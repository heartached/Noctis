using Noctis.Helpers;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Discord (Halil, 11-11): a deluxe or expanded edition that holds the original album's songs
/// plus a few bonus tracks. With the original's files kept once, "Link Tracks From" makes the
/// edition list them too (<see cref="AlbumLink"/>), as the very same Track instances: one row
/// per file in Songs, one favourite, one play count.
///
/// The rules, all decided here so every album build agrees:
///   * <see cref="Album.Tracks"/> stays the album's own files. Only <see cref="Album.EditionTracks"/>,
///     <see cref="Album.TrackCount"/> and <see cref="Album.TotalDuration"/> count the linked songs.
///   * A link takes the source album's own songs, never what that album links in itself: no
///     chains, no cycles.
///   * A linked song keeps its own disc and track number (an edition lists the original's songs
///     at their places, bonus tracks after them); on a tie the edition's own file comes first.
///   * Discord (Halil, 12-13): when the edition's own numbers and the linked ones name the same
///     places (FLXTRA: bonus tracks 01-06, then the original from 07), the numbers no longer
///     say where a linked song goes. The edition's own songs keep their places when their tags
///     count more tracks than the edition has files ("3 of 23": the linked songs fill the free
///     places in their order); else they are a bonus set and follow the linked songs. Such an
///     edition is <see cref="Album.EditionRenumbered"/>: rows show their place, not the tag.
///   * The edition's own copy of a song wins over the linked one, so a song kept in both
///     folders is not listed twice: same title, disc and track, or (12-13) same title and
///     length within <see cref="SameSongSeconds"/> whatever its number (a deluxe renumbers).
///     Two sources' copies of one song (the album and its single) are listed once too.
/// </summary>
public static class AlbumLinks
{
    /// <summary>Fills <see cref="Album.EditionTracks"/>, <see cref="Album.LinkedTracks"/>,
    /// <see cref="Album.LinkedAlbumIds"/>, the edition's count and length for every album a link
    /// names. Links to an album not in <paramref name="index"/> (hidden, not scanned yet) wait.</summary>
    public static void Attach(IReadOnlyDictionary<Guid, Album> index, IReadOnlyList<AlbumLink>? links)
    {
        if (links == null || links.Count == 0) return;

        foreach (var group in links.Where(l => l.AlbumId != l.SourceAlbumId).GroupBy(l => l.AlbumId))
        {
            if (!index.TryGetValue(group.Key, out var album)) continue;

            var seen = new HashSet<Guid>(album.Tracks.Select(t => t.Id));
            var ownKeys = new HashSet<string>(album.Tracks.Select(SongKey), StringComparer.Ordinal);
            var listed = album.Tracks.ToLookup(t => SearchText.Normalize(t.Title), StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var linked = new List<Track>();
            var sources = new List<Guid>();
            foreach (var link in group)
            {
                if (!index.TryGetValue(link.SourceAlbumId, out var source) || sources.Contains(source.Id)) continue;
                sources.Add(source.Id);
                foreach (var t in source.Tracks)
                {
                    if (ownKeys.Contains(SongKey(t)) || IsListed(listed, t) || !seen.Add(t.Id)) continue;
                    linked.Add(t);
                    var title = SearchText.Normalize(t.Title);
                    if (!listed.TryGetValue(title, out var same)) listed[title] = same = new List<Track>();
                    same.Add(t);
                }
            }
            if (sources.Count == 0) continue;

            var edition = InAlbumOrder(album.Tracks, linked, out var renumbered);

            album.LinkedTracks = linked;
            album.LinkedAlbumIds = sources;
            album.EditionRenumbered = renumbered;
            album.EditionTracks = edition;
            album.TrackCount = edition.Count;
            album.TotalDuration = TimeSpan.FromTicks(edition.Sum(t => t.Duration.Ticks));
        }
    }

    /// <summary>An edition's list: its own songs and the linked ones by disc and track number, the
    /// own file first on a tie (the rules above). The phone server lists a linked album the same way.</summary>
    public static List<Track> InAlbumOrder(IEnumerable<Track> own, IEnumerable<Track> linked)
        => InAlbumOrder(own, linked, out _);

    /// <summary>How far apart two copies of one song may be in length (Find Duplicates' tolerance).</summary>
    public const int SameSongSeconds = 2;

    /// <inheritdoc cref="InAlbumOrder(IEnumerable{Track}, IEnumerable{Track})"/>
    /// <param name="renumbered">The own and the linked numbers named the same places, so the
    /// list is in edition order and a row's place is not its tag's number (the rules above).</param>
    public static List<Track> InAlbumOrder(IEnumerable<Track> own, IEnumerable<Track> linked, out bool renumbered)
    {
        var ownList = own.ToList();
        var linkedList = linked.ToList();
        var owned = new HashSet<Track>(ownList, ReferenceEqualityComparer.Instance);
        List<Track> Sorted(IEnumerable<Track> tracks) => tracks
            .OrderBy(Disc)
            .ThenBy(t => t.TrackNumber <= 0 ? int.MaxValue : t.TrackNumber)
            .ThenBy(t => owned.Contains(t) ? 0 : 1)
            .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var ownPlaces = new HashSet<(int, int)>(ownList.Where(t => t.TrackNumber > 0).Select(t => (Disc(t), t.TrackNumber)));
        renumbered = linkedList.Any(t => t.TrackNumber > 0 && ownPlaces.Contains((Disc(t), t.TrackNumber)));
        if (!renumbered) return Sorted(ownList.Concat(linkedList));

        var ownSorted = Sorted(ownList);
        var linkedSorted = Sorted(linkedList);
        // The own songs' tags count a longer list than the files here: they are numbered within
        // the whole edition, on one disc. They keep their places; the linked songs take the rest.
        var claimed = ownList.Count == 0 ? 0 : ownList.Max(t => t.TrackCount);
        var oneDisc = ownList.Concat(linkedList).All(t => Disc(t) == 1);
        if (!oneDisc || claimed <= ownList.Count)
            return linkedSorted.Concat(ownSorted).ToList();

        var slots = new Track?[Math.Max(claimed, ownList.Count + linkedList.Count)];
        var unplaced = new List<Track>();
        foreach (var t in ownSorted)
        {
            if (t.TrackNumber > 0 && t.TrackNumber <= slots.Length && slots[t.TrackNumber - 1] == null) slots[t.TrackNumber - 1] = t;
            else unplaced.Add(t);
        }
        var next = 0;
        foreach (var t in linkedSorted.Concat(unplaced))
        {
            while (next < slots.Length && slots[next] != null) next++;
            if (next < slots.Length) slots[next] = t;
        }
        return slots.OfType<Track>().ToList();
    }

    private static int Disc(Track t) => t.DiscNumber <= 0 ? 1 : t.DiscNumber;

    /// <summary>A song of this title and length (within <see cref="SameSongSeconds"/>) is in the
    /// list already. A length unknown on either side proves nothing: no match.</summary>
    private static bool IsListed(Dictionary<string, List<Track>> listed, Track t)
    {
        if (t.Duration <= TimeSpan.Zero || !listed.TryGetValue(SearchText.Normalize(t.Title), out var same)) return false;
        foreach (var other in same)
            if (other.Duration > TimeSpan.Zero && Math.Abs((other.Duration - t.Duration).TotalSeconds) <= SameSongSeconds)
                return true;
        return false;
    }

    /// <summary>
    /// Links whose album key is gone from the new build follow that album's songs: an album
    /// renamed in Get Info, or re-keyed by the album grouping (GitHub #178), gets a new key, and
    /// the link moves with it when all of its songs now share one album. Returns null when no
    /// link changes. A key whose songs are simply missing (hidden folder, partial scan, unplugged
    /// drive) keeps its link as it is.
    /// </summary>
    public static List<AlbumLink>? Remap(IReadOnlyList<AlbumLink> links, IReadOnlyDictionary<Guid, Album> oldIndex,
        IReadOnlyDictionary<Guid, Track> trackIndex, IReadOnlyDictionary<Guid, Album> newIndex)
    {
        if (links.Count == 0 || oldIndex.Count == 0) return null;

        var changed = false;
        var result = new List<AlbumLink>(links.Count);
        foreach (var link in links)
        {
            var albumId = Follow(link.AlbumId);
            var sourceId = Follow(link.SourceAlbumId);
            if (albumId != link.AlbumId || sourceId != link.SourceAlbumId) changed = true;
            if (albumId == sourceId || result.Any(l => l.AlbumId == albumId && l.SourceAlbumId == sourceId))
            {
                changed = true;
                continue;
            }
            result.Add(new AlbumLink { AlbumId = albumId, SourceAlbumId = sourceId, ExtensionData = link.ExtensionData });
        }
        return changed ? result : null;

        Guid Follow(Guid id)
        {
            if (newIndex.ContainsKey(id) || !oldIndex.TryGetValue(id, out var old)) return id;
            Guid? target = null;
            foreach (var t in old.Tracks)
            {
                if (!trackIndex.TryGetValue(t.Id, out var now)) continue;
                if (target is { } other && other != now.AlbumId) return id;
                target = now.AlbumId;
            }
            return target is { } to && newIndex.ContainsKey(to) ? to : id;
        }
    }

    /// <summary>The links with <paramref name="albumId"/> listing <paramref name="sourceAlbumId"/>'s
    /// songs added; unchanged when that link is there already or names one album twice.</summary>
    public static List<AlbumLink> With(IReadOnlyList<AlbumLink> links, Guid albumId, Guid sourceAlbumId)
    {
        var result = links.ToList();
        if (albumId == Guid.Empty || sourceAlbumId == Guid.Empty || albumId == sourceAlbumId) return result;
        if (!result.Any(l => l.AlbumId == albumId && l.SourceAlbumId == sourceAlbumId))
            result.Add(new AlbumLink { AlbumId = albumId, SourceAlbumId = sourceAlbumId });
        return result;
    }

    /// <summary>The links without the one from <paramref name="albumId"/> to <paramref name="sourceAlbumId"/>.</summary>
    public static List<AlbumLink> Without(IReadOnlyList<AlbumLink> links, Guid albumId, Guid sourceAlbumId)
        => links.Where(l => !(l.AlbumId == albumId && l.SourceAlbumId == sourceAlbumId)).ToList();

    /// <summary>Albums that could lend their songs to <paramref name="album"/>: the same album
    /// artist's other albums that it does not link yet, by name.</summary>
    public static List<Album> Candidates(Album album, IEnumerable<Album> artistAlbums)
        => artistAlbums
            .Where(a => a.Id != album.Id && !album.LinkedAlbumIds.Contains(a.Id) && a.Tracks.Count > 0)
            .OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static string SongKey(Track t)
        => $"{(t.DiscNumber <= 0 ? 1 : t.DiscNumber)}\0{t.TrackNumber}\0{SearchText.Normalize(t.Title)}";
}
