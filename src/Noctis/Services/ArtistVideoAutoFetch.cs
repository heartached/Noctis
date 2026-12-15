using System.Text.Json;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Settings › Artwork › Artist videos: the Apple Music motion video behind an artist page's
/// header, fetched when the page opens (and only while Animated Artwork is on too). Kept in the
/// album loops' cache folder (<see cref="AnimatedArtworkCache.ArtistVideoPathFor"/>), so the
/// same size cap, least-recently-opened eviction and Clear apply and the cache never grows past
/// the user's cap. Lookups queue behind the album page's fetch and share its request spacing
/// (one at a time, 2 s apart). An artist with no exact-name match or no video is not asked
/// about again for <see cref="AnimatedArtworkAutoFetcher.MissLifetime"/>; an artist whose video
/// the user removed is never fetched again. Keyed by the library's artist id; the Apple artist
/// id each one resolved to is remembered, so a revisit needs no search.
/// </summary>
public sealed class ArtistVideoAutoFetcher
{
    /// <summary>The lookup: artist name, a known Apple id (0 = search), the shared gate, the
    /// artist's album titles in the library (they tell store artists of one name apart), and the
    /// quality to pick the stream for (<see cref="ArtistVideoQualities"/>).</summary>
    internal delegate Task<ArtistVideoLookup> LookupFunc(string artistName, long knownArtistId, PoliteGate gate, CancellationToken ct,
        IReadOnlyList<string>? libraryAlbums, string quality);

    /// <summary>The miss ledger's generation: 1 since namesakes are told apart by the library's
    /// albums, 2 since the one with by far the largest catalogue is taken when the albums say
    /// nothing, so the "more than one artist of that name" misses recorded before are asked again.</summary>
    internal const int MissGeneration = 2;

    /// <summary>The download of a picked variant to a part file.</summary>
    internal delegate Task<bool> DownloadFunc(ITunesArtworkService.AnimatedArtworkVariant variant, string partPath, CancellationToken ct);

    private readonly LookupFunc _lookup;
    private readonly DownloadFunc _download;
    private readonly BulkRunLedger _misses;
    private readonly PoliteGate _gate;
    private readonly SemaphoreSlim _one;
    private readonly string? _indexPath;
    private readonly object _indexLock = new();
    private Dictionary<Guid, long>? _index;
    private readonly string? _shrinkPath;
    private HashSet<string>? _shrinkTried;

    /// <summary>The cache files; its block list holds the artists not to fetch for.</summary>
    public AnimatedArtworkCache Cache { get; }

    /// <summary>The artist page read for its header alone (logo, picture, wide image): whether
    /// Apple answered, and the header (null for a page that is not the artist's).</summary>
    internal delegate Task<(bool Answered, AppleArtistPage? Header)> PageLookupFunc(long appleArtistId, PoliteGate gate, CancellationToken ct);

    /// <summary>The download of a logo image to a part file.</summary>
    internal delegate Task<bool> LogoDownloadFunc(string url, string partPath, CancellationToken ct);

    /// <summary>The Apple artist of exactly this name (ITunesArtworkService.ResolveArtistIdAsync).</summary>
    internal delegate Task<(ArtistVideoOutcome Outcome, long Id)> ArtistIdLookupFunc(string name, PoliteGate gate, CancellationToken ct,
        IReadOnlyList<string>? libraryAlbums);

    /// <summary>The artist's picture from the head of their page (ITunesArtworkService.FindArtistPictureAsync).</summary>
    internal delegate Task<(bool Answered, AppleArtistImage? Picture)> PictureLookupFunc(long appleArtistId, PoliteGate gate, CancellationToken ct);

    /// <summary>The download of an artist picture or wide image to a part file.</summary>
    internal delegate Task<bool> ImageDownloadFunc(string url, string partPath, CancellationToken ct);

    private readonly string? _picturePath;
    private HashSet<Guid>? _picture;
    private readonly PageLookupFunc? _pageLookup;
    private readonly LogoDownloadFunc? _logoDownload;
    private readonly string? _pageIndexPath;
    private Dictionary<long, PageEntry>? _pageIndex;
    private readonly ArtistIdLookupFunc? _idLookup;
    private readonly PictureLookupFunc? _pictureLookup;
    private readonly ImageDownloadFunc? _imageDownload;
    private readonly Func<DateTime> _now;
    private readonly string? _noMatchPath;
    private Dictionary<Guid, DateTime>? _noMatch;

