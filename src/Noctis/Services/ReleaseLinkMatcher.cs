using Noctis.Models;

namespace Noctis.Services;

/// <summary>What the Link &amp; Save Space list needs to know about one release.</summary>
/// <param name="OwnCount">The release's own files (<see cref="Album.Tracks"/>): one left with none
/// stays listed through its links (<see cref="LinkedReleaseAlbums"/>).</param>
/// <param name="IsLive">Tagged a live release (RELEASETYPE, or set by hand): its songs may run
/// into each other, so a file from another release could break the flow.</param>
public sealed record ReleaseFacts(Guid Id, string Name, int Year, int OwnCount, bool IsLive);

/// <summary>One song on several releases: the copy whose file stays, and the copies whose
/// release will list it instead of keeping its own file.</summary>
/// <param name="MixedExplicit">Copies marked explicit paired with copies carrying no advisory at
/// all (the audio evidence agreed, but the untagged one could still be the clean edit): the rows
/// say so and start unticked, and the copy that stays keeps the explicit mark.</param>
public sealed record ReleaseCopies(Track Keep, IReadOnlyList<Track> Others, bool MixedExplicit = false);

/// <summary>What a file's own tags say beyond the scanned <see cref="Track"/>: its iTunes advisory
/// (0 none, 1 explicit, 2 clean; <see cref="AdvancedTagIO.AdvancedFields.ItunesAdvisory"/>) and ISRC.</summary>
public sealed record ReleaseFileTags(int Advisory, string Isrc);

/// <summary>A Link &amp; Save Space scan: the songs and every release they are on.</summary>
public sealed record ReleaseLinkScan(IReadOnlyList<ReleaseCopies> Songs, IReadOnlyDictionary<Guid, ReleaseFacts> Releases)
{
    public static readonly ReleaseLinkScan Empty = new(Array.Empty<ReleaseCopies>(), new Dictionary<Guid, ReleaseFacts>());
}

