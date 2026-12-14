using Android.Content;
using Android.Media;
using Android.OS;
using Android.Runtime;
using AndroidX.Media3.Common;
using AndroidX.Media3.DataSource;
using AndroidX.Media3.ExoPlayer;
using AndroidX.Media3.ExoPlayer.Analytics;
using AndroidX.Media3.ExoPlayer.Audio;
using AndroidX.Media3.ExoPlayer.Source;
using AndroidX.Media3.ExoPlayer.Upstream;
using Avalonia.Threading;
using Noctis.Mobile.Services;
using Noctis.Models;
using Noctis.Services;
using AUri = Android.Net.Uri;
using JFile = Java.IO.File;
using JInteger = Java.Lang.Integer;
// Android.Media also defines AudioAttributes and MediaMetadata; alias the Media3 ones we
// mean (same pattern as AUri/JFile above) rather than fully-qualifying every use.
using AudioAttributes = AndroidX.Media3.Common.AudioAttributes;
using MediaMetadata = AndroidX.Media3.Common.MediaMetadata;
using Noctis.Localization;

namespace Noctis.Android.Services;

/// <summary>
/// IAudioPlayer over Media3 ExoPlayer. Main-thread only (ExoPlayer's application looper
/// is the Android main thread, which is also Avalonia's UI thread here), so no locking
/// and no marshalling: listener callbacks and the position timer already run there.
/// Gapless: the next file is appended to ExoPlayer's item list by PrepareNext; the
/// automatic transition raises TrackEnded, and the ViewModel's Play(next) is answered
/// without a restart because the path matches the item already playing.
/// </summary>
public sealed class Media3AudioPlayer : IAudioPlayer
{
    private const int PositionPollMs = 250;

    private const int StreamConnectTimeoutMs = 5000;
    private const int StreamReadTimeoutMs = 15000;
    /// <summary>Retries of a failed load before the error surfaces (the stock policy allows 3).</summary>
    private const int StreamLoadRetries = 1;

    private readonly Context _context;
    private readonly ILibraryService _library;
    private readonly IPersistenceService _persistence;
    private readonly IExoPlayer _player;
    // The signed-in desktop and its device key for stream requests (SetStreamAuth); null when
    // signed out. Read on ExoPlayer's loader threads by StreamAuthResolver.
    private volatile StreamAuth? _streamAuth;
    private readonly Listener _listener;
    // Audio stutter diagnostics (#mobile-beta 12-01): underruns, and the main thread's lateness
    // read off the position tick, with the collections around them (PlaybackHealth).
    private readonly AudioHealthListener _health;
    private readonly PlaybackHealth _playbackHealth = new();
    private string? _lastOutputLine;
    private readonly SessionForwardingPlayer _sessionPlayer;
    private readonly MeterTap _meterTap = new(RowEqLevels.Shared);
    // ReplayGain, scaled in the audio sink (ReplayGainAudioProcessor): each queued item's level is
    // set here on the main thread and taken up by the sink at that item's first sample.
    private readonly ReplayGainStage _replayGain = new();
    private ReplayGainMode _rgMode = ReplayGainMode.Off;
    private double _rgPreampDb;
    private bool _rgPreventClipping = true;
    // The position poll runs on the main looper's own Handler, not a DispatcherTimer. At
    // DispatcherPriority.Background Avalonia pumps the timer together with frames, so it
    // stopped whenever the app drew nothing, screen off included (device run 2026-09-22:
    // engine at 110 s, UI and the 5 s resume checkpoint frozen at 00:32 until a tap). A
    // Handler message is delivered whether or not anything renders, on the same thread as
    // before (the main looper is Avalonia's UI thread here), so no marshalling changes.
    private readonly Handler _positionHandler = new(Looper.MainLooper!);
    private int _positionPumpGeneration;

    private Dictionary<string, Track>? _byPath;
    private bool _gapless = true;
    private bool _autoTransitionPending;
    private bool _disposed;
    private int _volume = 100;
    private int _volumeAdjust;
    private bool _muted;
    // The sleep timer's fade-out layer (SetPlaybackFadeGain), on top of the volume; back to 1
    // whenever playback starts, so the song after a timer that paused is heard again.
    private double _fadeGain = 1.0;

    public event EventHandler? TrackEnded;
    public event EventHandler<TimeSpan>? PositionChanged;
    public event EventHandler<string>? PlaybackError;
    public event EventHandler<TimeSpan>? DurationResolved;
    public event EventHandler<string>? OutputModeChanged;

    /// <summary>
    /// Raised when the MediaSession's own Next transport command arrives (notification,
    /// lock screen, Bluetooth) — see <see cref="SessionForwardingPlayer"/>. Android-specific:
    /// deliberately not on <see cref="IAudioPlayer"/> since desktop has no out-of-process
    /// transport to route. The Task 9 ViewModel wiring subscribes to this to advance the
    /// queue the same way the in-app Next button does.
    /// </summary>
    public event EventHandler? SessionNextRequested;

    /// <summary>Raised for the session's own Previous transport command. See <see cref="SessionNextRequested"/>.</summary>
    public event EventHandler? SessionPreviousRequested;

    /// <summary>
    /// Raised for the session's Play while nothing is loaded (State Stopped: the queue ran out,
    /// or was restored after process death). Our Stop() clears ExoPlayer's items, so the
    /// session's own Play (Util.handlePlayButtonAction: prepare() when IDLE, then play())
    /// prepared an empty playlist and nothing played while the app still showed the song.
    /// The ViewModel starts what its own Play button would.
    /// </summary>
    public event EventHandler? SessionPlayRequested;

    /// <summary>Whether the app queue has a next/previous track, for the media session's
    /// transport buttons. ExoPlayer's own item list holds at most the current track plus a
    /// prepared gapless successor, so it is not the right source: under Repeat One it never
    /// has a next item, yet the queue always does. The Task 9 wiring points these at the
    /// ViewModel's queue.</summary>
    public Func<bool>? HasNextInQueue { get; set; }

    /// <summary>See <see cref="HasNextInQueue"/>.</summary>
    public Func<bool>? HasPreviousInQueue { get; set; }

    /// <summary>
    /// Where a desktop song ("noctis-remote://…") plays from: its downloaded file, else its
    /// https stream URL (INoctisAccountService.ResolvePlaybackUri); null for every other path.
    /// The MediaItem's id stays the library path, so the gapless handoff and the metadata
    /// lookup still match by it, and no URL reaches the session's MediaControllers.
    /// </summary>
    public Func<string, string?>? ResolveRemote { get; set; }

