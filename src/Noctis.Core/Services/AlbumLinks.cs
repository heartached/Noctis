using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services.MetadataSearch;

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
///   * Discord (Halil, 12-13): an album may also list single songs of any other release
///     (<see cref="AlbumSongLink"/>: a single's song on the album and on a compilation, one
///     file). Such a link may name the song's place on the album (the place of the copy it
///     stands in for): the song then sits there whatever its own tag says, and rows show
///     that number (<see cref="Album.PlaceOf"/>). An own copy of the song still wins, so a
///     file put back from the Recycle Bin is listed instead of the linked one.
///   * Discord (Halil, 12-17): a release whose last own file Link &amp; Save Space took stays,
///     listing the kept songs through its song links (<see cref="LinkedReleaseAlbums"/>, its
///     rules there). Its <see cref="Album.Tracks"/> is empty; this attaches its list as any other.
/// </summary>
public static class AlbumLinks
{
    /// <summary>Fills <see cref="Album.EditionTracks"/>, <see cref="Album.LinkedTracks"/>,
    /// <see cref="Album.LinkedAlbumIds"/>, the edition's count and length for every album a link
    /// names. Links to an album not in <paramref name="index"/> (hidden, not scanned yet) wait.</summary>
    /// <param name="songLinks">Single songs an album lists from another release; they need
    /// <paramref name="tracks"/> (every song by id) to be found.</param>
    public static void Attach(IReadOnlyDictionary<Guid, Album> index, IReadOnlyList<AlbumLink>? links,
        IReadOnlyList<AlbumSongLink>? songLinks = null, IReadOnlyDictionary<Guid, Track>? tracks = null)
    {
        var byAlbum = (links ?? Array.Empty<AlbumLink>()).Where(l => l.AlbumId != l.SourceAlbumId).ToLookup(l => l.AlbumId);
        var songsByAlbum = (tracks == null || songLinks == null ? Array.Empty<AlbumSongLink>() : songLinks).ToLookup(l => l.AlbumId);
        if (byAlbum.Count == 0 && songsByAlbum.Count == 0) return;

        foreach (var albumId in byAlbum.Select(g => g.Key).Concat(songsByAlbum.Select(g => g.Key)).Distinct().ToList())
        {
            if (!index.TryGetValue(albumId, out var album)) continue;
            var group = byAlbum[albumId];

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

            var songIds = new HashSet<Guid>();
            var places = new Dictionary<Guid, (int Disc, int Number)>();
            foreach (var link in songsByAlbum[albumId])
            {
                if (!tracks!.TryGetValue(link.TrackId, out var t) || t.AlbumId == album.Id) continue;
                if (seen.Add(t.Id))
                {
                    if (IsListed(listed, t)) { seen.Remove(t.Id); continue; }
                    linked.Add(t);
                    songIds.Add(t.Id);
                    var title = SearchText.Normalize(t.Title);
                    if (!listed.TryGetValue(title, out var same)) listed[title] = same = new List<Track>();
                    same.Add(t);
                }
                else if (album.Tracks.Any(own => own.Id == t.Id)) continue;
                if (link.TrackNumber > 0)
                    places[t.Id] = (link.DiscNumber > 0 ? link.DiscNumber : Disc(t), link.TrackNumber);
            }
            if (sources.Count == 0 && songIds.Count == 0) continue;

            var edition = InEditionOrder(album.Tracks, linked, places, out var renumbered);

            album.SongLinkedIds = songIds;
            album.EditionPlaces = places;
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

    /// <summary>An edition's list as <see cref="Attach"/> builds it: <see cref="InAlbumOrder(IEnumerable{Track}, IEnumerable{Track}, out bool)"/>,
    /// then each linked song whose link names its place (<paramref name="places"/>, the album's
    /// <see cref="Album.EditionPlaces"/>) put there. The phone server lists an album the same way.</summary>
    public static List<Track> InEditionOrder(IEnumerable<Track> own, IEnumerable<Track> linked,
        IReadOnlyDictionary<Guid, (int Disc, int Number)> places, out bool renumbered)
    {
        var ownList = own as IReadOnlyCollection<Track> ?? own.ToList();
        var linkedList = linked as IReadOnlyCollection<Track> ?? linked.ToList();
        var edition = InAlbumOrder(ownList, linkedList.Where(t => !places.ContainsKey(t.Id)), out renumbered);
        return places.Count == 0 ? edition
            : WithPlaced(edition, ownList, linkedList.Where(t => places.ContainsKey(t.Id)).ToList(), places, renumbered);
    }

    /// <summary><paramref name="edition"/> with the songs whose link names their place put there.
    /// By disc and number when the list is in tag order (the own file first on a tie, then the
    /// placed song); in a renumbered edition, whose rows count their place, as the n-th of its disc.</summary>
    private static List<Track> WithPlaced(List<Track> edition, IEnumerable<Track> own, List<Track> placed,
        IReadOnlyDictionary<Guid, (int Disc, int Number)> places, bool renumbered)
    {
        (int Disc, int Number) At(Track t) => places.TryGetValue(t.Id, out var p) ? p : (Disc(t), t.TrackNumber);

        if (!renumbered)
        {
            var owned = new HashSet<Track>(own, ReferenceEqualityComparer.Instance);
            return edition.Concat(placed)
                .OrderBy(t => At(t).Disc)
                .ThenBy(t => At(t).Number <= 0 ? int.MaxValue : At(t).Number)
                .ThenBy(t => owned.Contains(t) ? 0 : places.ContainsKey(t.Id) ? 1 : 2)
                .ToList();
        }

        var list = edition.ToList();
        foreach (var t in placed.OrderBy(t => At(t).Disc).ThenBy(t => At(t).Number))
        {
            var (disc, number) = At(t);
            var at = list.Count;
            var onDisc = 0;
            for (var i = 0; i < list.Count; i++)
            {
                var d = At(list[i]).Disc;
                if (d > disc || (d == disc && ++onDisc == number)) { at = i; break; }
            }
            list.Insert(at, t);
        }
        return list;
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

        Guid Follow(Guid id) => FollowAlbum(id, oldIndex, trackIndex, newIndex);
    }

    private static Guid FollowAlbum(Guid id, IReadOnlyDictionary<Guid, Album> oldIndex,
        IReadOnlyDictionary<Guid, Track> trackIndex, IReadOnlyDictionary<Guid, Album> newIndex)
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

    /// <summary><see cref="Remap"/> for song links: a link whose album key is gone from the new
    /// build follows that album's own songs to their new key. Returns null when none changes.</summary>
    public static List<AlbumSongLink>? RemapSongs(IReadOnlyList<AlbumSongLink> links, IReadOnlyDictionary<Guid, Album> oldIndex,
        IReadOnlyDictionary<Guid, Track> trackIndex, IReadOnlyDictionary<Guid, Album> newIndex)
    {
        if (links.Count == 0 || oldIndex.Count == 0) return null;

        var changed = false;
        var result = new List<AlbumSongLink>(links.Count);
        foreach (var link in links)
        {
            var albumId = FollowAlbum(link.AlbumId, oldIndex, trackIndex, newIndex);
            if (albumId == link.AlbumId) { result.Add(link); continue; }
            changed = true;
            if (result.Any(l => l.AlbumId == albumId && l.TrackId == link.TrackId)) continue;
            result.Add(new AlbumSongLink
            {
                AlbumId = albumId, TrackId = link.TrackId, DiscNumber = link.DiscNumber,
                TrackNumber = link.TrackNumber, ExtensionData = link.ExtensionData,
            });
        }
        return changed ? result : null;
    }

    /// <summary>The song links with <paramref name="add"/> in: one link per album and song, the
    /// newer one replacing the older (its place may differ). Links naming no album or song are left out.</summary>
    public static List<AlbumSongLink> WithSongs(IReadOnlyList<AlbumSongLink> links, IEnumerable<AlbumSongLink> add)
    {
        var result = links.ToList();
        foreach (var l in add)
        {
            if (l.AlbumId == Guid.Empty || l.TrackId == Guid.Empty) continue;
            result.RemoveAll(o => o.AlbumId == l.AlbumId && o.TrackId == l.TrackId);
            result.Add(new AlbumSongLink
            {
                AlbumId = l.AlbumId, TrackId = l.TrackId, DiscNumber = Math.Max(0, l.DiscNumber),
                TrackNumber = Math.Max(0, l.TrackNumber), ExtensionData = l.ExtensionData,
            });
        }
        return result;
    }

    /// <summary>The song links without <paramref name="albumId"/>'s link to <paramref name="trackId"/>.</summary>
    public static List<AlbumSongLink> WithoutSong(IReadOnlyList<AlbumSongLink> links, Guid albumId, Guid trackId)
        => links.Where(l => !(l.AlbumId == albumId && l.TrackId == trackId)).ToList();

    /// <summary>Two lists hold the same song links (order aside).</summary>
    public static bool SameSongLinks(IReadOnlyList<AlbumSongLink> a, IReadOnlyList<AlbumSongLink> b)
        => a.Count == b.Count && a.All(x => b.Any(y => y.AlbumId == x.AlbumId && y.TrackId == x.TrackId
            && y.DiscNumber == x.DiscNumber && y.TrackNumber == x.TrackNumber));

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

    /// <summary>How many releases <see cref="Candidates(Album, IEnumerable{Album}, IEnumerable{Album})"/>
    /// adds beyond the album artist's own (the submenu stays a short list, not the library).</summary>
    public const int MaxSharedArtistCandidates = 40;

    /// <summary>
    /// Discord (Halil, 12-13): Link Tracks From across release types. The album artist's other
    /// albums (<paramref name="artistAlbums"/>, as before), and any other release in
    /// <paramref name="allAlbums"/> that credits one of this album's artists: its album artist
    /// or at least one of its songs' artists names one of them (credits split as
    /// <see cref="MatchText.SplitArtists"/> splits them: "A feat. B &amp; C" = A, B, C). This
    /// album's artists are its album artist's names; for a compilation (album artist "Various
    /// Artists", none, or "Unknown Artist") the artists of its own songs. "Various Artists" and
    /// "Unknown Artist" never match by themselves. The added releases are those with the most
    /// songs by these artists, at most <see cref="MaxSharedArtistCandidates"/>; the whole list is
    /// by name. Not offered: this album, those it links already, empty ones.
    /// </summary>
    public static List<Album> Candidates(Album album, IEnumerable<Album> artistAlbums, IEnumerable<Album> allAlbums)
    {
        bool Open(Album a) => a.Id != album.Id && !album.LinkedAlbumIds.Contains(a.Id) && a.Tracks.Count > 0;

        var result = artistAlbums.Where(Open).ToList();
        var taken = new HashSet<Guid>(result.Select(a => a.Id));

        var keys = ArtistKeysOf(album);
        if (keys.Count > 0)
        {
            // Credits repeat across a library: each distinct one is split once.
            var credits = new Dictionary<string, bool>(StringComparer.Ordinal);
            bool Credits(string? credit)
            {
                if (string.IsNullOrWhiteSpace(credit)) return false;
                if (!credits.TryGetValue(credit, out var hit))
                    credits[credit] = hit = MatchText.SplitArtists(credit).Any(keys.Contains);
                return hit;
            }

            var shared = new List<(Album Album, int Songs)>();
            foreach (var a in allAlbums)
            {
                if (!Open(a) || taken.Contains(a.Id)) continue;
                var songs = a.Tracks.Count(t => Credits(t.Artist));
                if (songs == 0 && !Credits(a.Artist)) continue;
                shared.Add((a, songs));
                taken.Add(a.Id);
            }
            result.AddRange(shared
                .OrderByDescending(s => s.Songs)
                .ThenBy(s => s.Album.Name, StringComparer.OrdinalIgnoreCase)
                .Take(MaxSharedArtistCandidates)
                .Select(s => s.Album));
        }

        return result.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // The folded names Candidates matches on: the album artist's, or for a compilation the
    // artists of its own songs. "Various Artists" / "Unknown Artist" are no one's name.
    private static HashSet<string> ArtistKeysOf(Album album)
    {
        var nobody = new[] { MatchText.Fold("Various Artists"), MatchText.Fold("Unknown Artist") };
        var keys = new HashSet<string>(MatchText.SplitArtists(album.Artist), StringComparer.Ordinal);
        keys.ExceptWith(nobody);
        if (keys.Count == 0)
        {
            foreach (var t in album.Tracks) keys.UnionWith(MatchText.SplitArtists(t.Artist));
            keys.ExceptWith(nobody);
        }
        return keys;
    }

    private static string SongKey(Track t)
        => $"{(t.DiscNumber <= 0 ? 1 : t.DiscNumber)}\0{t.TrackNumber}\0{SearchText.Normalize(t.Title)}";
}
