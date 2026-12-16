using System.Diagnostics;
using DiscordRPC;
using DiscordRPC.IO;
using DiscordRPC.Logging;
using Newtonsoft.Json.Linq;

using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Manages Discord Rich Presence via the DiscordRPC library.
/// Thread-safe: all public methods are guarded by a <see cref="SemaphoreSlim"/>.
/// Idempotent: repeated connect/disconnect calls are safe no-ops.
/// Never throws to callers — failures are logged via <see cref="Debug.WriteLine"/>.
/// </summary>
public sealed class DiscordPresenceService : IDiscordPresenceService
{
    private const string ApplicationId = "1470224696976085096";

    /// <summary>
    /// Grace period between clearing the presence and tearing down the pipe.
    /// DiscordRPC.NET flushes presence frames on an internal worker thread; disposing
    /// immediately after <c>ClearPresence()</c> drops the queued clear frame, leaving a
    /// stale presence in Discord. The library exposes no synchronous flush, so we wait
    /// a bounded period to let the worker send it.
    /// </summary>
    private const int ClearFlushDelayMs = 250;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Func<DiscordRpcClient> _createClient;
    private DiscordRpcClient? _client;

    public DiscordPresenceService()
        => _createClient = () => new DiscordRpcClient(ApplicationId, client: WrapPipe(new ManagedNamedPipeClient()));

    /// <summary>Tests hand in a client over a fake pipe to read the frames Discord would get.</summary>
    internal DiscordPresenceService(Func<DiscordRpcClient> createClient) => _createClient = createClient;

    /// <summary>The activity's name (the card's "Listening to …" title), or null for the
    /// application's own ("Noctis"). Read by the pipe wrapper as each frame is written.</summary>
    private volatile string? _activityName;

    /// <summary>
    /// DiscordRPC's RichPresence has no "name" field (sealed, and cloned on the way out), but
    /// Discord takes one in SET_ACTIVITY and shows it as the card's title (asked 12-13: its
    /// answer echoed the name back). So the pipe the library writes to is wrapped, and the
    /// name is added to each activity frame as it goes out.
    /// </summary>
    internal INamedPipeClient WrapPipe(INamedPipeClient inner) => new NamingPipe(inner, () => _activityName);

    /// <summary>The name to send: the artist or the song title, as the status line's choice
    /// says, when the option is on; null (Discord uses "Noctis") otherwise.</summary>
    internal static string? ActivityName(DiscordPresenceTrack track, string title, string artist)
    {
        if (!track.SongInfoAsCardTitle) return null;
        var name = track.StatusDisplay switch
        {
            DiscordStatusDisplay.Title => Truncate(title, 128),
            DiscordStatusDisplay.AppName => null,
            _ => Truncate(artist, 128),
        };
        return string.IsNullOrEmpty(name) ? null : name;
    }

    /// <summary>Adds "name" to the activity of a SET_ACTIVITY frame. Any other frame, a clear
    /// (activity null) and anything unreadable come back unchanged.</summary>
    internal static string WithActivityName(string message, string? name)
    {
        if (string.IsNullOrEmpty(name) || !message.Contains("SET_ACTIVITY", StringComparison.Ordinal)) return message;
        try
        {
            // Dates stay text: a title that reads like one ("2020-01-01T00:00:00Z") would
            // otherwise be parsed and written back in another form.
            using var reader = new Newtonsoft.Json.JsonTextReader(new StringReader(message))
            {
                DateParseHandling = Newtonsoft.Json.DateParseHandling.None,
            };
            var body = JObject.Load(reader);
            if ((string?)body["cmd"] != "SET_ACTIVITY" || body["args"]?["activity"] is not JObject activity) return message;
            activity["name"] = name;
            return body.ToString(Newtonsoft.Json.Formatting.None);
        }
        catch (Newtonsoft.Json.JsonException) { return message; }
    }

