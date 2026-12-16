using Noctis.Helpers;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Keeps the library in near-real-time sync with on-disk changes under the
/// configured media folders. Bursts of filesystem events are coalesced over a
/// short quiet period (see <see cref="WatchDebouncer"/>) and then applied off
/// the UI thread via <see cref="ILibraryService.ImportFilesAsync"/> /
/// <see cref="ILibraryService.RemoveTracksAsync"/>.
/// </summary>
public sealed class LibraryWatcherService : ILibraryWatcherService
{
    // Quiet period after the last raw event before a batch is flushed — long
    // enough to coalesce a folder copy / multi-file save, short enough to feel
    // near-real-time.
    private const int DebounceMs = 1500;

    // A create/change event fires the instant a file appears, which can be while it
    // is still being copied/written. Importing a half-written file produces a track
    // that shows in the library but won't play. Files that aren't finished yet are
    // deferred and re-checked on this interval until they settle (or the cap is hit).
    private const int FileReadyRetryMs = 1000;
    private const int MaxImportAttempts = 30;

    private readonly ILibraryService _library;
    private readonly Func<AppSettings> _settingsAccessor;

    private readonly object _gate = new();
    private readonly WatchDebouncer _debouncer = new();
    private readonly List<FileSystemWatcher> _watchers = new();
    private readonly SemaphoreSlim _applyLock = new(1, 1);
    // Per-path count of how many times an import target was found still-being-written,
    // so a file that never settles is eventually imported anyway instead of retried forever.
    private readonly Dictionary<string, int> _importAttempts = new(PathComparison.Comparer);
    private System.Threading.Timer? _flushTimer;
    private bool _disposed;
    // Guarded by _gate: a watcher setup error was already logged during the current rebuild.
    private bool _setupErrorLogged;

    /// <inheritdoc />
    public event EventHandler? WatchFailed;

    public LibraryWatcherService(ILibraryService library, Func<AppSettings> settingsAccessor)
    {
        _library = library;
        _settingsAccessor = settingsAccessor;
        _flushTimer = new System.Threading.Timer(_ => Flush(), null, Timeout.Infinite, Timeout.Infinite);
    }

    public void Refresh()
    {
        if (_disposed) return;

        // Rebuild on the thread pool: callers include the UI thread (launch, music-folder
        // changes, the Watch Folders toggle), and on Linux enabling a recursive watcher
        // walks the whole folder tree on the calling thread (one inotify watch per
        // directory), which takes seconds on a cold disk or a network mount.
        _ = Task.Run(RebuildWatchers);
    }