    internal ArtistVideoAutoFetcher(
        LookupFunc lookup, DownloadFunc download, AnimatedArtworkCache cache, string? missLedgerPath, string? indexPath,
        PoliteGate gate, SemaphoreSlim one, Func<DateTime>? clock = null, string? shrinkLedgerPath = null,
        string? pictureListPath = null, PageLookupFunc? pageLookup = null, LogoDownloadFunc? logoDownload = null,
        string? pageIndexPath = null, ArtistIdLookupFunc? idLookup = null, PictureLookupFunc? pictureLookup = null,
        ImageDownloadFunc? imageDownload = null, string? noMatchPath = null)
    {
        _noMatchPath = noMatchPath;
        _idLookup = idLookup;
        _pictureLookup = pictureLookup;
        _imageDownload = imageDownload;
        _now = clock ?? (() => DateTime.UtcNow);
        _picturePath = pictureListPath;
        _pageLookup = pageLookup;
        _logoDownload = logoDownload;
        _pageIndexPath = pageIndexPath;
        _shrinkPath = shrinkLedgerPath;
        _lookup = lookup;
        _download = download;
        Cache = cache;
        _indexPath = indexPath;
        _gate = gate;
        _one = one;
        _misses = new BulkRunLedger(missLedgerPath, clock) { EntryLifetime = AnimatedArtworkAutoFetcher.MissLifetime, Generation = MissGeneration };
    }

    /// <summary>The app's wiring; every file under the data folder. Queues and paces with
    /// <paramref name="albums"/> (the album pages' fetcher) when given.</summary>
    public static ArtistVideoAutoFetcher For(ITunesArtworkService itunes, IPersistenceService persistence, AnimatedArtworkAutoFetcher? albums)
        => new(
            (name, id, gate, ct, albums, quality) => itunes.FindArtistVideoAsync(name, id, gate, ct, albums, quality),
            (variant, part, ct) => itunes.DownloadHlsVariantAsMp4Async(variant, part, ct),
            new AnimatedArtworkCache(persistence, Path.Combine(persistence.DataDirectory, BlockListFile)),
            Path.Combine(persistence.DataDirectory, MissLedgerFile),
            Path.Combine(persistence.DataDirectory, IndexFile),
            albums?.Gate ?? new PoliteGate(AnimatedArtworkAutoFetcher.RequestInterval),
            albums?.Turn ?? new SemaphoreSlim(1, 1),
            shrinkLedgerPath: Path.Combine(persistence.DataDirectory, ShrinkLedgerFile),
            pictureListPath: Path.Combine(persistence.DataDirectory, PictureListFile),
            pageLookup: (id, gate, ct) => itunes.FindArtistPageAsync(id, gate, ct),
            logoDownload: (url, part, ct) => itunes.DownloadArtistLogoAsync(url, part, ct),
            pageIndexPath: Path.Combine(persistence.DataDirectory, PageIndexFile),
            idLookup: async (name, gate, ct, albums) =>
            {
                var (outcome, id, _) = await itunes.ResolveArtistIdAsync(name, gate, ct, albums).ConfigureAwait(false);
                return (outcome, id);
            },
            pictureLookup: (id, gate, ct) => itunes.FindArtistPictureAsync(id, gate, ct),
            imageDownload: (url, part, ct) => itunes.DownloadArtistImageAsync(url, part, ct),
            noMatchPath: Path.Combine(persistence.DataDirectory, NoMatchFile));

    // Data folder files (Settings › Reset Everything deletes them).
    internal const string BlockListFile = "artist_video_no_autofetch.json";
    internal const string MissLedgerFile = "artist_video_autofetch_ledger.json";
    internal const string IndexFile = "artist_video_index.json";
    internal const string ShrinkLedgerFile = "artist_video_shrink_tried.json";
    internal const string PictureListFile = "artist_video_picture.json";
    /// <summary>What each Apple artist page's header held (logo, picture, wide image) and when it
    /// was read. Replaced artist_video_logo.json (logo only; a never released build of 12-05).</summary>
    internal const string PageIndexFile = "artist_page_index.json";

    /// <summary>Library artists Apple has no certain match for (no artist of exactly that name, or
    /// namesakes the library's albums do not tell apart), and when that was found.</summary>
    internal const string NoMatchFile = "artist_no_match.json";

    /// <summary>At the Standard quality, a cached clip wider than this was saved before the picker
    /// took the hero-size stream (or at 1080p/2160p): it is fetched again at the size picked now
    /// (<see cref="ReplaceForQualityAsync"/>).</summary>
    internal const int ShrinkAboveWidth = 1100;

    /// <summary>
    /// A cached clip of <paramref name="clipWidth"/>x<paramref name="clipHeight"/> is not what
    /// <paramref name="quality"/> saves: at Standard one wider than <see cref="ShrinkAboveWidth"/>,
    /// at 1080p or 2160p one whose long side is not that tier's (within 10%, as the picker).
    /// </summary>
    internal static bool NeedsReplacing(int clipWidth, int clipHeight, string? quality)
    {
        if (clipWidth <= 0 || clipHeight <= 0) return false;
        var wanted = ArtistVideoQualities.WantedLongSide(quality);
        var longSide = Math.Max(clipWidth, clipHeight);
        return wanted == 0 ? clipWidth > ShrinkAboveWidth : Math.Abs(longSide - wanted) > wanted / 10;
    }

