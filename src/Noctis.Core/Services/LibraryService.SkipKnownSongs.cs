using System.Collections.Concurrent;
using Noctis.Helpers;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// "Skip songs you already have" (owner 12-16, AppSettings.SkipKnownSongs): a file a scan, the
/// folder watcher or a drop finds for the first time stays out of the library when it is the
/// same song on the same release as one the library has (<see cref="DuplicateMatcher.IsSameSong"/>).
/// <list type="bullet">
/// <item>Nothing on disk is moved, changed or deleted, and a song already in the library never
/// leaves: only files the library did not hold are judged.</item>
/// <item>A scan holds such a file back during the walk and decides after it, against the songs the
/// walk found on disk: a moved file's old path is not found, so the moved file goes in as before,
/// and a skipped file goes in once the copy it stayed out for is gone (removed, its drive away).</item>
/// <item>Two new copies in one pass: the better one goes in (<see cref="DuplicateMatcher.PickKeep"/>'s
/// order, the same whatever order the files were read in).</item>
/// <item>Skipped files are remembered by size and write time (<see cref="SkippedSongLedger"/>), so a
/// later scan matches them without opening them again. Turning the setting off lets the next scan
/// bring them in.</item>
/// </list>
/// </summary>
public partial class LibraryService
{
    /// <inheritdoc />
    public event EventHandler<int>? KnownSongsSkipped;

    /// <summary>How many skipped files a pass names in the session log (the rest are counted).</summary>
    internal const int SkippedLogCap = 50;

    /// <summary>A new file a scan held back during its walk: the same song as one it already had.</summary>
    private sealed record HeldSong(Track Track, ScanEntry Entry, SkippedSongLedger.Entry? Remembered, string? ArtworkHash);

    /// <summary>One scan's or import's skip work. The walk-time index is locked: the walk is parallel.</summary>
    private sealed class KnownSongPass
    {
        private readonly object _gate = new();
        private readonly IEnumerable<Track> _library;
        private KnownSongIndex? _walkIndex;

        /// <summary>The library's songs, indexed on the first new file a pass meets: a scan that finds
        /// nothing new never builds it (8,400 songs: 50-180 ms). Callers hold <see cref="_gate"/> or
        /// run alone.</summary>
        private KnownSongIndex Walk
        {
            get
            {
                if (_walkIndex != null) return _walkIndex;
                var index = new KnownSongIndex();
                foreach (var t in _library)
                    if (t.SourceType == SourceType.Local && !string.IsNullOrWhiteSpace(t.FilePath))
                        index.AddKept(t);
                return _walkIndex = index;
            }
        }
        private readonly SkippedSongLedger _ledger;
        private readonly string _dataDirectory;

        public readonly ConcurrentBag<HeldSong> Held = new();
        /// <summary>Paths read again for real after the walk (a remembered file whose kept copy
        /// is gone): never held a second time.</summary>
        public readonly HashSet<string> Release = new(PathComparison.Comparer);
        public readonly List<(Track Skipped, Track Kept, SkippedSongLedger.Entry? Remembered)> Skipped = new();

        public KnownSongPass(IEnumerable<Track> library, string dataDirectory, bool useLedger)
        {
            _dataDirectory = dataDirectory;
            _ledger = useLedger ? SkippedSongLedger.Load(dataDirectory) : SkippedSongLedger.Empty();
            _library = library;
        }

        /// <summary>The walk met a file the library does not hold: when it was skipped before and is
        /// unchanged, and its remembered song is one this pass has, it is held without a tag read.</summary>
        public bool HoldRemembered(ScanEntry entry, Guid id)
        {
            if (Release.Contains(entry.Path)) return false;
            var remembered = _ledger.Find(entry.Path, entry.Length, entry.LastWriteTimeUtc);
            // Remembered before track numbers were: read it again, judged by today's rule.
            if (remembered?.TrackNumber == null) return false;
            var stub = SkippedSongLedger.ToTrack(remembered, id);
            Track? match;
            lock (_gate) match = Walk.Match(stub);
            if (match == null) return false;
            Held.Add(new HeldSong(stub, entry, remembered, null));
            return true;
        }