    private void RebuildWatchers()
    {
        lock (_gate)
        {
            if (_disposed) return;

            // Read under the lock so overlapping rebuilds, which may run in any order,
            // all settle on the latest folder set and toggle state.
            AppSettings settings;
            try { settings = _settingsAccessor() ?? new AppSettings(); }
            catch { return; }

            DisposeWatchers();
            _setupErrorLogged = false;

            if (!settings.WatchFoldersEnabled) return;

            foreach (var folder in settings.MusicFolders ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) continue;
                try
                {
                    var w = new FileSystemWatcher(folder)
                    {
                        IncludeSubdirectories = true,
                        // DirectoryName is required to see folder deletes/moves/renames:
                        // recycling or moving an album folder is a single directory-level
                        // event on Windows — no per-file events are raised for its contents.
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        InternalBufferSize = 64 * 1024
                    };
                    w.Created += OnCreated;
                    w.Changed += OnChanged;
                    w.Deleted += OnDeleted;
                    w.Renamed += OnRenamed;
                    w.Error += OnError;
                    w.EnableRaisingEvents = true;
                    _watchers.Add(w);
                }
                catch
                {
                    // A folder we can't watch (permissions, unmounted, too many
                    // handles) is skipped; the rest still get watched.
                }
            }
        }
    }

    internal static bool IsAudio(string path)
        => MetadataService.SupportedExtensions.Contains(Path.GetExtension(path)) && !MetadataService.IsOwnTempFile(path)
           && !MusicVideoClips.IsSongClip(path) && !AnimatedCoverLocator.IsAlbumLoop(path);

    // Paths the app itself is about to move, mapped to the UTC tick at which the
    // suppression expires. See ILibraryWatcherService.SuppressPaths.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _suppressed =
        new(PathComparison.Comparer);

    /// <inheritdoc />
    public void SuppressPaths(IEnumerable<string> paths, TimeSpan window)
    {
        var until = DateTime.UtcNow.Add(window).Ticks;
        foreach (var p in paths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            _suppressed[p] = until;
        }

        // Opportunistic prune so a long session can't accumulate expired entries.
        if (_suppressed.Count > 4096)
        {
            var now = DateTime.UtcNow.Ticks;
            foreach (var kv in _suppressed)
                if (kv.Value < now) _suppressed.TryRemove(kv.Key, out _);
        }
    }

    /// <summary>True while the app's own pending move covers this path.</summary>
    private bool IsSuppressed(string path)
    {
        if (_suppressed.IsEmpty) return false;
        if (!_suppressed.TryGetValue(path, out var until)) return false;
        if (DateTime.UtcNow.Ticks <= until) return true;
        _suppressed.TryRemove(path, out _);
        return false;
    }

    private void OnChanged(object sender, FileSystemEventArgs e)
    {
        if (IsAudio(e.FullPath))
        {
            Record(() => _debouncer.Record(e.FullPath, FileChangeKind.CreatedOrChanged));
            return;
        }
        RecordCoverImageChange(e.FullPath);
    }

    /// <summary>
    /// A replaced cover.jpg (or any recognised folder-art name) has no audio event of its
    /// own, so the library never re-read the album's cover. Route it through one sibling
    /// audio file: the import path sees an unchanged track and runs the folder-art
    /// staleness check for that album.
    /// </summary>
    private void RecordCoverImageChange(string imagePath)
    {
        if (!MetadataService.IsFolderArtCandidate(imagePath)) return;
        string? sibling = null;
        try
        {
            var dir = Path.GetDirectoryName(imagePath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            sibling = Directory.EnumerateFiles(dir).FirstOrDefault(IsAudio);
        }
        catch
        {
            // Folder vanished mid-event — nothing to refresh.
        }
        if (sibling == null) return;
        Record(() => _debouncer.Record(sibling, FileChangeKind.CreatedOrChanged));
    }

    private void OnCreated(object sender, FileSystemEventArgs e)
    {
        if (IsAudio(e.FullPath))
        {
            Record(() => _debouncer.Record(e.FullPath, FileChangeKind.CreatedOrChanged));
            return;
        }
        if (MetadataService.IsFolderArtCandidate(e.FullPath))
        {
            RecordCoverImageChange(e.FullPath);
            return;
        }
        // A folder moved into the watched tree arrives as a single directory-create
        // with no per-file events — pick up the audio it already contains.
        if (Directory.Exists(e.FullPath))
            RecordDirectoryContents(e.FullPath);
    }

    private void OnDeleted(object sender, FileSystemEventArgs e)
    {
        // The app's own file moves surface here as a delete of the old path. Recording
        // it would make ApplyBatchAsync call RemoveTracksAsync, which permanently
        // blacklists the path in ExcludedFilePaths — before the organizer has had a
        // chance to relocate the track.
        if (IsSuppressed(e.FullPath)) return;

        if (IsAudio(e.FullPath))
        {
            Record(() => _debouncer.Record(e.FullPath, FileChangeKind.Deleted));
            return;
        }
        // The entry is already gone, so a folder can't be told apart from a non-audio
        // file — record a directory (prefix) removal either way; a non-audio file's
        // path prefixes no track paths, so that case is a harmless no-op.
        Record(() => _debouncer.RecordDirectoryDeleted(e.FullPath));
    }

    private void OnRenamed(object sender, RenamedEventArgs e)
    {
        // A folder rename/move-within-the-tree is a single directory event: drop
        // every track under the old path and import the folder's current contents.
        if (Directory.Exists(e.FullPath))
        {
            Record(() => _debouncer.RecordDirectoryDeleted(e.OldFullPath));
            RecordDirectoryContents(e.FullPath);
            return;
        }
        // Same-volume File.Move by the organizer arrives as a rename; suppressing the
        // old side stops the debouncer recording it as a deletion.
        if (IsSuppressed(e.OldFullPath)) return;

        // Either side may carry a non-audio name (e.g. a download's ".part" → ".mp3").
        var oldAudio = IsAudio(e.OldFullPath);
        var newAudio = IsAudio(e.FullPath);
        if (!oldAudio && !newAudio) return;
        Record(() => _debouncer.RecordRename(oldAudio ? e.OldFullPath : null,
                                             newAudio ? e.FullPath : null));
    }

    private void RecordDirectoryContents(string dir)
    {
        List<string> files;
        try
        {
            // MaxRecursionDepth bounds a junction/symlink cycle (which recurses
            // forever under SearchOption.AllDirectories). AttributesToSkip=None
            // keeps the previous include-hidden behavior.
            files = Directory.EnumerateFiles(dir, "*", new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    MaxRecursionDepth = 64,
                    IgnoreInaccessible = true,
                    AttributesToSkip = FileAttributes.None
                })
                .Where(IsAudio)
                .ToList();
        }
        catch
        {
            // Directory vanished mid-enumeration — later events or the next scan reconcile.
            return;
        }
        if (files.Count == 0) return;
        Record(() =>
        {
            foreach (var f in files)
                _debouncer.Record(f, FileChangeKind.CreatedOrChanged);
        });
    }

    private void OnError(object sender, ErrorEventArgs e)
    {
        var ex = e.GetException();
        DebugLogger.Error(DebugLogger.Category.Error, "LibraryWatcher",
            $"watcher error: {ex?.Message}");

        // On Linux a folder that can't be watched (inotify watch limit reached, unreadable
        // subfolder) raises Error synchronously from inside EnableRaisingEvents, i.e. on the
        // rebuild thread that holds _gate, once per failing folder. A rebuild hits the same
        // errors again, so rebuilding for them queued rebuilds without end. Keep the
        // partially working watchers instead and say why once per rebuild.
        if (Monitor.IsEntered(_gate))
        {
            if (!_setupErrorLogged)
            {
                _setupErrorLogged = true;
                DebugLog.Write("LibraryWatcher", $"Some folders can't be watched: {ex?.Message}");
            }
            return;
        }

        // Rebuild the watcher set.
        Refresh();
        try { WatchFailed?.Invoke(this, EventArgs.Empty); } catch { /* the drive check is best-effort */ }

        // A buffer overflow means events were DROPPED, and rebuilding the watcher does
        // not recover them. The old comment claimed the next "explicit/startup scan"
        // reconciles, but nothing scheduled one — the library just stayed silently out of
        // sync until the user restarted or pressed Scan. Copying a large album folder
        // into a watched root is precisely the workload that overflows the 64 KB buffer
        // (already at the maximum), so this is not a rare path.
        if (ex is InternalBufferOverflowException)
        {
            DebugLog.Write("LibraryWatcher",
                "Watcher buffer overflowed — events were lost; queueing a reconciling scan.");
            QueueReconcilingScan();
        }
    }

    // Coalesces overflow-triggered rescans: an overflow often fires several times in a
    // burst, and a full scan per event would be far worse than the lost events.
    private const int ReconcileDelayMs = 5000;
    private Timer? _reconcileTimer;

    private void QueueReconcilingScan()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _reconcileTimer ??= new Timer(_ => RunReconcilingScan(), null, Timeout.Infinite, Timeout.Infinite);
            _reconcileTimer.Change(ReconcileDelayMs, Timeout.Infinite);
        }
    }

    private void RunReconcilingScan()
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var settings = _settingsAccessor();
                if (settings.MusicFolders.Count == 0) return;
                await _library.ScanAsync(settings.MusicFolders);
            }
            catch (Exception ex)
            {
                DebugLog.Write("LibraryWatcher", $"Reconciling scan failed: {ex.Message}");
            }
        });
    }

    private void Record(Action record)
    {
        lock (_gate)
        {
            if (_disposed) return;
            record();
            _flushTimer?.Change(DebounceMs, Timeout.Infinite);
        }
    }

    private void Flush()
    {
        WatchBatch batch;
        lock (_gate)
        {
            if (_disposed) return;
            batch = _debouncer.Drain();
        }
        if (batch.IsEmpty) return;

        // Hold back import targets that are still being written (the periodic scan
        // never sees these because by the time it runs the copy is done). A file
        // that keeps failing the readiness probe is imported after MaxImportAttempts
        // so a permanently-open file still gets a chance rather than being retried
        // forever; ImportFilesAsync harmlessly skips it if it's genuinely unreadable.
        var toImport = new List<string>(batch.ToImport.Count);
        List<string>? deferred = null;
        foreach (var path in batch.ToImport)
        {
            if (IsFileReady(path) || NextAttemptReachesCap(path))
            {
                toImport.Add(path);
                ClearAttempts(path);
            }
            else
            {
                (deferred ??= new List<string>()).Add(path);
            }
        }

        if (deferred != null)
        {
            lock (_gate)
            {
                if (!_disposed)
                {
                    foreach (var path in deferred)
                        _debouncer.Record(path, FileChangeKind.CreatedOrChanged);
                    _flushTimer?.Change(FileReadyRetryMs, Timeout.Infinite);
                }
            }
        }

        if (toImport.Count == 0 && batch.ToRemove.Count == 0 && batch.ToRemoveDirs.Count == 0) return;

        // The timer callback already runs off the UI thread; apply asynchronously
        // so we never block the timer thread on library I/O.
        _ = ApplyBatchAsync(new WatchBatch(toImport, batch.ToRemove, batch.ToRemoveDirs));
    }

    /// <summary>
    /// True once the file is fully written and no longer held open for writing.
    /// A file mid-copy still has a writer handle, so an exclusive open throws and we
    /// know to wait. A missing file counts as "ready" — the import step filters it out.
    /// </summary>
    private static bool IsFileReady(string path)
    {
        try
        {
            if (!File.Exists(path)) return true;

            // FileShare.Read, not None. An exclusive open fails for any *reader* holding
            // the file — another media player, a tag editor, the Windows Search indexer,
            // an AV scanner — not just a writer mid-copy. A file some other app kept open
            // therefore took the full 30 retries (30 seconds) to appear in the library.
            // A writer still holding it for writing is what we actually care about, and
            // that still fails this open.
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var length = fs.Length;
            if (length <= 0) return false;

            // "Still growing" is detected by comparing two size samples rather than by
            // lock ownership, which covers writers that opened with FileShare.Read.
            if (_lastSeenSize.TryGetValue(path, out var previous) && previous != length)
            {
                _lastSeenSize[path] = length;
                return false;
            }

            _lastSeenSize[path] = length;
            return true;
        }
        catch (IOException)
        {
            // Still locked by a writer — retry later.
            return false;
        }
        catch
        {
            // Permissions or any other non-transient error — don't block the import.
            return true;
        }
    }

    /// <summary>Last observed size per pending path, for the growth check in IsFileReady.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> _lastSeenSize =
        new(PathComparison.Comparer);

    private bool NextAttemptReachesCap(string path)
    {
        lock (_gate)
        {
            _importAttempts.TryGetValue(path, out var count);
            count++;
            if (count >= MaxImportAttempts)
            {
                _importAttempts.Remove(path);
                return true;
            }
            _importAttempts[path] = count;
            return false;
        }
    }

    private void ClearAttempts(string path)
    {
        lock (_gate) { _importAttempts.Remove(path); }
    }

    private async Task ApplyBatchAsync(WatchBatch batch)
    {
        // Serialize batches so overlapping flushes don't mutate the library concurrently.
        await _applyLock.WaitAsync().ConfigureAwait(false);
        try
        {
            // Removals go first so a folder moved away and back within one batch
            // (dir-removal + re-imports of the same files) ends up imported, not removed.
            if (batch.ToRemove.Count > 0 || batch.ToRemoveDirs.Count > 0)
            {
                var removeSet = new HashSet<string>(batch.ToRemove, PathComparison.Comparer);
                var dirPrefixes = batch.ToRemoveDirs
                    .Select(d => d.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                                 + Path.DirectorySeparatorChar)
                    .ToList();
                // AllTracks: a file deleted under a hidden folder must still leave the library.
                var gone = _library.AllTracks
                    .Where(t => removeSet.Contains(t.FilePath) ||
                                dirPrefixes.Any(p => t.FilePath.StartsWith(p, PathComparison.Comparison)))
                    .ToList();
                // A drive pulled out is not a deletion: songs whose music folder is not there
                // right now (or away, Hide songs when their drive is disconnected) stay.
                var away = await UnreachableRootsAsync(gone).ConfigureAwait(false);
                var ids = gone
                    .Where(t => away.Count == 0 || !FolderPathMatch.IsInOrSameAsAny(t.FilePath, away))
                    .Select(t => t.Id)
                    .ToList();
                if (ids.Count < gone.Count)
                    DebugLog.Write("LibraryWatcher", $"kept {gone.Count - ids.Count} song(s) whose music folder is not there right now");
                if (ids.Count > 0)
                    await _library.RemoveTracksAsync(ids).ConfigureAwait(false);
            }

            if (batch.ToImport.Count > 0)
                await _library.ImportDiscoveredFilesAsync(batch.ToImport).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Error, "LibraryWatcher",
                $"batch apply failed: {ex.Message}");
        }
        finally
        {
            _applyLock.Release();
        }
    }

    /// <summary>The music folders holding <paramref name="songs"/> that are away or not there
    /// now (time-limited: an offline share does not hold the batch up for long).</summary>
    private async Task<List<string>> UnreachableRootsAsync(IReadOnlyList<Track> songs)
    {
        var away = new List<string>(_library.OfflineFolders);
        if (songs.Count == 0) return away;
        List<string> roots;
        try { roots = (_settingsAccessor()?.MusicFolders ?? new List<string>()).Where(f => !string.IsNullOrWhiteSpace(f)).ToList(); }
        catch { return away; }
        foreach (var root in roots)
        {
            if (!songs.Any(t => FolderPathMatch.IsInOrSameAsAny(t.FilePath, new[] { root }))) continue;
            var state = await FolderPresence.CheckAsync(LocalFolderAvailabilityProbe.Instance, root, Array.Empty<string>(),
                TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            if (state != FolderPresence.State.Present) away.Add(root);
        }
        return away;
    }

    private void DisposeWatchers()
    {
        foreach (var w in _watchers)
        {
            try { w.EnableRaisingEvents = false; w.Dispose(); } catch { /* already gone */ }
        }
        _watchers.Clear();
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            DisposeWatchers();
            _importAttempts.Clear();
            _flushTimer?.Dispose();
            _flushTimer = null;
            _reconcileTimer?.Dispose();
            _reconcileTimer = null;
        }
    }
}