    /// <summary>The smaller replacement waiting for the old file to be let go of.</summary>
    internal static string NextPathFor(string path) => Path.ChangeExtension(path, ".next.mp4");

    /// <summary>The Apple artist id this artist resolved to before, 0 when none.</summary>
    public long KnownAppleId(Guid artistId)
    {
        lock (_indexLock) return Index().TryGetValue(artistId, out var id) ? id : 0;
    }

    /// <summary>Opening the artist's page will ask Apple (a lookup, maybe a download): nothing
    /// cached, not blocked, and no recent miss. The page shows its loading mark only then.</summary>
    public bool WouldFetch(Guid artistId)
        => !HasCachedVideo(artistId) && !Cache.IsBlocked(artistId) && !_misses.CheckedRecently(artistId, 0);

    /// <summary>
    /// The artist's cached video (marked used), or null. No network. The file of
    /// <paramref name="quality"/> first; without one, the nearest other quality's (so a changed
    /// setting keeps showing the video while the page fetches the new one in the background).
    /// </summary>
    public string? CachedPath(Guid artistId, string? quality = null)
    {
        if (Cache.IsBlocked(artistId)) return null;
        var appleId = KnownAppleId(artistId);
        if (appleId <= 0) return null;
        foreach (var q in SlotOrder(quality))
        {
            var path = Cache.ArtistVideoPathFor(appleId, q);
            TrySwapIn(path); // a smaller one fetched while the old one played
            if (!File.Exists(path)) continue;
            Cache.TouchFile(path);
            return path;
        }
        return null;
    }

    /// <summary>The Artist Video Quality a cached file was saved for, by its name
    /// (<see cref="AnimatedArtworkCache.ArtistVideoPathFor(long, string?)"/>).</summary>
    internal static string QualityOfPath(string? path)
    {
        var name = Path.GetFileName(path ?? string.Empty);
        foreach (var q in new[] { ArtistVideoQualities.P2160, ArtistVideoQualities.P1080 })
            if (name.EndsWith($".{q}.mp4", StringComparison.OrdinalIgnoreCase)) return q;
        return ArtistVideoQualities.Standard;
    }

    /// <summary>The qualities whose files stand in for <paramref name="quality"/>: itself, then the
    /// nearest, the lighter one on a tie.</summary>
    internal static IEnumerable<string> SlotOrder(string? quality)
    {
        var all = ArtistVideoQualities.All;
        var wanted = all.ToList().IndexOf(ArtistVideoQualities.Normalize(quality));
        return all.Select((q, i) => (q, i)).OrderBy(x => Math.Abs(x.i - wanted)).ThenBy(x => x.i).Select(x => x.q);
    }

    /// <summary>The artist has a video in the cache right now: the same answer as
    /// <see cref="CachedPath"/> without marking it used or swapping files (the artist page asks
    /// this as it opens, to hold the still portrait back for the video about to play).</summary>
    public bool HasCachedVideo(Guid artistId)
    {
        if (Cache.IsBlocked(artistId)) return false;
        var appleId = KnownAppleId(artistId);
        if (appleId <= 0) return false;
        return ArtistVideoQualities.All.Select(q => Cache.ArtistVideoPathFor(appleId, q))
            .Any(path => File.Exists(path) || File.Exists(NextPathFor(path)));
    }