    public Media3AudioPlayer(Context context, ILibraryService library, IPersistenceService persistence)
    {
        _context = context;
        _library = library;
        _persistence = persistence;

        var attributes = new AudioAttributes.Builder()
            .SetUsage(C.UsageMedia)
            .SetContentType(C.AudioContentTypeMusic)
            .Build();
        // The stock source stack with one addition for http: streams from the owner's desktop
        // authenticate with its device key in a header (SetStreamAuth), never in the URL, so
        // the key is in no MediaItem URI and no logged address. The resolver adds the header
        // per request, and only to the signed-in desktop's stream endpoint (StreamAuthScope) —
        // not as a factory-wide default request property, which would hand the key to any URL
        // the player were ever given. Files and content:// URIs never reach it.
        // Timeouts: the stock 8 s connect + three backed-off retries left a desktop song buffering
        // for over a minute (66 s measured on the emulator) when the desktop was off, before the
        // queue could move on. A LAN desktop that is up answers in milliseconds, so fail fast.
        var http = new DefaultHttpDataSource.Factory()
            .SetConnectTimeoutMs(StreamConnectTimeoutMs)
            .SetReadTimeoutMs(StreamReadTimeoutMs);
        var httpSources = new ResolvingDataSource.Factory(http, new StreamAuthResolver(this));
        // ExtensionRendererModeOn: the bundled FFmpeg renderer is tried only after the phone's
        // own decoders, so it is used for ALAC (no MediaCodec on most phones) and nothing else.
        // The audio sink carries the meter tap (MeterTap), which feeds the playing row's bars.
        var renderers = new TappedRenderersFactory(context, _meterTap, _replayGain)
            .SetExtensionRendererMode(DefaultRenderersFactory.ExtensionRendererModeOn);
        _player = new ExoPlayerBuilder(context, renderers)
            .SetMediaSourceFactory(new DefaultMediaSourceFactory(new DefaultDataSource.Factory(context, httpSources))
                .SetLoadErrorHandlingPolicy(new DefaultLoadErrorHandlingPolicy(StreamLoadRetries)))
            .SetAudioAttributes(attributes, true)     // true = Media3 handles audio focus (pause on loss, duck on transient)
            .SetHandleAudioBecomingNoisy(true)        // headphones unplugged → pause
            // CPU and Wi-Fi awake while playing with the screen off: a desktop stream stalls if
            // the radio powers down (WakeModeLocal held only the CPU). Files are unaffected.
            .SetWakeMode(C.WakeModeNetwork)
            .Build();
        _listener = new Listener(this);
        _player.AddListener(_listener);
        _health = new AudioHealthListener(this);
        _player.AddAnalyticsListener(_health);
        _ = HasDecoder("audio/alac"); // logged at startup; the account service asks the same (cached) answer
        PlaybackEngine.Player = _player;

        // Wraps _player for the MediaSession only (PlaybackEngine.SessionPlayer): intercepts
        // the session's own Next/Previous so they route through the queue instead of seeking
        // ExoPlayer's item list directly. See SessionForwardingPlayer's doc comment.
        _sessionPlayer = new SessionForwardingPlayer(this, _player);
        PlaybackEngine.SessionPlayer = _sessionPlayer;

        OutputLatency = EstimateOutputLatency(context);
        _meterTap.HardwareLatencyMs = (int)OutputLatency.TotalMilliseconds;
        _library.LibraryUpdated += OnLibraryUpdated;
    }

    public PlaybackState State { get; private set; } = PlaybackState.Stopped;
    public TimeSpan Duration { get; private set; }
    public TimeSpan Position { get; private set; }
    public TimeSpan OutputLatency { get; }
    public long CurrentSessionId { get; private set; }
    public string? CurrentMediaPath { get; private set; }

    public int Volume { get => _volume; set { _volume = Math.Clamp(value, 0, 100); ApplyVolume(); } }
    public int VolumeAdjust { get => _volumeAdjust; set { _volumeAdjust = Math.Clamp(value, -100, 100); ApplyVolume(); } }
    public bool IsMuted { get => _muted; set { _muted = value; ApplyVolume(); } }
    public long PendingSeekMs { get; set; } = -1;

    public bool ExclusiveModeActive => false;
    public bool EqualizerActive => false;
    public string OutputDescription => "Android AudioTrack (Media3)";
    public double ReplayGainAppliedDb
    {
        get
        {
            var gain = _replayGain.GainFor(CurrentMediaPath);
            return gain == 1f ? 0 : 20 * Math.Log10(gain);
        }
    }

