using Noctis.Helpers;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Duplicate detection + deletion over the local library. Grouping is delegated to the
/// pure <see cref="DuplicateMatcher"/>; this service owns the side effects (file deletion
/// and library removal).
/// </summary>
public sealed class DuplicateFinderService : IDuplicateFinderService
{
    private readonly ILibraryService _library;
    private readonly LibraryRemovalHelper.TrashAttempt _tryTrashFile;

    public DuplicateFinderService(ILibraryService library) : this(library, RecycleBin.TryMoveToTrash) { }

    /// <summary>Tests: a trash that does not reach the Recycle Bin.</summary>
    internal DuplicateFinderService(ILibraryService library, LibraryRemovalHelper.TrashAttempt tryTrashFile)
    {
        _library = library;
        _tryTrashFile = tryTrashFile;
    }

    public Task<IReadOnlyList<DuplicateGroup>> FindAsync(
        int durationToleranceSeconds = DuplicateMatcher.DefaultDurationToleranceSeconds,
        CancellationToken ct = default)
    {
        var snapshot = _library.Tracks.Where(t => t.SourceType == SourceType.Local).ToList();
        return Task.Run(() => DuplicateMatcher.FindDuplicates(snapshot, durationToleranceSeconds), ct);
    }

    public Task<ReleaseLinkScan> FindReleaseCopiesAsync(CancellationToken ct = default)
    {
        var snapshot = _library.Tracks.Where(t => t.SourceType == SourceType.Local).ToList();
        var albums = new Dictionary<Guid, Album>();
        foreach (var a in _library.Albums) albums.TryAdd(a.Id, a);
        return Task.Run(() => ReleaseLinkMatcher.Find(snapshot, albums), ct);
    }

    public async Task<int> DeleteAsync(IReadOnlyList<Guid> trackIds, CancellationToken ct = default)
        => (await DeleteAndLinkAsync(trackIds, new Dictionary<Guid, Guid>(), moveLyrics: false, ct)).Trashed;

    public async Task<DeleteLinkResult> DeleteAndLinkAsync(IReadOnlyList<Guid> trackIds,
        IReadOnlyDictionary<Guid, Guid> keptCopyOf, bool moveLyrics, CancellationToken ct = default)
    {
        if (trackIds is null || trackIds.Count == 0) return new DeleteLinkResult(0, 0, 0);

        var idSet = new HashSet<Guid>(trackIds);
        var byId = new Dictionary<Guid, Track>();
        foreach (var t in _library.Tracks) byId.TryAdd(t.Id, t);
        var targets = _library.Tracks
            .Where(t => idSet.Contains(t.Id) && !string.IsNullOrWhiteSpace(t.FilePath))
            .ToList();

        // Before anything leaves: where each copy stands on every release that lists it, and
        // the copy that stays in its stead. After the removal its album may be gone from the
        // index, and its place with it.
        var links = PlannedLinks(targets, keptCopyOf, byId, _library.Albums, _library.AlbumSongLinks);
        var lyricsTo = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (moveLyrics)
            foreach (var t in targets)
                if (keptCopyOf.TryGetValue(t.Id, out var keptId) && byId.TryGetValue(keptId, out var kept)
                    && !idSet.Contains(keptId) && !string.IsNullOrWhiteSpace(kept.FilePath))
                    lyricsTo.TryAdd(t.FilePath, kept.FilePath);

        // Only drop tracks from the library when their file was actually trashed
        // (or is already gone from disk). Removing on a failed trash left the file
        // in place but permanently excluded from future scans — a silent vanish.
        var trashed = 0;
        var freed = 0L;
        var removeIds = new List<Guid>(targets.Count);
        var trashedPaths = new List<string>(targets.Count);
        await Task.Run(() =>
        {
            // One "delete permanently?" No per drive, not one prompt per duplicate.
            var (trashFile, _) = LibraryRemovalHelper.SkipDeclinedTrash(_tryTrashFile, _tryTrashFile);
            foreach (var t in targets)
            {
                ct.ThrowIfCancellationRequested();
                if (trashFile(t.FilePath))
                {
                    trashed++;
                    freed += Math.Max(0, t.FileSize);
                    removeIds.Add(t.Id);
                    trashedPaths.Add(t.FilePath);
                }
                else if (!File.Exists(t.FilePath))
                {
                    removeIds.Add(t.Id); // stale entry — nothing on disk to keep
                }
            }

            // A removed copy's lyrics go to the copy that stays when it has none of its own.
            foreach (var path in trashedPaths)
                if (lyricsTo.TryGetValue(path, out var keptPath))
                    MoveLyricsWhenNone(path, keptPath);

            // Take each deleted copy's lyric sidecars with it. LibraryRemovalHelper has
            // handled this for the normal removal path all along; the duplicate finder
            // never called it, so every deleted duplicate left its .lrc/.ttml/.txt behind.
            if (trashedPaths.Count > 0)
                LibraryRemovalHelper.TrashSidecarFiles(trashedPaths, trashFile);
        }, ct);

        if (trashedPaths.Count > 0)
        {
            try { RemoveEmptiedFolders(trashedPaths, await LibraryRemovalHelper.GetProtectedRootsAsync()); }
            catch (Exception ex) { DebugLog.Write("Duplicates", $"empty folder cleanup skipped: {ex.Message}"); }
        }

        if (removeIds.Count > 0)
            await _library.RemoveTracksAsync(removeIds);

        // Every release that listed a copy that really left lists the kept copy at that place,
        // in one save and one rebuild. A copy the trash refused stays, and so does its listing.
        var left = new HashSet<Guid>(removeIds);
        var songLinks = links.Where(l => left.Contains(l.RemovedId)).Select(l => l.Link).ToList();
        if (songLinks.Count > 0)
            await _library.LinkAlbumSongsAsync(songLinks);

        await CarryFavoritesAsync(targets.Where(t => left.Contains(t.Id)), keptCopyOf, byId, left);

        var linked = links.Where(l => left.Contains(l.RemovedId)).Select(l => l.RemovedId).Distinct().Count();
        return new DeleteLinkResult(trashed, linked, freed);
    }