    /// <summary>Puts a waiting smaller replacement in place of <paramref name="path"/>, unless the
    /// old file is held open (playing): then it waits for the next start.</summary>
    private bool TrySwapIn(string path)
    {
        var next = NextPathFor(path);
        if (!File.Exists(next)) return false;
        try
        {
            Cache.CommitFile(path, next);
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>
    /// The hero started a cached clip of <paramref name="clipWidth"/>x<paramref name="clipHeight"/>
    /// that is not what <paramref name="quality"/> saves (<see cref="NeedsReplacing"/>: one saved
    /// before the picker took the hero-size stream, or at another Artist Video Quality). It is
    /// looked up again and the variant picked now downloaded in the shared one-at-a-time turn; it
    /// replaces the old file at once when it can, else at the next start (the old one keeps playing
    /// meanwhile, so the page never goes blank for it). Asked once per artist and quality
    /// (remembered on disk), unless Apple did not answer (offline: the old file stays, asked again
    /// next time). At Standard only a smaller stream replaces the clip; at 1080p and 2160p any
    /// other size does (an artist without 2160p gets its 1080p). Never throws except for
    /// cancellation. True when a replacement was saved.
    /// </summary>
    public async Task<bool> ReplaceForQualityAsync(Guid artistId, string artistName, int clipWidth, int clipHeight,
        string? quality, long capBytes, CancellationToken ct)
    {
        quality = ArtistVideoQualities.Normalize(quality);
        if (!NeedsReplacing(clipWidth, clipHeight, quality)) return false;
        var appleId = KnownAppleId(artistId);
        if (appleId <= 0 || Cache.IsBlocked(artistId) || ReplaceTried(appleId, quality)) return false;

        await _one.WaitAsync(ct).ConfigureAwait(false);
        string? part = null;
        try
        {
            if (Cache.IsBlocked(artistId) || ReplaceTried(appleId, quality)) return false;
            // The quality's own file; when it is the one playing (an old one of that name), the
            // new one waits beside it and is swapped in at the next start.
            var path = Cache.ArtistVideoPathFor(appleId, quality);
            if (!HasCachedVideo(artistId)) return false;

            ArtistVideoLookup found;
            try
            {
                found = await _lookup(artistName, appleId, _gate, ct, null, quality).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                DebugLog.Write(ITunesArtworkService.LogSource, $"artist video replace: {artistName}: {ex.Message}");
                return false;
            }
            if (found.Outcome == ArtistVideoOutcome.Failed) return false; // offline: keep it, ask next time
            var standard = quality == ArtistVideoQualities.Standard;
            if (found.Outcome != ArtistVideoOutcome.Found || found.Variant is not { } variant || found.ArtistId != appleId
                || (standard ? variant.Width >= clipWidth : variant.Width == clipWidth && variant.Height == clipHeight))
            {
                RecordReplaceTried(appleId, quality, replaced: false); // nothing better: never asked again
                return false;
            }

            part = Path.ChangeExtension(path, ".shrink.part");
            await _gate.WaitTurnAsync(ct).ConfigureAwait(false);
            if (!await _download(variant, part, ct).ConfigureAwait(false)) return false;
            if (Cache.IsBlocked(artistId)) return false; // removed on the page meanwhile

            if (File.Exists(path)) File.Move(part, NextPathFor(path), overwrite: true);
            else Cache.CommitFile(path, part);
            part = null;
            RecordReplaceTried(appleId, quality, replaced: true);
            DebugLogger.Info(DebugLogger.Category.Playback, "ArtistVideo.Replace",
                $"artist_{appleId}: {clipWidth}x{clipHeight} -> {variant.Width}x{variant.Height} ({quality})");
            TrySwapIn(path);
            Cache.Trim(capBytes);
            return true;
        }
        finally
        {
            try { if (part != null && File.Exists(part)) File.Delete(part); } catch { /* best effort */ }
            _one.Release();
        }
    }

    private static string TriedKey(long appleId, string quality) => $"{appleId}:{quality}";

    private bool ReplaceTried(long appleId, string quality)
    {
        lock (_indexLock) return TriedSet().Contains(TriedKey(appleId, quality));
    }

    /// <summary>Remembers that <paramref name="quality"/> was asked for this artist. A saved
    /// replacement forgets the other qualities' answers: they were about the file it replaced, so
    /// switching back to one of them asks again.</summary>
    private void RecordReplaceTried(long appleId, string quality, bool replaced)
    {
        lock (_indexLock)
        {
            var set = TriedSet();
            var key = TriedKey(appleId, quality);
            var changed = set.Add(key);
            if (replaced)
                changed |= set.RemoveWhere(k => k != key && k.StartsWith(appleId + ":", StringComparison.Ordinal)) > 0;
            if (!changed || _shrinkPath == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_shrinkPath)!);
                File.WriteAllText(_shrinkPath, JsonSerializer.Serialize(set));
            }
            catch (Exception ex)
            {
                DebugLog.Write(ITunesArtworkService.LogSource, $"artist video: replace list not saved: {ex.Message}");
            }
        }
    }

