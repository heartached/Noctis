using System.Globalization;
using System.Text.Json;

namespace Noctis.Services;

/// <summary>The two keyed artist art services the desktop's Artist Logos setting can pick.</summary>
public enum ArtistArtProvider
{
    Fanart,
    TheAudioDb,
}

/// <summary>An artist's art from one service, on disk: the transparent logo and the wide image
/// (either may be missing).</summary>
public sealed record ArtistArt(ArtistArtProvider Provider, string? LogoPath, string? WidePath)
{
    public bool IsEmpty => LogoPath == null && WidePath == null;
}

/// <summary>
/// Settings › Artwork › Artist Logos on the desktop (Discord 12-15): an artist's logo and wide
/// header image from fanart.tv or TheAudioDB, one service per call, cached on disk.
/// <list type="bullet">
/// <item><b>Which artist.</b> A MusicBrainz id the caller knows (the user's own pick of the
/// artist, else the songs' own MusicBrainz artist tag) is taken as it is. Without one the name
/// goes to MusicBrainz's search, keeping only hits of exactly that name (or alias) scored 90 or
/// more; namesakes are told apart by the library's song titles, and when nothing tells them
/// apart there is no art (a wrong artist's logo is worse than the name). MusicBrainz's one
/// request a second is kept across every lookup of this class, with the app's User-Agent.
/// TheAudioDB's own exact-name search stands in when MusicBrainz gives no answer.</item>
/// <item><b>Keys.</b> fanart.tv answers only with a key (401 "missing api_key or client_key
/// parameter" without one, measured 12-16): the build's project key (api_key) and/or the
/// user's personal key (client_key). TheAudioDB's free key may only be used for development
/// (its terms of use, 2025-07-01: "You cannot publish apps to an appstore unless you are a
/// paid subscriber"), so only the user's key or the build's. No key, no request; a key never
/// reaches a log line.</item>
/// <item><b>Only real art.</b> A logo must be a PNG (transparency), a wide image a JPEG or PNG,
/// both within the image bound. Nothing is drawn or generated in their place.</item>
/// <item><b>Cache.</b> <c>&lt;directory&gt;/&lt;service&gt;/&lt;hash of the name&gt;</c>: the files and
/// a small record of the answer, which stands for <see cref="DefaultRetryAfter"/>; a lookup
/// that got no answer records nothing, so the next visit asks again. MusicBrainz ids are kept
/// under <c>mbid/</c> (a found id for <see cref="MbidLifetime"/>, "none" for
/// <see cref="DefaultRetryAfter"/>). One lookup per artist and service at a time.</item>
/// </list>
/// </summary>
public sealed class ArtistArtService
{
    public const string FanartUrl = ArtistLogoService.FanartUrl;
    public const string TheAudioDbUrl = ArtistLogoService.TheAudioDbUrl;
    public const string MusicBrainzUrl = ArtistLogoService.MusicBrainzUrl;

    /// <summary>How long a recorded answer (art or none) stands before the service is asked again.</summary>
    public static readonly TimeSpan DefaultRetryAfter = TimeSpan.FromDays(14);

    /// <summary>How long a found MusicBrainz id is kept.</summary>
    public static readonly TimeSpan MbidLifetime = TimeSpan.FromDays(180);

    private static readonly string UserAgent =
        $"Noctis/{typeof(ArtistArtService).Assembly.GetName().Version?.ToString(3) ?? "1.0"} (https://github.com/heartached/Noctis)";

    // MusicBrainz's pace is per caller, not per page: shared by every instance.
    private static readonly SemaphoreSlim MusicBrainzGate = new(1, 1);
    private static DateTime _lastMusicBrainzCall = DateTime.MinValue;

    private readonly HttpClient _http;
    private readonly string _directory;
    private readonly Func<ArtistLogoKeys> _keys;
    private readonly Func<string, IEnumerable<string>>? _libraryTitles;
    private readonly TimeSpan _timeout, _retryAfter, _musicBrainzSpacing;
    private readonly Func<DateTime> _utcNow;
    private readonly SemaphoreSlim _lookupGate = new(1, 1);
    private readonly object _lock = new();
    private readonly Dictionary<string, Task<ArtistArt?>> _pending = new(StringComparer.Ordinal);

