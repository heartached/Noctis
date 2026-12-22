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
    private readonly IPlayHistoryService? _history;
    private readonly Func<string, bool> _markExplicit;
    private readonly Func<Track, ReleaseFileTags?> _readTags;

    public DuplicateFinderService(ILibraryService library, IMetadataService metadata, IPlayHistoryService history)
        : this(library, RecycleBin.TryMoveToTrash, history, path => metadata.WriteAdvisory(path, 1)) { }

    /// <summary>Tests: a trash that does not reach the Recycle Bin, a play log, an explicit-tag
    /// writer and a tag reader of their own.</summary>
    internal DuplicateFinderService(ILibraryService library, LibraryRemovalHelper.TrashAttempt tryTrashFile,
        IPlayHistoryService? history = null, Func<string, bool>? markExplicit = null, Func<Track, ReleaseFileTags?>? readTags = null)
    {
        _library = library;
        _tryTrashFile = tryTrashFile;
        _history = history;
        _markExplicit = markExplicit ?? (_ => false);
        _readTags = readTags ?? ReadFileTags;
    }

    /// <summary>A file's advisory and ISRC, or null when it cannot be read.</summary>
    private static ReleaseFileTags? ReadFileTags(Track t)
    {
        try
        {
            var fields = AdvancedTagIO.ReadAll(t.FilePath);
            return new ReleaseFileTags(fields.ItunesAdvisory, fields.Isrc ?? string.Empty);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Duplicates", $"tags unreadable, no explicit pairing for '{t.FilePath}': {ex.Message}");
            return null;
        }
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
        return Task.Run(() => ReleaseLinkMatcher.Find(snapshot, albums, readTags: _readTags), ct);
    }

    public async Task<int> DeleteAsync(IReadOnlyList<Guid> trackIds, CancellationToken ct = default)
        => (await DeleteAndLinkAsync(trackIds, new Dictionary<Guid, Guid>(), moveLyrics: false, ct: ct)).Trashed;

    public async Task<DeleteLinkResult> DeleteAndLinkAsync(IReadOnlyList<Guid> trackIds,
        IReadOnlyDictionary<Guid, Guid> keptCopyOf, bool moveLyrics, bool carryExplicit = false, CancellationToken ct = default)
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
        // Discord (Halil, 12-17): a release whose every own file goes and that lists a kept copy
        // instead stays, listing it (LinkedReleaseAlbums). Its facts and its cover are read now,
        // while its files are still there; it is kept only if they all really leave.
        var keeping = ReleasesToKeep(targets, links, _library.Albums, _library.LinkedReleases);
        var keptCovers = new Dictionary<Guid, byte[]>();
        foreach (var r in keeping)
            if (_library.ReadAlbumCover(r.Release.AlbumId) is { Length: > 0 } cover)
                keptCovers[r.Release.AlbumId] = cover;
        var lyricsTo = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (moveLyrics)
            foreach (var t in targets)
                if (keptCopyOf.TryGetValue(t.Id, out var keptId) && byId.TryGetValue(keptId, out var kept)
                    && !idSet.Contains(keptId) && !string.IsNullOrWhiteSpace(kept.FilePath))
                    lyricsTo.TryAdd(t.FilePath, kept.FilePath);
        // Link & Save Space paired an explicit copy with an untagged one: the copy that stays keeps the mark.
        var explicitTo = new List<(Guid RemovedId, Track Kept)>();
        if (carryExplicit)
            foreach (var t in targets)
                if (t.IsExplicit && keptCopyOf.TryGetValue(t.Id, out var keptId) && byId.TryGetValue(keptId, out var kept)
                    && !idSet.Contains(keptId) && !kept.IsExplicit && !string.IsNullOrWhiteSpace(kept.FilePath))
                    explicitTo.Add((t.Id, kept));
        var markedExplicit = new List<Track>();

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

            // The mark goes into the kept file too: the next read of its tags (a rescan, Edit
            // Info) would otherwise take it away again.
            var trashedIds = new HashSet<Guid>(removeIds);
            foreach (var (removedId, kept) in explicitTo)
            {
                if (!trashedIds.Contains(removedId) || markedExplicit.Contains(kept)) continue;
                bool written;
                try { written = _markExplicit(kept.FilePath); }
                catch (Exception ex) { written = false; DebugLog.Write("Duplicates", $"explicit mark not written: {ex.Message}"); }
                if (!written) DebugLog.Write("Duplicates", $"explicit mark kept in the library only: '{kept.FilePath}'");
                markedExplicit.Add(kept);
            }
        }, ct);

        // Before the removal's library save, which then keeps it.
        foreach (var kept in markedExplicit) kept.IsExplicit = true;

        if (trashedPaths.Count > 0)
        {
            try { RemoveEmptiedFolders(trashedPaths, await LibraryRemovalHelper.GetProtectedRootsAsync()); }
            catch (Exception ex) { DebugLog.Write("Duplicates", $"empty folder cleanup skipped: {ex.Message}"); }
        }

        // Every release that listed a copy that really left lists the kept copy at that place,
        // in one save and one rebuild. A copy the trash refused stays, and so does its listing.
        var left = new HashSet<Guid>(removeIds);
        var songLinks = links.Where(l => left.Contains(l.RemovedId)).Select(l => l.Link).ToList();
        var stay = keeping.Where(r => r.OwnIds.All(left.Contains)
                && songLinks.Any(l => l.AlbumId == r.Release.AlbumId))
            .Select(r => r.Release).ToList();
        if (stay.Count > 0)
        {
            await _library.RemoveTracksKeepingReleasesAsync(removeIds, stay, songLinks,
                keptCovers.Where(c => stay.Any(r => r.AlbumId == c.Key)).ToDictionary(c => c.Key, c => c.Value));
        }
        else
        {
            if (removeIds.Count > 0)
                await _library.RemoveTracksAsync(removeIds);
            if (songLinks.Count > 0)
                await _library.LinkAlbumSongsAsync(songLinks);
        }

        var gone = targets.Where(t => left.Contains(t.Id)).ToList();
        await CarryUserStateAsync(gone, keptCopyOf, byId, left);

        // The removed copies' logged plays (skips, listening time, device, playlist) are the kept
        // copy's now, as its count is: Statistics, the Wrap and a play removed later (which takes
        // one off its song's count) find them on it. Each play keeps its id, so a linked computer
        // that has it already does not take it twice.
        var playsTo = new Dictionary<Guid, Guid>();
        foreach (var removed in gone)
            if (keptCopyOf.TryGetValue(removed.Id, out var keptId) && !left.Contains(keptId) && byId.ContainsKey(keptId))
                playsTo[removed.Id] = keptId;
        if (playsTo.Count > 0 && _history != null)
        {
            try { _history.RemapTrackIds(playsTo); }
            catch (Exception ex) { DebugLog.Write("Duplicates", $"plays not moved to the kept copies: {ex.Message}"); }
        }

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

    /// <summary>The releases all of whose own files are in <paramref name="removing"/> and that a
    /// planned link makes list a kept copy instead: their facts as they are now (the newer
    /// members a kept release of the same album carried, kept), and their own files' ids.</summary>
    internal static List<(LinkedRelease Release, HashSet<Guid> OwnIds)> ReleasesToKeep(IReadOnlyList<Track> removing,
        IReadOnlyList<(Guid RemovedId, AlbumSongLink Link)> links, IReadOnlyList<Album> albums, IReadOnlyList<LinkedRelease> existing)
    {
        var result = new List<(LinkedRelease, HashSet<Guid>)>();
        if (links.Count == 0) return result;
        var going = new HashSet<Guid>(removing.Select(t => t.Id));
        var now = DateTime.UtcNow;
        foreach (var albumId in removing.Select(t => t.AlbumId).Distinct())
        {
            var album = albums.FirstOrDefault(a => a.Id == albumId);
            if (album == null || album.Tracks.Count == 0 || !album.Tracks.All(t => going.Contains(t.Id))
                || !links.Any(l => l.Link.AlbumId == albumId)) continue;
            var release = LinkedReleaseAlbums.Snapshot(album, now);
            release.ExtensionData ??= existing.FirstOrDefault(r => r.AlbumId == albumId)?.ExtensionData;
            result.Add((release, new HashSet<Guid>(album.Tracks.Select(t => t.Id))));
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

    /// <summary>What a removed copy's listener did goes to the kept copy: its plays add to the
    /// kept copy's count, "last played" is the later of the two, a favourite leaves the kept copy
    /// a favourite (with its first favouriting time) and the higher rating stays. Saved as user
    /// state, so the sync ledger carries it like any heart click or play: a phone or linked
    /// computer takes the kept copy's new count (counts only ever grow there).</summary>
    private async Task CarryUserStateAsync(IEnumerable<Track> gone, IReadOnlyDictionary<Guid, Guid> keptCopyOf,
        IReadOnlyDictionary<Guid, Track> tracks, HashSet<Guid> left)
    {
        var changed = new List<Track>();
        var favourited = new List<Track>();
        foreach (var removed in gone)
        {
            if (!keptCopyOf.TryGetValue(removed.Id, out var keptId) || left.Contains(keptId)
                || !tracks.TryGetValue(keptId, out var kept)) continue;
            var touched = false;
            if (removed.PlayCount > 0)
            {
                kept.PlayCount = (int)Math.Min(int.MaxValue, (long)kept.PlayCount + removed.PlayCount);
                touched = true;
            }
            if (removed.LastPlayed is { } played && (kept.LastPlayed is not { } had || Utc(played) > Utc(had)))
            {
                kept.LastPlayed = played;
                touched = true;
            }
            if (removed.IsFavorite && !kept.IsFavorite)
            {
                kept.FavoritedAt = removed.FavoritedAt;
                kept.IsFavorite = true;
                favourited.Add(kept);
                touched = true;
            }
            if (removed.Rating > kept.Rating)
            {
                kept.Rating = removed.Rating;
                touched = true;
            }
            if (touched && !changed.Contains(kept)) changed.Add(kept);
        }
        if (changed.Count == 0) return;
        try
        {
            await _library.SaveTrackUserStateAsync(changed);
            if (favourited.Count > 0) _library.NotifyFavoritesChanged(favourited);
        }
        catch (Exception ex) { DebugLog.Write("Duplicates", $"plays and favourites not carried over: {ex.Message}"); }
    }

    private static DateTime Utc(DateTime value) => value.Kind switch
    {
        DateTimeKind.Utc => value,
        DateTimeKind.Local => value.ToUniversalTime(),
        _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
    };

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