    /// <summary>The "asked already" list: "appleId:quality" entries. A file written before the
    /// quality setting holds bare ids, the Standard shrink's answers: read as such.</summary>
    private HashSet<string> TriedSet()
    {
        if (_shrinkTried != null) return _shrinkTried;
        _shrinkTried = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (_shrinkPath != null && File.Exists(_shrinkPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_shrinkPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    foreach (var e in doc.RootElement.EnumerateArray())
                    {
                        if (e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out var id))
                            _shrinkTried.Add(TriedKey(id, ArtistVideoQualities.Standard));
                        else if (e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } k)
                            _shrinkTried.Add(k);
                    }
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist video: replace list unreadable: {ex.Message}");
        }
        return _shrinkTried;
    }

    /// <summary>
    /// The artist's video: the cached one, else looked up and downloaded now. Null when the
    /// artist is blocked, was a miss recently, has no exact match or no video, or anything
    /// failed. Never throws except for cancellation.
    /// </summary>
    /// <param name="libraryAlbums">The artist's album titles in the library, for namesakes.</param>
    /// <param name="quality">Settings › Artwork › Artist Video Quality: the stream a new download
    /// takes (<see cref="ArtistVideoQualities"/>). A cached video of another quality is returned
    /// as it is; the page replaces it in the background (<see cref="ReplaceForQualityAsync"/>).</param>
    public async Task<string?> FetchAsync(Guid artistId, string artistName, long capBytes, CancellationToken ct,
        IReadOnlyList<string>? libraryAlbums = null, string? quality = null)
    {
        if (CachedPath(artistId, quality) is { } cached) return cached;
        if (Cache.IsBlocked(artistId) || _misses.CheckedRecently(artistId, 0)) return null;

        await _one.WaitAsync(ct).ConfigureAwait(false);
        string? part = null;
        try
        {
            // Another visit may have fetched (or removed) it while this one waited.
            if (CachedPath(artistId, quality) is { } now) return now;
            if (Cache.IsBlocked(artistId) || _misses.CheckedRecently(artistId, 0)) return null;

            ArtistVideoLookup found;
            try
            {
                found = await _lookup(artistName, KnownAppleId(artistId), _gate, ct, libraryAlbums,
                    ArtistVideoQualities.Normalize(quality)).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                DebugLog.Write(ITunesArtworkService.LogSource, $"artist video: {artistName}: {ex.Message}");
                return null;
            }

            if (found.ArtistId > 0) Remember(artistId, found.ArtistId);
            // The picture and header lookups share it (the video keeps its own 14-day miss rule).
            else if (found.Outcome == ArtistVideoOutcome.NoArtist) RecordNoMatch(artistId);
            // The page was read: its logo, picture and wide image (or that it has none) are known
            // without asking again.
            if (found.ArtistId > 0 && found.Outcome is ArtistVideoOutcome.Found or ArtistVideoOutcome.NoVideo)
                RememberPage(found.ArtistId, found.Page);
            if (found.Outcome != ArtistVideoOutcome.Found || found.Variant is null)
            {
                // Offline is not a miss: asked again on the next visit.
                if (found.Outcome is ArtistVideoOutcome.NoArtist or ArtistVideoOutcome.NoVideo)
                {
                    _misses.Record(artistId, 0);
                    _misses.Save();
                }
                return null;
            }

            Directory.CreateDirectory(Cache.Folder);
            var path = Cache.ArtistVideoPathFor(found.ArtistId, quality);
            part = path + ".part";
            await _gate.WaitTurnAsync(ct).ConfigureAwait(false);
            if (!await _download(found.Variant, part, ct).ConfigureAwait(false)) return null;

            // Removed (and blocked) on the page while the download ran.
            if (Cache.IsBlocked(artistId)) return null;
            Cache.CommitFile(path, part);
            Cache.Trim(capBytes);
            return File.Exists(path) ? path : null;
        }
        finally
        {
            try { if (part != null && File.Exists(part)) File.Delete(part); } catch { /* best effort */ }
            _one.Release();
        }
    }

    /// <summary>
    /// The page's Remove Artist Video: never fetched again for this artist, and its cached
    /// files (every quality) deleted (retried briefly: the hero may still be letting go of it).
    /// </summary>
    public async Task RemoveAsync(Guid artistId)
    {
        Cache.Block(artistId);
        SetShowsPicture(artistId, false);
        var appleId = KnownAppleId(artistId);
        if (appleId <= 0) return;
        try { File.Delete(Cache.ArtistLogoPathFor(appleId)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        foreach (var path in ArtistVideoQualities.All.Select(q => Cache.ArtistVideoPathFor(appleId, q)))
        {
            try { File.Delete(NextPathFor(path)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            for (var attempt = 0; attempt < 20 && File.Exists(path); attempt++)
            {
                try
                {
                    File.Delete(path);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    await Task.Delay(100).ConfigureAwait(false);
                }
            }
        }
    }

    // ── Video or picture, per artist (the artist page's switch) ──

    /// <summary>The user switched this artist's page to its picture: the hero shows the portrait
    /// and nothing is fetched or played. Kept on disk (<see cref="PictureListFile"/>).</summary>
    public bool ShowsPicture(Guid artistId)
    {
        lock (_indexLock) return PictureSet().Contains(artistId);
    }

    /// <summary>Records the artist page's switch: picture (true) or video (false).</summary>
    public void SetShowsPicture(Guid artistId, bool picture)
    {
        lock (_indexLock)
        {
            var set = PictureSet();
            if (!(picture ? set.Add(artistId) : set.Remove(artistId)) || _picturePath == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_picturePath)!);
                var tmp = _picturePath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(set));
                File.Move(tmp, _picturePath, overwrite: true);
            }
            catch (Exception ex)
            {
                DebugLog.Write(ITunesArtworkService.LogSource, $"artist video: picture list not saved: {ex.Message}");
            }
        }
    }

    private HashSet<Guid> PictureSet()
    {
        if (_picture != null) return _picture;
        _picture = new HashSet<Guid>();
        try
        {
            if (_picturePath != null && File.Exists(_picturePath))
                _picture = JsonSerializer.Deserialize<HashSet<Guid>>(File.ReadAllText(_picturePath)) ?? new();
        }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist video: picture list unreadable: {ex.Message}");
        }
        return _picture;
    }

    // ── The artist page's header: logo, picture, wide image (one page read serves them all) ──

    /// <summary>One artist page as read: its header, when, and by which picture rule
    /// (<see cref="PictureRule"/>; 0 for a record saved before rules were numbered).</summary>
    internal sealed record PageEntry(AppleArtistPage Header, DateTime ReadAt, int Rule = 0);

    /// <summary>
    /// The rule a page's picture was read by. 2 (12-06): the header's picture counts whatever
    /// folder of Apple's image host it is in; before, only "AMCArtistImages" did, and a page
    /// like Juice WRLD's was recorded as having no picture. A record without a picture made by
    /// an older rule is not trusted: the page is read again once.
    /// </summary>
    internal const int PictureRule = 2;

    /// <summary>How long a page read stands before the artist page reads it again (Apple changes
    /// an artist's pictures now and then; a month keeps it to one request a month per artist).</summary>
    internal static readonly TimeSpan PageLifetime = TimeSpan.FromDays(30);

    private static readonly AppleArtistPage NoHeader = new(null, null, null);

    /// <summary>The header the artist's page held when it was last read, null when it never was.</summary>
    public AppleArtistPage? KnownPage(Guid artistId)
    {
        var appleId = KnownAppleId(artistId);
        return appleId > 0 && TryKnownPage(appleId, out var entry) ? entry.Header : null;
    }

    // ── No certain match, remembered (the video, picture and header lookups share it) ──

    /// <summary>How long "no certain match" stands: the store search is not made again for the
    /// artist (page visits, picture sweeps, the video) until then, or until Find Picture Online.</summary>
    internal static readonly TimeSpan NoMatchLifetime = TimeSpan.FromDays(30);

    /// <summary>Apple had no certain match for the artist within <see cref="NoMatchLifetime"/>.</summary>
    public bool IsUnmatched(Guid artistId)
    {
        lock (_indexLock)
            return NoMatchSet().TryGetValue(artistId, out var at) && _now() - at < NoMatchLifetime;
    }

    /// <summary>Find Picture Online: the artist is matched again on the next lookup.</summary>
    public void ForgetNoMatch(Guid artistId)
    {
        lock (_indexLock)
            if (NoMatchSet().Remove(artistId)) SaveNoMatch();
    }

    private void RecordNoMatch(Guid artistId)
    {
        lock (_indexLock)
        {
            NoMatchSet()[artistId] = _now();
            SaveNoMatch();
        }
    }

    private void SaveNoMatch()
    {
        if (_noMatchPath == null || _noMatch == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_noMatchPath)!);
            var tmp = _noMatchPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_noMatch));
            File.Move(tmp, _noMatchPath, overwrite: true);
        }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist match: no-match list not saved: {ex.Message}");
        }
    }

    private Dictionary<Guid, DateTime> NoMatchSet()
    {
        if (_noMatch != null) return _noMatch;
        _noMatch = new Dictionary<Guid, DateTime>();
        try
        {
            if (_noMatchPath != null && File.Exists(_noMatchPath))
                _noMatch = JsonSerializer.Deserialize<Dictionary<Guid, DateTime>>(File.ReadAllText(_noMatchPath)) ?? new();
        }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist match: no-match list unreadable: {ex.Message}");
        }
        return _noMatch;
    }

    /// <summary>The artist was matched to an Apple artist before (by the video, picture or header lookup).</summary>
    public bool IsMatched(Guid artistId) => KnownAppleId(artistId) > 0;

    /// <summary>
    /// Matches the library artist to the Apple artist of exactly that name (the video lookup's
    /// rule: namesakes told apart by the library's albums, else none), in the shared turn and
    /// spacing, and remembers it. The known id when there is one, no request. Never throws
    /// except for cancellation.
    /// </summary>
    public async Task<(ArtistVideoOutcome Outcome, long AppleId)> MatchAsync(Guid artistId, string name,
        IReadOnlyList<string>? libraryAlbums, CancellationToken ct)
    {
        if (KnownAppleId(artistId) is > 0 and var known) return (ArtistVideoOutcome.Found, known);
        if (IsUnmatched(artistId)) return (ArtistVideoOutcome.NoArtist, 0);
        if (_idLookup == null) return (ArtistVideoOutcome.Failed, 0);
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (KnownAppleId(artistId) is > 0 and var now) return (ArtistVideoOutcome.Found, now);
            if (IsUnmatched(artistId)) return (ArtistVideoOutcome.NoArtist, 0);
            var (outcome, id) = await _idLookup(name, _gate, ct, libraryAlbums).ConfigureAwait(false);
            if (outcome == ArtistVideoOutcome.Found && id > 0)
            {
                Remember(artistId, id);
                return (outcome, id);
            }
            if (outcome != ArtistVideoOutcome.Failed) RecordNoMatch(artistId);
            return (outcome == ArtistVideoOutcome.Found ? ArtistVideoOutcome.NoArtist : outcome, 0);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist match {name}: {ex.Message}");
            return (ArtistVideoOutcome.Failed, 0);
        }
        finally { _one.Release(); }
    }

    /// <summary>
    /// The artist page's header for a matched artist: the one on record while it is younger than
    /// <see cref="PageLifetime"/>, else the page read now (in the shared turn and spacing) and
    /// recorded; the older record when Apple does not answer. Null for an unmatched or blocked
    /// artist. Never throws except for cancellation.
    /// </summary>
    public async Task<AppleArtistPage?> FetchPageAsync(Guid artistId, CancellationToken ct)
    {
        if (Cache.IsBlocked(artistId)) return null;
        var appleId = KnownAppleId(artistId);
        if (appleId <= 0) return null;
        if (TryKnownPage(appleId, out var entry) && _now() - entry.ReadAt < PageLifetime) return entry.Header;
        if (_pageLookup == null) return entry?.Header;
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (TryKnownPage(appleId, out entry) && _now() - entry.ReadAt < PageLifetime) return entry.Header;
            var (answered, header) = await _pageLookup(appleId, _gate, ct).ConfigureAwait(false);
            if (!answered) return entry?.Header; // offline: asked again next time
            RememberPage(appleId, header);
            return header ?? NoHeader;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist page {appleId}: {ex.Message}");
            return entry?.Header;
        }
        finally { _one.Release(); }
    }

    /// <summary>
    /// The matched artist's own picture for the library's picture sweep: from the page on record
    /// when there is one, else from the head of their page (a few KB, in the shared turn and
    /// spacing). Answered false when Apple did not answer. No request for an unmatched or blocked
    /// artist (answered, none).
    /// </summary>
    public async Task<(bool Answered, AppleArtistImage? Picture)> FetchPictureAsync(Guid artistId, CancellationToken ct)
    {
        if (Cache.IsBlocked(artistId)) return (true, null);
        var appleId = KnownAppleId(artistId);
        if (appleId <= 0) return (true, null);
        if (TryKnownPage(appleId, out var entry) && _now() - entry.ReadAt < PageLifetime) return (true, entry.Header.Picture);
        if (_pictureLookup == null) return (false, null);
        await _one.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await _pictureLookup(appleId, _gate, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist picture {appleId}: {ex.Message}");
            return (false, null);
        }
        finally { _one.Release(); }
    }

    /// <summary>Downloads an artist picture or wide image to <paramref name="destination"/> (replaced
    /// whole, never half-written), in the shared turn and spacing. False on any failure.</summary>
    public async Task<bool> DownloadImageAsync(string url, string destination, CancellationToken ct)
    {
        if (_imageDownload == null) return false;
        await _one.WaitAsync(ct).ConfigureAwait(false);
        var part = destination + ".part";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            await _gate.WaitTurnAsync(ct).ConfigureAwait(false);
            if (!await _imageDownload(url, part, ct).ConfigureAwait(false)) return false;
            File.Move(part, destination, overwrite: true);
            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist image download: {ex.Message}");
            return false;
        }
        finally
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { /* best effort */ }
            _one.Release();
        }
    }

    // ── The artist's logo (Apple Music's lettering of the name, "artistLogo" on the page) ──

    /// <summary>The artist's logo in the cache with its colour, or null. No network.</summary>
    public CachedArtistLogo? CachedLogo(Guid artistId)
    {
        if (Cache.IsBlocked(artistId)) return null;
        var appleId = KnownAppleId(artistId);
        if (appleId <= 0 || !TryKnownPage(appleId, out var entry) || entry.Header.Logo is not { Url.Length: > 0 } logo) return null;
        var path = Cache.ArtistLogoPathFor(appleId);
        return File.Exists(path) ? new CachedArtistLogo(path, logo.Color) : null;
    }

    /// <summary>
    /// The artist's logo: the cached file, else downloaded from the address the page gave when
    /// it was read (the video lookup, found or not, or the header lookup). With no page on record
    /// (a video cached before pages were kept) the artist page is read once more for it (in the
    /// shared turn and spacing). The answer is remembered either way. Null when there is none or
    /// anything failed. Never throws except for cancellation.
    /// </summary>
    public async Task<CachedArtistLogo?> FetchLogoAsync(Guid artistId, CancellationToken ct)
    {
        if (CachedLogo(artistId) is { } cached) return cached;
        if (Cache.IsBlocked(artistId) || _logoDownload == null) return null;
        var appleId = KnownAppleId(artistId);
        if (appleId <= 0) return null;

        await _one.WaitAsync(ct).ConfigureAwait(false);
        string? part = null;
        try
        {
            if (!TryKnownPage(appleId, out var entry))
            {
                if (_pageLookup == null) return null;
                var (answered, found) = await _pageLookup(appleId, _gate, ct).ConfigureAwait(false);
                if (!answered) return null; // offline: asked again next time
                RememberPage(appleId, found);
                TryKnownPage(appleId, out entry);
            }
            if (entry?.Header.Logo is not { Url.Length: > 0 } logo) return null;

            var path = Cache.ArtistLogoPathFor(appleId);
            if (!File.Exists(path))
            {
                Directory.CreateDirectory(Cache.Folder);
                part = path + ".part";
                await _gate.WaitTurnAsync(ct).ConfigureAwait(false);
                if (!await _logoDownload(logo.Url, part, ct).ConfigureAwait(false)) return null;
                if (Cache.IsBlocked(artistId)) return null;
                File.Move(part, path, overwrite: true);
                part = null;
            }
            return new CachedArtistLogo(path, logo.Color);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist logo {appleId}: {ex.Message}");
            return null;
        }
        finally
        {
            try { if (part != null && File.Exists(part)) File.Delete(part); } catch { /* best effort */ }
            _one.Release();
        }
    }

    private bool TryKnownPage(long appleId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out PageEntry? entry)
    {
        lock (_indexLock) return PageIndex().TryGetValue(appleId, out entry);
    }

    /// <summary>Records what the Apple artist's page header held (null = nothing of it), read now.</summary>
    private void RememberPage(long appleId, AppleArtistPage? header)
    {
        lock (_indexLock)
        {
            var index = PageIndex();
            index[appleId] = new PageEntry(header ?? NoHeader, _now(), PictureRule);
            if (_pageIndexPath == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_pageIndexPath)!);
                var tmp = _pageIndexPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(index));
                File.Move(tmp, _pageIndexPath, overwrite: true);
            }
            catch (Exception ex)
            {
                DebugLog.Write(ITunesArtworkService.LogSource, $"artist page index not saved: {ex.Message}");
            }
        }
    }

    /// <summary>The page index: Apple artist id → {Header, ReadAt}. An unreadable file is no index
    /// (every page is read again once); an entry of another shape is skipped.</summary>
    private Dictionary<long, PageEntry> PageIndex()
    {
        if (_pageIndex != null) return _pageIndex;
        _pageIndex = new Dictionary<long, PageEntry>();
        try
        {
            if (_pageIndexPath != null && File.Exists(_pageIndexPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_pageIndexPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var p in doc.RootElement.EnumerateObject())
                    {
                        if (!long.TryParse(p.Name, out var id) || p.Value.ValueKind != JsonValueKind.Object) continue;
                        try
                        {
                            if (p.Value.Deserialize<PageEntry>() is { Header: not null } entry
                                && (entry.Header.Picture != null || entry.Rule >= PictureRule))
                                _pageIndex[id] = entry;
                        }
                        catch (JsonException) { }
                    }
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist page index unreadable: {ex.Message}");
        }
        return _pageIndex;
    }

    private void Remember(Guid artistId, long appleId)
    {
        lock (_indexLock)
        {
            var index = Index();
            if (index.TryGetValue(artistId, out var had) && had == appleId) return;
            index[artistId] = appleId;
            if (_indexPath == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_indexPath)!);
                var tmp = _indexPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(index));
                File.Move(tmp, _indexPath, overwrite: true);
            }
            catch (Exception ex)
            {
                DebugLog.Write(ITunesArtworkService.LogSource, $"artist video: index not saved: {ex.Message}");
            }
        }
    }

    private Dictionary<Guid, long> Index()
    {
        if (_index != null) return _index;
        _index = new Dictionary<Guid, long>();
        try
        {
            if (_indexPath != null && File.Exists(_indexPath))
                _index = JsonSerializer.Deserialize<Dictionary<Guid, long>>(File.ReadAllText(_indexPath)) ?? new();
        }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist video: index unreadable: {ex.Message}");
        }
        return _index;
    }
}

/// <summary>An artist's logo on disk and its colour ("rrggbb", null when Apple gave none).</summary>
public sealed record CachedArtistLogo(string Path, string? Color);
