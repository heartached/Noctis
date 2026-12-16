using System.Diagnostics;
using Noctis.Models;

namespace Noctis.Services;

public class ArtistImageService
{
    /// <summary>The Deezer lookup itself (name matching, impostor ranking, the download),
    /// shared with the phone; this service keeps the cache, sidecars and sweeps.</summary>
    private readonly DeezerArtistPhotos _deezer;
    private readonly string _artistArtworkDir;
    private readonly SemaphoreSlim _fetchGate = new(1, 1);

    /// <summary>
    /// Delay before each Deezer request (a picked account's photo check, the fan count). Deezer
    /// allows 50 requests per 5 seconds and an artist costs up to two (search + image).
    /// </summary>
    private const int RequestPacingMs = 120;

    /// <summary>Library the artist's own track titles are read from when several Deezer
    /// accounts share the name; null (tests, tools) falls back to fan count alone.</summary>
    private readonly ILibraryService? _library;

    public ArtistImageService(HttpClient http, IPersistenceService persistence, ILibraryService? library = null)
    {
        _deezer = new DeezerArtistPhotos(http);
        _library = library;
        _artistArtworkDir = Path.Combine(persistence.DataDirectory, "artwork", "artists");
        Directory.CreateDirectory(_artistArtworkDir);

        // Defer the placeholder purge off the DI resolution path so it doesn't
        // enumerate the artwork directory on the UI thread during startup.
        PlaceholderPurge = Task.Run(PurgePlaceholders);
    }

    /// <summary>The startup placeholder purge (tests await it).</summary>
    internal Task PlaceholderPurge { get; }