    /// <summary>
    /// The song links that keep each removed copy listed: its own release, and every other
    /// release that lists it (Link Tracks From, an earlier song link), each at the place the
    /// copy has there, pointing at the copy kept in its stead. None where the kept copy is on
    /// that release itself, or is going too.
    /// <para>Every stored song link naming a removed copy is carried over too, also one that
    /// lists nothing right now (its album hidden, or holding its own copy): removing a song
    /// drops the links that name it, and the release would lose the song when it shows again.
    /// Same album and place; a link that named no place gets the removed copy's own.</para>
    /// </summary>
    internal static List<(Guid RemovedId, AlbumSongLink Link)> PlannedLinks(IReadOnlyList<Track> removing,
        IReadOnlyDictionary<Guid, Guid> keptCopyOf, IReadOnlyDictionary<Guid, Track> tracks, IReadOnlyList<Album> albums,
        IReadOnlyList<AlbumSongLink>? songLinks = null)
    {
        var result = new List<(Guid, AlbumSongLink)>();
        if (keptCopyOf.Count == 0) return result;
        var going = new HashSet<Guid>(removing.Select(t => t.Id));
        var albumById = new Dictionary<Guid, Album>();
        var listedOn = new Dictionary<Guid, List<Album>>();
        foreach (var a in albums)
        {
            albumById.TryAdd(a.Id, a);
            foreach (var t in a.LinkedTracks)
            {
                if (!going.Contains(t.Id)) continue;
                if (!listedOn.TryGetValue(t.Id, out var list)) listedOn[t.Id] = list = new List<Album>();
                list.Add(a);
            }
        }

        foreach (var removed in removing)
        {
            if (!keptCopyOf.TryGetValue(removed.Id, out var keptId) || going.Contains(keptId)
                || !tracks.TryGetValue(keptId, out var kept)) continue;

            var own = albumById.GetValueOrDefault(removed.AlbumId);
            var places = new List<(Guid AlbumId, (int Disc, int Number) Place)>
            {
                (removed.AlbumId, own != null ? PlaceOn(own, removed) : (removed.DiscNumber <= 0 ? 1 : removed.DiscNumber, removed.TrackNumber)),
            };
            foreach (var other in listedOn.GetValueOrDefault(removed.Id) ?? new List<Album>())
                places.Add((other.Id, PlaceOn(other, removed)));
            foreach (var link in songLinks ?? Array.Empty<AlbumSongLink>())
            {
                if (link.TrackId != removed.Id || places.Any(p => p.AlbumId == link.AlbumId)) continue;
                places.Add((link.AlbumId, link.TrackNumber > 0
                    ? (link.DiscNumber > 0 ? link.DiscNumber : (removed.DiscNumber <= 0 ? 1 : removed.DiscNumber), link.TrackNumber)
                    : (removed.DiscNumber <= 0 ? 1 : removed.DiscNumber, removed.TrackNumber)));
            }

            var linkedTo = new HashSet<Guid>();
            foreach (var (albumId, (disc, number)) in places)
            {
                if (albumId == Guid.Empty || albumId == kept.AlbumId || !linkedTo.Add(albumId)) continue;
                result.Add((removed.Id, new AlbumSongLink
                {
                    AlbumId = albumId, TrackId = kept.Id, DiscNumber = disc, TrackNumber = Math.Max(0, number),
                }));
            }
        }
        return result;
    }

