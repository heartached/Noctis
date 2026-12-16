using System.Collections.Concurrent;
using Noctis.Models;

namespace Noctis.Services;

public class AnimatedCoverService : IAnimatedCoverService
{
    private static readonly string[] SupportedExtensions = { ".mp4", ".webm" };

    private readonly IPersistenceService _persistence;

    public AnimatedCoverService(IPersistenceService persistence)
    {
        _persistence = persistence;
    }

    /// <summary>
    /// A loop was just saved (the editor, a song's pick) or fetched (opening an album): its path.
    /// The Discord card's animated cover is made from it right away (DiscordArtworkPicker).
    /// Raised on the thread that stored it; handlers must not throw.
    /// </summary>
    public static event Action<string>? LoopStored;

    internal static void RaiseLoopStored(string path)
    {
        try { LoopStored?.Invoke(path); }
        catch (Exception ex) { DebugLog.Write("AnimatedCover", $"LoopStored handler: {ex.Message}"); }
    }

    /// <summary>Tests: opens the source of <see cref="ImportAsync"/> (a stream that fails midway).</summary>
    internal Func<string, Stream>? OpenSource { get; init; }

    /// <summary>What each music folder held of its own loop (cover.mp4 / cover.webm) when
    /// <see cref="Resolve"/> last looked there: null for none. <see cref="ResolveKnown"/> answers
    /// from it without touching the drive.</summary>
    private static readonly ConcurrentDictionary<string, string?> FolderLoops = new(StringComparer.OrdinalIgnoreCase);

    public string? Resolve(Track track) => ResolveCore(track, lookInFolder: true);

    /// <inheritdoc />
    public string? ResolveKnown(Track track) => ResolveCore(track, lookInFolder: false);

    private string? ResolveCore(Track track, bool lookInFolder)
    {
        if (string.IsNullOrWhiteSpace(track.FilePath))
            return null;

        // A clip with the song's own name next to it is its MUSIC VIDEO
        // (Helpers.MusicVideoLocator, 09-15), not an animated cover: resolving it here
        // too made the lyrics page show the clip cropped to the square cover slot the
        // moment "Music videos" was switched off, and every album tile play it (Discord,
        // aaron 2026-09-21). Animated covers are cover.mp4/.webm beside the album or the
        // app's own animated_covers cache.
        // The song's own loop first: it is kept only when it differs from the album's (ImportAsync),
        // and looked at after cover.mp4 beside the music it never showed (12-13).
        foreach (var ext in SupportedExtensions)
        {
            var p = _persistence.GetAnimatedCoverPath(track.AlbumId, track.Id, ext);
            if (File.Exists(p)) return p;
        }

        var folder = Path.GetDirectoryName(track.FilePath);
        if (!string.IsNullOrEmpty(folder))
        {
            string? beside = null;
            if (lookInFolder)
            {
                foreach (var ext in SupportedExtensions)
                {
                    var p = Path.Combine(folder, "cover" + ext);
                    if (File.Exists(p)) { beside = p; break; }
                }
                FolderLoops[folder] = beside;
            }
            else
            {
                FolderLoops.TryGetValue(folder, out beside);
            }
            if (beside != null) return beside;
        }

        foreach (var ext in SupportedExtensions)
        {
            var p = _persistence.GetAnimatedCoverPath(track.AlbumId, null, ext);
            if (File.Exists(p)) return p;
        }

        // Last: a loop fetched on opening the album (GitHub #167). Anything the user saved wins.
        var cached = _persistence.GetCachedAnimatedCoverPath(track.AlbumId);
        return File.Exists(cached) ? cached : null;
    }

    public bool HasStoredCover(IReadOnlyList<Track> albumTracks)
    {
        if (albumTracks.Count == 0) return false;
        var albumId = albumTracks[0].AlbumId;
        if (File.Exists(_persistence.GetCachedAnimatedCoverPath(albumId))) return true;
        foreach (var ext in SupportedExtensions)
        {
            if (File.Exists(_persistence.GetAnimatedCoverPath(albumId, null, ext))) return true;
            foreach (var t in albumTracks)
                if (File.Exists(_persistence.GetAnimatedCoverPath(albumId, t.Id, ext))) return true;
        }
        return false;
    }

    public async Task<string> ImportAsync(Track track, string sourcePath, AnimatedCoverScope scope)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Source not found", sourcePath);

        _persistence.EnsureAnimatedCoverDir();