        /// <summary>The walk read a file the library does not hold: held back when this pass has its
        /// song already, else known from now on (a later copy of it is held against it).</summary>
        public bool Hold(Track track, ScanEntry entry, string? artworkHash)
        {
            Track? match;
            lock (_gate)
            {
                match = Release.Contains(entry.Path) ? null : Walk.Match(track);
                if (match == null) Walk.AddNew(track);
            }
            if (match == null) return false;
            Held.Add(new HeldSong(track, entry, null, artworkHash));
            return true;
        }

        /// <summary>
        /// After the walk: each held file against the songs the walk found on disk
        /// (<paramref name="found"/>; <paramref name="wasInLibrary"/> says which the library held).
        /// <paramref name="accept"/> takes a held file in (<paramref name="readAgain"/> one whose tags
        /// were only remembered). Returns the ids of new files a better held copy replaced.
        /// </summary>
        public HashSet<Guid> Resolve(IEnumerable<Track> found, Func<Track, bool> wasInLibrary,
            Action<HeldSong> accept, Action<HeldSong> readAgain)
        {
            var dropped = new HashSet<Guid>();
            if (Held.IsEmpty) return dropped;
            var index = new KnownSongIndex();
            foreach (var t in found)
            {
                if (wasInLibrary(t)) index.AddKept(t);
                else index.AddNew(t);
            }
            // Every held file counts in its folder before any is decided (track number rule).
            foreach (var held in Held) index.CountPending(held.Track);
            foreach (var held in Held.OrderBy(h => h.Track.FilePath, StringComparer.OrdinalIgnoreCase).ThenBy(h => h.Track.Id))
            {
                var keptFor = index.Offer(held.Track, out var replaced);
                if (keptFor != null)
                {
                    Skipped.Add((held.Track, keptFor, held.Remembered));
                    continue;
                }
                if (held.Remembered != null)
                {
                    Release.Add(held.Track.FilePath);
                    readAgain(held);
                }
                else
                {
                    accept(held);
                }
                if (replaced != null)
                {
                    dropped.Add(replaced.Id);
                    StaysOutFor(replaced, held.Track);
                }
            }
            return dropped;
        }

        /// <summary>A new copy a better one replaced: it stays out for that one, and so does every
        /// file that had stayed out for it.</summary>
        private void StaysOutFor(Track replaced, Track better)
        {
            for (var i = 0; i < Skipped.Count; i++)
                if (Skipped[i].Kept.Id == replaced.Id)
                    Skipped[i] = (Skipped[i].Skipped, better, Skipped[i].Remembered);
            Skipped.RemoveAll(s => s.Skipped.Id == replaced.Id);
            Skipped.Add((replaced, better, null));
        }

        /// <summary>Each skipped file's path with the path of the copy it stayed out for.</summary>
        public IReadOnlyDictionary<string, string> KeptCopies()
        {
            var map = new Dictionary<string, string>(PathComparison.Comparer);
            foreach (var (skipped, kept, _) in Skipped) map[skipped.FilePath] = kept.FilePath;
            return map;
        }

        private readonly List<(Track Track, string? ArtworkHash)> _deferred = new();

        /// <summary>An import's file the library does not hold: decided by <see cref="ResolveDeferred"/>
        /// once every file of the import is read, so a new album folder's files are judged together.</summary>
        public void Defer(Track track, string? artworkHash) => _deferred.Add((track, artworkHash));

        /// <summary>The import's deferred files that go in. A kept copy counts only while its file is
        /// there (one existence check, for a file that matched); of two new copies the better one
        /// goes in. Decided in path order, after every file is counted in its folder.</summary>
        public List<(Track Track, string? ArtworkHash)> ResolveDeferred()
        {
            foreach (var (track, _) in _deferred) Walk.CountPending(track);
            var accepted = new List<(Track Track, string? ArtworkHash)>();
            foreach (var (track, hash) in _deferred.OrderBy(d => d.Track.FilePath, StringComparer.OrdinalIgnoreCase).ThenBy(d => d.Track.Id))
            {
                var keptFor = Walk.Offer(track, out var replaced, isPresent: k => File.Exists(k.FilePath));
                if (keptFor != null)
                {
                    Skipped.Add((track, keptFor, null));
                    continue;
                }
                accepted.Add((track, hash));
                if (replaced is { } r)
                {
                    accepted.RemoveAll(a => a.Track.Id == r.Id);
                    StaysOutFor(r, track);
                }
            }
            _deferred.Clear();
            return accepted;
        }

