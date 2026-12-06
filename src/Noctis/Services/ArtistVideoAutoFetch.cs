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
    /// albums, so the "more than one artist of that name" misses recorded before are asked again.</summary>
    internal const int MissGeneration = 1;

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

    /// <summary>The artist page read again for its logo alone (a video cached before logos were
    /// kept): whether Apple answered, and the logo when the page has one.</summary>
    internal delegate Task<(bool Answered, ArtistLogoRef? Logo)> LogoLookupFunc(long appleArtistId, PoliteGate gate, CancellationToken ct);

    /// <summary>The download of a logo image to a part file.</summary>
    internal delegate Task<bool> LogoDownloadFunc(string url, string partPath, CancellationToken ct);

    private readonly string? _picturePath;
    private HashSet<Guid>? _picture;
    private readonly LogoLookupFunc? _logoLookup;
    private readonly LogoDownloadFunc? _logoDownload;
    private readonly string? _logoIndexPath;
    private Dictionary<long, ArtistLogoRef>? _logoIndex;

    internal ArtistVideoAutoFetcher(
        LookupFunc lookup, DownloadFunc download, AnimatedArtworkCache cache, string? missLedgerPath, string? indexPath,
        PoliteGate gate, SemaphoreSlim one, Func<DateTime>? clock = null, string? shrinkLedgerPath = null,
        string? pictureListPath = null, LogoLookupFunc? logoLookup = null, LogoDownloadFunc? logoDownload = null,
        string? logoIndexPath = null)
    {
        _picturePath = pictureListPath;
        _logoLookup = logoLookup;
        _logoDownload = logoDownload;
        _logoIndexPath = logoIndexPath;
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
            logoLookup: (id, gate, ct) => itunes.FindArtistLogoAsync(id, gate, ct),
            logoDownload: (url, part, ct) => itunes.DownloadArtistLogoAsync(url, part, ct),
            logoIndexPath: Path.Combine(persistence.DataDirectory, LogoIndexFile));

    // Data folder files (Settings › Reset Everything deletes them).
    internal const string BlockListFile = "artist_video_no_autofetch.json";
    internal const string MissLedgerFile = "artist_video_autofetch_ledger.json";
    internal const string IndexFile = "artist_video_index.json";
    internal const string ShrinkLedgerFile = "artist_video_shrink_tried.json";
    internal const string PictureListFile = "artist_video_picture.json";
    internal const string LogoIndexFile = "artist_video_logo.json";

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
            // The page was read: its logo (or that it has none) is known without asking again.
            if (found.ArtistId > 0 && found.Outcome is ArtistVideoOutcome.Found or ArtistVideoOutcome.NoVideo)
                RememberLogo(found.ArtistId, found.Logo);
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

    // ── The artist's logo (Apple Music's lettering of the name, "artistLogo" on the page) ──

    /// <summary>The artist's logo in the cache with its colour, or null. No network. A file whose
    /// colour is not on record (an index written before colours were kept) counts as not cached.</summary>
    public CachedArtistLogo? CachedLogo(Guid artistId)
    {
        if (Cache.IsBlocked(artistId)) return null;
        var appleId = KnownAppleId(artistId);
        if (appleId <= 0 || !TryKnownLogo(appleId, out var known) || known.Url.Length == 0) return null;
        var path = Cache.ArtistLogoPathFor(appleId);
        return File.Exists(path) ? new CachedArtistLogo(path, known.Color) : null;
    }

    /// <summary>
    /// The artist's logo: the cached file, else downloaded from the address the page gave when
    /// the video was looked up (a video found or not: the page was read either way). With no
    /// logo on record (a video cached before logos were kept) the artist page is read once more
    /// for it (in the shared turn and spacing). The answer is remembered either way, so an
    /// artist without a logo is never asked about again (until Reset). Null when there is none
    /// or anything failed. Never throws except for cancellation.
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
            if (!TryKnownLogo(appleId, out var logo))
            {
                if (_logoLookup == null) return null;
                var (answered, found) = await _logoLookup(appleId, _gate, ct).ConfigureAwait(false);
                if (!answered) return null; // offline: asked again next time
                RememberLogo(appleId, found);
                logo = found ?? NoLogo;
            }
            if (logo.Url.Length == 0) return null;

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

    /// <summary>The index's entry for an artist whose page has no logo.</summary>
    private static readonly ArtistLogoRef NoLogo = new(string.Empty, null);

    private bool TryKnownLogo(long appleId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ArtistLogoRef? logo)
    {
        lock (_indexLock) return LogoIndex().TryGetValue(appleId, out logo);
    }

    /// <summary>Records the page's logo for the Apple artist (null = the page has none).</summary>
    private void RememberLogo(long appleId, ArtistLogoRef? logo)
    {
        lock (_indexLock)
        {
            var index = LogoIndex();
            logo ??= NoLogo;
            if (index.TryGetValue(appleId, out var had) && had == logo) return;
            index[appleId] = logo;
            if (_logoIndexPath == null) return;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_logoIndexPath)!);
                var tmp = _logoIndexPath + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(index));
                File.Move(tmp, _logoIndexPath, overwrite: true);
            }
            catch (Exception ex)
            {
                DebugLog.Write(ITunesArtworkService.LogSource, $"artist logo: index not saved: {ex.Message}");
            }
        }
    }

    /// <summary>The logo index: Apple artist id → {Url, Color} (Url "" = no logo). An entry of an
    /// earlier shape (the address alone, a never released build of 12-05) is skipped, so that
    /// artist's page is read once more for the colour.</summary>
    private Dictionary<long, ArtistLogoRef> LogoIndex()
    {
        if (_logoIndex != null) return _logoIndex;
        _logoIndex = new Dictionary<long, ArtistLogoRef>();
        try
        {
            if (_logoIndexPath != null && File.Exists(_logoIndexPath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_logoIndexPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    foreach (var p in doc.RootElement.EnumerateObject())
                    {
                        if (!long.TryParse(p.Name, out var id) || p.Value.ValueKind != JsonValueKind.Object) continue;
                        var url = p.Value.TryGetProperty(nameof(ArtistLogoRef.Url), out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                        var color = p.Value.TryGetProperty(nameof(ArtistLogoRef.Color), out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
                        if (url != null) _logoIndex[id] = new ArtistLogoRef(url, color);
                    }
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write(ITunesArtworkService.LogSource, $"artist logo: index unreadable: {ex.Message}");
        }
        return _logoIndex;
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
