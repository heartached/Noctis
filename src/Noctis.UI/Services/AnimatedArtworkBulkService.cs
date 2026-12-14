using Noctis.Models;

namespace Noctis.Services;

/// <summary>What one album's lookup came to.</summary>
public enum AnimatedArtworkLookup
{
    /// <summary>A clear match's loop was downloaded.</summary>
    Saved,
    /// <summary>The store answered, but nothing was clearly this album with a square loop.</summary>
    NoMatch,
    /// <summary>Not looked up (no album artist) or the store returned nothing at all.</summary>
    NoCandidates,
}

public sealed record AnimatedArtworkBulkProgress(int Done, int Total, Guid AlbumId, string Outcome);

public sealed record AnimatedArtworkBulkSummary(int Found, int NotFound, int Skipped, int Failed)
{
    /// <summary>Of <see cref="Skipped"/>: looked up in an earlier run and nothing was found then.</summary>
    public int CheckedBefore { get; init; }
}

/// <summary>
/// Animated artwork for many albums at once (Discord, Cosmo 11-02: "…and also adding animated
/// wallpaper, and just not having to do it by hand"). The same Apple Music lookup the Metadata
/// editor's Find animated artwork runs, minus the chooser: an album gets a loop only when the
/// store album is clearly the same one (title and artist both close, no karaoke/tribute look),
/// so a near miss is left alone rather than guessed. One album at a time, requests spaced out
/// (<see cref="PoliteGate"/>); albums that already have a cover.mp4/.webm or a saved loop are
/// skipped, and albums looked up before are remembered (<see cref="BulkRunLedger"/>) so a stopped
/// run resumes. Loops are saved album-scoped in the app's cache; files next to the music are
/// never written.
/// </summary>
public sealed class AnimatedArtworkBulkService
{
    private readonly Func<ITunesArtworkService.AnimatedArtworkQuery, CancellationToken, Task<IReadOnlyList<ITunesArtworkService.RankedAlbumCandidate>>> _find;
    private readonly Func<ITunesArtworkService.ArtworkCandidate, CancellationToken, Task<ITunesArtworkService.AnimatedArtworkAlbum?>> _open;
    private readonly Func<ITunesArtworkService.AnimatedArtworkVariant, string, CancellationToken, Task<bool>> _download;
    private readonly IAnimatedCoverService _covers;
    private readonly string? _ledgerPath;

    /// <summary>Spacing between two requests to Apple.</summary>
    internal TimeSpan RequestInterval { get; init; } = TimeSpan.FromSeconds(1.5);
    internal Func<DateTime>? Clock { get; init; }
    internal Func<TimeSpan, CancellationToken, Task>? Delay { get; init; }

    /// <summary>GitHub #185: true when the whole-library run should take the 2160p loop
    /// (Settings › Artwork › Animated Artwork Quality); read per album, so a change mid-run applies.</summary>
    internal Func<bool> PreferMaxQuality { get; init; } = () => false;
    /// <summary>
    /// 12-14: whether a store album found by name shows this album's cover: given the album's
    /// song, the store's cover and the loop's still (either may be null), false when the album's
    /// own cover is clearly another picture than both (<see cref="CoverLikeness"/>): another
    /// edition's loop then stays out, and the album page keeps the cover the Albums grid shows.
    /// Null (tests): every match by name is taken, as before. Picking a loop by hand in Edit Info
    /// does not go through this.
    /// </summary>
    internal Func<Track, string?, string?, CancellationToken, Task<bool>>? ShowsOwnCover { get; init; }
    /// <summary>Confident candidates opened per album before giving up on it.</summary>
    internal const int CandidatesToOpen = 2;

    /// <summary>The fetch on opening an album (desktop AnimatedArtworkAutoFetcher, the phone's
    /// AppleMusicLoops): how long "the store had no clear match with a loop" is remembered.</summary>
    internal static readonly TimeSpan OnOpenMissLifetime = TimeSpan.FromDays(14);

    /// <summary>The fetch on opening an album: spacing between two requests to Apple (the bulk
    /// run's 1.5 s, a little more).</summary>
    internal static readonly TimeSpan OnOpenRequestInterval = TimeSpan.FromSeconds(2);