    /// <summary>
    /// One-time cleanup: remove old Last.fm placeholder images (all ≤5KB, same generic star icon)
    /// so they get re-fetched from Deezer with real artist photos, and Deezer's grey "no photo"
    /// silhouettes cached before downloads recognised them (10-12), so those artists get the
    /// app's own placeholder. Only a file of the silhouette's exact length is read, and a
    /// user-picked portrait is never touched.
    /// </summary>
    private void PurgePlaceholders()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_artistArtworkDir, "*.jpg"))
            {
                var info = new FileInfo(file);
                // A picked portrait (Choose from File, Use Album Cover) may be small too.
                if (File.Exists(Path.ChangeExtension(file, ".custom")))
                    continue;
                if (info.Length > 0 && info.Length <= 5120)
                    info.Delete();
                else if (DeezerArtistPhotos.IsNoPhotoFile(file))
                {
                    info.Delete();
                    TryDelete(Path.ChangeExtension(file, ".src"));
                }
            }
        }
        catch { }
    }

    public string GetCachedImagePath(Guid artistId)
        => Path.Combine(_artistArtworkDir, $"{artistId}.jpg");

    public bool HasCachedImage(Guid artistId)
        => File.Exists(GetCachedImagePath(artistId));

    /// <summary>Sentinel marking an artist whose image the user explicitly removed,
    /// so the background fetcher leaves it blank instead of re-downloading.</summary>
    private string GetRemovedMarkerPath(Guid artistId)
        => Path.Combine(_artistArtworkDir, $"{artistId}.removed");

    public bool IsImageRemoved(Guid artistId)
        => File.Exists(GetRemovedMarkerPath(artistId));

    // ── Deezer fan count (artist page "7,994,069 fans", 09-15) ──
    // The portrait search already reads nb_fan to tell the real account from a same-name
    // impostor, so the number is recorded beside the portrait for free; an artist whose
    // portrait predates this (or is custom/removed) gets one paced search of its own.

    /// <summary>How long a recorded fan count is shown before Deezer is asked again.</summary>
    internal static readonly TimeSpan FanCountRefreshInterval = TimeSpan.FromDays(7);

    private string GetFanCountPath(Guid artistId)
        => Path.Combine(_artistArtworkDir, $"{artistId}.fans");

    /// <summary>The last recorded Deezer fan count, or null when none was ever recorded.</summary>
    public long? TryGetCachedFanCount(Guid artistId)
    {
        try
        {
            var path = GetFanCountPath(artistId);
            if (!File.Exists(path)) return null;
            return long.TryParse(File.ReadAllText(path).Trim(), out var fans) && fans >= 0 ? fans : null;
        }
        catch
        {
            return null;
        }
    }

    internal void WriteFanCount(Guid artistId, long fans)
    {
        if (fans < 0) return;
        try
        {
            var path = GetFanCountPath(artistId);
            File.WriteAllText(path, fans.ToString(System.Globalization.CultureInfo.InvariantCulture));
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArtistImage] Failed to record fan count for {artistId}: {ex.Message}");
        }
    }

    /// <summary>
    /// The artist's Deezer fan count: the recorded one while it is fresh, else one search
    /// (same match ranking as the portrait). Never throws except for cancellation; a
    /// failed lookup returns whatever was recorded before, or null.
    /// </summary>
    public async Task<long?> GetFanCountAsync(Guid artistId, string artistName, CancellationToken ct = default)
    {
        var cached = TryGetCachedFanCount(artistId);
        if (cached != null)
        {
            try
            {
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(GetFanCountPath(artistId)) < FanCountRefreshInterval)
                    return cached;
            }
            catch { return cached; }
        }

        if (string.IsNullOrWhiteSpace(artistName) || artistName == "Unknown Artist")
            return cached;

        try
        {
            await Task.Delay(RequestPacingMs, ct).ConfigureAwait(false);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DownloadTimeout);
            var match = await FindDeezerArtistAsync(artistName.Trim(), artistId, timeoutCts.Token).ConfigureAwait(false);
            if (match == null) return cached;
            WriteFanCount(artistId, match.Fans);
            return match.Fans;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArtistImage] Fan count lookup failed for '{artistName}': {ex.Message}");
            return cached;
        }
    }

    /// <summary>Sentinel marking a user-picked portrait: the refresh sweep must never
    /// replace it with whatever the service currently serves.</summary>
    private string GetCustomMarkerPath(Guid artistId)
        => Path.Combine(_artistArtworkDir, $"{artistId}.custom");

    /// <summary>
    /// Sidecar holding the URL the cached portrait was downloaded from. Its write time
    /// doubles as "last checked against the service": the refresh sweep re-queries the
    /// service once the sidecar is older than <see cref="RefreshInterval"/>, and only
    /// downloads when the URL changed (Deezer image URLs carry the image hash, so a new
    /// photo is a new URL). A cached portrait with no sidecar predates this and gets
    /// one download-and-compare on its first sweep.
    /// </summary>
    private string GetSourceMarkerPath(Guid artistId)
        => Path.Combine(_artistArtworkDir, $"{artistId}.src");

    /// <summary>How long a cached portrait is trusted before the service is asked again.</summary>
    internal static readonly TimeSpan RefreshInterval = TimeSpan.FromHours(24);

    /// <summary>
    /// Saves a user-picked image as the artist's portrait, overriding any auto-fetched
    /// art and clearing a prior "removed" marker. Returns the cached path, or null on failure.
    /// </summary>
    public async Task<string?> SetCustomImageAsync(Artist artist, byte[] imageData)
    {
        if (imageData == null || imageData.Length == 0)
            return null;

        var cachedPath = GetCachedImagePath(artist.Id);
        try
        {
            await WriteImageAtomicAsync(cachedPath, imageData);

            var marker = GetRemovedMarkerPath(artist.Id);
            if (File.Exists(marker))
                File.Delete(marker);
            File.WriteAllText(GetCustomMarkerPath(artist.Id), string.Empty);
            TryDelete(GetSourceMarkerPath(artist.Id));
            ForgetApplePicture(artist.Id);

            artist.ImagePath = cachedPath;
            return cachedPath;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArtistImage] Failed to set custom image for '{artist.Name}': {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Discord 12-04 ("use album picture instead of artist picture"): one of the artist's own album
    /// covers becomes their picture, saved as a picked picture (<see cref="SetCustomImageAsync"/>),
    /// so every place that shows the artist's picture shows it, it survives restarts, and the
    /// refresh sweep never replaces it with a download. Find Picture Online hands the picture back
    /// to the download. Returns the cached path, or null when the cover cannot be read.
    /// </summary>
    public async Task<string?> UseAlbumCoverAsync(Artist artist, string coverPath)
    {
        byte[] data;
        try { data = await File.ReadAllBytesAsync(coverPath).ConfigureAwait(false); }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArtistImage] Album cover unreadable for '{artist.Name}': {ex.Message}");
            return null;
        }
        return await SetCustomImageAsync(artist, data).ConfigureAwait(false);
    }

    /// <summary>
    /// Removes the artist's portrait (custom or auto-fetched) and marks it so the
    /// background fetcher won't re-download it. The grid falls back to the placeholder.
    /// </summary>
    public void RemoveImage(Artist artist)
    {
        try
        {
            var cachedPath = GetCachedImagePath(artist.Id);
            if (File.Exists(cachedPath))
                File.Delete(cachedPath);

            File.WriteAllText(GetRemovedMarkerPath(artist.Id), string.Empty);
            TryDelete(GetCustomMarkerPath(artist.Id));
            TryDelete(GetSourceMarkerPath(artist.Id));
            ForgetApplePicture(artist.Id);
            artist.ImagePath = null;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArtistImage] Failed to remove image for '{artist.Name}': {ex.Message}");
        }
    }

    /// <summary>
    /// Fetches and caches artist pictures in the background and keeps cached ones current.
    /// The automatic source is Apple Music alone (owner 12-06; see the Apple section below):
    /// an artist Apple has no picture of keeps the placeholder, and a picture Deezer supplied
    /// before goes once Apple has answered. A picked Deezer account's photo (Search Artist
    /// Info) is still checked with Deezer every <see cref="RefreshInterval"/>. Calls
    /// onImageReady for each artist whose picture is new or replaced, and with an empty path
    /// for one whose picture was taken away; the shared bitmap cache is invalidated for a
    /// replaced file so live tiles repaint it.
    /// </summary>
    // Bumped by StopFetchesAsync: a sweep started before it (or still queued for the gate) ends.
    private int _sweepGeneration;

    /// <summary>
    /// Settings › Reset Everything: ends every sweep over the old library and waits for the one
    /// in flight, so no portrait lands in the artwork folder after it is emptied (the Artists
    /// tab's whole-library sweep kept downloading for minutes after the reset).
    /// </summary>
    public async Task StopFetchesAsync()
    {
        Interlocked.Increment(ref _sweepGeneration);
        await _fetchGate.WaitAsync().ConfigureAwait(false);
        _fetchGate.Release();
    }

    /// <summary>
    /// Raised by Settings › Clear Artwork Cache once the portraits are deleted. The grids and
    /// Home build their rows again from the library update that follows; an open artist page
    /// holds its own portrait path, so it listens here to fetch the photo again.
    /// </summary>
    public event EventHandler? CacheCleared;

    /// <summary>Raises <see cref="CacheCleared"/>.</summary>
    public void NotifyCacheCleared() => CacheCleared?.Invoke(this, EventArgs.Empty);

    /// <param name="ct">The caller went away (an artist page left and disposed): the sweep ends,
    /// and lets go of <paramref name="onImageReady"/> (and the page it points at) at once, rather than
    /// after its Apple check's turn (12-05: DetailPageRetentionTests).</param>
    public async Task FetchAndCacheAsync(IReadOnlyList<Artist> artists, Action<Artist, string>? onImageReady = null,
        CancellationToken ct = default)
    {
        try
        {
            await SweepAsync(artists, onImageReady, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task SweepAsync(IReadOnlyList<Artist> artists, Action<Artist, string>? onImageReady, CancellationToken ct)
    {
        var generation = Volatile.Read(ref _sweepGeneration);
        // Get off the caller's thread before doing anything.
        //
        // The Artists tab calls this fire-and-forget from Refresh(). With an uncontended
        // semaphore the WaitAsync below completes synchronously, and with no
        // ConfigureAwait(false) the continuation stayed on the UI thread — so for every
        // already-cached artist the loop never hit a real await and just ran two blocking
        // File.Exists calls inline. On a 4,000-artist library that was thousands of stats
        // on the UI thread before the tab could paint.
        await Task.Yield();

        // Portraits already on disk are surfaced before queueing for the gate (GitHub #137).
        // The loop below holds the gate through all of its network work (a paced re-check
        // of every portrait older than RefreshInterval, up to DownloadTimeout per stalled
        // request), so Home's six artists waited behind the Artists tab's full-library
        // sweep and an artist late in the name order waited for every earlier refresh:
        // pictures that were already cached stayed blank for minutes.
        // On the thread pool: Task.Yield resumes on the caller's context, which for the
        // Home and Artists tabs is the UI thread, and this is one stat per artist.
        await Task.Run(() => SurfaceCachedImages(artists, onImageReady)).ConfigureAwait(false);

        await _fetchGate.WaitAsync(ct).ConfigureAwait(false);

        try
        {
            var artistsByName = artists
                .Where(a => !string.IsNullOrWhiteSpace(a.Name))
                .GroupBy(a => a.Name.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

            // Checks that were made before (a picture to look at again, a "none" that is a
            // month old): at most this many per sweep, so a large library is gone over a little
            // at a time. An artist never asked about is not counted: with no other source, a
            // new library would otherwise get twenty pictures per visit.
            var recheckBudget = AppleChecksPerSweep;

            foreach (var artist in artists)
            {
                if (generation != Volatile.Read(ref _sweepGeneration)) break;
                ct.ThrowIfCancellationRequested();
                var cachedPath = GetCachedImagePath(artist.Id);

                // Honor an explicit user removal: keep the portrait blank instead of
                // re-downloading. Checked before the cache hit so a lingering file
                // (e.g. from a fetch that raced the removal) never resurfaces.
                if (File.Exists(GetRemovedMarkerPath(artist.Id)))
                {
                    if (artist.ImagePath != null)
                        artist.ImagePath = null;
                    continue;
                }

                var cached = File.Exists(cachedPath);

                // A picked picture (a file, an album cover, a Deezer account) is the user's.
                if (IsPicked(artist.Id))
                {
                    if (cached) Surface(artist, cachedPath, onImageReady);
                    // A picked Deezer account's photo is kept current with Deezer (and asked
                    // for again while the account has none).
                    if (IsRefreshDue(artist))
                    {
                        await Task.Delay(RequestPacingMs, ct).ConfigureAwait(false);
                        try
                        {
                            if (await TryRefreshCachedImageAsync(artist.Name.Trim(), artist.Id, cachedPath).ConfigureAwait(false))
                            {
                                ArtworkCache.Invalidate(cachedPath);
                                artist.ImagePath = cachedPath;
                                onImageReady?.Invoke(artist, cachedPath);
                            }
                        }
                        catch (Exception ex)
                        {
                            Debug.WriteLine($"[ArtistImage] Refresh check failed for '{artist.Name}': {ex.Message}");
                        }
                    }
                    continue;
                }

                // A picture Deezer supplied before, with Apple's "none" on record: it goes.
                if (cached && IsLeftoverDeezerPicture(artist.Id))
                {
                    DropAutomaticPicture(artist);
                    onImageReady?.Invoke(artist, string.Empty);
                    cached = false;
                }

                if (cached) Surface(artist, cachedPath, onImageReady);

                if (string.IsNullOrWhiteSpace(artist.Name) || artist.Name == "Unknown Artist")
                    continue;

                // Apple Music's picture: asked for the first time, or again when the last
                // answer is a month old.
                if (IsAppleCheckDue(artist) && (ReadAppleMarker(artist.Id) == null || recheckBudget-- > 0))
                {
                    switch (await TryApplePictureAsync(artist, ct).ConfigureAwait(false))
                    {
                        case PictureChange.Saved:
                            ArtworkCache.Invalidate(cachedPath);
                            artist.ImagePath = cachedPath;
                            onImageReady?.Invoke(artist, cachedPath);
                            continue;
                        case PictureChange.Removed:
                            onImageReady?.Invoke(artist, string.Empty);
                            cached = false;
                            break;
                    }
                }

                // "A feat. B" with no picture of its own shows A's.
                if (!cached && !File.Exists(cachedPath))
                    TryUsePrimaryArtistImageFallback(artist, artistsByName, onImageReady);
            }
        }
        finally
        {
            _fetchGate.Release();
        }
    }

    /// <summary>
    /// Points each artist at its cached portrait, or clears it for one the user removed,
    /// reporting every newly surfaced path. Local files only, never the network; runs
    /// off the caller's thread. The gated loop re-checks all of it, so a removal or a
    /// download landing in between is still honored there.
    /// </summary>
    private void SurfaceCachedImages(IReadOnlyList<Artist> artists, Action<Artist, string>? onImageReady)
    {
        foreach (var artist in artists)
        {
            if (File.Exists(GetRemovedMarkerPath(artist.Id)))
            {
                if (artist.ImagePath != null)
                    artist.ImagePath = null;
                continue;
            }

            var cachedPath = GetCachedImagePath(artist.Id);
            if (!File.Exists(cachedPath)) continue;
            // A leftover Deezer picture is not shown first and taken away a moment later. Only
            // a picture with a Deezer source record is looked at here (one more stat, and the
            // marker read only for those): Apple's pictures have none, and this runs for the
            // whole library before anything shows.
            if (File.Exists(GetSourceMarkerPath(artist.Id)) && IsLeftoverDeezerPicture(artist.Id)) continue;
            Surface(artist, cachedPath, onImageReady);
        }
    }

    private static void Surface(Artist artist, string cachedPath, Action<Artist, string>? onImageReady)
    {
        if (artist.ImagePath == cachedPath) return;
        artist.ImagePath = cachedPath;
        onImageReady?.Invoke(artist, cachedPath);
    }

    /// <summary>
    /// Find Picture Online: looks the artist up again and downloads their picture, clearing a
    /// prior "removed" marker so it is not suppressed on the next sweep. Apple Music's picture
    /// for an automatic or a custom picture; the picked Deezer account's photo for an artist
    /// pinned to one (Search Artist Info). A custom picture (a file, an album cover) is only
    /// given up for a picture that was found: with none online it stays. Returns the cached
    /// path, or null when nothing was found.
    /// </summary>
    public async Task<string?> RefetchImageAsync(Artist artist)
    {
        if (artist == null || string.IsNullOrWhiteSpace(artist.Name) || artist.Name == "Unknown Artist")
            return null;

        var artistName = artist.Name.Trim();
        var cachedPath = GetCachedImagePath(artist.Id);
        TryDelete(GetRemovedMarkerPath(artist.Id));

        if (GetPinnedDeezerId(artist.Id) != null)
        {
            TryDelete(GetCustomMarkerPath(artist.Id));
            try
            {
                if (await TryDownloadAndSaveAsync(artistName, artist.Id, cachedPath).ConfigureAwait(false))
                {
                    ArtworkCache.Invalidate(cachedPath);
                    artist.ImagePath = cachedPath;
                    return cachedPath;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[ArtistImage] Refetch failed for '{artist.Name}': {ex.Message}");
            }
            return null;
        }

        ForgetApplePicture(artist.Id);
        // An uncertain match is asked about again: the user asked for a fresh look.
        AppleProvider()?.ForgetNoMatch(artist.Id);
        try
        {
            if (await TryApplePictureAsync(artist, CancellationToken.None, overCustom: true).ConfigureAwait(false) == PictureChange.Saved)
            {
                ArtworkCache.Invalidate(cachedPath);
                artist.ImagePath = cachedPath;
                return cachedPath;
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArtistImage] Apple picture failed for '{artist.Name}': {ex.Message}");
        }

        return null;
    }

    /// <summary>Hard ceiling for a single artist-image download, headers plus body.</summary>
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Downloads the photo of the Deezer account the artist is pinned to (Search Artist Info;
    /// the only caller is Find Picture Online on a pinned artist) and writes it to
    /// <paramref name="cachedPath"/>, recording the source URL beside it. Returns true if an
    /// image was downloaded and saved.
    /// </summary>
    private async Task<bool> TryDownloadAndSaveAsync(string artistName, Guid artistId, string cachedPath,
        CancellationToken ct = default)
    {
        // HttpClient.Timeout only covers up to the response headers when
        // ResponseHeadersRead is used, and no token was threaded through the body read —
        // so a stalled/half-open connection to the CDN blocked ReadBytesBoundedAsync with
        // nothing able to cancel it. Because FetchAndCacheAsync holds _fetchGate for the
        // whole sweep, one stalled socket blocked every later artist-image fetch for the
        // rest of the process lifetime, and shutdown couldn't cancel it either.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DownloadTimeout);
        var token = timeoutCts.Token;

        var match = await FindDeezerArtistAsync(artistName, artistId, token).ConfigureAwait(false);
        if (match == null)
            return false;
        WriteFanCount(artistId, match.Fans);

        // Deezer's silhouette is no photo: the no-match path takes over.
        if ((await DownloadImageBytesAsync(match.ImageUrl, token).ConfigureAwait(false)).Bytes is not { } imageData)
            return false;

        await WriteImageAtomicAsync(cachedPath, imageData, token).ConfigureAwait(false);
        WriteSourceMarker(artistId, match.ImageUrl);
        return true;
    }

    /// <summary>
    /// The photo of a picked Deezer account is due for a check with Deezer once its source
    /// sidecar is older than <see cref="RefreshInterval"/> (or missing). Only a pinned account's:
    /// every other picture is Apple's (its own check), a file or an album cover.
    /// </summary>
    private bool IsRefreshDue(Artist artist)
    {
        if (string.IsNullOrWhiteSpace(artist.Name) || artist.Name == "Unknown Artist")
            return false;
        if (File.Exists(GetCustomMarkerPath(artist.Id)))
            return false;
        if (GetPinnedDeezerId(artist.Id) == null)
            return false;

        var src = GetSourceMarkerPath(artist.Id);
        if (!File.Exists(src))
            return true;
        // A sidecar written by an older match-ranking (before the fan-count tie-break)
        // may record an impostor's photo: re-check it now, not in 24 hours.
        if (ReadSourceMarker(src) == null)
            return true;
        return DateTime.UtcNow - File.GetLastWriteTimeUtc(src) >= RefreshInterval;
    }

    /// <summary>
    /// Sidecar format version. Bump when the way a photo is CHOSEN changes, so every
    /// portrait picked by the old logic is re-evaluated on the next sweep.
    /// v2: exact-name ties broken by Deezer fan count (impostor accounts share the name).
    /// v3: names compared without diacritics ("Arcángel" is "Arcangel" on Deezer) and
    ///     same-name accounts verified against the library's own track titles.
    /// </summary>
    private const string SourceMarkerVersion = "v3";

    /// <summary>Returns the recorded URL, or null when the sidecar is missing/outdated.</summary>
    private static string? ReadSourceMarker(string src)
    {
        try
        {
            if (!File.Exists(src)) return null;
            var lines = File.ReadAllLines(src);
            if (lines.Length < 2 || lines[0].Trim() != SourceMarkerVersion) return null;
            var url = lines[1].Trim();
            return url.Length == 0 ? null : url;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Asks the service for the artist's current photo URL. Unchanged URL: only the
    /// check time is stamped, nothing is downloaded. Changed URL (or no recorded URL):
    /// the photo is downloaded and swapped in if its bytes differ from the cached file.
    /// Returns true when the cached file was replaced.
    /// </summary>
    private async Task<bool> TryRefreshCachedImageAsync(string artistName, Guid artistId, string cachedPath)
    {
        using var timeoutCts = new CancellationTokenSource(DownloadTimeout);
        var token = timeoutCts.Token;

        var match = await FindDeezerArtistAsync(artistName, artistId, token).ConfigureAwait(false);
        if (match == null)
            return false; // service outage / no match: keep what we have, retry next sweep
        WriteFanCount(artistId, match.Fans);
        var imageUrl = match.ImageUrl;

        var src = GetSourceMarkerPath(artistId);
        var knownUrl = ReadSourceMarker(src);
        if (string.Equals(knownUrl, imageUrl, StringComparison.Ordinal))
        {
            WriteSourceMarker(artistId, imageUrl); // bumps the check time
            return false;
        }

        var download = await DownloadImageBytesAsync(imageUrl, token).ConfigureAwait(false);
        if (download.Bytes is not { } imageData)
        {
            // Deezer's silhouette: keep the portrait we have, and record the URL so the next
            // sweep finds it unchanged instead of downloading the silhouette again.
            if (download.NoPhoto)
                WriteSourceMarker(artistId, imageUrl);
            return false;
        }

        WriteSourceMarker(artistId, imageUrl);

        // No recorded URL means the file may already be this very photo.
        if (knownUrl == null && File.Exists(cachedPath))
        {
            var existing = await File.ReadAllBytesAsync(cachedPath, token).ConfigureAwait(false);
            if (existing.AsSpan().SequenceEqual(imageData))
                return false;
        }

        await WriteImageAtomicAsync(cachedPath, imageData, token).ConfigureAwait(false);
        return true;
    }

    /// <summary>Deezer's 1800px size for a 1000px photo URL (see <see cref="DeezerArtistPhotos.UpgradeSize"/>).</summary>
    internal static string UpgradeDeezerSize(string imageUrl) => DeezerArtistPhotos.UpgradeSize(imageUrl);

    private Task<DeezerArtistPhotos.ImageDownload> DownloadImageBytesAsync(string imageUrl, CancellationToken token)
        => _deezer.DownloadImageAsync(imageUrl, token);

    /// <summary>
    /// Writes via a temp file + rename so a tile decoding the portrait mid-write never
    /// reads a truncated JPEG — a replaced photo lands while the grid is showing it.
    /// </summary>
    private static async Task WriteImageAtomicAsync(string cachedPath, byte[] imageData, CancellationToken ct = default)
    {
        // The cache subdirectory is created once in the constructor, so a "Clear Artwork
        // Cache" (which deletes the whole artwork tree) left every later write throwing
        // DirectoryNotFoundException into a swallowing catch — artist photos silently
        // stopped caching until the next app restart.
        var dir = Path.GetDirectoryName(cachedPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var tmp = cachedPath + ".tmp";
        await File.WriteAllBytesAsync(tmp, imageData, ct).ConfigureAwait(false);
        File.Move(tmp, cachedPath, overwrite: true);
    }

    private void WriteSourceMarker(Guid artistId, string imageUrl)
    {
        try
        {
            var src = GetSourceMarkerPath(artistId);
            File.WriteAllText(src, SourceMarkerVersion + Environment.NewLine + imageUrl + Environment.NewLine);
            File.SetLastWriteTimeUtc(src, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArtistImage] Failed to record source for {artistId}: {ex.Message}");
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch { }
    }

    /// <summary>
    /// Searches Deezer for the artist (<see cref="DeezerArtistPhotos.FindAsync"/>: the full name,
    /// then the primary artist; same-name accounts ranked by fans and verified against the
    /// library's own titles) and returns the chosen account's photo URL and fan count. An artist
    /// the user pinned to a Deezer account (GitHub #141) is asked by that account's id instead.
    /// </summary>
    private async Task<DeezerArtistPhotos.Match?> FindDeezerArtistAsync(string artistName, Guid artistId, CancellationToken ct = default)
        => (GetPinnedDeezerId(artistId) is { } pinned
            ? await _deezer.GetArtistAsync(pinned, ct).ConfigureAwait(false)
            : await _deezer.FindAsync(artistName, () => LibraryTitleKeys(artistName), ct).ConfigureAwait(false)).Match;

    // ── Manual pick (GitHub #141: "Search Artist Info" on the artist page) ──

    /// <summary>Sidecar naming the Deezer account the user picked for the artist: the portrait,
    /// its refresh and the fan count then come from that account, never the name search.</summary>
    private string GetPinMarkerPath(Guid artistId)
        => Path.Combine(_artistArtworkDir, $"{artistId}.deezer");

    /// <summary>The Deezer account the user picked for the artist, or null (automatic).</summary>
    public long? GetPinnedDeezerId(Guid artistId)
    {
        try
        {
            var path = GetPinMarkerPath(artistId);
            if (!File.Exists(path)) return null;
            return long.TryParse(File.ReadAllText(path).Trim(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var id) && id > 0 ? id : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Deezer's own list for a manual search (see <see cref="DeezerArtistPhotos.SearchAsync"/>).</summary>
    public async Task<IReadOnlyList<DeezerArtistPhotos.SearchHit>> SearchArtistsAsync(string query, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(DownloadTimeout);
        return await _deezer.SearchAsync(query, timeoutCts.Token).ConfigureAwait(false);
    }

    /// <summary>
    /// Pins the artist to the Deezer account the user picked and swaps its photo in (a custom or
    /// removed portrait is handed back to the service, as with Find Picture Online). An account
    /// with no photo leaves no portrait rather than the wrong one. Returns the cached path, or
    /// null when there is no photo; the pin stands either way.
    /// </summary>
    public async Task<string?> PinDeezerArtistAsync(Artist artist, DeezerArtistPhotos.SearchHit pick, CancellationToken ct = default)
    {
        var cachedPath = GetCachedImagePath(artist.Id);
        File.WriteAllText(GetPinMarkerPath(artist.Id), pick.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        TryDelete(GetRemovedMarkerPath(artist.Id));
        TryDelete(GetCustomMarkerPath(artist.Id));
        // A picked Deezer account is the user's choice: Apple's picture never replaces it.
        ForgetApplePicture(artist.Id);
        WriteFanCount(artist.Id, pick.Fans);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(DownloadTimeout);
            var download = pick.ImageUrl is { } url
                ? await DownloadImageBytesAsync(url, timeoutCts.Token).ConfigureAwait(false)
                : new DeezerArtistPhotos.ImageDownload(null, true);
            if (download.Bytes is { } imageData)
            {
                await WriteImageAtomicAsync(cachedPath, imageData, timeoutCts.Token).ConfigureAwait(false);
                WriteSourceMarker(artist.Id, pick.ImageUrl!);
                ArtworkCache.Invalidate(cachedPath);
                artist.ImagePath = cachedPath;
                return cachedPath;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArtistImage] Pinned photo download failed for '{artist.Name}': {ex.Message}");
            return File.Exists(cachedPath) ? cachedPath : null;
        }

        // The picked account has no photo: the previous (wrong) one goes.
        TryDelete(cachedPath);
        TryDelete(GetSourceMarkerPath(artist.Id));
        ArtworkCache.Invalidate(cachedPath);
        artist.ImagePath = null;
        return null;
    }

    /// <summary>Back to automatic: drops the pin and asks Apple Music for the artist's picture.
    /// The picked account's photo goes either way. Returns the portrait's path (Apple's, or a
    /// custom picture that was in place), or null when there is none: Apple has no picture of
    /// the artist, or did not answer (the next sweep asks again).</summary>
    public async Task<string?> ClearDeezerPinAsync(Artist artist)
    {
        TryDelete(GetPinMarkerPath(artist.Id));
        TryDelete(GetFanCountPath(artist.Id));
        var path = await RefetchImageAsync(artist).ConfigureAwait(false);
        if (path != null) return path;
        DropAutomaticPicture(artist);
        // A custom picture (a file, an album cover) picked while the account was pinned stays.
        var cachedPath = GetCachedImagePath(artist.Id);
        return File.Exists(cachedPath) ? cachedPath : null;
    }

    // ── Apple Music pictures (owner 12-05: "fetch the artist profile images from apple music") ──
    //
    // Apple's picture of the artist (circleArtwork) is the only automatic one (owner 12-06:
    // "remove the other service"; Deezer was the fall-back until then). With no artist of exactly
    // that name on Apple Music, or no picture of them, the artist keeps the placeholder, and a
    // picture Deezer supplied before is taken away once Apple has answered (not while Apple does
    // not answer). A picked picture (.custom: Choose from File, Use Album Cover) and a picked
    // Deezer account (.deezer: Search Artist Info) are never replaced or removed.
    // The Apple side goes through the artist video fetcher: the same match (the video
    // lookup's: exact name, namesakes told apart by the library's albums, else none), the Apple
    // artist id it remembers, the page record it keeps, and its one-at-a-time turn and 2 s spacing.

    /// <summary>The Apple side (the shared artist fetcher, wired by the app's services in
    /// Program.ConfigureServices); null fetches nothing (a service built by a test or a tool).</summary>
    internal Func<ArtistVideoAutoFetcher?> AppleProvider { get; set; } = () => null;

    /// <summary>Apple checks made AGAIN per sweep (each at most a search and a page head, ~2 s
    /// apart): pictures and "none" answers a month old are gone over a little at a time. An
    /// artist's first check is not counted (see the sweep).</summary>
    internal static int AppleChecksPerSweep { get; set; } = 20;

    /// <summary>How long an Apple check stands (found, or none) before it is made again.</summary>
    internal static readonly TimeSpan AppleCheckInterval = TimeSpan.FromDays(30);

    /// <summary>The saved size of an Apple picture (a picked Deezer account's is 1800 px too):
    /// sharp in the header and the Artists grid at any scale, the grids decode it smaller.</summary>
    internal const int ApplePictureSize = 1800;

    /// <summary>The saved width of the wide header image (Apple's are 4320x2160): the widest the
    /// artwork cache decodes (ArtworkCache.NormalizeDecodeWidth).</summary>
    internal const int AppleWideWidth = 2048;

    private const string AppleMarkerVersion = "a3";

    /// <summary>Markers written by 1.8.0, before a guest artist with namesakes on Apple could be
    /// matched (12-15): a picture one of them names is still Apple's, a "none" is checked again
    /// (Rick Ross, Gunna and Gucci Mane were recorded as none).</summary>
    private const string AppleMarkerNamesakeVersion = "a2";

    /// <summary>Markers written before 12-06, when only pictures under Apple's "AMCArtistImages"
    /// folder counted: a picture one of them names is still Apple's, a "none" is checked again
    /// (Juice WRLD's picture is under "Features115" and was recorded as none).</summary>
    private const string AppleMarkerOldVersion = "a1";

    /// <summary>Sidecar of the Apple check: the picture's address when the portrait is Apple's,
    /// empty when Apple has none (or no artist of that name). Its write time is the check's.</summary>
    private string GetAppleMarkerPath(Guid artistId)
        => Path.Combine(_artistArtworkDir, $"{artistId}.apple");

    /// <summary>The wide header image (Apple's wideArtwork), kept only beside an Apple picture.</summary>
    public string GetWideImagePath(Guid artistId)
        => Path.Combine(_artistArtworkDir, "wide", $"{artistId}.jpg");

    private string? ReadAppleMarker(Guid artistId)
    {
        try
        {
            var path = GetAppleMarkerPath(artistId);
            if (!File.Exists(path)) return null;
            var lines = File.ReadAllLines(path);
            if (lines.Length == 0) return null;
            var url = lines.Length >= 2 ? lines[1].Trim() : string.Empty;
            return lines[0].Trim() switch
            {
                AppleMarkerVersion => url,
                AppleMarkerNamesakeVersion or AppleMarkerOldVersion when url.Length > 0 => url,
                _ => null,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The Apple check on record is a "none" written under an older rule.</summary>
    private bool HasOutdatedNoneMarker(Guid artistId)
    {
        try
        {
            var path = GetAppleMarkerPath(artistId);
            if (!File.Exists(path)) return false;
            var lines = File.ReadAllLines(path);
            return lines.Length > 0 && lines[0].Trim() != AppleMarkerVersion
                   && (lines.Length < 2 || lines[1].Trim().Length == 0);
        }
        catch
        {
            return false;
        }
    }

    private void WriteAppleMarker(Guid artistId, string url)
    {
        try
        {
            var path = GetAppleMarkerPath(artistId);
            File.WriteAllText(path, AppleMarkerVersion + Environment.NewLine + url + Environment.NewLine);
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArtistImage] Failed to record the Apple check for {artistId}: {ex.Message}");
        }
    }

    private void ForgetApplePicture(Guid artistId)
    {
        TryDelete(GetAppleMarkerPath(artistId));
        TryDelete(GetWideImagePath(artistId));
        TryDelete(GetWideImagePath(artistId) + ".src");
    }

    /// <summary>The cached portrait is Apple's picture.</summary>
    public bool IsAppleSourced(Guid artistId) => ReadAppleMarker(artistId) is { Length: > 0 };

    /// <summary>The user picked this artist's picture (a file, an album cover, a Deezer account).</summary>
    internal bool IsPicked(Guid artistId)
        => File.Exists(GetCustomMarkerPath(artistId)) || GetPinnedDeezerId(artistId) != null;

    /// <summary>An Apple check is due: an automatic picture (or none yet) whose last check is older
    /// than <see cref="AppleCheckInterval"/>, or never made.</summary>
    private bool IsAppleCheckDue(Artist artist)
    {
        if (string.IsNullOrWhiteSpace(artist.Name) || artist.Name == "Unknown Artist") return false;
        if (IsPicked(artist.Id) || File.Exists(GetRemovedMarkerPath(artist.Id))) return false;
        if (AppleProvider() == null) return false;
        var marker = GetAppleMarkerPath(artist.Id);
        if (ReadAppleMarker(artist.Id) == null) return true;
        try { return DateTime.UtcNow - File.GetLastWriteTimeUtc(marker) >= AppleCheckInterval; }
        catch { return true; }
    }

    /// <summary>The artist's album titles in the library (they tell Apple's namesakes apart).</summary>
    private IReadOnlyList<string> LibraryAlbumTitles(string artistName)
        => _library?.Albums
               .Where(a => ViewModels.LibraryAlbumsViewModel.ContainsArtistToken(a.Artist, artistName))
               .Select(a => a.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList()
           ?? (IReadOnlyList<string>)Array.Empty<string>();

    /// <summary>What an Apple check did to the artist's portrait file.</summary>
    internal enum PictureChange
    {
        /// <summary>Nothing on disk changed.</summary>
        None,
        /// <summary>Apple's picture was saved as the portrait.</summary>
        Saved,
        /// <summary>The automatic portrait was taken away: Apple has no picture of the artist.</summary>
        Removed,
    }

    /// <summary>A cached portrait that is nobody's any more: not picked, not Apple's, and Apple
    /// has answered that it has none (a picture Deezer supplied before 12-06).</summary>
    private bool IsLeftoverDeezerPicture(Guid artistId)
        => !IsPicked(artistId) && ReadAppleMarker(artistId) is { Length: 0 };

    /// <summary>Takes the automatic portrait away (the file, its Deezer source record, the wide
    /// header image). Never a picked one. True when a portrait file was deleted.</summary>
    private bool DropAutomaticPicture(Artist artist)
    {
        if (IsPicked(artist.Id)) return false;
        var cachedPath = GetCachedImagePath(artist.Id);
        var had = File.Exists(cachedPath);
        TryDelete(cachedPath);
        TryDelete(GetSourceMarkerPath(artist.Id));
        TryDelete(GetWideImagePath(artist.Id));
        TryDelete(GetWideImagePath(artist.Id) + ".src");
        if (had)
        {
            ArtworkCache.Invalidate(cachedPath);
            DominantColorExtractor.InvalidateEdgeColor(cachedPath);
        }
        if (artist.ImagePath != null) artist.ImagePath = null;
        return had;
    }

    /// <summary>Records Apple's "none" (no artist of that name, or no picture of them) and takes
    /// the automatic portrait away with it.</summary>
    private PictureChange RecordNoApplePicture(Artist artist)
    {
        var removed = DropAutomaticPicture(artist);
        if (!IsPicked(artist.Id)) WriteAppleMarker(artist.Id, string.Empty);
        return removed ? PictureChange.Removed : PictureChange.None;
    }

    /// <summary>
    /// One Apple check of the artist's picture: match the artist (no request when matched before),
    /// read their picture (the page on record, else the page head), and save it when it is new.
    /// A picked or removed picture is never touched (<paramref name="overCustom"/>: Find Picture
    /// Online may replace a custom one, with a picture that was found). With no artist of exactly
    /// that name, or no picture, "none" is recorded and the automatic portrait goes; Apple not
    /// answering records nothing and changes nothing. Never throws except for cancellation.
    /// </summary>
    internal async Task<PictureChange> TryApplePictureAsync(Artist artist, CancellationToken ct, bool overCustom = false)
    {
        if (File.Exists(GetRemovedMarkerPath(artist.Id))) return PictureChange.None;
        var custom = File.Exists(GetCustomMarkerPath(artist.Id));
        if (GetPinnedDeezerId(artist.Id) != null || (custom && !overCustom)) return PictureChange.None;
        if (AppleProvider() is not { } apple) return PictureChange.None;
        try
        {
            // A "none" from an older rule is asked again: the match's own "no match" record
            // (kept for a month) would answer for it without a search.
            if (HasOutdatedNoneMarker(artist.Id)) apple.ForgetNoMatch(artist.Id);
            var (outcome, _) = await apple.MatchAsync(artist.Id, artist.Name.Trim(), LibraryAlbumTitles(artist.Name), ct).ConfigureAwait(false);
            if (outcome == ArtistVideoOutcome.Failed) return PictureChange.None;
            // A custom picture stays when nothing was found for it.
            if (outcome != ArtistVideoOutcome.Found) return custom ? PictureChange.None : RecordNoApplePicture(artist);
            var (answered, picture) = await apple.FetchPictureAsync(artist.Id, ct).ConfigureAwait(false);
            if (!answered) return PictureChange.None;
            if (picture == null) return custom ? PictureChange.None : RecordNoApplePicture(artist);
            if (!await SaveApplePictureAsync(apple, artist, picture, ct).ConfigureAwait(false)) return PictureChange.None;
            if (custom) TryDelete(GetCustomMarkerPath(artist.Id));
            return PictureChange.Saved;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArtistImage] Apple picture failed for '{artist.Name}': {ex.Message}");
            return PictureChange.None;
        }
    }

    /// <summary>Saves Apple's <paramref name="picture"/> as the portrait when it is not the one
    /// saved already. True when the portrait file changed. The caller has ruled out a picture
    /// that must stay (removed, pinned, custom).</summary>
    private async Task<bool> SaveApplePictureAsync(ArtistVideoAutoFetcher apple, Artist artist, AppleArtistImage picture, CancellationToken ct)
    {
        var url = picture.UrlFor(ApplePictureSize);
        var cachedPath = GetCachedImagePath(artist.Id);
        if (ReadAppleMarker(artist.Id) == url && File.Exists(cachedPath))
        {
            WriteAppleMarker(artist.Id, url); // checked now, unchanged
            return false;
        }
        if (!await apple.DownloadImageAsync(url, cachedPath, ct).ConfigureAwait(false)) return false;
        WriteAppleMarker(artist.Id, url);
        TryDelete(GetSourceMarkerPath(artist.Id));
        ArtworkCache.Invalidate(cachedPath);
        DominantColorExtractor.InvalidateEdgeColor(cachedPath);
        artist.ImagePath = cachedPath;
        return true;
    }

    /// <summary>What the artist page's header gets from Apple: a portrait that changed (null when
    /// it did not), the wide header image with its width over height (null when none), and
    /// whether the automatic portrait was taken away (Apple has no picture of the artist).</summary>
    public sealed record AppleHeader(string? NewPortraitPath, string? WidePath, double WideAspect, bool PortraitRemoved = false);

    /// <summary>The wide header image saved before, when the portrait is Apple's; no network.</summary>
    public AppleHeader? CachedAppleHeader(Artist artist)
    {
        if (!IsAppleSourced(artist.Id) || IsPicked(artist.Id)) return null;
        var wide = GetWideImagePath(artist.Id);
        if (!File.Exists(wide)) return null;
        // A file saved from a "wide" image that is not one (AppleArtistPage.WideHeader) is not shown.
        var page = AppleProvider()?.KnownPage(artist.Id);
        if (page is { Wide: not null, WideHeader: null }) return null;
        return new AppleHeader(null, wide, page?.WideHeader?.Aspect ?? 2);
    }

    /// <summary>
    /// The artist page opened: Apple's header for the artist. Matches the artist (once), reads
    /// their page when it was not read in the last <see cref="ArtistVideoAutoFetcher.PageLifetime"/>
    /// (the video lookup's read counts), saves Apple's picture as the portrait when it is new (an
    /// automatic picture only), and the wide header image when Apple has one and the portrait is
    /// Apple's. With no artist of that name, or no picture of them, the automatic portrait goes
    /// (<see cref="AppleHeader.PortraitRemoved"/>). Null when the picture was removed or picked,
    /// or Apple did not answer. Never throws except for cancellation.
    /// </summary>
    public async Task<AppleHeader?> FetchAppleHeaderAsync(Artist artist, CancellationToken ct)
    {
        if (File.Exists(GetRemovedMarkerPath(artist.Id)) || AppleProvider() is not { } apple) return null;
        if (string.IsNullOrWhiteSpace(artist.Name) || artist.Name == "Unknown Artist") return null;
        // A picked picture keeps the centred layout: nothing of Apple's header goes with it.
        if (IsPicked(artist.Id)) return null;
        try
        {
            // A recent "none" (no artist of that name, or no picture) is not asked about again.
            if (!apple.IsMatched(artist.Id) && ReadAppleMarker(artist.Id) is { Length: 0 } && !IsAppleCheckDue(artist))
                return DropAutomaticPicture(artist) ? new AppleHeader(null, null, 2, PortraitRemoved: true) : null;
            var (outcome, _) = await apple.MatchAsync(artist.Id, artist.Name.Trim(), LibraryAlbumTitles(artist.Name), ct).ConfigureAwait(false);
            if (outcome != ArtistVideoOutcome.Found)
            {
                if (outcome != ArtistVideoOutcome.NoArtist || IsPicked(artist.Id)) return null;
                return RecordNoApplePicture(artist) == PictureChange.Removed ? new AppleHeader(null, null, 2, PortraitRemoved: true) : null;
            }
            var page = await apple.FetchPageAsync(artist.Id, ct).ConfigureAwait(false);
            if (page == null || IsPicked(artist.Id)) return null;

            if (page.Picture == null)
                return new AppleHeader(null, null, 2, PortraitRemoved: RecordNoApplePicture(artist) == PictureChange.Removed);

            string? portrait = null;
            if (await SaveApplePictureAsync(apple, artist, page.Picture, ct).ConfigureAwait(false))
                portrait = GetCachedImagePath(artist.Id);

            string? widePath = null;
            if (page.WideHeader is { } wide && IsAppleSourced(artist.Id) && !IsPicked(artist.Id))
            {
                widePath = GetWideImagePath(artist.Id);
                var url = wide.UrlFor(AppleWideWidth);
                var src = widePath + ".src";
                var known = File.Exists(src) ? (await File.ReadAllTextAsync(src, ct).ConfigureAwait(false)).Trim() : null;
                if (known != url || !File.Exists(widePath))
                {
                    if (await apple.DownloadImageAsync(url, widePath, ct).ConfigureAwait(false))
                    {
                        await File.WriteAllTextAsync(src, url, ct).ConfigureAwait(false);
                        ArtworkCache.Invalidate(widePath);
                    }
                    else if (!File.Exists(widePath)) widePath = null;
                }
            }
            else if (page.WideHeader == null)
            {
                TryDelete(GetWideImagePath(artist.Id));
                TryDelete(GetWideImagePath(artist.Id) + ".src");
            }
            return new AppleHeader(portrait, widePath, page.WideHeader?.Aspect ?? 2);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Debug.WriteLine($"[ArtistImage] Apple header failed for '{artist.Name}': {ex.Message}");
            return null;
        }
    }

    /// <summary>Normalised titles of the library tracks credited to the artist.</summary>
    private HashSet<string> LibraryTitleKeys(string artistName)
    {
        var keys = new HashSet<string>(StringComparer.Ordinal);
        var tracks = _library?.Tracks;
        if (tracks == null)
            return keys;
        foreach (var track in tracks)
        {
            if (!ViewModels.LibraryAlbumsViewModel.ContainsArtistToken(track.Artist, artistName)
                && !ViewModels.LibraryAlbumsViewModel.ContainsArtistToken(track.AlbumArtist, artistName))
                continue;
            var key = TitleKey(track.Title);
            if (key.Length >= 3)
                keys.Add(key);
        }
        return keys;
    }

    /// <summary>See <see cref="DeezerArtistPhotos.TitleKey"/>.</summary>
    internal static string TitleKey(string? title) => DeezerArtistPhotos.TitleKey(title);

    /// <summary>See <see cref="DeezerArtistPhotos.FoldDiacritics"/>.</summary>
    internal static string FoldDiacritics(string value) => DeezerArtistPhotos.FoldDiacritics(value);

    private bool TryUsePrimaryArtistImageFallback(
        Artist artist,
        IReadOnlyDictionary<string, Artist> artistsByName,
        Action<Artist, string>? onImageReady)
    {
        foreach (var candidate in BuildArtistCandidates(artist.Name).Skip(1))
        {
            string? fallbackPath = null;
            if (artistsByName.TryGetValue(candidate, out var primaryArtist))
            {
                fallbackPath = primaryArtist.ImagePath;
                if (string.IsNullOrWhiteSpace(fallbackPath) || !File.Exists(fallbackPath))
                    fallbackPath = GetCachedImagePath(primaryArtist.Id);
            }

            if (string.IsNullOrWhiteSpace(fallbackPath) || !File.Exists(fallbackPath))
                fallbackPath = GetCachedImagePath(ComputeArtistId(candidate));

            if (!File.Exists(fallbackPath))
                continue;

            if (!string.Equals(artist.ImagePath, fallbackPath, StringComparison.OrdinalIgnoreCase))
            {
                artist.ImagePath = fallbackPath;
                onImageReady?.Invoke(artist, fallbackPath);
            }

            return true;
        }

        return false;
    }

    private static Guid ComputeArtistId(string artistName)
    {
        var hash = System.Security.Cryptography.MD5.HashData(
            System.Text.Encoding.UTF8.GetBytes(artistName.Trim().ToLowerInvariant()));
        return new Guid(hash);
    }

    private static IEnumerable<string> BuildArtistCandidates(string artistName)
        => DeezerArtistPhotos.BuildArtistCandidates(artistName);
}