    public void Play(string filePath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath)) return;
        CurrentSessionId++;

        // Gapless handoff already happened inside ExoPlayer: the ViewModel is telling us
        // what we are already playing. Do not restart it.
        if (_autoTransitionPending && _player.CurrentMediaItem?.MediaId == filePath)
        {
            _autoTransitionPending = false;
            CurrentMediaPath = filePath;
            _replayGain.Announce(filePath);
            State = PlaybackState.Playing;
            RaiseDurationIfKnown();
            EnsureServiceStarted();
            StartPositionPump();
            return;
        }

        _autoTransitionPending = false;
        _replayGain.Announce(filePath);
        _player.SetMediaItem(BuildItem(filePath));
        ForgetUnqueuedReplayGain();
        _player.Prepare();
        if (PendingSeekMs >= 0)
        {
            _player.SeekTo(PendingSeekMs);
            PendingSeekMs = -1;
        }
        _fadeGain = 1.0;
        ApplyVolume();
        _player.Play();
        CurrentMediaPath = filePath;
        Position = TimeSpan.Zero;
        State = PlaybackState.Playing;
        EnsureServiceStarted();
        StartPositionPump();
    }

    public void Pause()
    {
        if (_disposed || State != PlaybackState.Playing) return;
        _player.Pause();
        State = PlaybackState.Paused;
        // Only our own Pause() stops the poll: an externally-caused pause (audio focus,
        // headphone unplug, lock-screen) never calls this, so the timer keeps ticking and
        // OnPlayerPosition's "the tick is where the UI catches up" resync still fires.
        StopPositionPump();
    }

    public void Resume()
    {
        if (_disposed || State != PlaybackState.Paused) return;
        ResetFade();
        _player.Play();
        State = PlaybackState.Playing;
        // OnTaskRemoved stops the service when the app is swiped away paused; resuming after a
        // reopen needs it back as much as Play() does (see EnsureServiceStarted).
        EnsureServiceStarted();
        StartPositionPump();
    }

    public void Stop()
    {
        if (_disposed) return;
        StopPositionPump();
        _player.Stop();
        _player.ClearMediaItems();
        _autoTransitionPending = false;
        CurrentMediaPath = null;
        Position = TimeSpan.Zero;
        State = PlaybackState.Stopped;
    }

    public void Seek(TimeSpan position)
    {
        if (_disposed || State == PlaybackState.Stopped) return;
        _player.SeekTo((long)position.TotalMilliseconds);
        Position = position;
        PositionChanged?.Invoke(this, position);
    }

    public void SetGapless(bool enabled)
    {
        _gapless = enabled;
        if (!enabled) CancelPreparedNext();
    }

    public void PrepareNext(string filePath, long startPositionMs = -1)
    {
        if (_disposed || !_gapless || _player.MediaItemCount == 0) return;
        var current = _player.CurrentMediaItemIndex;
        if (_player.MediaItemCount > current + 1 && _player.GetMediaItemAt(current + 1)?.MediaId == filePath)
            return; // already queued
        TrimAfterCurrent();
        // Its level is set now and taken up by the sink at its first sample, not before.
        _player.AddMediaItem(BuildItem(filePath));
        ForgetUnqueuedReplayGain();
    }

    public void CancelPreparedNext()
    {
        if (_disposed) return;
        TrimAfterCurrent();
    }

    private void TrimAfterCurrent()
    {
        var current = _player.CurrentMediaItemIndex;
        while (_player.MediaItemCount > current + 1)
            _player.RemoveMediaItem(_player.MediaItemCount - 1);
    }

    /// <summary>
    /// The signed-in desktop ("https://host:port") and its device key, sent as the
    /// X-Noctis-Key header with that desktop's stream requests; nulls once signed out. Set only
    /// while signed in. Any thread: the next request reads it.
    /// </summary>
    public void SetStreamAuth(string? serverUrl, string? deviceKey) =>
        _streamAuth = string.IsNullOrEmpty(serverUrl) || string.IsNullOrEmpty(deviceKey) ? null : new StreamAuth(serverUrl, deviceKey);

    private sealed record StreamAuth(string ServerUrl, string DeviceKey);

    public void SetPlaybackRate(double rate)
    {
        if (_disposed) return;
        _player.SetPlaybackSpeed((float)Math.Clamp(rate, 0.5, 2.0));
    }

    public void CommitVolume() { }
    public void SetNormalization(bool enabled) { }
    public void SetExclusiveMode(bool enabled) { }
    public void ApplyReplayGain(string mode, double preampDb) => ApplyReplayGain(mode, preampDb, _rgPreventClipping);

    /// <summary>
    /// Settings › Listening › ReplayGain. Every queued item's level is worked out again
    /// (ReplayGainLevel, from the song's tags) and the playing one glides to its new level in the
    /// sink (ReplayGainStage.SettingsRampMs); the next song takes its own at its first sample.
    /// </summary>
    public void ApplyReplayGain(string mode, double preampDb, bool preventClipping)
    {
        if (_disposed) return;
        var parsed = ReplayGainLevel.ParseMode(mode);
        var preamp = double.IsFinite(preampDb) ? Math.Clamp(preampDb, ReplayGainLevel.MinPreampDb, ReplayGainLevel.MaxPreampDb) : 0;
        var changed = parsed != _rgMode || preamp != _rgPreampDb || preventClipping != _rgPreventClipping;
        _rgMode = parsed;
        _rgPreampDb = preamp;
        _rgPreventClipping = preventClipping;
        if (changed) RefreshReplayGain(log: true);
    }

    /// <summary>The level a song plays at under the current settings (1 = as it is).</summary>
    private double ReplayGainFor(Track? track) =>
        ReplayGainLevel.Linear(_rgMode, track, _rgPreampDb, _rgPreventClipping);

    /// <summary>Main thread: every item in ExoPlayer's list gets its level again (settings or tags
    /// changed), then the sink glides the playing one there.</summary>
    private void RefreshReplayGain(bool log)
    {
        for (var i = 0; i < _player.MediaItemCount; i++)
        {
            var id = _player.GetMediaItemAt(i)?.MediaId;
            if (id == null) continue;
            var track = Lookup(id);
            _replayGain.SetGain(id, ReplayGainFor(track));
            if (log) LogReplayGain(track, id);
        }
        _replayGain.Refresh();
    }

    /// <summary>Drops the levels of items no longer in ExoPlayer's list.</summary>
    private void ForgetUnqueuedReplayGain()
    {
        var ids = new List<string>(_player.MediaItemCount);
        for (var i = 0; i < _player.MediaItemCount; i++)
            if (_player.GetMediaItemAt(i)?.MediaId is { } id) ids.Add(id);
        _replayGain.Retain(ids);
    }

    /// <summary>"ReplayGain: Track, 'Song': track -7.84 dB, album -6.10 dB, peak 0.988, pre-amp 0.0 dB,
    /// clip guard on -> -7.84 dB" in the exported log, once per item built (and per settings change).</summary>
    private void LogReplayGain(Track? track, string path)
    {
        var gain = _replayGain.GainFor(path);
        if (_rgMode == ReplayGainMode.Off && gain == 1f) return;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        string Num(double? v, string format) => v is { } d ? d.ToString(format, inv) : "none";
        var applied = gain == 1f ? "0.00" : (20 * Math.Log10(gain)).ToString("+0.00;-0.00", inv);
        DebugLog.Write("Audio", $"ReplayGain: {ReplayGainLevel.ModeName(_rgMode)}, '{track?.Title ?? FallbackTitle(path)}': " +
            $"track {Num(track?.ReplayGainTrackDb, "+0.00;-0.00")} dB, album {Num(track?.ReplayGainAlbumDb, "+0.00;-0.00")} dB, " +
            $"peak {Num(track?.ReplayGainTrackPeak, "0.000")}, pre-amp {_rgPreampDb.ToString("+0.0;-0.0;0.0", inv)} dB, " +
            $"clip guard {(_rgPreventClipping ? "on" : "off")} -> {applied} dB");
    }
    public void SetCrossfade(bool enabled, int durationSeconds, AutoMixFadeCurve fadeCurve = AutoMixFadeCurve.SmoothEase, bool fadeOut = true, bool overlap = false) { }
    public void SetPitchSemitones(double semitones) { }
    public void SetUpmixMode(string mode) { }
    public void SetAdvancedEqualizer(bool enabled, float[] bands, float preampDb) { }

    // ── ExoPlayer callbacks (main thread) ──

    private void OnPlaybackStateChanged(int playbackState)
    {
        if (playbackState == BasePlayer.InterfaceConsts.StateReady)
        {
            RaiseDurationIfKnown();
        }
        else if (playbackState == BasePlayer.InterfaceConsts.StateEnded)
        {
            // End of the LAST item (an auto-advance to a queued item raises
            // OnMediaItemTransition instead, never Ended).
            StopPositionPump();
            State = PlaybackState.Stopped;
            TrackEnded?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnMediaItemTransition(MediaItem? item, int reason)
    {
        if (reason != BasePlayer.InterfaceConsts.MediaItemTransitionReasonAuto || item == null) return;
        // ExoPlayer moved to the item PrepareNext queued: tell the ViewModel the previous
        // track ended; its Play(next) will match this item and leave it running.
        _autoTransitionPending = true;
        CurrentMediaPath = item.MediaId;
        // The sink took up this item's level at its first sample already; this is the fallback
        // for a sink that could not name the item (ReplayGainAudioProcessor).
        _replayGain.Announce(item.MediaId);
        Position = TimeSpan.Zero;
        TrackEnded?.Invoke(this, EventArgs.Empty);
    }

    private void OnPlayerError(PlaybackException error)
    {
        StopPositionPump();
        State = PlaybackState.Stopped;
        if (CurrentMediaPath is { } path && !SafGrants.CanRead(_context, path))
        {
            PlaybackError?.Invoke(this, Loc.T(Noctis.Mobile.Services.DeviceMusicScan.IsDeviceMusicPath(path)
                ? "Mobile.Player.LostMusicAccess" : "Mobile.Player.LostFolderAccess"));
            return;
        }
        // Redacted: the text reaches the log and the Now Playing error line.
        PlaybackError?.Invoke(this, LogRedactor.Redact($"{error.ErrorCodeName}: {error.Message}"));
    }

    /// <summary>
    /// A song whose audio no decoder on this phone accepts does not fail in Media3: the audio
    /// renderer is left disabled and the clock runs, so it "plays" in silence to the end
    /// (reproduced with an ALAC .m4a on an emulator that has no ALAC decoder: session PLAYING,
    /// position advancing, AudioFlinger "0 are active"). Surface it as a playback error so the
    /// queue skips it and the reason is visible, instead of silence.
    /// </summary>
    private void OnTracksChanged(Tracks tracks)
    {
        if (!tracks.ContainsType(C.TrackTypeAudio) || tracks.IsTypeSupported(C.TrackTypeAudio, true)) return;
        var mime = FirstAudioMime(tracks);
        DebugLog.Write("Audio", $"No decoder on this phone for {mime ?? "an unknown format"}; skipping the song");
        StopPositionPump();
        State = PlaybackState.Stopped;
        PlaybackError?.Invoke(this, Loc.T("Mobile.Player.CantDecode", mime == null ? Loc.T("Mobile.Player.UnknownFormat") : DescribeMime(mime)));
    }

    private static string? FirstAudioMime(Tracks tracks)
    {
        // Groups is an untyped Java list: its items may arrive as plain Java objects.
        foreach (var item in tracks.Groups)
        {
            var group = item as Tracks.Group ?? (item as Java.Lang.Object)?.JavaCast<Tracks.Group>();
            if (group == null || group.Type != C.TrackTypeAudio) continue;
            for (var i = 0; i < group.Length; i++)
                if (group.GetTrackFormat(i).SampleMimeType is { Length: > 0 } mime) return mime;
        }
        return null;
    }

    private static string DescribeMime(string mime) => mime switch
    {
        "audio/alac" => "ALAC (Apple Lossless)",
        _ => mime,
    };

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> DecoderCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether this phone has a decoder for <paramref name="mime"/> (e.g. "audio/alac", missing on
    /// many phones). Asked of MediaCodecList once per type and logged, so an exported log answers
    /// "why is this song silent" without a debugger. False when the list cannot be read: the
    /// caller then takes the path that plays everywhere (FLAC from the desktop).
    /// </summary>
    internal static bool HasDecoder(string mime) => DecoderCache.GetOrAdd(mime, QueryDecoders);

    private static bool QueryDecoders(string mime)
    {
        try
        {
            var infos = new MediaCodecList(MediaCodecListKind.RegularCodecs).GetCodecInfos() ?? Array.Empty<MediaCodecInfo>();
            var names = infos
                .Where(i => !i.IsEncoder && i.GetSupportedTypes().Any(t => string.Equals(t, mime, StringComparison.OrdinalIgnoreCase)))
                .Select(i => i.Name)
                .ToList();
            var ffmpeg = FfmpegSupports(mime);
            DebugLog.Write("Audio", $"Decoders for {mime}: {(names.Count == 0 ? "none" : string.Join(", ", names))}; bundled FFmpeg: {(ffmpeg ? "yes" : "no")}");
            return names.Count > 0 || ffmpeg;
        }
        catch (Exception ex)
        {
            DebugLog.Write("Audio", $"Decoder list unavailable: {ex.GetType().Name}");
            return FfmpegSupports(mime);
        }
    }

    /// <summary>
    /// Whether the bundled Media3 FFmpeg extension (Libs/media3-decoder-ffmpeg-*.aar, unbound)
    /// loaded its native library and was built with a decoder for <paramref name="mime"/>.
    /// Static Java call through JNI: FfmpegLibrary.supportsFormat(String).
    /// </summary>
    private static bool FfmpegSupports(string mime)
    {
        try
        {
            using var cls = Java.Lang.Class.ForName("androidx.media3.decoder.ffmpeg.FfmpegLibrary");
            var method = JNIEnv.GetStaticMethodID(cls.Handle, "supportsFormat", "(Ljava/lang/String;)Z");
            using var jmime = new Java.Lang.String(mime);
            return JNIEnv.CallStaticBooleanMethod(cls.Handle, method, new JValue(jmime));
        }
        catch (Exception ex)
        {
            DebugLog.Write("Audio", $"Bundled FFmpeg unavailable: {ex.GetType().Name}");
            return false;
        }
    }

    private void OnIsPlayingChanged(bool isPlaying)
    {
        // Audio focus loss, headphone unplug and lock-screen Pause all land here without a
        // Pause() call from us. Mirror it so the ViewModel's next toggle does the right thing.
        // No PlayWhenReady check, and StateReady required for the pause: see PlayerStateMirror.
        MirrorState(PlayerStateMirror.OnIsPlayingChanged(State, isPlaying,
            _player.PlaybackState == BasePlayer.InterfaceConsts.StateReady));
    }

    /// <summary>
    /// A permanent focus loss or a session Pause while a stream is still buffering clears
    /// PlayWhenReady with no IsPlaying change (buffering made it false already), so
    /// OnIsPlayingChanged never saw it and State stayed Playing over a paused player.
    /// </summary>
    private void OnPlayWhenReadyChanged(bool playWhenReady, int reason)
    {
        var next = PlayerStateMirror.OnPlayWhenReadyChanged(State, playWhenReady);
        if (next != State) DebugLog.Write("Audio", $"Paused from outside the app (reason {reason}, playback state {_player.PlaybackState})");
        MirrorState(next);
    }

    private void MirrorState(PlaybackState next)
    {
        if (next == State) return;
        if (next == PlaybackState.Paused)
        {
            // Deliberately do NOT stop the poll timer here (unlike our own Pause()): it must
            // keep ticking through an external pause, because PollPosition's tick is the only
            // thing that drives OnPlayerPosition, which is how the ViewModel notices this
            // state change happened at all.
            State = PlaybackState.Paused;
        }
        else if (next == PlaybackState.Playing)
        {
            // Mirror image of our own Resume(): a session Play (notification, lock screen,
            // Bluetooth) reaches ExoPlayer directly — SessionForwardingPlayer only intercepts
            // seek-to-next/previous, not play/pause — so nothing else here restarts the timer.
            // Without this the UI freezes (no more PositionChanged ticks) and IsPlaying/State
            // silently disagree until the next unrelated tick, if any.
            State = PlaybackState.Playing;
            ResetFade();
            StartPositionPump();
        }
    }

    /// <summary>
    /// Starts (or restarts) the 250 ms position poll. Idempotent in effect: a restart orphans
    /// the running chain, whose next tick sees a stale generation and stops, so there is never
    /// more than one live chain and no RemoveCallbacks bookkeeping.
    /// </summary>
    private void StartPositionPump()
    {
        var generation = ++_positionPumpGeneration;
        _playbackHealth.Restart();
        _positionHandler.PostDelayed(() => PositionTick(generation), PositionPollMs);
    }

    private void StopPositionPump() => _positionPumpGeneration++;

    private void PositionTick(int generation)
    {
        if (_disposed || generation != _positionPumpGeneration) return;
        if (State == PlaybackState.Playing
            && _playbackHealth.Tick(System.Diagnostics.Stopwatch.GetElapsedTime(0).TotalMilliseconds, PositionPollMs, InBackground) is { } late)
            DebugLog.Write("Audio", late);
        PollPosition();
        // An outside pause (focus loss, unplug, lock screen) leaves the chain running so that
        // this tick tells the ViewModel; once it has, a paused player has nothing more to say.
        // It ran four times a second for as long as the app lived (battery). Resume() and
        // OnIsPlayingChanged's Play branch start a new chain; Seek reports its own position.
        if (State == PlaybackState.Paused) return;
        _positionHandler.PostDelayed(() => PositionTick(generation), PositionPollMs);
    }

    private void PollPosition()
    {
        if (_disposed || CurrentMediaPath == null) return;
        var ms = _player.CurrentPosition;
        if (ms < 0) return;
        Position = TimeSpan.FromMilliseconds(ms);
        PositionChanged?.Invoke(this, Position);
    }

    private void RaiseDurationIfKnown()
    {
        var ms = _player.Duration;
        if (ms == C.TimeUnset || ms <= 0) return;
        Duration = TimeSpan.FromMilliseconds(ms);
        DurationResolved?.Invoke(this, Duration);
    }

    private void ApplyVolume()
    {
        if (_disposed) return;
        var gain = _muted ? 0f : (_volume / 100f) * (1f + _volumeAdjust / 100f) * (float)_fadeGain;
        _player.Volume = Math.Clamp(gain, 0f, 1f);
    }

    /// <summary>
    /// The sleep timer's fade (NowPlayingViewModel.SleepTimer): a gain under the volume, which it
    /// never changes. Set straight away: the ViewModel steps it on every 250 ms position tick, as
    /// the desktop's ramps do, so the steps are already small.
    /// </summary>
    public void SetPlaybackFadeGain(double gain, int rampMs)
    {
        if (_disposed) return;
        _fadeGain = Math.Clamp(gain, 0.0, 1.0);
        ApplyVolume();
    }

    private void ResetFade()
    {
        if (_fadeGain >= 1.0) return;
        _fadeGain = 1.0;
        ApplyVolume();
    }

    private void EnsureServiceStarted()
    {
        // No one-way latch: OnTaskRemoved stops the service whenever the app is swiped away
        // while not playing (the normal case) while this player instance lives on across a
        // reopen, so a latch here would leave the next Play() with no MediaSession, no
        // notification and no foreground-service protection. StartService on an
        // already-running service is cheap. API 26+ throws if called while the app has no
        // visible activity in the foreground (background start restriction); log and carry
        // on rather than crash playback over a missing notification.
        //
        // StartService, NOT StartForegroundService, now that the service really does go
        // foreground. Media3 owns that promotion: MediaNotificationManager.startForeground()
        // calls ContextCompat.startForegroundService() and Util.setForegroundServiceNotification()
        // back to back itself (verified against the 1.11.0 bytecode), so the 5-second
        // startForegroundService → startForeground contract is opened and honoured in one
        // synchronous step, with its own start intent that MediaSessionService.onStartCommand
        // recognises. If we opened that contract here instead, we would owe the system a
        // startForeground() that only arrives after Media3's internal MediaController has
        // connected and decided the player should be in the foreground — asynchronous, and
        // never at all for a paused player — so a background start would trade a missing
        // notification for a ForegroundServiceDidNotStartInTime kill. All this call has to do
        // is get the service instantiated so OnCreate can AddSession; it runs right after
        // _player.Play() from a visible activity, which is exactly when a plain start is legal.
        try
        {
            _context.StartService(new Intent(_context, typeof(NoctisPlaybackService)));
        }
        catch (Exception ex)
        {
            DebugLog.Write("Audio", $"StartService failed: {ex.Message}");
        }
    }

    private MediaItem BuildItem(string path)
    {
        var uri = PlaybackUri(path);

        var meta = new MediaMetadata.Builder();
        var track = Lookup(path);
        _replayGain.SetGain(path, ReplayGainFor(track), track?.Title ?? FallbackTitle(path));
        LogReplayGain(track, path);
        if (track != null)
        {
            meta.SetTitle(track.Title).SetArtist(track.Artist).SetAlbumTitle(track.Album);
            // The bytes, not a file:// artworkUri. SystemUI draws the notification and the
            // lock screen in its own process and cannot read a path inside our private files
            // dir, so a URI there renders as a blank cover. A cached cover can be a full-size
            // scan, so a big one is shrunk first (SessionArtworkBytes, cached per album);
            // a missing or unreadable file must never take the rest of the metadata down
            // with it, hence the guard and the catch.
            // A track with its own embedded cover (TrackArtwork) shows that, not its album's.
            var art = !string.IsNullOrEmpty(track.AlbumArtworkPath) && File.Exists(track.AlbumArtworkPath)
                ? track.AlbumArtworkPath
                : _persistence.GetArtworkPath(track.AlbumId);
            // Only a cover already read goes on here. Reading (and for a big scan, decoding and
            // re-encoding) one ran on this thread, the UI thread, at every skip and again for the
            // song queued behind it: a 3000 px PNG cover is a full decode, hundreds of ms on a
            // mid-range phone (beta, Realme 7 Pro: "song skipping is laggy"). A cover not read yet
            // is read on the pool and put on the item when it is ready (ApplySessionArtwork).
            if (File.Exists(art))
            {
                if (CachedSessionArtwork(art) is { } bytes)
                    meta.SetArtworkData(bytes, JInteger.ValueOf(MediaMetadata.PictureTypeFrontCover));
                else
                    LoadSessionArtworkInBackground(path, art, track.Title);
            }
        }
        else
        {
            meta.SetTitle(FallbackTitle(path));
        }

        return new MediaItem.Builder()
            .SetUri(uri)
            .SetMediaId(path)
            .SetMediaMetadata(meta.Build())
            .Build();
    }

    // The last few session covers, by path, size and write time: a queue passes the same
    // album's cover for every song, and shrinking a full-size scan is not free. Filled on pool
    // threads (LoadSessionArtworkInBackground), read on the main thread: locked.
    private readonly Dictionary<string, byte[]> _sessionArtwork = new();
    private readonly HashSet<string> _sessionArtworkLoading = new();
    private const int SessionArtworkCacheSize = 8;

    private static string SessionArtworkKey(string path)
    {
        var info = new FileInfo(path);
        return $"{path}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
    }

    /// <summary>The session cover for <paramref name="art"/> when it has been read already; null otherwise.</summary>
    private byte[]? CachedSessionArtwork(string art)
    {
        var key = SessionArtworkKey(art);
        lock (_sessionArtwork) return _sessionArtwork.TryGetValue(key, out var bytes) ? bytes : null;
    }

    /// <summary>Reads <paramref name="art"/> on the pool, then puts it on every queued item of
    /// <paramref name="mediaPath"/> (the playing one, the one queued behind it).</summary>
    private void LoadSessionArtworkInBackground(string mediaPath, string art, string? title)
    {
        var key = SessionArtworkKey(art);
        lock (_sessionArtwork)
            if (!_sessionArtworkLoading.Add(key)) return;
        _ = Task.Run(() =>
        {
            byte[]? bytes = null;
            try
            {
                bytes = SessionArtworkBytes(art);
            }
            catch (Exception ex)
            {
                DebugLog.Write("Audio", $"Artwork read failed for '{title}': {ex.Message}");
            }
            lock (_sessionArtwork)
            {
                _sessionArtworkLoading.Remove(key);
                if (bytes != null)
                {
                    if (_sessionArtwork.Count >= SessionArtworkCacheSize) _sessionArtwork.Clear();
                    _sessionArtwork[key] = bytes;
                }
            }
            if (bytes != null) _positionHandler.Post(() => ApplySessionArtwork(mediaPath, bytes));
        });
    }

    /// <summary>
    /// Main thread: the cover onto the items of <paramref name="mediaPath"/> still in the list.
    /// The item is rebuilt from itself (same URI, same id), so ExoPlayer updates it in place
    /// (ProgressiveMediaSource.canUpdateMediaItem) instead of re-preparing the playing song.
    /// </summary>
    private void ApplySessionArtwork(string mediaPath, byte[] bytes)
    {
        if (_disposed) return;
        try
        {
            for (var i = 0; i < _player.MediaItemCount; i++)
            {
                var item = _player.GetMediaItemAt(i);
                if (item?.MediaId != mediaPath || item.MediaMetadata.ArtworkData != null) continue;
                var meta = item.MediaMetadata.BuildUpon()
                    .SetArtworkData(bytes, JInteger.ValueOf(MediaMetadata.PictureTypeFrontCover))
                    .Build();
                _player.ReplaceMediaItem(i, item.BuildUpon().SetMediaMetadata(meta).Build());
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Audio", $"Session artwork update failed: {ex.Message}");
        }
    }

    /// <summary>The cover bytes for the session: the file itself when small, else a
    /// <see cref="SessionArtwork.MaxEdge"/> px JPEG of it (Media3 copies these bytes on every
    /// update; a 16.5 MB scan per queued song ran the heap out). Null when it can't be decoded.
    /// Pool thread (LoadSessionArtworkInBackground): BitmapFactory is thread-safe.</summary>
    private static byte[]? SessionArtworkBytes(string path)
    {
        var info = new FileInfo(path);
        if (!SessionArtwork.NeedsShrinking(info.Length)) return File.ReadAllBytes(path);

        var bounds = new global::Android.Graphics.BitmapFactory.Options { InJustDecodeBounds = true };
        global::Android.Graphics.BitmapFactory.DecodeFile(path, bounds);
        var options = new global::Android.Graphics.BitmapFactory.Options
        {
            InSampleSize = SessionArtwork.SampleSize(bounds.OutWidth, bounds.OutHeight),
        };
        using var bitmap = global::Android.Graphics.BitmapFactory.DecodeFile(path, options);
        if (bitmap == null) return null;
        using var stream = new MemoryStream();
        bitmap.Compress(global::Android.Graphics.Bitmap.CompressFormat.Jpeg!, 88, stream);
        bitmap.Recycle();
        return stream.ToArray();
    }

    /// <summary>What ExoPlayer reads for <paramref name="path"/>: a desktop song's download or
    /// stream (<see cref="ResolveRemote"/>), a SAF content:// URI, or a file.</summary>
    private AUri PlaybackUri(string path)
    {
        string? resolved = null;
        try
        {
            resolved = ResolveRemote?.Invoke(path);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Audio", $"Resolving a desktop song failed: {ex.Message}");
        }
        if (resolved != null)
        {
            return resolved.StartsWith("http", StringComparison.OrdinalIgnoreCase) || resolved.StartsWith("file://", StringComparison.OrdinalIgnoreCase)
                ? AUri.Parse(resolved)!
                : AUri.FromFile(new JFile(resolved))!;
        }
        // An unresolved desktop song (signed out) falls through to a file that is not there:
        // ExoPlayer reports a source error, which the ViewModel handles like any unreadable file.
        return path.StartsWith("content://", StringComparison.Ordinal)
            ? AUri.Parse(path)!
            : AUri.FromFile(new JFile(path))!;
    }

    /// <summary>
    /// Title for a path with no library match. GetFileNameWithoutExtension is meaningless for
    /// a SAF/MediaStore content:// URI like "content://…/document/…1234" (no file name, just
    /// an opaque id in the path) — decode the URI's last path segment instead, or fall back to
    /// a plain label when even that is empty. Any other scheme (a desktop song's
    /// noctis-remote://, a URL) or a query is never shown: it is no title, and the notification
    /// and every MediaController would see it.
    /// </summary>
    private static string FallbackTitle(string path)
    {
        var unknown = Loc.T("Mobile.Player.UnknownTrack");
        if (path.StartsWith("content://", StringComparison.Ordinal))
        {
            var last = AUri.Parse(path)?.LastPathSegment;
            var decoded = string.IsNullOrEmpty(last) ? null : AUri.Decode(last);
            return string.IsNullOrWhiteSpace(decoded) ? unknown : decoded;
        }
        if (path.Contains("://", StringComparison.Ordinal) || path.Contains('?')) return unknown;
        var name = Path.GetFileNameWithoutExtension(path);
        return string.IsNullOrWhiteSpace(name) ? unknown : name;
    }

    private Track? Lookup(string path)
    {
        if (_byPath == null)
        {
            try
            {
                // Tracks is the live backing list; a background scan can mutate it mid-enumeration
                // on this same UI thread's track-change path. Snapshot before grouping and, if the
                // snapshot itself races a mutation, fall back to no metadata for this item rather
                // than crashing the transition — _byPath stays null so the next call retries.
                _byPath = _library.Tracks.ToArray().GroupBy(t => t.FilePath).ToDictionary(g => g.Key, g => g.First());
            }
            catch (InvalidOperationException ex)
            {
                DebugLog.Write("Audio", $"Track lookup snapshot raced a library update: {ex.Message}");
                return null;
            }
        }
        return _byPath.GetValueOrDefault(path);
    }

    private void OnLibraryUpdated(object? sender, EventArgs e)
    {
        _byPath = null;
        // A song's ReplayGain may have just been read (the tag backfill, a sync with the desktop).
        // The event can come from a pool thread; ExoPlayer is only touched on the main looper.
        if (_rgMode != ReplayGainMode.Off)
            _positionHandler.Post(() =>
            {
                if (!_disposed) RefreshReplayGain(log: false);
            });
    }

    /// <summary>
    /// ExoPlayer's position already tracks the AudioTrack head, so what remains is the
    /// output buffer the mixer holds: two buffers of the device's native size is the
    /// usual figure. Zero when the properties are unavailable.
    /// </summary>
    private static TimeSpan EstimateOutputLatency(Context context)
    {
        try
        {
            var audio = (AudioManager?)context.GetSystemService(Context.AudioService);
            var frames = int.TryParse(audio?.GetProperty(AudioManager.PropertyOutputFramesPerBuffer), out var f) ? f : 0;
            var rate = int.TryParse(audio?.GetProperty(AudioManager.PropertyOutputSampleRate), out var r) ? r : 0;
            if (frames > 0 && rate > 0)
                return TimeSpan.FromSeconds(2.0 * frames / rate);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Audio", $"Output latency probe failed: {ex.Message}");
        }
        return TimeSpan.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopPositionPump();
        _library.LibraryUpdated -= OnLibraryUpdated;
        _player.RemoveListener(_listener);
        _player.RemoveAnalyticsListener(_health);
        // NoctisPlaybackService may still hold a MediaSession wrapping _sessionPlayer (which
        // wraps _player): stop it before releasing the player so its OnDestroy releases the
        // session while the player it wraps is still alive, instead of the session touching a
        // released Java object later. StopService is a request, not a synchronous wait for
        // OnDestroy, but ordering it first is the best this process can do.
        try
        {
            _context.StopService(new Intent(_context, typeof(NoctisPlaybackService)));
        }
        catch (Exception ex)
        {
            DebugLog.Write("Audio", $"StopService failed: {ex.Message}");
        }
        _player.Release();
        if (ReferenceEquals(PlaybackEngine.Player, _player)) PlaybackEngine.Player = null;
        if (ReferenceEquals(PlaybackEngine.SessionPlayer, _sessionPlayer)) PlaybackEngine.SessionPlayer = null;
        // Deterministic JNI global-ref release rather than waiting on finalization.
        _listener.Dispose();
        _health.Dispose();
        _sessionPlayer.Dispose();
    }

    // ── Audio stutter diagnostics (main thread: analytics callbacks come on the player's looper) ──

    private void OnAudioUnderrun(long bufferMs, long sinceFeedMs) =>
        DebugLog.Write("Audio", _playbackHealth.Underrun(System.Diagnostics.Stopwatch.GetElapsedTime(0).TotalMilliseconds,
            bufferMs, sinceFeedMs, ProcessState()));

    /// <summary>"Audio output: 44100 Hz, PCM encoding 2, buffer 500 ms (88200 bytes)": once per
    /// new AudioTrack whose shape differs from the last one's.</summary>
    private void OnAudioTrackInitialized(AudioSinkAudioTrackConfig config)
    {
        var frameBytes = config.Encoding switch { C.EncodingPcm16bit => 2, C.EncodingPcmFloat or C.EncodingPcm32bit => 4, C.EncodingPcm24bit => 3, _ => 0 }
                         * Math.Max(1, System.Numerics.BitOperations.PopCount((uint)config.ChannelConfig));
        var ms = frameBytes > 0 && config.SampleRate > 0 ? 1000L * config.BufferSize / frameBytes / config.SampleRate : -1;
        var line = $"Audio output: {config.SampleRate} Hz, encoding {config.Encoding}, buffer {(ms >= 0 ? $"{ms} ms" : "?")} ({config.BufferSize} bytes)" +
                   $"{(config.Offload ? ", offload" : "")}{(config.Tunneling ? ", tunneling" : "")}";
        if (line == _lastOutputLine) return;
        _lastOutputLine = line;
        DebugLog.Write("Audio", line);
    }

    /// <summary>How Android ranks the process (100 with the app on screen, 125 for the foreground
    /// service that keeps it playing in the background); -1 when it cannot say.</summary>
    private static int Importance()
    {
        try
        {
            using var info = new global::Android.App.ActivityManager.RunningAppProcessInfo();
            global::Android.App.ActivityManager.GetMyMemoryState(info);
            return (int)info.Importance;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>The app is not on screen: the lines say so, as a stutter "with the app closed" is
    /// one of the reports. Asked only when a line is written.</summary>
    private static bool InBackground() => Importance() is not (100 or -1);

    private static string ProcessState()
    {
        var importance = Importance();
        if (importance < 0) return "process state unknown";
        var name = importance switch
        {
            100 => "foreground",
            125 => "foreground service",
            <= 200 => "visible",
            <= 230 => "perceptible",
            <= 300 => "service",
            _ => "cached",
        };
        return $"process {name} ({importance})";
    }

    /// <summary>The queue's next/previous may have changed without anything new playing (Repeat
    /// toggled, a song queued or removed): the lock screen and notification buttons follow.
    /// Main thread.</summary>
    public void NotifyQueueCommandsChanged()
    {
        if (!_disposed) _sessionPlayer.NotifyQueueCommandsChanged();
    }

    private void RaiseSessionNextRequested() => SessionNextRequested?.Invoke(this, EventArgs.Empty);
    private void RaiseSessionPreviousRequested() => SessionPreviousRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Whether the session's Play goes to the ViewModel (<see cref="SessionPlayRequested"/>)
    /// instead of ExoPlayer: nothing is loaded and someone listens. Paused stays ExoPlayer's own
    /// resume, which OnIsPlayingChanged mirrors.</summary>
    private bool RoutesSessionPlay => !_disposed && State == PlaybackState.Stopped && SessionPlayRequested != null;

    /// <summary>Adds the device key header to the signed-in desktop's stream requests; every
    /// other request passes through untouched. Runs on ExoPlayer's loader threads.</summary>
    /// <summary>
    /// The stock renderers over a stock DefaultAudioSink (what DefaultRenderersFactory.buildAudioSink
    /// builds in Media3 1.11) with two audio processors added: a TeeAudioProcessor into the meter
    /// tap (it meters the song as decoded), then ReplayGain's gain stage. Both the platform
    /// decoders' renderer and the FFmpeg one write to this one sink.
    /// </summary>
    private sealed class TappedRenderersFactory : DefaultRenderersFactory
    {
        private readonly MeterTap _tap;
        private readonly ReplayGainStage _replayGain;

        public TappedRenderersFactory(Context context, MeterTap tap, ReplayGainStage replayGain) : base(context)
        {
            _tap = tap;
            _replayGain = replayGain;
        }

        protected override IAudioSink? BuildAudioSink(Context context, bool enableFloatOutput, bool enableAudioOutputPlaybackParameters)
        {
            var sink = new DefaultAudioSink.Builder(context)
                .SetEnableFloatOutput(enableFloatOutput)
                .SetEnableAudioOutputPlaybackParameters(enableAudioOutputPlaybackParameters)
                .SetAudioProcessors(new AndroidX.Media3.Common.Audio.IAudioProcessor[] { new TeeAudioProcessor(_tap), new ReplayGainAudioProcessor(_replayGain) })
                .Build();
            _tap.Sink = sink;
            return sink;
        }
    }

    private sealed class StreamAuthResolver : Java.Lang.Object, ResolvingDataSource.IResolver
    {
        private readonly Media3AudioPlayer _owner;
        public StreamAuthResolver(Media3AudioPlayer owner) => _owner = owner;

        public DataSpec? ResolveDataSpec(DataSpec? dataSpec)
        {
            var auth = _owner._streamAuth;
            if (dataSpec == null || auth == null || !StreamAuthScope.Allows(dataSpec.Uri?.ToString(), auth.ServerUrl)) return dataSpec;
            return dataSpec.WithAdditionalHeaders(new Dictionary<string, string> { [StreamAuthScope.HeaderName] = auth.DeviceKey });
        }

        public AUri? ResolveReportedUri(AUri? uri) => uri;
    }

    /// <summary>Media3's analytics: only the audio output's underruns, its errors and each new
    /// AudioTrack. Every argument is a new Java peer, disposed at once (see Listener.OnEvents).</summary>
    private sealed class AudioHealthListener : Java.Lang.Object, IAnalyticsListener
    {
        private readonly Media3AudioPlayer _owner;
        public AudioHealthListener(Media3AudioPlayer owner) => _owner = owner;

        public void OnAudioUnderrun(AnalyticsListenerEventTime? eventTime, int bufferSize, long bufferSizeMs, long elapsedSinceLastFeedMs)
        {
            eventTime?.Dispose();
            _owner.OnAudioUnderrun(bufferSizeMs, elapsedSinceLastFeedMs);
        }

        public void OnAudioSinkError(AnalyticsListenerEventTime? eventTime, Java.Lang.Exception? audioSinkError)
        {
            eventTime?.Dispose();
            DebugLog.Write("Audio", $"Audio output error: {audioSinkError?.GetType().Name}: {LogRedactor.Redact(audioSinkError?.Message ?? "")}");
            audioSinkError?.Dispose();
        }

        public void OnAudioTrackInitialized(AnalyticsListenerEventTime? eventTime, AudioSinkAudioTrackConfig? audioTrackConfig)
        {
            eventTime?.Dispose();
            if (audioTrackConfig is null) return;
            _owner.OnAudioTrackInitialized(audioTrackConfig);
            audioTrackConfig.Dispose();
        }

        public void OnEvents(IPlayer? player, AnalyticsListenerEvents? events) => events?.Dispose();

        // The generated Java side of this class forwards every one of AnalyticsListener's 81
        // methods into managed code, not only those above (obj/.../Media3AudioPlayer_AudioHealthListener.java),
        // and one not written here wraps its arguments in new Java peers that die undisposed: the
        // Java GC bridge inside the next collection (see Listener.OnEvents). These repeat while a
        // song plays: the loading flag flips each time the 50 s buffer refills (Media3 1.11.1
        // DefaultLoadControl, min = max = 50 000 ms; a file is read 1 MB at a time,
        // ProgressiveMediaSource.DEFAULT_LOADING_CHECK_INTERVAL_BYTES), each read a load start and
        // end, and a stream a bandwidth estimate. Disposed at once like the others.
        public void OnIsLoadingChanged(AnalyticsListenerEventTime? eventTime, bool isLoading) => eventTime?.Dispose();

        public void OnLoadingChanged(AnalyticsListenerEventTime? eventTime, bool isLoading) => eventTime?.Dispose();

        public void OnLoadStarted(AnalyticsListenerEventTime? eventTime, LoadEventInfo? loadEventInfo, MediaLoadData? mediaLoadData, int retryCount) =>
            DisposeAll(eventTime, loadEventInfo, mediaLoadData);

        public void OnLoadCompleted(AnalyticsListenerEventTime? eventTime, LoadEventInfo? loadEventInfo, MediaLoadData? mediaLoadData) =>
            DisposeAll(eventTime, loadEventInfo, mediaLoadData);

        public void OnBandwidthEstimate(AnalyticsListenerEventTime? eventTime, int totalLoadTimeMs, long totalBytesLoaded, long bitrateEstimate) =>
            eventTime?.Dispose();

        private static void DisposeAll(Java.Lang.Object? a, Java.Lang.Object? b, Java.Lang.Object? c)
        {
            a?.Dispose();
            b?.Dispose();
            c?.Dispose();
        }
    }

    /// <summary>Java-side listener; every IPlayerListener method has a default body, so only these are overridden.</summary>
    private sealed class Listener : Java.Lang.Object, IPlayerListener
    {
        private readonly Media3AudioPlayer _owner;
        public Listener(Media3AudioPlayer owner) => _owner = owner;
        public void OnPlaybackStateChanged(int playbackState) => _owner.OnPlaybackStateChanged(playbackState);
        public void OnMediaItemTransition(MediaItem? mediaItem, int reason) => _owner.OnMediaItemTransition(mediaItem, reason);
        public void OnPlayerError(PlaybackException error) => _owner.OnPlayerError(error);
        public void OnTracksChanged(Tracks tracks) => _owner.OnTracksChanged(tracks);
        public void OnIsPlayingChanged(bool isPlaying) => _owner.OnIsPlayingChanged(isPlaying);
        public void OnPlayWhenReadyChanged(bool playWhenReady, int reason) => _owner.OnPlayWhenReadyChanged(playWhenReady, reason);

        /// <summary>
        /// Unused, but Java calls it after every batch of player events and the binding wraps
        /// its argument in a new managed peer each time. A Java peer that dies undisposed makes
        /// the next minor GC run the Java GC bridge, a full Java collection inside the pause:
        /// 60-75 ms of every ~80 ms lyrics stall on an S23 (11-17). Disposed here, it never
        /// reaches the bridge.
        /// </summary>
        public void OnEvents(IPlayer? player, PlayerEvents? events) => events?.Dispose();
    }

    /// <summary>
    /// Wraps _player for the MediaSession only. MediaSession.Builder(context, player) hands
    /// session-originated transport commands — the notification, lock screen and Bluetooth
    /// Next/Previous — straight to the wrapped player's SeekToNextMediaItem/
    /// SeekToPreviousMediaItem. That jumps ExoPlayer's own media-item list with a SEEK
    /// transition reason, which OnMediaItemTransition ignores (only AUTO drives TrackEnded),
    /// so CurrentMediaPath, the ViewModel's CurrentTrack and the queue cursor all stay on the
    /// old track while a different one plays; when it then ends, TrackEnded advances the
    /// untouched cursor onto the same old track and plays it a second time from zero.
    /// Overriding these four methods to raise events instead keeps every transport path —
    /// in-app buttons and session controls alike — flowing through PlaybackQueue. Task 9's
    /// ViewModel wiring subscribes to SessionNextRequested/SessionPreviousRequested.
    ///
    /// Media3 derives the notification's Next/Previous buttons (and the media-button dispatch
    /// gate) from THIS player's AvailableCommands/IsCommandAvailable/HasNextMediaItem/
    /// HasPreviousMediaItem, which ForwardingPlayer forwards straight to the wrapped ExoPlayer
    /// by default. But ExoPlayer's own item list holds at most the current track plus one
    /// prepared gapless successor — "has next" there means "a gapless item happens to be
    /// queued right now", not "the app queue has a next track". Left unoverridden, the button
    /// vanishes whenever gapless is off, on the last prepared item, and permanently under
    /// Repeat One (PrepareUpcoming never queues a successor in that mode). Overriding all four
    /// to consult _owner.HasNextInQueue/HasPreviousInQueue instead keeps the notification in
    /// sync with what Next/Previous will actually do. Falls back to the base (ExoPlayer-driven)
    /// answer when a predicate is unset, so nothing regresses before Task 9 wires them.
    /// </summary>
    private sealed class SessionForwardingPlayer : ForwardingPlayer
    {
        private readonly Media3AudioPlayer _owner;
        public SessionForwardingPlayer(Media3AudioPlayer owner, IPlayer player) : base(player) => _owner = owner;

        public override void SeekToNext() => _owner.RaiseSessionNextRequested();
        public override void SeekToNextMediaItem() => _owner.RaiseSessionNextRequested();
        public override void SeekToPrevious() => _owner.RaiseSessionPreviousRequested();
        public override void SeekToPreviousMediaItem() => _owner.RaiseSessionPreviousRequested();

        // Nothing loaded: the session's prepare-then-play would only prepare an empty playlist
        // (straight to ENDED); the ViewModel loads and starts the song instead.
        public override void Prepare()
        {
            if (!_owner.RoutesSessionPlay) base.Prepare();
        }

        public override void Play()
        {
            if (_owner.RoutesSessionPlay) _owner.SessionPlayRequested?.Invoke(_owner, EventArgs.Empty);
            else base.Play();
        }

        public override bool HasNextMediaItem => _owner.HasNextInQueue?.Invoke() ?? base.HasNextMediaItem;
        public override bool HasPreviousMediaItem => _owner.HasPreviousInQueue?.Invoke() ?? base.HasPreviousMediaItem;

        public override bool IsCommandAvailable(int command)
        {
            if (IsNextCommand(command) && _owner.HasNextInQueue is { } hasNext) return hasNext();
            if (IsPreviousCommand(command) && _owner.HasPreviousInQueue is { } hasPrevious) return hasPrevious();
            return base.IsCommandAvailable(command);
        }

        // The session asks for the commands again and again while a song plays. Every answer
        // used to be three new Java peers (the wrapped player's commands, a builder, the built
        // commands) left to die undisposed, and a dead Java peer makes the next minor GC run
        // the Java GC bridge: a full Java collection inside the pause, 60-75 ms of every ~80 ms
        // lyrics stall on an S23 (11-17). The wrapped player's commands are kept (Java hands
        // back the same object, which then maps to this peer instead of a new one) and the
        // answer is reused while it and the queue's next/previous stay the same.
        private PlayerCommands? _baseCommands;
        private PlayerCommands? _answer;
        private bool? _answerNext, _answerPrevious;

        public override PlayerCommands AvailableCommands
        {
            get
            {
                var commands = base.AvailableCommands;
                if (!ReferenceEquals(commands, _baseCommands))
                {
                    _baseCommands?.Dispose();
                    _baseCommands = commands;
                    _answer?.Dispose();
                    _answer = null;
                }
                if (_owner.HasNextInQueue == null && _owner.HasPreviousInQueue == null) return commands;
                var next = _owner.HasNextInQueue?.Invoke();
                var previous = _owner.HasPreviousInQueue?.Invoke();
                if (_answer != null && next == _answerNext && previous == _answerPrevious) return _answer;
                using var builder = commands.BuildUpon();
                ApplyOverride(builder, BasePlayer.InterfaceConsts.CommandSeekToNext, next);
                ApplyOverride(builder, BasePlayer.InterfaceConsts.CommandSeekToNextMediaItem, next);
                ApplyOverride(builder, BasePlayer.InterfaceConsts.CommandSeekToPrevious, previous);
                ApplyOverride(builder, BasePlayer.InterfaceConsts.CommandSeekToPreviousMediaItem, previous);
                _answer?.Dispose();
                _answer = builder.Build();
                _answerNext = next;
                _answerPrevious = previous;
                return _answer;
            }
        }

        // The session re-reads the commands only when a listener is told they changed, and the
        // wrapped player says so for its own reasons alone. A queue change that plays nothing
        // new (Repeat switched on for the last song) left the lock screen without Next while
        // the app's own button worked (S23, 11-19). The listeners are kept so the owner can
        // tell them.
        private readonly List<IPlayerListener> _listeners = new();

        public override void AddListener(IPlayerListener? listener)
        {
            if (listener != null) _listeners.Add(listener);
            base.AddListener(listener);
        }

        public override void RemoveListener(IPlayerListener? listener)
        {
            if (listener != null) _listeners.Remove(listener);
            base.RemoveListener(listener);
        }

        /// <summary>Tells the session the queue's next/previous may have changed. Main thread.</summary>
        public void NotifyQueueCommandsChanged()
        {
            if (_owner.HasNextInQueue?.Invoke() == _answerNext && _owner.HasPreviousInQueue?.Invoke() == _answerPrevious) return;
            var commands = AvailableCommands;
            foreach (var listener in _listeners.ToArray()) listener.OnAvailableCommandsChanged(commands);
        }

        private static void ApplyOverride(PlayerCommands.Builder builder, int command, bool? available)
        {
            if (available is not { } on) return;
            if (on) builder.Add(command); else builder.Remove(command);
        }

        private static bool IsNextCommand(int command) =>
            command == BasePlayer.InterfaceConsts.CommandSeekToNext || command == BasePlayer.InterfaceConsts.CommandSeekToNextMediaItem;

        private static bool IsPreviousCommand(int command) =>
            command == BasePlayer.InterfaceConsts.CommandSeekToPrevious || command == BasePlayer.InterfaceConsts.CommandSeekToPreviousMediaItem;
    }
}