    public AnimatedArtworkBulkService(
        Func<ITunesArtworkService.AnimatedArtworkQuery, CancellationToken, Task<IReadOnlyList<ITunesArtworkService.RankedAlbumCandidate>>> find,
        Func<ITunesArtworkService.ArtworkCandidate, CancellationToken, Task<ITunesArtworkService.AnimatedArtworkAlbum?>> open,
        Func<ITunesArtworkService.AnimatedArtworkVariant, string, CancellationToken, Task<bool>> download,
        IAnimatedCoverService covers,
        string? ledgerPath)
    {
        _find = find;
        _open = open;
        _download = download;
        _covers = covers;
        _ledgerPath = ledgerPath;
    }

    /// <summary>The app's wiring: the iTunes/Apple Music service and the animated cover cache.</summary>
    public static AnimatedArtworkBulkService For(
        ITunesArtworkService itunes, IAnimatedCoverService covers, string? ledgerPath, Func<bool>? preferMaxQuality = null) => new(
        (q, ct) => itunes.FindAnimatedArtworkCandidatesAsync(q, 5, ct),
        (c, ct) => itunes.GetAnimatedArtworkAlbumAsync(c.ViewUrl, c, ct),
        (v, path, ct) => itunes.DownloadHlsVariantAsMp4Async(v, path, ct),
        covers, ledgerPath)
    {
        PreferMaxQuality = preferMaxQuality ?? (() => false),
        ShowsOwnCover = (rep, coverUrl, posterUrl, ct) => ShowsOwnCoverAsync(itunes, rep, coverUrl, posterUrl, ct),
    };

    /// <summary>The lookup alone (<see cref="FindAndDownloadAsync"/>, with the own-cover check), for
    /// the phone: no whole-library run, no stored covers to skip or import into.</summary>
    public static AnimatedArtworkBulkService LookupOnly(ITunesArtworkService itunes) =>
        For(itunes, NoStoredCovers.Instance, ledgerPath: null);

    private sealed class NoStoredCovers : IAnimatedCoverService
    {
        public static readonly NoStoredCovers Instance = new();
        public string? Resolve(Track track) => null;
        public Task<string> ImportAsync(Track track, string sourcePath, AnimatedCoverScope scope) =>
            throw new NotSupportedException("The lookup alone stores no covers.");
        public Task RemoveAsync(Track track, AnimatedCoverScope scope) => Task.CompletedTask;
    }