/// <summary>
/// Discord (Halil, 12-13) "Link Duplicates / Save Space": the same song on different releases
/// (standard and deluxe, single or EP and album, album and compilation), kept as one file that
/// every release lists (<see cref="AlbumSongLink"/>). Pure: no I/O, everything comes from the
/// scanned <see cref="Track"/> metadata and the built albums.
///
/// The rules:
///   * Local files only, each on a known album. Same primary artist and title as Find Duplicates
///     compares them (<see cref="DuplicateMatcher.Normalize"/>: "Song" and "Song (Live)" or
///     "Song (Remastered 2011)" are different songs), both lengths known and within
///     <see cref="DuplicateMatcher.DefaultDurationToleranceSeconds"/> of the cluster's shortest,
///     so a chain of small steps cannot merge different recordings.
///   * An explicit copy never pairs with a clean one. A copy with no advisory at all pairs with
///     an explicit one only when the audio evidence agrees: its length is within the tolerance
///     of the explicit copies' shortest, its file is not tagged clean (ITUNESADVISORY=2, read
///     from the file: the scanned flag says only "explicit or not"), its release does not hold
///     an explicit copy of the song too (then it is that release's clean edit) and is not
///     named clean / edited / censored, and its ISRC, when both sides have one, is the same.
///     Such a song is <see cref="ReleaseCopies.MixedExplicit"/>.
///   * The copies are on different releases. A release holding the song twice is a plain
///     duplicate (the Duplicates mode's), and is left out here.
///   * The copy that stays: the best audio (<see cref="DuplicateMatcher.ByQuality"/>), then the
///     release with the earlier year, then the one with fewer own songs (the single or the
///     original keeps the file, the deluxe or compilation links), then a stable order.
///   * A release that already lists the kept copy is skipped (already linked).
/// </summary>
public static class ReleaseLinkMatcher
{
    /// <param name="readTags">Reads a file's advisory and ISRC (<see cref="ReleaseFileTags"/>), or
    /// null when it cannot. Asked only about the copies of a song that has both explicit and
    /// untagged copies. Null: no file is read, the scanned metadata alone decides.</param>
    public static ReleaseLinkScan Find(IEnumerable<Track> tracks, IReadOnlyDictionary<Guid, Album>? albums = null,
        int durationToleranceSeconds = DuplicateMatcher.DefaultDurationToleranceSeconds,
        Func<Track, ReleaseFileTags?>? readTags = null)
    {
        var local = tracks
            .Where(t => t is not null && t.SourceType == SourceType.Local && !string.IsNullOrWhiteSpace(t.FilePath)
                        && t.AlbumId != Guid.Empty)
            .ToList();
        var releases = Facts(local, albums);
        var tagCache = new Dictionary<Guid, ReleaseFileTags?>();
        ReleaseFileTags? Tags(Track t)
        {
            if (readTags == null) return new ReleaseFileTags(0, string.Empty);
            if (!tagCache.TryGetValue(t.Id, out var tags)) tagCache[t.Id] = tags = readTags(t);
            return tags;
        }

        var songs = new List<ReleaseCopies>();
        var byKey = local
            .Where(t => t.Duration > TimeSpan.Zero)
            .GroupBy(t => (Artist: DuplicateMatcher.Normalize(t.PrimaryArtist), Title: DuplicateMatcher.Normalize(t.Title)))
            .Where(g => g.Key.Artist.Length > 0 && g.Key.Title.Length > 0)
            .OrderBy(g => g.Key.Artist, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Title, StringComparer.Ordinal);

        foreach (var key in byKey)
        {
            var explicitCopies = key.Where(t => t.IsExplicit).ToList();
            var untagged = key.Where(t => !t.IsExplicit).ToList();
            var explicitClusters = Clusters(explicitCopies, durationToleranceSeconds);

            // An untagged copy joins the explicit copies only when nothing says it is the clean edit.
            if (explicitClusters.Count > 0 && untagged.Count > 0)
            {
                var explicitReleases = new HashSet<Guid>(explicitCopies.Select(t => t.AlbumId));
                var joined = new HashSet<Guid>();
                foreach (var u in untagged.OrderBy(t => t.Duration).ThenBy(t => t.Id))
                {
                    if (explicitReleases.Contains(u.AlbumId) || NamedClean(u, releases)) continue;
                    var target = explicitClusters
                        .Where(c => Math.Abs((u.Duration - c[0].Duration).TotalSeconds) <= durationToleranceSeconds)
                        .OrderBy(c => Math.Abs((u.Duration - c[0].Duration).Ticks))
                        .ThenBy(c => c[0].Duration)
                        .FirstOrDefault();
                    if (target == null || !SameRecordingByTags(u, target, Tags)) continue;
                    target.Add(u);
                    joined.Add(u.Id);
                }
                untagged = untagged.Where(t => !joined.Contains(t.Id)).ToList();
            }

            // Untagged songs first, then explicit ones, as before.
            foreach (var cluster in Clusters(untagged, durationToleranceSeconds))
                Flush(cluster, releases, albums, songs);
            foreach (var cluster in explicitClusters)
                Flush(cluster, releases, albums, songs);
        }
        return new ReleaseLinkScan(songs, releases);
    }

    /// <summary>As DuplicateMatcher: copies by length, each cluster anchored on its shortest copy
    /// (its first), so a chain of small steps cannot merge different recordings.</summary>
    private static List<List<Track>> Clusters(IEnumerable<Track> copies, int durationToleranceSeconds)
    {
        var result = new List<List<Track>>();
        List<Track>? cluster = null;
        foreach (var t in copies.OrderBy(t => t.Duration).ThenBy(t => t.Id))
        {
            if (cluster == null || Math.Abs((t.Duration - cluster[0].Duration).TotalSeconds) > durationToleranceSeconds)
                result.Add(cluster = new List<Track>());
            cluster.Add(t);
        }
        return result;
    }