    private sealed class NamingPipe(INamedPipeClient inner, Func<string?> name) : INamedPipeClient
    {
        public ILogger Logger { get => inner.Logger; set => inner.Logger = value; }
        public bool IsConnected => inner.IsConnected;
#pragma warning disable CS0618 // the interface still declares it
        public int ConnectedPipe => inner.ConnectedPipe;
#pragma warning restore CS0618
        public bool Connect(int pipe) => inner.Connect(pipe);
        public bool ReadFrame(out PipeFrame frame) => inner.ReadFrame(out frame);
        public bool WriteFrame(PipeFrame frame)
        {
            if (frame.Opcode == Opcode.Frame)
            {
                var original = frame.Message;
                var message = WithActivityName(original, name());
                // Message's setter takes the text as it is; PipeFrame's constructor would
                // serialize the string again, as a quoted JSON string.
                if (!ReferenceEquals(message, original)) frame.Message = message;
            }
            return inner.WriteFrame(frame);
        }
        public void Close() => inner.Close();
        public void Dispose() => inner.Dispose();
    }

    // Monotonic stamp for presence mutations (updates and clears). SemaphoreSlim
    // wakes waiters in no particular order, so when tracks are skipped rapidly an
    // older update could acquire the gate AFTER a newer one and overwrite Discord
    // with a stale song. Each call takes a stamp on entry and bails inside the
    // gate if a newer call has arrived since — last call wins.
    private long _presenceSequence;

    // Last successfully-published artwork key and the track it belonged to.
    // Used to avoid flipping good art to the app icon when the artwork relay
    // transiently drops mid-track (relay outage -> null URL -> would otherwise
    // overwrite the cached cover with the logo).
    private string? _lastArtworkKey;
    private string? _lastTrackIdentity;

    /// <summary>Track we have already reported as having no cover, so seeks don't repeat it.</summary>
    private string? _noArtLoggedForIdentity;

    public bool IsConnected => _client is { IsInitialized: true, IsDisposed: false };

    // Background reconnect. Bounded so a permanently-absent Discord doesn't retry
    // forever, and cancelled by Disconnect/Dispose.
    private const int ReconnectDelaySeconds = 30;
    private const int MaxReconnectAttempts = 20;   // ~10 minutes
    private int _reconnectAttempts;
    private CancellationTokenSource? _reconnectCts;

    /// <summary>Set by the owner; reconnect stops when this returns false.</summary>
    public Func<bool>? IsEnabled { get; set; }

    private void ScheduleReconnect()
    {
        if (_reconnectAttempts >= MaxReconnectAttempts) return;
        if (_reconnectCts != null) return;   // one in flight is enough

        var cts = new CancellationTokenSource();
        _reconnectCts = cts;

        _ = Task.Run(async () =>
        {
            try
            {
                while (!cts.IsCancellationRequested && _reconnectAttempts < MaxReconnectAttempts)
                {
                    await Task.Delay(TimeSpan.FromSeconds(ReconnectDelaySeconds), cts.Token);
                    if (cts.IsCancellationRequested) return;
                    if (IsEnabled?.Invoke() == false) return;
                    if (IsConnected) return;

                    _reconnectAttempts++;
                    if (await ConnectAsync(cts.Token)) return;
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { Debug.WriteLine($"[Discord] Reconnect loop: {ex.Message}"); }
            finally
            {
                if (ReferenceEquals(_reconnectCts, cts))
                {
                    _reconnectCts = null;
                    cts.Dispose();
                }
            }
        });
    }

    private void CancelReconnect()
    {
        var cts = _reconnectCts;
        _reconnectCts = null;
        try { cts?.Cancel(); cts?.Dispose(); } catch { }
    }

    public event Action? Connected;

    public async Task<bool> ConnectAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        var connectedNow = false;
        try
        {
            if (IsConnected) return true;

            // Tear down stale client if it exists
            DisposeClient();

            var client = _createClient();
            client.SkipIdenticalPresence = true;

            // Discord answers a SET_ACTIVITY it refuses with an error and keeps showing the
            // previous activity, so this is the only sign an update never took effect.
            client.OnError += (_, e) =>
                DebugLog.Write("Discord", $"Discord refused the update: ({e.Code}) {e.Message}");

            client.OnConnectionFailed += (_, _) =>
                Debug.WriteLine("[Discord] Connection failed — Discord may not be running.");

            var ok = await Task.Run(() => client.Initialize(), ct);
            if (!ok)
            {
                Debug.WriteLine("[Discord] Initialize returned false.");
                DebugLog.Write("Discord",
                    "Could not open the Discord RPC pipe — Discord may not be running. Will retry.");
                client.Dispose();

                // Retry in the background. ConnectAsync is called exactly once,
                // fire-and-forget, from SettingsViewModel.LoadAsync — so if Discord
                // wasn't running at that moment the user got no presence at all for the
                // rest of the session (every publish site is gated on IsConnected) until
                // they manually toggled the setting off and on.
                ScheduleReconnect();
                return false;
            }

            _client = client;
            // Reset the retry budget on success. Without this the count only ever grew, so
            // once a session had spent all 20 attempts (Discord closed for a while) no later
            // drop could ever be recovered from — ScheduleReconnect became a permanent no-op.
            _reconnectAttempts = 0;
            Debug.WriteLine("[Discord] Connected.");
            DebugLog.Write("Discord", "Rich Presence connected.");
            connectedNow = true;
            return true;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Discord] ConnectAsync failed: {ex.Message}");
            return false;
        }
        finally
        {
            _gate.Release();
            // After the gate: the handler publishes the playing song, which takes the gate itself.
            if (connectedNow)
            {
                try { Connected?.Invoke(); }
                catch (Exception ex) { Debug.WriteLine($"[Discord] Connected handler: {ex.Message}"); }
            }
        }
    }