    /// <summary>The app's <see cref="ShowsOwnCover"/>: true unless the album's cover file was read and is
    /// clearly another picture than every store picture that could be fetched (none fetched: true).</summary>
    internal static async Task<bool> ShowsOwnCoverAsync(
        ITunesArtworkService itunes, Track rep, string? coverUrl, string? posterUrl, CancellationToken ct)
    {
        var path = rep.AlbumArtworkPath;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return true;
        var own = await Task.Run(() => CoverLikeness.SignatureOfFile(path), ct).ConfigureAwait(false);
        if (own is null) return true;
        var compared = 0;
        foreach (var url in new[] { coverUrl, posterUrl })
        {
            if (string.IsNullOrWhiteSpace(url)) continue;
            byte[]? bytes;
            try { bytes = await itunes.DownloadAsync(url, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { bytes = null; }
            if (bytes is null || CoverLikeness.Signature(bytes) is not { } theirs) continue;
            compared++;
            if (CoverLikeness.MayBeSame(own, theirs)) return true;
        }
        return compared == 0;
    }

    /// <summary>The library's albums as track groups, one per album id (local songs with an album name).</summary>
    public static IReadOnlyList<IReadOnlyList<Track>> GroupAlbums(IEnumerable<Track> tracks)
        => tracks
            .Where(t => t.SourceType == SourceType.Local && t.AlbumId != Guid.Empty && HasAlbumName(t))
            .GroupBy(t => t.AlbumId)
            .Select(g => (IReadOnlyList<Track>)g.ToList())
            .OrderBy(g => AlbumArtist(g[0]), StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(g => g[0].Album, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

    private static bool HasAlbumName(Track t)
        => !string.IsNullOrWhiteSpace(t.Album) && !t.Album.Equals("Unknown Album", StringComparison.OrdinalIgnoreCase);

    internal static string AlbumArtist(Track t)
        => !string.IsNullOrWhiteSpace(t.AlbumArtist) ? t.AlbumArtist : t.Artist ?? string.Empty;

    /// <summary>True when the store album is clearly the local one: auto-picking needs both
    /// the title and the artist close, and nothing that looks like a karaoke/tribute record.</summary>
    internal static bool IsConfident(ITunesArtworkService.ArtworkCandidate c, string album, string artist)
        => artist.Length > 0
           && AnimatedArtworkMatcher.TitleSimilarity(c.CollectionName, album) >= AnimatedArtworkMatcher.SameTitle
           && AnimatedArtworkMatcher.ArtistSimilarity(c.ArtistName, artist) >= AnimatedArtworkMatcher.SameArtist
           && !AnimatedArtworkMatcher.LooksLikeJunk(c.CollectionName, c.ArtistName, album);

    public async Task<AnimatedArtworkBulkSummary> RunAsync(
        IReadOnlyList<IReadOnlyList<Track>> albums, bool recheck, IProgress<AnimatedArtworkBulkProgress>? progress, CancellationToken ct)
    {
        int found = 0, notFound = 0, skipped = 0, failed = 0, before = 0, done = 0;
        var gate = new PoliteGate(RequestInterval, Clock, Delay);
        var ledger = new BulkRunLedger(_ledgerPath, Clock) { Generation = LookupGeneration };
        try
        {
            foreach (var album in albums)
            {
                ct.ThrowIfCancellationRequested();
                var rep = album[0];
                string outcome;
                if (_covers.Resolve(rep) is not null)
                {
                    skipped++;
                    outcome = "already has one";
                }
                else if (!recheck && ledger.CheckedRecently(rep.AlbumId, 0))
                {
                    skipped++;
                    before++;
                    outcome = "looked up before";
                }
                else
                {
                    try
                    {
                        var saved = await FindAndSaveAsync(album, gate, ct).ConfigureAwait(false);
                        if (saved) { found++; outcome = "animated artwork saved"; }
                        else { notFound++; outcome = "none found"; }
                        ledger.Record(rep.AlbumId, saved ? 1 : 0);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        failed++;
                        outcome = "failed";
                        DebugLog.Write(ITunesArtworkService.LogSource, $"bulk: {rep.Album}: {ex.Message}");
                    }
                }
                done++;
                progress?.Report(new AnimatedArtworkBulkProgress(done, albums.Count, rep.AlbumId, outcome));
                if (done % 10 == 0) ledger.Save();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped: what was saved stays, the ledger below lets the next run resume.
        }
        finally
        {
            ledger.Save();
        }
        return new AnimatedArtworkBulkSummary(found, notFound, skipped, failed) { CheckedBefore = before };
    }

    private async Task<bool> FindAndSaveAsync(IReadOnlyList<Track> album, PoliteGate gate, CancellationToken ct)
    {
        var rep = album[0];
        var temp = Path.Combine(Path.GetTempPath(), $"noctis-bulkanim-{Guid.NewGuid():N}.mp4");
        try
        {
            if (await FindAndDownloadAsync(album, gate, temp, PreferMaxQuality(), ct).ConfigureAwait(false) != AnimatedArtworkLookup.Saved) return false;
            await _covers.ImportAsync(rep, temp, AnimatedCoverScope.Album).ConfigureAwait(false);
            return true;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* temp file, best effort */ }
        }
    }

    /// <summary>
    /// The one lookup both the whole-library run and the fetch on opening an album use: the
    /// store albums that clearly are this one (<see cref="IsConfident"/>; ranked with the
    /// album's year and song count as tie-breaks), the first with a square loop downloaded to
    /// <paramref name="destination"/>. Nothing is written unless the result is
    /// <see cref="AnimatedArtworkLookup.Saved"/>.
    /// </summary>
    /// <param name="preferMax">GitHub #185: take the 2160p loop (else the 1080p one); see <see cref="PickVariant"/>.</param>
    internal async Task<AnimatedArtworkLookup> FindAndDownloadAsync(
        IReadOnlyList<Track> album, PoliteGate gate, string destination, bool preferMax, CancellationToken ct)
    {
        var rep = album[0];
        var title = rep.Album.Trim();
        var artist = AlbumArtist(rep).Trim();
        if (title.Length == 0 || artist.Length == 0) return AnimatedArtworkLookup.NoCandidates;
        await gate.WaitTurnAsync(ct).ConfigureAwait(false);
        var query = new ITunesArtworkService.AnimatedArtworkQuery(title, artist, artist, Typed: false)
        {
            Year = album.Select(t => t.Year).FirstOrDefault(y => y > 0),
            TrackCount = album.Count,
        };
        // GitHub #229: the home and US storefronts first; only when none of their editions has a
        // loop, the other storefronts, whose editions (other ids) may carry the loop.
        var anyCandidates = false;
        var opened = new HashSet<long>();
        foreach (var stage in new[] { query, query with { OtherStorefronts = true } })
        {
            if (stage.OtherStorefronts) await gate.WaitTurnAsync(ct).ConfigureAwait(false);
            var ranked = await _find(stage, ct).ConfigureAwait(false);
            anyCandidates |= ranked.Count > 0;
            foreach (var candidate in ranked
                         .Where(r => IsConfident(r.Candidate, title, artist) && opened.Add(r.Candidate.CollectionId))
                         .Take(CandidatesToOpen))
            {
                await gate.WaitTurnAsync(ct).ConfigureAwait(false);
                var page = await _open(candidate.Candidate, ct).ConfigureAwait(false);
                // Square loops only: a portrait-only loop would be squashed into the square cover.
                if (page is null || page.IsTallOnly || page.Variants.Count == 0) continue;

                if (ShowsOwnCover is { } showsOwnCover
                    && !await showsOwnCover(rep, page.CoverThumbUrl ?? candidate.Candidate.ThumbUrl, page.PosterUrl, ct).ConfigureAwait(false))
                {
                    DebugLog.Write(ITunesArtworkService.LogSource, $"auto: \"{title}\" by {artist}: \"{page.Title}\" has another cover, left out");
                    continue;
                }

                var variant = PickVariant(page.Variants, preferMax);
                await gate.WaitTurnAsync(ct).ConfigureAwait(false);
                if (!await _download(variant, destination, ct).ConfigureAwait(false))
                {
                    try { if (File.Exists(destination)) File.Delete(destination); } catch { /* best effort */ }
                    continue;
                }
                DebugLog.Write(ITunesArtworkService.LogSource, $"auto: \"{title}\" by {artist} -> \"{page.Title}\" ({variant.Label})");
                return AnimatedArtworkLookup.Saved;
            }
        }
        return anyCandidates ? AnimatedArtworkLookup.NoMatch : AnimatedArtworkLookup.NoCandidates;
    }

    /// <summary>
    /// The lookup's generation for <see cref="BulkRunLedger.Generation"/>: misses recorded by an
    /// older lookup count as never checked. 1 = GitHub #229, other storefronts' editions asked
    /// too; albums the US-only lookup missed get another try.
    /// </summary>
    internal const int LookupGeneration = 1;

    /// <summary>
    /// The loop to download from a page's tiers (<c>ITunesArtworkService.PickTierVariants</c>:
    /// "1080p" and/or "2160p", or one lower-res fallback). The 1080p tier by default (the
    /// editor's first pill); with <paramref name="preferMax"/> the 2160p tier (GitHub #185),
    /// falling back to what the album has when it has no 2160p loop, and the other way round.
    /// </summary>
    internal static ITunesArtworkService.AnimatedArtworkVariant PickVariant(
        IReadOnlyList<ITunesArtworkService.AnimatedArtworkVariant> variants, bool preferMax)
    {
        var wanted = preferMax ? AnimatedArtworkQualities.P2160 : AnimatedArtworkQualities.P1080;
        return variants.FirstOrDefault(v => string.Equals(v.Label, wanted, StringComparison.OrdinalIgnoreCase))
               ?? variants.FirstOrDefault(v => string.Equals(v.Label, AnimatedArtworkQualities.P1080, StringComparison.OrdinalIgnoreCase))
               ?? variants[0];
    }
}