        // GitHub #287: the songs of one album share one file. A loop picked for a song was kept
        // for that song alone, so the album's other songs showed none and each one picked saved
        // another copy of the same bytes. Now a song's pick is the album's loop, unless the album
        // has a loop of its own (saved, or cover.mp4 beside the music) that differs from it.
        var fromSong = scope == AnimatedCoverScope.Track;
        if (fromSong)
        {
            var albumLoop = AlbumLoopOf(track);
            if (albumLoop is null)
            {
                scope = AnimatedCoverScope.Album;
            }
            else if (await Task.Run(() => AnimatedCoverLocator.SameBytes(albumLoop, sourcePath)).ConfigureAwait(false))
            {
                // The album's loop already: the song shows it, no copy of its own.
                await DeleteWithRetryAsync(SongLoopsOf(track)).ConfigureAwait(false);
                return albumLoop;
            }
        }

        var ext = NormalizeExtension(Path.GetExtension(sourcePath));
        var trackId = scope == AnimatedCoverScope.Track ? (Guid?)track.Id : null;
        var dst = _persistence.GetAnimatedCoverPath(track.AlbumId, trackId, ext);
        // Written beside the loop and moved over it once complete: a copy that failed partway
        // left a cut-off file under the loop's own name, which Resolve then played (the
        // previous loop already deleted). Not an .mp4/.webm, so nothing plays it half-written.
        var part = dst + ".part";
        // Open both handles for true async I/O (FileOptions.Asynchronous). File.OpenRead /
        // File.Create return synchronous handles, so CopyToAsync would block the calling
        // (UI) thread for the whole copy — a multi-MB animated cover froze the window for
        // 10s+. Overlapped I/O lets the copy run without holding the thread.
        // Retry on sharing violations: replacing the cover that is currently playing
        // races the asynchronous release of the old file's LibVLC session. A loop still held
        // (shared for deleting, as a playing cover holds it) refuses the move with "access
        // denied" instead, which was not retried: the save failed at once (12-14).
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    await using (var src = OpenSource?.Invoke(sourcePath) ?? new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan))
                    await using (var dstStream = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.Asynchronous))
                        await src.CopyToAsync(dstStream);
                    File.Move(part, dst, overwrite: true);
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 5)
                {
                    await Task.Delay(300);
                }
            }
        }
        catch
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { /* best effort */ }
            throw;
        }

        // The new loop is in place: what it replaces goes.
        foreach (var other in SupportedExtensions)
        {
            var p = _persistence.GetAnimatedCoverPath(track.AlbumId, trackId, other);
            if (!string.Equals(p, dst, StringComparison.OrdinalIgnoreCase) && File.Exists(p)) try { File.Delete(p); } catch { }
        }
        // A song's pick that became the album's: the song's older own loop goes, or Resolve
        // (song first) kept showing the one it replaced.
        if (fromSong && trackId is null)
            await DeleteWithRetryAsync(SongLoopsOf(track)).ConfigureAwait(false);
        if (trackId is null)
        {
            // A saved album cover replaces a fetched one: the cached copy would only take up room.
            var cached = _persistence.GetCachedAnimatedCoverPath(track.AlbumId);
            if (File.Exists(cached)) try { File.Delete(cached); } catch { }
            // The album's new loop: the songs' copies of the same bytes are not needed any more.
            await Task.Run(() => DeleteSongCopiesOf(track.AlbumId, dst)).ConfigureAwait(false);
        }
        else
        {
            // Another song of the album kept the same loop of its own: one file for both (12-13).
            await Task.Run(() => ShareWithOtherSongs(track.AlbumId, dst)).ConfigureAwait(false);
        }
        RaiseLoopStored(dst);
        return dst;
    }

    public async Task RemoveAsync(Track track, AnimatedCoverScope scope)
    {
        // Delete BOTH scopes: Resolve falls back track → album, so a track-scoped
        // dialog removing only its own file would leave an album-scoped cover
        // showing (and vice versa). Sidecar files next to the music are untouched.
        var candidates = new List<string>();
        foreach (var ext in SupportedExtensions)
        {
            candidates.Add(_persistence.GetAnimatedCoverPath(track.AlbumId, track.Id, ext));
            candidates.Add(_persistence.GetAnimatedCoverPath(track.AlbumId, null, ext));
        }
        // And the fetched one: Resolve falls back to it too, so leaving it kept the cover showing.
        candidates.Add(_persistence.GetCachedAnimatedCoverPath(track.AlbumId));

        // The visible cover is held open by a LibVLC session; the UI releases it just
        // before this runs, but the session teardown is asynchronous — retry briefly
        // instead of letting a sharing violation silently keep the file.
        for (var attempt = 0; attempt < 6; attempt++)
        {
            foreach (var p in candidates)
            {
                try { if (File.Exists(p)) File.Delete(p); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }

            if (!candidates.Any(File.Exists))
                return;

            await Task.Delay(300);
        }
    }

    // ── One file per album (GitHub #287) ──

    /// <summary>The album's own loop as the song sees it, a song's loop aside: <c>cover.mp4</c> /
    /// <c>.webm</c> beside the song, else the album's saved loop. A fetched loop (the size-capped
    /// cache) is the app's guess, not the album's choice: a pick replaces it.</summary>
    private string? AlbumLoopOf(Track track)
    {
        if (!string.IsNullOrWhiteSpace(track.FilePath) && Path.GetDirectoryName(track.FilePath) is { Length: > 0 } folder)
            foreach (var ext in SupportedExtensions)
            {
                var p = Path.Combine(folder, "cover" + ext);
                if (File.Exists(p)) return p;
            }
        foreach (var ext in SupportedExtensions)
        {
            var p = _persistence.GetAnimatedCoverPath(track.AlbumId, null, ext);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    private IEnumerable<string> SongLoopsOf(Track track)
        => SupportedExtensions.Select(ext => _persistence.GetAnimatedCoverPath(track.AlbumId, track.Id, ext));

    /// <summary>A file's size, write time and (once asked) content hash. A file whose size or
    /// write time changed after it was hashed is never deleted as a copy.</summary>
    private sealed class Fingerprint(string path)
    {
        private readonly FileInfo _info = new(path);
        private byte[]? _hash;

        public string Path => _info.FullName;
        public long Length { get; } = new FileInfo(path).Length;
        private readonly DateTime _written = File.GetLastWriteTimeUtc(path);

        public byte[] Hash()
        {
            if (_hash != null) return _hash;
            using var fs = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.SequentialScan);
            return _hash = System.Security.Cryptography.SHA256.HashData(fs);
        }

        public bool SameBytes(Fingerprint other)
            => Length == other.Length && Hash().AsSpan().SequenceEqual(other.Hash());

        public bool Unchanged()
        {
            _info.Refresh();
            return _info.Exists && _info.Length == Length && _info.LastWriteTimeUtc == _written;
        }
    }

    private static Fingerprint? Print(string path)
    {
        try { return File.Exists(path) ? new Fingerprint(path) : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Deletes <paramref name="copy"/> when it is still the file that was compared.
    /// Returns its size when it went, else 0.</summary>
    private static long DeleteCopy(Fingerprint copy)
    {
        try
        {
            if (!copy.Unchanged()) return 0;
            File.Delete(copy.Path);
            return copy.Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
    }

    private static async Task DeleteWithRetryAsync(IEnumerable<string> paths)
    {
        var list = paths.ToList();
        // A playing loop may be held for a moment by a winding-down player session (RemoveAsync).
        for (var attempt = 0; attempt < 6; attempt++)
        {
            foreach (var p in list)
                try { if (File.Exists(p)) File.Delete(p); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            if (!list.Any(File.Exists)) return;
            await Task.Delay(300).ConfigureAwait(false);
        }
    }

    private string LoopFolder => Path.GetDirectoryName(_persistence.GetAnimatedCoverPath(Guid.Empty, null, ".mp4")) ?? string.Empty;

    /// <summary>The songs' own loops of <paramref name="albumId"/> (<c>&lt;album&gt;__&lt;song&gt;.ext</c>).</summary>
    private List<string> SongLoopFiles(Guid albumId)
    {
        try
        {
            if (!Directory.Exists(LoopFolder)) return new();
            return Directory.EnumerateFiles(LoopFolder, albumId + "__*")
                .Where(p => SupportedExtensions.Contains(Path.GetExtension(p).ToLowerInvariant()))
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(); }
    }

    /// <summary>After the album's loop was saved: its songs' copies of the same bytes go (a song
    /// whose loop differs keeps it).</summary>
    private void DeleteSongCopiesOf(Guid albumId, string albumLoop)
    {
        try
        {
            if (Print(albumLoop) is not { } kept) return;
            int files = 0;
            long bytes = 0;
            foreach (var song in SongLoopFiles(albumId))
                if (Print(song) is { } copy && copy.SameBytes(kept) && DeleteCopy(copy) is > 0 and var n)
                {
                    files++;
                    bytes += n;
                }
            if (files > 0) LogReclaimed(files, bytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>A song's own loop just saved at <paramref name="songLoop"/>: when another song of the
    /// album keeps the same bytes as its own loop, the name becomes a second name of that file
    /// (<see cref="SharedTrackCovers.LinkOver"/>, the per-song covers' hard links). Each song keeps
    /// its own name, so replacing or removing one song's loop leaves the other's. Off Windows, or on
    /// a volume without hard links, the copy stays as before.</summary>
    private void ShareWithOtherSongs(Guid albumId, string songLoop)
    {
        try
        {
            foreach (var other in SongLoopFiles(albumId))
            {
                if (string.Equals(Path.GetFullPath(other), Path.GetFullPath(songLoop), StringComparison.OrdinalIgnoreCase)) continue;
                if (Noctis.Helpers.HardLinks.SameFile(other, songLoop)) return;
                if (!AnimatedCoverLocator.SameBytes(other, songLoop)) continue;
                if (SharedTrackCovers.LinkOver(other, songLoop))
                    LogReclaimed(1, new FileInfo(songLoop).Length);
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Songs of one album that hold the same loop of their own (not the album's): one file
    /// for them all, through hard links (see <see cref="ShareWithOtherSongs"/>). Names already one
    /// file are left alone; one changed since it was read is never re-pointed.</summary>
    private static (int Files, long Bytes) LinkSameSongLoops(IEnumerable<Fingerprint> songs)
    {
        int files = 0;
        long bytes = 0;
        foreach (var bySize in songs.Where(s => File.Exists(s.Path)).GroupBy(s => s.Length))
        {
            var pool = bySize.ToList();
            while (pool.Count > 1)
            {
                var first = pool[0];
                pool.RemoveAt(0);
                foreach (var copy in pool.ToList())
                {
                    if (Noctis.Helpers.HardLinks.SameFile(first.Path, copy.Path)) { pool.Remove(copy); continue; }
                    if (!copy.SameBytes(first)) continue;
                    pool.Remove(copy);
                    if (!copy.Unchanged() || !first.Unchanged()) continue;
                    if (!SharedTrackCovers.LinkOver(first.Path, copy.Path)) continue;
                    files++;
                    bytes += copy.Length;
                }
            }
        }
        return (files, bytes);
    }

    private static void LogReclaimed(int files, long bytes)
        => DebugLog.Write("AnimatedCover", $"merged {files} duplicate loop file(s), {bytes:N0} bytes reclaimed");

    /// <summary>
    /// GitHub #287, the copies saved before: per album, a song's loop with the same bytes as the
    /// album's saved loop goes; with no saved loop, the same loop kept for several songs (or for a
    /// song and the fetched cache) becomes the album's saved loop and the other copies go. Only
    /// byte-identical files (same size, then the same SHA-256) are merged: a loop that differs is
    /// a choice and stays, a lone song's loop stays, and nothing beside the music is touched.
    /// Run off the UI thread (start-up). Returns the files deleted and the bytes they took.
    /// <paramref name="inUse"/> (full paths): loops on screen; their albums are skipped.
    /// </summary>
    public (int Files, long Bytes) ReclaimDuplicates(Func<string, bool>? inUse = null, Func<Guid, bool>? albumHasLoopBesideMusic = null)
    {
        int files = 0;
        long bytes = 0;
        try
        {
            if (!Directory.Exists(LoopFolder)) return (0, 0);
            // A save a crash or a killed app cut short (ImportAsync's ".part"); a running one is fresh.
            // And a link to a shared loop that one cut short (SharedTrackCovers.LinkOver's ".sharing").
            foreach (var stale in Directory.EnumerateFiles(LoopFolder, "*.part").Concat(Directory.EnumerateFiles(LoopFolder, "*.sharing")))
                try { if (File.GetLastWriteTimeUtc(stale) < DateTime.UtcNow - AnimatedArtworkCache.StalePartAge) File.Delete(stale); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            var songLoops = new Dictionary<Guid, List<string>>();
            foreach (var path in Directory.EnumerateFiles(LoopFolder))
            {
                if (!SupportedExtensions.Contains(Path.GetExtension(path).ToLowerInvariant())) continue;
                var name = Path.GetFileNameWithoutExtension(path);
                var sep = name.IndexOf("__", StringComparison.Ordinal);
                if (sep <= 0 || !Guid.TryParse(name.AsSpan(0, sep), out var album) || !Guid.TryParse(name.AsSpan(sep + 2), out _))
                    continue;
                (songLoops.TryGetValue(album, out var list) ? list : songLoops[album] = new()).Add(path);
            }

            foreach (var (album, paths) in songLoops)
            {
                try
                {
                    var (f, b) = ReclaimAlbum(album, paths, inUse, albumHasLoopBesideMusic);
                    files += f;
                    bytes += b;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // One unreadable album: the others still go.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("AnimatedCover", $"duplicate loops not merged: {ex.Message}");
        }
        if (files > 0) LogReclaimed(files, bytes);
        return (files, bytes);
    }

    private (int Files, long Bytes) ReclaimAlbum(Guid album, List<string> songPaths, Func<string, bool>? inUse, Func<Guid, bool>? hasLoopBesideMusic)
    {
        // A loop on screen is left alone, and so is the rest of its album: the cover feed opens its
        // file letting it be moved or deleted (probe: the merge moved the playing copy away), and
        // the next loop pass then finds no file. Merged at the next start instead.
        if (inUse != null)
        {
            var all = songPaths
                .Concat(SupportedExtensions.Select(ext => _persistence.GetAnimatedCoverPath(album, null, ext)))
                .Append(_persistence.GetCachedAnimatedCoverPath(album));
            if (all.Any(p => inUse(Path.GetFullPath(p)))) return (0, 0);
        }

        int files = 0;
        long bytes = 0;
        void Delete(Fingerprint copy)
        {
            var n = DeleteCopy(copy);
            if (n <= 0) return;
            files++;
            bytes += n;
        }

        var songs = songPaths.OrderBy(p => p, StringComparer.Ordinal).Select(Print).OfType<Fingerprint>().ToList();
        var cachePath = _persistence.GetCachedAnimatedCoverPath(album);
        // A fetched loop on screen right now is left alone (AnimatedArtworkCache.Hold).
        var cache = AnimatedArtworkCache.IsInUse(cachePath) ? null : Print(cachePath);
        var saved = SupportedExtensions.Select(ext => _persistence.GetAnimatedCoverPath(album, null, ext))
            .Select(Print).OfType<Fingerprint>().FirstOrDefault();

        void Link(IEnumerable<Fingerprint> rest)
        {
            var (f, b) = LinkSameSongLoops(rest);
            files += f;
            bytes += b;
        }

        if (saved != null)
        {
            foreach (var song in songs.Where(s => s.SameBytes(saved)))
                Delete(song);
            // The saved loop outranks the fetched one, which never shows beside it.
            if (cache != null && cache.SameBytes(saved)) Delete(cache);
            // Songs sharing a loop other than the album's: one file for them (12-13).
            Link(songs);
            return (files, bytes);
        }

        // A cover.mp4 beside the music shows before the album's saved loop: songs' loops made the
        // saved one would only be hidden (12-13: they lost their pick). They stay the songs' own.
        if (hasLoopBesideMusic?.Invoke(album) == true)
        {
            Link(songs);
            return (files, bytes);
        }

        // No saved loop: the largest set of songs holding the same bytes (two or more, or one
        // that the fetched loop matches) becomes the album's loop.
        List<Fingerprint>? best = null;
        var matchesCache = false;
        foreach (var bySize in songs.GroupBy(s => s.Length))
        {
            var pool = bySize.ToList();
            while (pool.Count > 0)
            {
                var first = pool[0];
                var same = pool.Where(s => ReferenceEquals(s, first) || s.SameBytes(first)).ToList();
                pool.RemoveAll(same.Contains);
                var withCache = cache != null && cache.SameBytes(first);
                if (same.Count + (withCache ? 1 : 0) < 2) continue;
                if (best == null || same.Count > best.Count)
                {
                    best = same;
                    matchesCache = withCache;
                }
            }
        }
        if (best == null)
        {
            Link(songs);
            return (files, bytes);
        }

        var keeper = best[0];
        if (!keeper.Unchanged()) return (0, 0);
        var target = _persistence.GetAnimatedCoverPath(album, null, NormalizeExtension(Path.GetExtension(keeper.Path)));
        try
        {
            File.Move(keeper.Path, target, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, 0);
        }
        foreach (var copy in best.Skip(1))
            Delete(copy);
        if (matchesCache) Delete(cache!);
        // The other songs sharing a loop of their own (not the one that became the album's).
        Link(songs.Where(s => !best.Contains(s)));
        return (files, bytes);
    }

    private static string NormalizeExtension(string ext)
    {
        ext = (ext ?? string.Empty).ToLowerInvariant();
        return SupportedExtensions.Contains(ext) ? ext : ".mp4";
    }
}