    /// <param name="keys">Read on every lookup: the user may type a key while the app runs.</param>
    /// <param name="libraryTitles">The library's song titles for a name, to tell namesakes apart.</param>
    public ArtistArtService(HttpClient http, string directory, Func<ArtistLogoKeys> keys,
        Func<string, IEnumerable<string>>? libraryTitles = null, TimeSpan? timeout = null, TimeSpan? retryAfter = null,
        TimeSpan? musicBrainzSpacing = null, Func<DateTime>? utcNow = null)
    {
        _http = http;
        _directory = directory;
        _keys = keys;
        _libraryTitles = libraryTitles;
        _timeout = timeout ?? ArtistLogoService.DefaultTimeout;
        _retryAfter = retryAfter ?? DefaultRetryAfter;
        _musicBrainzSpacing = musicBrainzSpacing ?? ArtistLogoService.MusicBrainzSpacing;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
    }

    /// <summary>Whether the service has a key to ask with.</summary>
    public bool IsEnabled(ArtistArtProvider provider)
    {
        var keys = SafeKeys();
        return provider == ArtistArtProvider.Fanart
            ? !string.IsNullOrWhiteSpace(keys.FanartProjectKey) || !string.IsNullOrWhiteSpace(keys.FanartClientKey)
            : keys.HasTheAudioDb;
    }

    private ArtistLogoKeys SafeKeys()
    {
        try { return _keys() ?? new ArtistLogoKeys(); }
        catch { return new ArtistLogoKeys(); }
    }

    private static string Folder(ArtistArtProvider provider) => provider == ArtistArtProvider.Fanart ? "fanart" : "theaudiodb";
    private string Dir(ArtistArtProvider provider) => Path.Combine(_directory, Folder(provider));
    internal string LogoPath(ArtistArtProvider p, string key) => Path.Combine(Dir(p), key + ".logo.png");
    internal string WidePath(ArtistArtProvider p, string key, bool png) => Path.Combine(Dir(p), key + (png ? ".wide.png" : ".wide.jpg"));
    internal string RecordPath(ArtistArtProvider p, string key) => Path.Combine(Dir(p), key + ".json");
    private string MbidPath(string key) => Path.Combine(_directory, "mbid", key + ".txt");

    private static bool IsAskable(string? artistName) =>
        !string.IsNullOrWhiteSpace(artistName)
        && !string.Equals(artistName.Trim(), "Unknown Artist", StringComparison.OrdinalIgnoreCase)
        && !string.Equals(artistName.Trim(), "Various Artists", StringComparison.OrdinalIgnoreCase);

    /// <summary>The art already on disk, or null. Never asks the network (and answers without a
    /// key: art fetched once stays).</summary>
    public ArtistArt? Cached(ArtistArtProvider provider, string artistName)
    {
        if (!IsAskable(artistName)) return null;
        var key = ArtistLogoService.Key(artistName);
        var logo = LogoPath(provider, key);
        string? wide = WidePath(provider, key, png: false);
        if (!File.Exists(wide)) wide = WidePath(provider, key, png: true);
        var art = new ArtistArt(provider, File.Exists(logo) ? logo : null, File.Exists(wide) ? wide : null);
        return art.IsEmpty ? null : art;
    }

    /// <summary>The service's answer for the artist is on record and recent: no request is made.</summary>
    public bool IsAnswered(ArtistArtProvider provider, string artistName, string? knownMbid = null)
    {
        if (!IsAskable(artistName)) return true;
        var record = ReadRecord(provider, ArtistLogoService.Key(artistName));
        return record != null && _utcNow() - record.At < _retryAfter && (knownMbid == null || record.Mbid == knownMbid);
    }