    private static readonly System.Text.RegularExpressions.Regex CleanWords =
        new(@"(?<![A-Za-z0-9])(clean|edited|censored)(?![A-Za-z0-9])",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The copy's release says it is the clean one ("Album (Clean)", "Album [Edited]").</summary>
    private static bool NamedClean(Track t, IReadOnlyDictionary<Guid, ReleaseFacts> releases)
        => CleanWords.IsMatch(t.Album ?? string.Empty)
           || (releases.TryGetValue(t.AlbumId, out var r) && CleanWords.IsMatch(r.Name ?? string.Empty));

    /// <summary>The untagged copy's file is not tagged clean (and could be read), and where it and
    /// the explicit copies carry ISRCs, one of theirs is its own.</summary>
    private static bool SameRecordingByTags(Track untagged, List<Track> explicitCluster, Func<Track, ReleaseFileTags?> tags)
    {
        if (tags(untagged) is not { } own || own.Advisory == 2) return false;
        var isrc = NormalizeIsrc(own.Isrc);
        if (isrc.Length == 0) return true;
        var theirs = explicitCluster.Where(t => t.IsExplicit)
            .Select(t => NormalizeIsrc(tags(t)?.Isrc)).Where(s => s.Length > 0).ToList();
        return theirs.Count == 0 || theirs.Contains(isrc);
    }

    private static string NormalizeIsrc(string? isrc)
        => string.IsNullOrWhiteSpace(isrc) ? string.Empty
            : new string(isrc.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();

    private static void Flush(List<Track> cluster, IReadOnlyDictionary<Guid, ReleaseFacts> releases,
        IReadOnlyDictionary<Guid, Album>? albums, List<ReleaseCopies> songs)
    {
        // One copy per release; a release with two is a plain duplicate, not this mode's.
        var copies = cluster.GroupBy(t => t.AlbumId).Where(g => g.Count() == 1).Select(g => g.First()).ToList();
        if (copies.Count < 2) return;

        var keep = PickKeep(copies, releases);
        var others = copies
            .Where(t => t.Id != keep.Id)
            .Where(t => !(albums != null && albums.TryGetValue(t.AlbumId, out var album)
                          && album.EditionTracks.Any(e => e.Id == keep.Id)))
            .OrderBy(t => ReleaseOrder(t, releases).Year)
            .ThenBy(t => ReleaseOrder(t, releases).Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (others.Count == 0) return;
        // Explicit and untagged copies together: only a cluster the explicit rule let them into.
        var mixed = others.Any(t => t.IsExplicit != keep.IsExplicit) || others.Select(t => t.IsExplicit).Distinct().Count() > 1;
        songs.Add(new ReleaseCopies(keep, others, mixed));
    }

    /// <summary>The copy whose file stays: the best audio, then the earlier release, then the
    /// release with fewer own songs, then by release name, path and id (stable).</summary>
    public static Track PickKeep(IReadOnlyList<Track> copies, IReadOnlyDictionary<Guid, ReleaseFacts> releases)
        => DuplicateMatcher.ByQuality(copies)
            .ThenBy(t => ReleaseOrder(t, releases).Year)
            .ThenBy(t => ReleaseOrder(t, releases).OwnCount)
            .ThenBy(t => ReleaseOrder(t, releases).Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(t => t.Id)
            .First();

    private static (int Year, int OwnCount, string Name) ReleaseOrder(Track t, IReadOnlyDictionary<Guid, ReleaseFacts> releases)
        => releases.TryGetValue(t.AlbumId, out var r)
            ? (r.Year > 0 ? r.Year : int.MaxValue, r.OwnCount, r.Name)
            : (t.Year > 0 ? t.Year : int.MaxValue, int.MaxValue, t.Album ?? string.Empty);

    /// <summary>Each release's facts: from its built album when there is one, else from its songs here.</summary>
    private static Dictionary<Guid, ReleaseFacts> Facts(List<Track> local, IReadOnlyDictionary<Guid, Album>? albums)
    {
        var result = new Dictionary<Guid, ReleaseFacts>();
        foreach (var g in local.GroupBy(t => t.AlbumId))
        {
            var songs = g.ToList();
            var tagYear = songs.Select(t => t.Year).Where(y => y > 0).DefaultIfEmpty(0).Min();
            var live = songs.Any(t => t.ReleaseType == ReleaseType.Live && (t.ReleaseTypeFromTag || t.IsReleaseTypeOverridden));
            if (albums != null && albums.TryGetValue(g.Key, out var album))
            {
                result[g.Key] = new ReleaseFacts(g.Key, album.Name, album.Year > 0 ? album.Year : tagYear,
                    Math.Max(album.Tracks.Count, songs.Count), album.Tracks.Count > 0 ? album.ReleaseType == ReleaseType.Live : live);
            }
            else
            {
                result[g.Key] = new ReleaseFacts(g.Key, songs[0].Album ?? string.Empty, tagYear, songs.Count, live);
            }
        }
        return result;
    }

    /// <summary>The releases left with no file of their own when <paramref name="removing"/> go:
    /// they stay listed through their links (Discord 12-17, LinkedReleaseAlbums), and the
    /// confirmation says so.</summary>
    public static HashSet<Guid> EmptiedReleases(IEnumerable<Track> removing, IReadOnlyDictionary<Guid, ReleaseFacts> releases)
    {
        var result = new HashSet<Guid>();
        foreach (var g in removing.DistinctBy(t => t.Id).GroupBy(t => t.AlbumId))
            if (releases.TryGetValue(g.Key, out var r) && g.Count() >= r.OwnCount)
                result.Add(g.Key);
        return result;
    }
}