        /// <summary>
        /// Writes what this pass skipped to the ledger and the session log, and returns how many.
        /// <paramref name="keepOld"/> says which of the old entries still stand (a scan: those it
        /// could not look at; an import: every one).
        /// </summary>
        public int Finish(Func<string, bool> keepOld)
        {
            var entries = new Dictionary<string, SkippedSongLedger.Entry>(PathComparison.Comparer);
            foreach (var old in _ledger.Entries)
                if (keepOld(old.Path)) entries[old.Path] = old;
            foreach (var (skipped, kept, remembered) in Skipped)
            {
                var entry = remembered ?? SkippedSongLedger.From(skipped, kept);
                entry.KeptPath = kept.FilePath;
                entries[entry.Path] = entry;
            }
            if (Skipped.Count > 0 || entries.Count != _ledger.Entries.Count)
                SkippedSongLedger.Save(_dataDirectory, entries.Values);
            LogSkipped(Skipped.Select(s => (s.Skipped.FilePath, s.Kept.FilePath)).ToList());
            return Skipped.Count;
        }
    }

    /// <summary>Names the skipped files in the session log (Settings › About › Copy Logs): the first
    /// <see cref="SkippedLogCap"/>, each with the copy kept, and how many more.</summary>
    private static void LogSkipped(IReadOnlyList<(string Skipped, string Kept)> skipped)
    {
        if (skipped.Count == 0) return;
        DebugLog.Write("Library", $"Skip songs you already have: {skipped.Count} file(s) left out " +
                                  $"(full list: {SkippedSongLedger.FileName} in the data folder)");
        foreach (var (path, kept) in skipped.OrderBy(s => s.Skipped, StringComparer.OrdinalIgnoreCase).Take(SkippedLogCap))
            DebugLog.Write("Library", $"  skipped '{path}' (you have '{kept}')");
        if (skipped.Count > SkippedLogCap)
            DebugLog.Write("Library", $"  ... and {skipped.Count - SkippedLogCap} more");
    }

    private void RaiseKnownSongsSkipped(int count)
    {
        if (count <= 0) return;
        try { KnownSongsSkipped?.Invoke(this, count); }
        catch (Exception ex) { DebugLog.Write("Library", $"KnownSongsSkipped handler failed: {ex.Message}"); }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> ImportDroppedFilesAsync(IEnumerable<string> filePaths,
        CancellationToken ct = default, IProgress<int>? progress = null)
    {
        await _scanGate.WaitAsync(ct);
        try
        {
            return await ImportFilesCoreAsync(filePaths, ct, progress, discovered: false, mayskip: true);
        }
        finally
        {
            _scanGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> FindSongsYouHaveAsync(IReadOnlyCollection<string> filePaths,
        CancellationToken ct = default)
    {
        var none = new Dictionary<string, string>(PathComparison.Comparer);
        if (filePaths.Count == 0) return none;
        var settings = await _persistence.LoadSettingsAsync();
        if (!settings.SkipKnownSongs) return none;
        var library = VisibleTracks(_tracks);
        var known = AllTrackIndex();
        var dataDirectory = _persistence.DataDirectory;
        var skipped = await Task.Run(() =>
        {
            var pass = new KnownSongPass(library, dataDirectory, useLedger: false);
            foreach (var path in filePaths.Distinct(PathComparison.Comparer).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                ct.ThrowIfCancellationRequested();
                if (known.ContainsKey(TrackIdForPath(path))) continue;
                Track? track;
                try { track = _metadata.ReadTrackMetadata(path); }
                catch (Exception ex) { DebugLog.Write("Library", $"Skip songs you already have: '{path}' unreadable: {ex.Message}"); continue; }
                if (track == null) continue;
                track.Id = TrackIdForPath(path);
                pass.Defer(track, null);
            }
            pass.ResolveDeferred();
            // Nothing to remember: these files are outside the music folders until they are moved in.
            LogSkipped(pass.Skipped.Select(s => (s.Skipped.FilePath, s.Kept.FilePath)).ToList());
            return pass.KeptCopies();
        }, ct);
        RaiseKnownSongsSkipped(skipped.Count);
        return skipped;
    }
}
