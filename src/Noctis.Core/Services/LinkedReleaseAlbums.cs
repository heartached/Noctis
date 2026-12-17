using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Discord (Halil, 12-17): Link &amp; Save Space may take a release's last own file (a lower
/// quality single linked to the album's FLAC). Albums are built from their own files, so the
/// release used to vanish from the artist page. Now it stays, as a <see cref="LinkedRelease"/>
/// listing the kept songs through its <see cref="AlbumSongLink"/>s.
///
/// The rules, decided here so every album build agrees (and see <see cref="AlbumLinks"/>):
///   * Its facts (name, album artist, year, type, genre, date, label, explicit) are kept when
///     its last own file goes, as they were; its cover is copied beside them before the file goes.
///   * It is built only while no own file of it is shown: an own copy put back (Recycle Bin)
///     makes the album an ordinary one again, built from its files, never twice.
///   * It is built only while it lists at least one song: the kept file removed, hidden or on a
///     drive that is away leaves nothing to list, and it shows again when the song does.
///   * It keeps the songs as the very same Track instances: one row in Songs, one play count,
///     one favourite. <see cref="Album.Tracks"/> stays empty, so nothing that edits, moves,
///     converts or deletes "the album's files" ever reaches another release's file.
///   * Removing it from the library forgets it (and its links): no file is touched.
/// </summary>
public static class LinkedReleaseAlbums
{
    /// <summary>The kept facts of <paramref name="album"/>, as its own files give them now.</summary>
    public static LinkedRelease Snapshot(Album album, DateTime nowUtc) => new()
    {
        AlbumId = album.Id,
        Name = album.Name ?? string.Empty,
        Artist = album.Artist ?? string.Empty,
        Year = album.Year,
        Genre = album.Genre ?? string.Empty,
        ReleaseType = album.ReleaseType,
        IsCompilation = album.IsCompilation,
        IsExplicit = album.IsExplicit,
        ReleaseDate = album.Tracks.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.ReleaseDate))?.ReleaseDate ?? string.Empty,
        Copyright = album.Copyright,
        Label = album.RecordLabel,
        KeptUtc = nowUtc,
        ExtensionData = album.LinkedRelease?.ExtensionData,
    };

    /// <summary>
    /// The albums to add to a build: one per kept release that has no album of its own files in
    /// <paramref name="built"/> and that has a link (song or whole album) naming it. Each comes
    /// with no own songs; <see cref="AlbumLinks.Attach"/> then fills its list, and
    /// <see cref="ListsNothing"/> says which to leave out after that.
    /// </summary>
    /// <param name="coverPath">The cover file of an album id when there is one, else null.</param>
    public static List<Album> StandIns(IReadOnlyList<LinkedRelease>? releases, IReadOnlyDictionary<Guid, Album> built,
        IReadOnlyList<AlbumSongLink>? songLinks, IReadOnlyList<AlbumLink>? links, Func<Guid, string?> coverPath)
    {
        var result = new List<Album>();
        if (releases == null || releases.Count == 0) return result;
        var named = new HashSet<Guid>((songLinks ?? Array.Empty<AlbumSongLink>()).Select(l => l.AlbumId));
        named.UnionWith((links ?? Array.Empty<AlbumLink>()).Select(l => l.AlbumId));
        var seen = new HashSet<Guid>();
        foreach (var r in releases)
        {
            if (r == null || r.AlbumId == Guid.Empty || !seen.Add(r.AlbumId) || built.ContainsKey(r.AlbumId)
                || !named.Contains(r.AlbumId)) continue;
            result.Add(new Album
            {
                Id = r.AlbumId,
                Name = string.IsNullOrWhiteSpace(r.Name) ? "Unknown Album" : r.Name,
                Artist = string.IsNullOrWhiteSpace(r.Artist) ? "Unknown Artist" : r.Artist,
                Year = r.Year,
                Genre = r.Genre ?? string.Empty,
                ArtworkPath = coverPath(r.AlbumId),
                Tracks = new List<Track>(),
                LinkedRelease = r,
            });
        }
        return result;
    }

    /// <summary>A stand-in that, after <see cref="AlbumLinks.Attach"/>, lists no song.</summary>
    public static bool ListsNothing(Album album) => album.IsLinkedOnly && album.EditionTracks.Count == 0;

    /// <summary>The kept releases without the ones no link names any more (unlinked, their
    /// songs removed on purpose): they can never list a song again. Null when none goes.</summary>
    public static List<LinkedRelease>? WithoutUnlinked(IReadOnlyList<LinkedRelease> releases,
        IReadOnlyList<AlbumSongLink> songLinks, IReadOnlyList<AlbumLink> links)
    {
        if (releases.Count == 0) return null;
        var named = new HashSet<Guid>(songLinks.Select(l => l.AlbumId));
        named.UnionWith(links.Select(l => l.AlbumId));
        var next = releases.Where(r => named.Contains(r.AlbumId)).ToList();
        return next.Count == releases.Count ? null : next;
    }

    /// <summary>The kept releases with <paramref name="add"/> in: one per album, the newer one
    /// replacing the older.</summary>
    public static List<LinkedRelease> With(IReadOnlyList<LinkedRelease> releases, IEnumerable<LinkedRelease> add)
    {
        var result = releases.ToList();
        foreach (var r in add)
        {
            if (r == null || r.AlbumId == Guid.Empty) continue;
            result.RemoveAll(o => o.AlbumId == r.AlbumId);
            result.Add(r);
        }
        return result;
    }
}
