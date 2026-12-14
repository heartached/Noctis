using Noctis.Models;

namespace Noctis.Services;

/// <summary>What the Link &amp; Save Space list needs to know about one release.</summary>
/// <param name="OwnCount">The release's own files (<see cref="Album.Tracks"/>): an album is built
/// from them, so one left with none is no longer listed.</param>
/// <param name="IsLive">Tagged a live release (RELEASETYPE, or set by hand): its songs may run
/// into each other, so a file from another release could break the flow.</param>
public sealed record ReleaseFacts(Guid Id, string Name, int Year, int OwnCount, bool IsLive);

/// <summary>One song on several releases: the copy whose file stays, and the copies whose
/// release will list it instead of keeping its own file.</summary>
public sealed record ReleaseCopies(Track Keep, IReadOnlyList<Track> Others);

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
///   * An explicit copy never pairs with one that is not marked explicit. The tag only says
///     "explicit" (ITUNESADVISORY=1); a clean version and an untagged one look the same, so an
///     untagged copy does not pair with an explicit one either.
///   * The copies are on different releases. A release holding the song twice is a plain
///     duplicate (the Duplicates mode's), and is left out here.
///   * The copy that stays: the best audio (<see cref="DuplicateMatcher.ByQuality"/>), then the
///     release with the earlier year, then the one with fewer own songs (the single or the
///     original keeps the file, the deluxe or compilation links), then a stable order.
///   * A release that already lists the kept copy is skipped (already linked).
/// </summary>
public static class ReleaseLinkMatcher
{
    public static ReleaseLinkScan Find(IEnumerable<Track> tracks, IReadOnlyDictionary<Guid, Album>? albums = null,
        int durationToleranceSeconds = DuplicateMatcher.DefaultDurationToleranceSeconds)
    {
        var local = tracks
            .Where(t => t is not null && t.SourceType == SourceType.Local && !string.IsNullOrWhiteSpace(t.FilePath)
                        && t.AlbumId != Guid.Empty)
            .ToList();
        var releases = Facts(local, albums);

        var songs = new List<ReleaseCopies>();
        var byKey = local
            .Where(t => t.Duration > TimeSpan.Zero)
            .GroupBy(t => (Artist: DuplicateMatcher.Normalize(t.PrimaryArtist), Title: DuplicateMatcher.Normalize(t.Title), t.IsExplicit))
            .Where(g => g.Key.Artist.Length > 0 && g.Key.Title.Length > 0)
            .OrderBy(g => g.Key.Artist, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Title, StringComparer.Ordinal)
            .ThenBy(g => g.Key.IsExplicit);

        foreach (var key in byKey)
        {
            // As DuplicateMatcher: the cluster's anchor is its shortest copy.
            var cluster = new List<Track>();
            var anchor = TimeSpan.Zero;
            foreach (var t in key.OrderBy(t => t.Duration).ThenBy(t => t.Id))
            {
                if (cluster.Count > 0 && Math.Abs((t.Duration - anchor).TotalSeconds) > durationToleranceSeconds)
                {
                    Flush(cluster, releases, albums, songs);
                    cluster = new List<Track>();
                }
                if (cluster.Count == 0) anchor = t.Duration;
                cluster.Add(t);
            }
            Flush(cluster, releases, albums, songs);
        }
        return new ReleaseLinkScan(songs, releases);
    }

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
        if (others.Count > 0) songs.Add(new ReleaseCopies(keep, others));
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
    /// an album is built from its own files, so it would no longer be listed.</summary>
    public static HashSet<Guid> EmptiedReleases(IEnumerable<Track> removing, IReadOnlyDictionary<Guid, ReleaseFacts> releases)
    {
        var result = new HashSet<Guid>();
        foreach (var g in removing.DistinctBy(t => t.Id).GroupBy(t => t.AlbumId))
            if (releases.TryGetValue(g.Key, out var r) && g.Count() >= r.OwnCount)
                result.Add(g.Key);
        return result;
    }
}