    public async Task DisconnectAsync()
    {
        CancelReconnect();
        await _gate.WaitAsync();
        try
        {
            // Flush a clear frame and give the RPC worker time to send it before we
            // close the pipe — otherwise the presence lingers in Discord after toggle-off.
            if (_client is { IsDisposed: false })
            {
                try { _client.ClearPresence(); } catch { /* best effort */ }
                await Task.Delay(ClearFlushDelayMs);
            }

            DisposeClient();
            Debug.WriteLine("[Discord] Disconnected.");
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Discord] DisconnectAsync failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task UpdateAsync(DiscordPresenceTrack track, TimeSpan position, TimeSpan? duration, bool isPlaying)
    {
        var seq = Interlocked.Increment(ref _presenceSequence);
        await _gate.WaitAsync();
        try
        {
            if (seq != Interlocked.Read(ref _presenceSequence)) return; // superseded by a newer update/clear
            if (!IsConnected) return;

            var title = string.IsNullOrWhiteSpace(track.Title) ? "Unknown" : track.Title;
            var artist = string.IsNullOrWhiteSpace(track.Artist) ? "Unknown Artist" : track.Artist;
            var album = track.Album;

            var identity = TrackIdentity(title, artist, album);
            var artworkKey = ResolveArtworkKey(track.ArtworkUrl, identity, _lastArtworkKey, _lastTrackIdentity);
            if (artworkKey != null)
            {
                _lastArtworkKey = artworkKey;
                _lastTrackIdentity = identity;
            }
            else if (!string.Equals(_noArtLoggedForIdentity, identity, StringComparison.Ordinal))
            {
                // With no key the image is omitted and Discord falls back to the application
                // icon — which is exactly what "I can't see album covers" looks like. Say so
                // once per track; the Loon log line alongside it names the reason.
                _noArtLoggedForIdentity = identity;
                DebugLog.Write("Discord",
                    $"Published \"{title}\" without a cover; Discord shows the app icon instead.");
            }

            var presence = new RichPresence
            {
                Type = ActivityType.Listening,
                StatusDisplay = MapStatusDisplay(track.StatusDisplay),
                Details = Truncate(title, 128),
                State = Truncate(isPlaying ? artist : BuildPausedState(artist, position), 128),
                // Only the artwork URL goes in here. Every asset *name* this used to send
                // ("noctis_icon" large, "play"/"pause" small) has to exist in the Discord
                // application's Art Assets, and it has none — GET /oauth2/applications/
                // {id}/assets returns []. Discord answers SET_ACTIVITY by echoing the
                // activity back with unknown asset names stripped, so those keys never
                // rendered; they only replaced the cover with a broken-image placeholder
                // whenever the relay URL was missing. A null key is omitted from the
                // payload, which is what Discord did with them anyway.
                Assets = new Assets
                {
                    LargeImageKey = artworkKey,
                    LargeImageText = BuildLargeImageText(artworkKey, album, artist, track.ShowAlbum),
                },
            };

            if (isPlaying && duration.HasValue && duration.Value.TotalSeconds > 0)
            {
                var now = DateTime.UtcNow;
                presence.Timestamps = new Timestamps
                {
                    Start = now - position,
                    End = now + (duration.Value - position),
                };
            }
            else if (!isPlaying)
            {
                presence.Timestamps = PausedTimestamps(position, duration, DateTime.UtcNow);
            }

            // SkipIdenticalPresence compares every field except StatusDisplay, so a change of
            // the status line alone (Settings while paused: no timestamps to differ) was
            // dropped and the member list kept the old line until the next song. The name is
            // not a field of the library's at all, so a change of it alone is forced too.
            var client = _client!;
            var name = ActivityName(track, title, artist);
            var forceSend = StatusDisplayChanged(client.CurrentPresence, presence)
                || !string.Equals(name, _activityName, StringComparison.Ordinal);
            _activityName = name;
            if (forceSend) client.SkipIdenticalPresence = false;
            try { client.SetPresence(presence); }
            finally { if (forceSend) client.SkipIdenticalPresence = true; }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Discord] UpdateAsync failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ClearAsync()
    {
        var seq = Interlocked.Increment(ref _presenceSequence);
        await _gate.WaitAsync();
        try
        {
            if (seq != Interlocked.Read(ref _presenceSequence)) return; // superseded by a newer update
            _client?.ClearPresence();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Discord] ClearAsync failed: {ex.Message}");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Forgets the cached artwork key. Called when the artwork relay drops: a reconnect
    /// rotates its clientId, so every URL handed out under the old one is dead. Without
    /// this, position updates kept re-publishing that dead URL and Discord replaced the
    /// cover with a broken-image placeholder instead of simply keeping the last good art.
    /// </summary>
    public void InvalidateArtworkCache()
    {
        _lastArtworkKey = null;
        _lastTrackIdentity = null;
    }

    public void Dispose()
    {
        // Best-effort synchronous teardown (called from DI container or shutdown path)
        CancelReconnect();
        try
        {
            DisposeClient();
        }
        catch
        {
            // Ignore disposal errors
        }
    }

    // ── Helpers ──

    private void DisposeClient()
    {
        // Forget cached art so a later reconnect can't reuse a key from a prior session.
        InvalidateArtworkCache();

        if (_client == null) return;
        try
        {
            _client.ClearPresence();
            _client.Dispose();
        }
        catch
        {
            // Ignore errors during teardown
        }
        _client = null;
    }

    /// <summary>Stable identity for a track, used to scope cached artwork keys.</summary>
    private static string TrackIdentity(string title, string artist, string? album)
        => $"{title}{artist}{album}";

    /// <summary>
    /// Which presence field Discord's one-line status shows after "Listening to": State
    /// carries the artist, Details the title, and Name the application's name.
    /// </summary>
    internal static StatusDisplayType MapStatusDisplay(DiscordStatusDisplay display) => display switch
    {
        DiscordStatusDisplay.Title => StatusDisplayType.Details,
        DiscordStatusDisplay.AppName => StatusDisplayType.Name,
        _ => StatusDisplayType.State,
    };

    /// <summary>
    /// True when <paramref name="next"/> differs from the last sent presence in its status
    /// line. The library's identical-presence check ignores that field, so such an update
    /// must be sent with the check off or it never reaches Discord.
    /// </summary>
    internal static bool StatusDisplayChanged(RichPresence? current, RichPresence next)
        => current != null && current.StatusDisplay != next.StatusDisplay;

    /// <summary>How far before now the paused bar ends, so a viewer whose clock runs up to this
    /// much behind still sees the bar standing still.</summary>
    private static readonly TimeSpan PausedBarSlack = TimeSpan.FromMinutes(1);

    /// <summary>How far ahead a bar paused at 0:00 starts: it stands at 0:00 until then.</summary>
    private static readonly TimeSpan PausedAtStartHorizon = TimeSpan.FromDays(30);

    /// <summary>
    /// The paused card's time bar (GitHub #311; PR #313 by AnonymousWP). Without timestamps Discord draws its own green
    /// counter from when it got the activity, which reads as a song playing from 0:00. With
    /// both it draws a Listening bar of (end - start) with clamp(now - start, 0, end - start)
    /// played (its web client, read 2026-12-16), so a bar only stands still at one of its two
    /// ends: the bar ends at the paused position, standing at it for as long as the pause lasts.
    /// At the very start it stands at 0:00 of the song's length instead; with neither a
    /// position nor a length there is no bar to draw (null, as before).
    /// </summary>
    internal static Timestamps? PausedTimestamps(TimeSpan position, TimeSpan? duration, DateTime nowUtc)
    {
        if (position >= TimeSpan.FromSeconds(1))
        {
            var end = nowUtc - PausedBarSlack;
            return new Timestamps { Start = end - position, End = end };
        }
        if (duration is { TotalSeconds: > 0 } length)
        {
            var start = nowUtc + PausedAtStartHorizon;
            return new Timestamps { Start = start, End = start + length };
        }
        return null;
    }

    // The paused position as text too: the bar stands still (PausedTimestamps), but its right
    // end is the position, not the song's length.
    internal static string BuildPausedState(string artist, TimeSpan position)
    {
        var time = position.TotalHours >= 1
            ? position.ToString(@"h\:mm\:ss")
            : position.ToString(@"m\:ss");
        return $"\u23F8 {artist.Trim()} \u00B7 {time}";
    }

    /// <summary>
    /// The large image's hover text, which Discord's "Listening to" card renders as the
    /// third line under the artist. Album by default; with "Show album" off the line is
    /// dropped entirely rather than repeating the artist. Always null without an image
    /// key — Discord ignores text on an asset that isn't there.
    /// </summary>
    internal static string? BuildLargeImageText(string? artworkKey, string? album, string artist, bool showAlbum)
    {
        if (artworkKey == null) return null;
        if (!showAlbum) return null;
        return Truncate(!string.IsNullOrWhiteSpace(album) ? album : artist, 128);
    }

    /// <summary>
    /// Chooses the Discord <c>LargeImageKey</c>. Prefers a fresh artwork URL; if none is
    /// available (relay transiently down) it reuses the last good key for the SAME track so
    /// Discord keeps showing the already-cached cover instead of losing it. Returns null
    /// for a track we have no art for at all, which omits the image from the payload —
    /// the application has no uploaded art assets to fall back on, so naming one only
    /// produced a broken-image placeholder.
    /// </summary>
    public static string? ResolveArtworkKey(string? incomingUrl, string identity, string? lastKey, string? lastIdentity)
    {
        if (!string.IsNullOrWhiteSpace(incomingUrl)) return incomingUrl;
        if (lastKey != null && string.Equals(identity, lastIdentity, StringComparison.Ordinal)) return lastKey;
        return null;
    }

    /// <summary>
    /// Truncates a string to fit Discord's field limits (max 128 chars)
    /// and pads to meet the minimum 2-character requirement.
    /// Discord rejects the entire SET_ACTIVITY (error 4000, "length must be at least 2
    /// characters long") when any text field is 1 char.
    /// </summary>
    internal static string Truncate(string? value, int maxLength)
    {
        // DiscordRPC trims every field before sending, so measure what it will send: a tag
        // like "A " passed the length check here, went out as "A" and Discord refused the
        // whole update, leaving the previous song on the card.
        value = value?.Trim();
        if (string.IsNullOrEmpty(value)) return string.Empty;
        var cut = maxLength - 3;
        // Never split an emoji (or any surrogate pair) in half: the lone high surrogate is
        // not valid UTF-8 and reaches Discord as U+FFFD, a "?" box before the "...".
        if (value.Length > maxLength && char.IsHighSurrogate(value[cut - 1])) cut--;
        var result = value.Length <= maxLength ? value : value[..cut] + "...";
        // Discord requires all text fields to be at least 2 characters.
        // Single-char names (e.g. album "?") cause the entire SetPresence call to fail silently.
        if (result.Length == 1)
            result = result + "\u200B"; // zero-width space pad
        return result;
    }
}