    /// <summary>
    /// The artist's art from the service: the cached files while the recorded answer is recent,
    /// else a lookup. Null when there is none, no key is set, the artist could not be told apart
    /// from a namesake, or the lookup failed; never throws for a failed lookup. Cancelling stops
    /// waiting; a lookup under way finishes and is cached for the next visit.
    /// </summary>
    /// <param name="knownMbid">The artist's MusicBrainz id when the caller knows it (a user's pick,
    /// the songs' tags): no name search then.</param>
    public async Task<ArtistArt?> GetAsync(ArtistArtProvider provider, string artistName, string? knownMbid = null, CancellationToken ct = default)
    {
        if (!IsAskable(artistName)) return null;
        ct.ThrowIfCancellationRequested();
        if (knownMbid != null && !Guid.TryParse(knownMbid, out _)) knownMbid = null;
        if (IsAnswered(provider, artistName, knownMbid) || !IsEnabled(provider)) return Cached(provider, artistName);
        var key = ArtistLogoService.Key(artistName);
        var pendingKey = Folder(provider) + "/" + key;
        Task<ArtistArt?> task;
        lock (_lock)
        {
            if (!_pending.TryGetValue(pendingKey, out task!))
            {
                task = Task.Run(() => FetchAsync(provider, artistName.Trim(), key, knownMbid));
                _pending[pendingKey] = task;
            }
        }
        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task<ArtistArt?> FetchAsync(ArtistArtProvider provider, string artistName, string key, string? knownMbid)
    {
        var keys = SafeKeys();
        try
        {
            await _lookupGate.WaitAsync().ConfigureAwait(false);
            try
            {
                using var timeout = new CancellationTokenSource(_timeout);
                await LookupAsync(provider, artistName, key, knownMbid, keys, timeout.Token).ConfigureAwait(false);
            }
            finally
            {
                _lookupGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            DebugLog.Write("Artist", "Artist art lookup timed out");
        }
        catch (Exception ex)
        {
            DebugLog.Write("Artist", $"Artist art lookup failed: {Scrub(ex.Message, keys)}");
        }
        finally
        {
            lock (_lock) _pending.Remove(Folder(provider) + "/" + key);
        }
        return Cached(provider, artistName);
    }

    /// <summary>What a service gave for one artist: logo and wide image addresses, best first.</summary>
    internal sealed record Offer(IReadOnlyList<string> Logos, IReadOnlyList<string> Wides);

    private async Task LookupAsync(ArtistArtProvider provider, string artistName, string key, string? knownMbid,
        ArtistLogoKeys keys, CancellationToken ct)
    {
        var mbid = knownMbid;
        Offer? offer = null;
        var answered = true;
        if (mbid == null)
        {
            var resolved = await ResolveMbidAsync(artistName, key, ct).ConfigureAwait(false);
            mbid = resolved.Mbid;
            if (!resolved.Answered)
            {
                answered = false;
                // MusicBrainz gave no answer: TheAudioDB's own name search, exact name only.
                if (provider == ArtistArtProvider.TheAudioDb)
                {
                    var byName = await TheAudioDbAsync($"search.php?s={Uri.EscapeDataString(artistName)}", artistName, keys, ct).ConfigureAwait(false);
                    if (byName.Answered)
                    {
                        answered = true;
                        offer = byName.Offer;
                        mbid = byName.Mbid;
                    }
                }
            }
            else if (mbid == null)
            {
                WriteRecord(provider, key, new Record(_utcNow(), null, false, false));
                return; // no certain artist: no art
            }
        }

        if (offer == null && mbid != null)
        {
            if (provider == ArtistArtProvider.Fanart)
            {
                var fanart = await FanartAsync(mbid, keys, ct).ConfigureAwait(false);
                answered = fanart.Answered;
                offer = fanart.Offer;
            }
            else
            {
                var byId = await TheAudioDbAsync($"artist-mb.php?i={Uri.EscapeDataString(mbid)}", null, keys, ct).ConfigureAwait(false);
                answered = byId.Answered;
                offer = byId.Offer;
            }
        }
        if (!answered || offer == null) return;

        // Each piece: the first address that gives a real image; a download that failed keeps
        // what was saved before and leaves the answer unrecorded, so it is asked again.
        var logo = await SaveFirstAsync(offer.Logos, LogoPath(provider, key), pngOnly: true, ct).ConfigureAwait(false);
        var wide = await SaveFirstAsync(offer.Wides, null, pngOnly: false, ct, provider, key).ConfigureAwait(false);
        if (logo == Saved.Failed || wide == Saved.Failed) return;
        if (logo == Saved.None) TryDelete(LogoPath(provider, key));
        if (wide == Saved.None)
        {
            TryDelete(WidePath(provider, key, png: false));
            TryDelete(WidePath(provider, key, png: true));
        }
        WriteRecord(provider, key, new Record(_utcNow(), mbid, logo == Saved.Yes, wide == Saved.Yes));
    }

    private enum Saved { None, Yes, Failed }

    private async Task<Saved> SaveFirstAsync(IReadOnlyList<string> urls, string? path, bool pngOnly, CancellationToken ct,
        ArtistArtProvider provider = default, string? key = null)
    {
        var failed = false;
        foreach (var url in urls)
        {
            byte[]? bytes;
            try
            {
                using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    if ((int)response.StatusCode >= 500 || (int)response.StatusCode == 429) failed = true;
                    continue;
                }
                bytes = await HttpSafety.ReadBytesBoundedAsync(response.Content, HttpSafety.MaxImageBytes, ct).ConfigureAwait(false);
            }
            catch (HttpRequestException)
            {
                failed = true;
                continue;
            }
            var png = ArtistLogoService.IsPng(bytes);
            if (pngOnly ? !png : !(png || IsJpeg(bytes))) continue;
            var target = path ?? WidePath(provider, key!, png);
            await SaveAsync(target, bytes).ConfigureAwait(false);
            if (path == null) TryDelete(WidePath(provider, key!, !png)); // the other kind, from an older answer
            return Saved.Yes;
        }
        return failed ? Saved.Failed : Saved.None;
    }

    internal static bool IsJpeg(ReadOnlySpan<byte> data) =>
        data.Length > 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

    // ---- MusicBrainz --------------------------------------------------------------------------

    private async Task<ArtistLogoService.MbidResult> ResolveMbidAsync(string artistName, string key, CancellationToken ct)
    {
        var path = MbidPath(key);
        try
        {
            if (File.Exists(path))
            {
                var known = File.ReadAllText(path).Trim();
                var age = _utcNow() - File.GetLastWriteTimeUtc(path);
                if (known.Length > 0 && Guid.TryParse(known, out _) && age < MbidLifetime) return new(known, true);
                if (known.Length == 0 && age < _retryAfter) return new(null, true);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        var url = $"{MusicBrainzUrl}artist/?query={Uri.EscapeDataString("artist:" + Quote(artistName))}&fmt=json&limit=10";
        var json = await MusicBrainzGetAsync(url, ct).ConfigureAwait(false);
        if (json == null) return new(null, false);
        var hits = ArtistLogoService.SameNameArtists(json, artistName);
        ArtistLogoService.MbidResult result;
        if (hits.Count <= 1) result = new(hits.FirstOrDefault(), true);
        else
        {
            var titles = LibraryTitles(artistName);
            if (titles.Count == 0) result = new(null, true);
            else
            {
                var query = "artist:" + Quote(artistName) + " AND (" + string.Join(" OR ", titles.Select(t => "recording:" + Quote(t))) + ")";
                var recordings = await MusicBrainzGetAsync($"{MusicBrainzUrl}recording/?query={Uri.EscapeDataString(query)}&fmt=json&limit=50", ct).ConfigureAwait(false);
                if (recordings == null) return new(null, false);
                result = new(ArtistLogoService.PickCredited(recordings, hits, titles), true);
            }
        }
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, result.Mbid ?? string.Empty);
            File.SetLastWriteTimeUtc(path, _utcNow());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("Artist", $"Saving an artist's MusicBrainz id failed: {ex.Message}");
        }
        return result;
    }

    private IReadOnlyList<string> LibraryTitles(string artistName)
    {
        if (_libraryTitles == null) return Array.Empty<string>();
        try
        {
            return _libraryTitles(artistName)
                .Where(t => DeezerArtistPhotos.TitleKey(t).Length >= 3)
                .Select(t => { var cut = t.IndexOfAny(new[] { '(', '[' }); return (cut > 0 ? t[..cut] : t).Trim(); })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(ArtistLogoService.VerifyTitleLimit)
                .ToList();
        }
        catch (Exception ex)
        {
            DebugLog.Write("Artist", $"Reading the artist's titles failed: {ex.Message}");
            return Array.Empty<string>();
        }
    }

    private async Task<string?> MusicBrainzGetAsync(string url, CancellationToken ct)
    {
        await MusicBrainzGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var wait = _lastMusicBrainzCall + _musicBrainzSpacing - DateTime.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait, ct).ConfigureAwait(false);
            _lastMusicBrainzCall = DateTime.UtcNow;
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                DebugLog.Write("Artist", $"MusicBrainz answered {(int)response.StatusCode} for an artist art lookup");
                return null;
            }
            return await HttpSafety.ReadStringBoundedAsync(response.Content, ct: ct).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        finally
        {
            MusicBrainzGate.Release();
        }
    }

    // ---- fanart.tv ----------------------------------------------------------------------------

    private async Task<(Offer? Offer, bool Answered)> FanartAsync(string mbid, ArtistLogoKeys keys, CancellationToken ct)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(keys.FanartProjectKey)) query.Add("api_key=" + Uri.EscapeDataString(keys.FanartProjectKey.Trim()));
        if (!string.IsNullOrWhiteSpace(keys.FanartClientKey)) query.Add("client_key=" + Uri.EscapeDataString(keys.FanartClientKey.Trim()));
        if (query.Count == 0) return (null, false);
        try
        {
            using var response = await _http.GetAsync($"{FanartUrl}{Uri.EscapeDataString(mbid)}?{string.Join("&", query)}", ct).ConfigureAwait(false);
            // fanart.tv answers 404 for an artist it has no images of: an answer.
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return (new Offer(Array.Empty<string>(), Array.Empty<string>()), true);
            if (!response.IsSuccessStatusCode)
            {
                DebugLog.Write("Artist", $"fanart.tv answered {(int)response.StatusCode} for an artist art lookup");
                return (null, false);
            }
            var json = await HttpSafety.ReadStringBoundedAsync(response.Content, ct: ct).ConfigureAwait(false);
            return (FanartOffer(json), true);
        }
        catch (HttpRequestException)
        {
            return (null, false);
        }
    }

    /// <summary>fanart.tv's artist answer: the logos best first (HD most liked, English or
    /// textless first, then the older small logos) and the backgrounds (1920×1080) most liked
    /// first. Older answers give http:// addresses on assets.fanart.tv, which serves https too.</summary>
    internal static Offer FanartOffer(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        IEnumerable<(string Url, int Likes, string? Lang)> Items(string kind) =>
            root.ValueKind == JsonValueKind.Object && root.TryGetProperty(kind, out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray()
                    .Select(e => (Url: Https(Str(e, "url")), Likes: int.TryParse(Str(e, "likes"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 0, Lang: Str(e, "lang")))
                    .Where(e => e.Url != null)
                    .Select(e => (e.Url!, e.Likes, e.Lang))
                    .ToList()
                : Enumerable.Empty<(string, int, string?)>();
        var logos = new List<string>();
        foreach (var kind in new[] { "hdmusiclogo", "musiclogo" })
            logos.AddRange(Items(kind).OrderBy(e => e.Lang is null or "" or "en" or "00" ? 0 : 1).ThenByDescending(e => e.Likes).Select(e => e.Url));
        var wides = Items("artistbackground").OrderByDescending(e => e.Likes).Select(e => e.Url).ToList();
        return new Offer(logos, wides);
    }

    private static string? Https(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        if (u.Scheme == Uri.UriSchemeHttps) return u.AbsoluteUri;
        if (u.Scheme == Uri.UriSchemeHttp && u.Host.EndsWith("fanart.tv", StringComparison.OrdinalIgnoreCase))
            return new UriBuilder(u) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.AbsoluteUri;
        return null;
    }

    // ---- TheAudioDB ---------------------------------------------------------------------------

    private async Task<(Offer? Offer, string? Mbid, bool Answered)> TheAudioDbAsync(string query, string? exactName, ArtistLogoKeys keys, CancellationToken ct)
    {
        if (!keys.HasTheAudioDb) return (null, null, false);
        try
        {
            using var response = await _http.GetAsync($"{TheAudioDbUrl}{Uri.EscapeDataString(keys.TheAudioDbKey!.Trim())}/{query}", ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                DebugLog.Write("Artist", $"TheAudioDB answered {(int)response.StatusCode} for an artist art lookup");
                return (null, null, false);
            }
            var json = await HttpSafety.ReadStringBoundedAsync(response.Content, ct: ct).ConfigureAwait(false);
            var (mbid, offer) = TheAudioDbOffer(json, exactName);
            return (offer, mbid, true);
        }
        catch (HttpRequestException)
        {
            return (null, null, false);
        }
    }

    /// <summary>TheAudioDB's artist answer: its MusicBrainz id, the logo and the wide images
    /// (the fanart, 1280×720, then the wide thumb). With <paramref name="exactName"/> (a name
    /// search) only an artist of exactly that name or alternate name counts.</summary>
    internal static (string? Mbid, Offer Offer) TheAudioDbOffer(string json, string? exactName)
    {
        var none = new Offer(Array.Empty<string>(), Array.Empty<string>());
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("artists", out var artists)
            || artists.ValueKind != JsonValueKind.Array) return (null, none);
        var wanted = exactName == null ? null : ArtistLogoService.NameKey(exactName);
        foreach (var artist in artists.EnumerateArray())
        {
            if (wanted != null)
            {
                var names = new[] { Str(artist, "strArtist") }.Concat((Str(artist, "strArtistAlternate") ?? "").Split(','));
                if (!names.Any(n => ArtistLogoService.NameKey(n) == wanted)) continue;
            }
            var logos = new[] { Str(artist, "strArtistLogo") }.Select(HttpsOnly).OfType<string>().ToList();
            var wides = new[] { "strArtistFanart", "strArtistFanart2", "strArtistFanart3", "strArtistFanart4", "strArtistWideThumb" }
                .Select(p => HttpsOnly(Str(artist, p))).OfType<string>().Distinct().ToList();
            var mbid = Str(artist, "strMusicBrainzID") is { Length: > 0 } id && Guid.TryParse(id, out _) ? id : null;
            return (mbid, new Offer(logos, wides));
        }
        return (null, none);
    }

    private static string? HttpsOnly(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps ? u.AbsoluteUri : null;

    // ---- Records and files --------------------------------------------------------------------

    internal sealed record Record(DateTime At, string? Mbid, bool Logo, bool Wide);

    private Record? ReadRecord(ArtistArtProvider provider, string key)
    {
        try
        {
            var path = RecordPath(provider, key);
            return File.Exists(path) ? JsonSerializer.Deserialize<Record>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private void WriteRecord(ArtistArtProvider provider, string key, Record record)
    {
        try
        {
            Directory.CreateDirectory(Dir(provider));
            var path = RecordPath(provider, key);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(record));
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("Artist", $"Recording an artist art answer failed: {ex.Message}");
        }
    }

    /// <summary>Through a temporary file and a rename, so a page decoding it never reads half an image.</summary>
    private static async Task SaveAsync(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        await File.WriteAllBytesAsync(tmp, bytes).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: true);
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    private static string? Str(JsonElement e, string property) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Scrub(string message, ArtistLogoKeys keys)
    {
        foreach (var secret in new[] { keys.FanartProjectKey, keys.FanartClientKey, keys.TheAudioDbKey })
            if (!string.IsNullOrWhiteSpace(secret)) message = message.Replace(secret.Trim(), "[redacted]", StringComparison.Ordinal);
        return LogRedaction.Scrub(message);
    }
}