    /// <summary>Where <paramref name="track"/> stands on <paramref name="album"/>: its link's place
    /// or own tag, or in a renumbered edition (whose places count rows) its row on its disc.</summary>
    private static (int Disc, int Number) PlaceOn(Album album, Track track)
    {
        var place = album.PlaceOf(track);
        if (!album.EditionRenumbered) return place;
        var row = 0;
        foreach (var t in album.EditionTracks)
        {
            if (album.PlaceOf(t).Disc != place.Disc) continue;
            row++;
            if (t.Id == track.Id) return (place.Disc, row);
        }
        return place;
    }

    /// <summary>A removed favourite leaves the kept copy a favourite, with its first favouriting
    /// time. Saved as user state, so the sync ledger carries it like any heart click.</summary>
    private async Task CarryFavoritesAsync(IEnumerable<Track> gone, IReadOnlyDictionary<Guid, Guid> keptCopyOf,
        IReadOnlyDictionary<Guid, Track> tracks, HashSet<Guid> left)
    {
        var changed = new List<Track>();
        foreach (var removed in gone)
        {
            if (!removed.IsFavorite || !keptCopyOf.TryGetValue(removed.Id, out var keptId) || left.Contains(keptId)
                || !tracks.TryGetValue(keptId, out var kept) || kept.IsFavorite) continue;
            kept.FavoritedAt = removed.FavoritedAt;
            kept.IsFavorite = true;
            changed.Add(kept);
        }
        if (changed.Count == 0) return;
        try
        {
            await _library.SaveTrackUserStateAsync(changed);
            _library.NotifyFavoritesChanged(changed);
        }
        catch (Exception ex) { DebugLog.Write("Duplicates", $"favourites not carried over: {ex.Message}"); }
    }

    /// <summary>Moves a removed copy's lyric sidecars to the copy that stays, only when that copy
    /// has no sidecar at all (its own lyrics are never replaced). Never throws.</summary>
    internal static void MoveLyricsWhenNone(string removedPath, string keptPath)
    {
        try
        {
            var keptHasAny = LibraryRemovalHelper.SidecarExtensions
                .SelectMany(ext => LyricsSidecarLocator.CandidatePaths(keptPath, ext))
                .Any(File.Exists);
            if (keptHasAny) return;
            foreach (var ext in LibraryRemovalHelper.SidecarExtensions)
            foreach (var (from, to) in LyricsSidecarLocator.RenamedPaths(removedPath, keptPath, ext))
            {
                try { LyricsSidecarLocator.MoveIfPresent(from, to); }
                catch (Exception ex) { DebugLog.Write("Duplicates", $"lyrics not moved: {ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Duplicates", $"lyrics not moved: {ex.Message}");
        }
    }

    /// <summary>
    /// Removes the folder a deleted duplicate leaves behind when nothing at all is left in
    /// it, then its emptied parents. Only a completely empty folder goes; music folders, the
    /// well-known user folders and drive roots never do. Never throws.
    /// </summary>
    internal static void RemoveEmptiedFolders(IEnumerable<string> deletedPaths, HashSet<string> protectedRoots)
    {
        try
        {
            foreach (var start in deletedPaths.Select(Path.GetDirectoryName)
                         .Where(d => !string.IsNullOrEmpty(d))
                         .Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var dir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(start!));
                while (!string.IsNullOrEmpty(dir)
                       && !protectedRoots.Contains(dir)
                       && Path.GetDirectoryName(dir) is { Length: > 0 } parent   // not a drive root
                       && Directory.Exists(dir)
                       && !Directory.EnumerateFileSystemEntries(dir).Any())
                {
                    Directory.Delete(dir, recursive: false);
                    dir = Path.TrimEndingDirectorySeparator(parent);
                }
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Duplicates", $"empty folder cleanup stopped: {ex.Message}");
        }
    }
}
