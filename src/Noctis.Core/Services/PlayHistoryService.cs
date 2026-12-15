using System.Runtime.InteropServices;
using System.Text.Json;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services.Sync;

namespace Noctis.Services;

/// <summary>
/// JSON-file-backed play event log under the Noctis data directory.
/// Recording is cheap and thread-safe; disk writes are debounced and
/// run on the thread pool so playback paths never block on I/O.
///
/// On disk: play_history.json (a JSON array of events, the format every version has
/// written) plus, once the log is large, play_history.recent.json holding only the
/// events logged since play_history.json was last rewritten. A save then rewrites that
/// small tail instead of the whole log; the base file is rewritten ("compacted") every
/// <see cref="CompactAfterTailEvents"/> plays, or when an event already in it changes.
/// </summary>
public sealed class PlayHistoryService : IPlayHistoryService
{
    /// <summary>
    /// Events kept, oldest trimmed first. Was 10,000: the Statistics page, the Settings
    /// Statistics tab and the Wrap all read this log, and the owner's profiles logged
    /// 8,470 (dev) and 4,800 (main) events between June and 10-09 2026, so the current
    /// year's first months were weeks from being trimmed. At the measured ~44 plays a day
    /// 250,000 is about 15 years (a 40 MB file, ~0.2 s to load off the UI thread).
    /// </summary>
    internal const int MaxEvents = 250_000;

    /// <summary>
    /// Up to this many events a save rewrites the whole file, as before (~3 MB, a few ms),
    /// so small logs stay a single play_history.json. Past it a save writes only the tail.
    /// </summary>
    internal const int FullRewriteMaxEvents = 20_000;

    /// <summary>Tail size at which the next save folds the tail into play_history.json.</summary>
    internal const int CompactAfterTailEvents = 2_000;

    private const int SaveDebounceMs = 3_000;
    private const string TailFileName = "play_history.recent.json";
    private const string SyncFileName = "play_history.sync.json";

    private readonly object _lock = new();
    private readonly string _filePath;
    private readonly string _tailPath;
    private readonly string _syncPath;

    // Plays removed (Statistics › Play History) and device names, in play_history.sync.json:
    // what a link to another computer needs besides the plays. Replaced, never edited, on change.
    private readonly HashSet<Guid> _removedIds = new();
    private volatile IReadOnlyList<RemovedPlay> _removed = Array.Empty<RemovedPlay>();
    private volatile IReadOnlyDictionary<string, string> _deviceNames = new Dictionary<string, string>(StringComparer.Ordinal);
    private int _syncDirtyVersion;
    private int _syncCleanVersion;
    private readonly int _maxEvents;
    private Timer? _saveDebounce;

    // The live log is _buffer[_start .. _start + _count). Slots inside a published snapshot
    // are never written again: appends go past the end, trimming only advances _start, and
    // a full buffer is replaced by a new one (older snapshots keep the old array). That is
    // what lets RecordPlay publish a new snapshot without copying the log.
    private PlayHistoryEvent[]? _buffer;
    private int _start;
    private int _count;

    // Events appended since load, and how many of those play_history.json already holds.
    // The difference is the tail.
    private long _appended;
    private long _baseAppended;

    // Bumped when an event already written to play_history.json changes (a skip, a remap)
    // or the file failed to parse; the next save then rewrites it.
    private int _baseDirtyVersion;
    private int _baseCleanVersion;

    // Which play_history.json the tail on disk extends: its event count and the time of its
    // last event (PlayedAtUtc is never edited). A tail left behind by a compaction that
    // crashed before deleting it no longer matches, so it is not applied twice.
    private int _baseFileCount;
    private long _baseFileLastTicks;

    public PlayHistoryService(string? filePath = null) : this(filePath, MaxEvents) { }

    internal PlayHistoryService(string? filePath, int maxEvents)
    {
        _filePath = filePath ?? Path.Combine(AppPaths.DataRoot, "play_history.json");
        _tailPath = Path.Combine(Path.GetDirectoryName(_filePath) ?? string.Empty, TailFileName);
        _syncPath = Path.Combine(Path.GetDirectoryName(_filePath) ?? string.Empty, SyncFileName);
        _maxEvents = Math.Max(1, maxEvents);
    }

    /// <summary>
    /// Immutable snapshot of the event log, swapped on write rather than copied on read.
    ///
    /// The getter used to call EnsureLoaded (a synchronous ReadAllText + deserialize of
    /// the whole log) and then allocate a fresh full-size array via ToArray —
    /// on every access. Every caller is a UI-thread path: HomeViewModel on each debounced
    /// LibraryUpdated, StatisticsViewModel, SettingsViewModel and WrapViewModel. First
    /// access blocked the UI on disk I/O and each later one allocated a full copy.
    /// </summary>
    private volatile IReadOnlyList<PlayHistoryEvent> _snapshot = Array.Empty<PlayHistoryEvent>();

    public IReadOnlyList<PlayHistoryEvent> Events
    {
        get
        {
            // Fast path: already loaded, no lock, no copy.
            if (_loaded) return _snapshot;

            lock (_lock)
            {
                EnsureLoaded();
                return _snapshot;
            }
        }
    }

    /// <summary>
    /// Loads the log off the UI thread. Call once at startup so the first Events access
    /// doesn't pay for the read.
    /// </summary>
    public Task PreloadAsync() => Task.Run(() =>
    {
        try
        {
            lock (_lock) { EnsureLoaded(); }
        }
        catch { /* a missing/corrupt log is handled by EnsureLoaded */ }
    });

    private volatile bool _loaded;

    /// <summary>
    /// Publishes the live window. Must be called under _lock after an append. It used to
    /// copy the whole log (ToArray) on every play: 2 MB of large-object heap per track at
    /// 250,000 events.
    /// </summary>
    private void PublishSnapshot() => _snapshot = new ArraySegment<PlayHistoryEvent>(_buffer!, _start, _count);

    private int TailCount => (int)Math.Min(_appended - _baseAppended, _count);

    public void RecordPlay(Track track) => RecordPlay(track, DateTime.UtcNow);

    public void RecordPlay(Track track, Guid playlistId, string playlistName) =>
        Record(track, DateTime.UtcNow, null, playlistId, playlistName);

    public void RecordPlay(Track track, DateTime playedUtc) => Record(track, playedUtc, null, null, null);

    public void RecordPlay(Track track, DateTime playedUtc, string? device) => Record(track, playedUtc, device, null, null);

    private void Record(Track track, DateTime playedUtc, string? device, Guid? playlistId, string? playlistName)
    {
        var now = DateTime.UtcNow;
        playedUtc = playedUtc.Kind == DateTimeKind.Local ? playedUtc.ToUniversalTime() : DateTime.SpecifyKind(playedUtc, DateTimeKind.Utc);
        if (playedUtc > now) playedUtc = now;
        var e = new PlayHistoryEvent
        {
            Id = Guid.NewGuid(),
            Device = PlaySync.CleanDevice(device),
            TrackId = track.Id,
            Title = track.Title,
            Artist = track.Artist,
            PlayedAtUtc = playedUtc,
            Skipped = false,
            PlaylistId = playlistId,
            PlaylistName = playlistId == null ? null : playlistName,
        };
        // A media server's song (GitHub #268): keep its album, the song is in no library.
        if (track.SourceType is SourceType.Navidrome or SourceType.Jellyfin && track.SourceConnectionId.Length > 0)
        {
            e.ServerAlbumKey = string.IsNullOrEmpty(track.SourceAlbumId) ? null : $"{track.SourceConnectionId}:{track.SourceAlbumId}";
            e.ServerAlbumIdentity = track.AlbumId;
        }
        IReadOnlyList<PlayHistoryEvent>? trimmedFrom = null;
        lock (_lock)
        {
            EnsureLoaded();
            // At the cap the oldest play goes: the window as it is now still holds it (its slots
            // are never written again), for PlaysTrimmed.
            if (_count >= _maxEvents) trimmedFrom = new ArraySegment<PlayHistoryEvent>(_buffer!, _start, _count);
            if (_count > 0 && playedUtc < _buffer![_start + _count - 1].PlayedAtUtc)
            {
                if (!InsertInOrder(e)) trimmedFrom = null;
            }
            else
            {
                Append(e);
                _appended++;

                PublishSnapshot();
                ScheduleSave();
            }
        }
        if (trimmedFrom != null) RaisePlaysTrimmed(trimmedFrom, 1);
    }

    public event Action<IReadOnlyList<PlayHistoryEvent>, int>? PlaysTrimmed;

    private void RaisePlaysTrimmed(IReadOnlyList<PlayHistoryEvent> before, int count)
    {
        if (count <= 0 || PlaysTrimmed is not { } handler) return;
        try { handler(before, count); }
        catch (Exception ex) { DebugLogger.Error(DebugLogger.Category.Error, "PlayHistory.PlaysTrimmed", ex.Message); }
    }

    /// <summary>
    /// A play older than the newest one logged (a phone's, reported late): put in its place, so
    /// the log stays oldest first (PruneOlderThan cuts a prefix, the week and the rails read it in
    /// order). Into a new buffer, as ClearAsync does: slots inside a published snapshot are never
    /// written again. It lands inside what play_history.json holds, so the next save rewrites it.
    /// Rare (a live play appends); one copy of the log each. Under _lock. False: the play is older
    /// than every one at the cap, so it was not kept (nothing was trimmed).
    /// </summary>
    private bool InsertInOrder(PlayHistoryEvent e)
    {
        // After every event at the same time or earlier: the first one later than it.
        int lo = 0, hi = _count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (_buffer![_start + mid].PlayedAtUtc <= e.PlayedAtUtc) lo = mid + 1;
            else hi = mid;
        }
        // At the cap the oldest goes, as Append trims: a play older than all of them goes itself.
        var drop = _count >= _maxEvents ? 1 : 0;
        if (drop == 1 && lo == 0) return false;
        var next = new PlayHistoryEvent[Capacity(_count + 1 - drop)];
        Array.Copy(_buffer!, _start + drop, next, 0, lo - drop);
        next[lo - drop] = e;
        Array.Copy(_buffer!, _start + lo, next, lo - drop + 1, _count - lo);
        _buffer = next;
        _start = 0;
        _count += 1 - drop;
        _appended++;
        RewriteAfterRemoval();
        return true;
    }

    /// <summary>Adds one event, trimming the oldest at the cap. Under _lock.</summary>
    private void Append(PlayHistoryEvent e)
    {
        if (_count >= _maxEvents)
        {
            // Trim by moving the window; the slot stays as it was for older snapshots.
            _start++;
            _count--;
        }
        if (_start + _count == _buffer!.Length)
        {
            var next = new PlayHistoryEvent[Capacity(_count + 1)];
            Array.Copy(_buffer, _start, next, 0, _count);
            _buffer = next;
            _start = 0;
        }
        _buffer[_start + _count] = e;
        _count++;
    }

    /// <summary>
    /// Buffer size for <paramref name="needed"/> events: doubling while small, and at the
    /// cap a little slack so trimming copies the log once per that many plays, not per play.
    /// </summary>
    private int Capacity(int needed)
    {
        var slack = Math.Max(64, _maxEvents / 64);
        return Math.Max(needed, Math.Min(Math.Max(needed * 2, 256), _maxEvents + slack));
    }

    public void RecordSkip(Track track)
    {
        lock (_lock)
        {
            EnsureLoaded();
            // The play event was added when the track started, so it sits at
            // (or very near) the tail. Scan a short window from the end.
            var floor = Math.Max(0, _count - 25);
            for (var i = _count - 1; i >= floor; i--)
            {
                var e = _buffer![_start + i];
                if (e.TrackId == track.Id)
                {
                    // Edited in place: the snapshot's shape doesn't change, so nothing to
                    // republish. An event already in play_history.json needs it rewritten.
                    e.Skipped = true;
                    if (i < _count - TailCount) _baseDirtyVersion++;
                    ScheduleSave();
                    return;
                }
            }
        }
    }

    public void SetListened(Track track, TimeSpan listened)
    {
        var ms = Math.Max(0, (long)listened.TotalMilliseconds);
        lock (_lock)
        {
            EnsureLoaded();
            // The latest play of the track sits at (or very near) the tail, as for RecordSkip.
            var floor = Math.Max(0, _count - 25);
            for (var i = _count - 1; i >= floor; i--)
            {
                var e = _buffer![_start + i];
                if (e.TrackId != track.Id) continue;
                if (e.ListenedMs == ms) return;
                e.ListenedMs = ms;
                if (i < _count - TailCount) _baseDirtyVersion++;
                ScheduleSave();
                return;
            }
        }
    }

    public void RemapTrackIds(IReadOnlyDictionary<Guid, Guid> remap)
    {
        if (remap.Count == 0) return;
        lock (_lock)
        {
            EnsureLoaded();
            var changed = false;
            var baseEnd = _count - TailCount;
            for (var i = 0; i < _count; i++)
            {
                var e = _buffer![_start + i];
                if (remap.TryGetValue(e.TrackId, out var newId))
                {
                    e.TrackId = newId;
                    changed = true;
                    if (i < baseEnd) _baseDirtyVersion++;
                }
            }
            if (!changed) return;
            ScheduleSave();
        }
    }

    public int PruneOlderThan(DateTime cutoffUtc)
    {
        lock (_lock)
        {
            EnsureLoaded();
            // Events are logged in time order, so the old ones are a prefix.
            var drop = 0;
            while (drop < _count && _buffer![_start + drop].PlayedAtUtc < cutoffUtc) drop++;
            if (drop == 0) return 0;
            // Trims by moving the window, as Append does at the cap; older snapshots are untouched.
            _start += drop;
            _count -= drop;
            RewriteAfterRemoval();
            return drop;
        }
    }

    public Task ClearAsync()
    {
        lock (_lock)
        {
            EnsureLoaded();
            // A fresh buffer: a snapshot a reader still holds keeps the old array.
            _buffer = new PlayHistoryEvent[Capacity(1)];
            _start = 0;
            _count = 0;
            _removedIds.Clear();
            _removed = Array.Empty<RemovedPlay>();
            _deviceNames = new Dictionary<string, string>(StringComparer.Ordinal);
            _syncDirtyVersion++;
            RewriteAfterRemoval();
        }
        return FlushAsync();
    }

    // ── Removing plays and merging a linked computer's (see PlaySync) ──

    public IReadOnlyList<RemovedPlay> RemovedPlays
    {
        get
        {
            if (!_loaded) lock (_lock) EnsureLoaded();
            return _removed;
        }
    }

    public IReadOnlyDictionary<string, string> DeviceNames
    {
        get
        {
            if (!_loaded) lock (_lock) EnsureLoaded();
            return _deviceNames;
        }
    }

    public void NameDevices(IReadOnlyDictionary<string, string> names)
    {
        lock (_lock)
        {
            EnsureLoaded();
            Dictionary<string, string>? next = null;
            foreach (var (rawId, rawName) in names)
            {
                if (PlaySync.CleanDevice(rawId) is not { } id || PlaySync.CleanName(rawName) is not { } name) continue;
                if (_deviceNames.TryGetValue(id, out var known) && known == name) continue;
                next ??= new Dictionary<string, string>(_deviceNames, StringComparer.Ordinal);
                next[id] = name;
            }
            if (next is null) return;
            _deviceNames = next;
            _syncDirtyVersion++;
            ScheduleSave();
        }
    }

    /// <summary>Raised (outside the log's lock) when plays of a time span left the log (arrived
    /// false) or came in from a linked computer (arrived true). The saved Wrap periods of that
    /// span are rebuilt from it (MainWindowViewModel).</summary>
    public event Action<DateTime, DateTime, bool>? PlaysChanged;

    /// <summary>The plays that left the log, raised with <see cref="PlaysChanged"/> (outside the
    /// log's lock): a saved Wrap day still holding them takes them out (MainWindowViewModel).</summary>
    public event Action<IReadOnlyList<PlayHistoryEvent>>? PlaysLeft;

    private void RaisePlaysChanged(IReadOnlyList<PlayHistoryEvent> plays, bool arrived)
    {
        if (plays.Count > 0 && !arrived && PlaysLeft is { } left)
        {
            try { left(plays); }
            catch (Exception ex) { DebugLogger.Error(DebugLogger.Category.Error, "PlayHistory.PlaysLeft", ex.Message); }
        }
        if (plays.Count == 0 || PlaysChanged is not { } handler) return;
        DateTime from = DateTime.MaxValue, to = DateTime.MinValue;
        foreach (var e in plays)
        {
            if (e.PlayedAtUtc < from) from = e.PlayedAtUtc;
            if (e.PlayedAtUtc > to) to = e.PlayedAtUtc;
        }
        try { handler(from, to, arrived); }
        catch (Exception ex) { DebugLogger.Error(DebugLogger.Category.Error, "PlayHistory.PlaysChanged", ex.Message); }
    }

    public IReadOnlyList<PlayHistoryEvent> RemovePlays(IReadOnlyCollection<Guid> ids)
    {
        var removed = RemovePlaysCore(ids);
        RaisePlaysChanged(removed, arrived: false);
        return removed;
    }

    private IReadOnlyList<PlayHistoryEvent> RemovePlaysCore(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0) return Array.Empty<PlayHistoryEvent>();
        var wanted = ids as ISet<Guid> ?? new HashSet<Guid>(ids);
        lock (_lock)
        {
            EnsureLoaded();
            var removed = new List<PlayHistoryEvent>();
            var tombstones = new List<RemovedPlay>();
            var keep = new PlayHistoryEvent[Capacity(_count)];
            var kept = 0;
            for (var i = 0; i < _count; i++)
            {
                var e = _buffer![_start + i];
                if (e.Id is { } id && wanted.Contains(id))
                {
                    removed.Add(e);
                    tombstones.Add(new RemovedPlay(id, e.PlayedAtUtc));
                }
                else keep[kept++] = e;
            }
            if (removed.Count == 0) return Array.Empty<PlayHistoryEvent>();
            // A fresh buffer, as ClearAsync: a snapshot a reader still holds keeps the old array.
            _buffer = keep;
            _start = 0;
            _count = kept;
            AddRemoved(tombstones);
            RewriteAfterRemoval();
            return removed;
        }
    }

    public PlayMergeResult MergePlays(IReadOnlyList<PlayHistoryEvent> plays, IReadOnlyList<RemovedPlay> removed, string? ownDevice)
    {
        var result = MergePlaysCore(plays, removed, ownDevice, out var arrived, out var trimmedFrom, out var trimmed);
        if (trimmedFrom != null) RaisePlaysTrimmed(trimmedFrom, trimmed);
        RaisePlaysChanged(result.Removed, arrived: false);
        if (arrived != null) RaisePlaysChanged(arrived, arrived: true);
        return result;
    }

    private PlayMergeResult MergePlaysCore(IReadOnlyList<PlayHistoryEvent> plays, IReadOnlyList<RemovedPlay> removed, string? ownDevice,
        out List<PlayHistoryEvent>? arrived, out IReadOnlyList<PlayHistoryEvent>? trimmedFrom, out int trimmed)
    {
        arrived = null;
        trimmedFrom = null;
        trimmed = 0;
        lock (_lock)
        {
            EnsureLoaded();
            var index = new Dictionary<Guid, int>(_count);
            for (var i = 0; i < _count; i++)
                if (_buffer![_start + i].Id is { } id) index.TryAdd(id, i);

            // Removals first: a play removed on either computer stays removed.
            var drop = new HashSet<int>();
            var gone = new List<PlayHistoryEvent>();
            var tombstones = new List<RemovedPlay>();
            var tombstoneIds = new HashSet<Guid>();
            foreach (var r in removed)
            {
                if (r.Id == Guid.Empty || _removedIds.Contains(r.Id) || !tombstoneIds.Add(r.Id)) continue;
                tombstones.Add(r);
                if (index.TryGetValue(r.Id, out var i) && drop.Add(i)) gone.Add(_buffer![_start + i]);
            }

            var added = new List<PlayHistoryEvent>();
            var fresh = new HashSet<Guid>();
            var updated = 0;
            var baseEnd = _count - TailCount;
            foreach (var p in plays)
            {
                if (p?.Id is not { } id || id == Guid.Empty || _removedIds.Contains(id)) continue;
                if (tombstoneIds.Contains(id)) continue;
                if (index.TryGetValue(id, out var i))
                {
                    if (drop.Contains(i)) continue;
                    // The same play: a skip and a longer listening time only ever add up.
                    var e = _buffer![_start + i];
                    var changed = false;
                    if (p.Skipped && !e.Skipped) { e.Skipped = true; changed = true; }
                    if (p.ListenedMs is { } ms && (e.ListenedMs is not { } had || ms > had)) { e.ListenedMs = ms; changed = true; }
                    if (!changed) continue;
                    updated++;
                    if (i < baseEnd) _baseDirtyVersion++;
                    continue;
                }
                if (!fresh.Add(id)) continue;
                if (ownDevice is not null && string.Equals(p.Device, ownDevice, StringComparison.Ordinal)) p.Device = null;
                p.PlayedAtUtc = p.PlayedAtUtc.Kind == DateTimeKind.Utc ? p.PlayedAtUtc : DateTime.SpecifyKind(p.PlayedAtUtc.ToUniversalTime(), DateTimeKind.Utc);
                added.Add(p);
            }

            if (tombstones.Count > 0) AddRemoved(tombstones);
            if (added.Count == 0 && drop.Count == 0)
            {
                if (updated > 0 || tombstones.Count > 0) ScheduleSave();
                return updated == 0 ? PlayMergeResult.None : new PlayMergeResult(0, updated, Array.Empty<PlayHistoryEvent>());
            }

            // The log stays oldest first: the kept events and the new ones merged by time (a play
            // at the same time as one already here goes after it). At the cap the oldest go.
            added.Sort((a, b) => a.PlayedAtUtc.CompareTo(b.PlayedAtUtc));
            ShareStrings(added);
            var total = _count - drop.Count + added.Count;
            var merged = new PlayHistoryEvent[total];
            int k = 0, j = 0;
            for (var i = 0; i < _count; i++)
            {
                if (drop.Contains(i)) continue;
                var e = _buffer![_start + i];
                while (j < added.Count && added[j].PlayedAtUtc < e.PlayedAtUtc) merged[k++] = added[j++];
                merged[k++] = e;
            }
            while (j < added.Count) merged[k++] = added[j++];
            var skip = Math.Max(0, total - _maxEvents);
            // The plays that count on their songs (PlaySync.Count): kept here (not trimmed at the
            // cap at once) and another computer's (this computer counted its own when it played
            // them). At the cap, a play older than every one here is one this log trimmed (its
            // play is in the count already), not a new one.
            var oldest = _count >= _maxEvents && _count > 0 ? _buffer![_start].PlayedAtUtc : DateTime.MinValue;
            var capped = skip == 0 ? null : new HashSet<PlayHistoryEvent>(merged.Take(skip), ReferenceEqualityComparer.Instance);
            var counted = added.Where(p => p.Device is not null && p.PlayedAtUtc >= oldest && capped?.Contains(p) != true).ToList();
            var next = new PlayHistoryEvent[Capacity(total - skip + 1)];
            Array.Copy(merged, skip, next, 0, total - skip);
            _buffer = next;
            _start = 0;
            _count = total - skip;
            _appended += added.Count;
            RewriteAfterRemoval();
            arrived = added;
            // The merged log before the cap took its oldest (a local array, never changed again).
            if (skip > 0) (trimmedFrom, trimmed) = (merged, skip);
            return new PlayMergeResult(added.Count, updated, gone, Counted: counted);
        }
    }

    /// <summary>Remembers removals (at most as many as the log keeps, the oldest plays' going
    /// first) for play_history.sync.json. Under _lock.</summary>
    private void AddRemoved(List<RemovedPlay> tombstones)
    {
        var list = new List<RemovedPlay>(_removed.Count + tombstones.Count);
        list.AddRange(_removed);
        foreach (var t in tombstones)
            if (_removedIds.Add(t.Id)) list.Add(t);
        if (list.Count > _maxEvents)
        {
            list.Sort((a, b) => a.PlayedAtUtc.CompareTo(b.PlayedAtUtc));
            foreach (var old in list.Take(list.Count - _maxEvents)) _removedIds.Remove(old.Id);
            list.RemoveRange(0, list.Count - _maxEvents);
        }
        _removed = list;
        _syncDirtyVersion++;
        ScheduleSave();
    }

    /// <summary>After events left the front: publish, and have the next save rewrite
    /// play_history.json (and drop the tail) instead of appending to the old base. Under _lock.</summary>
    private void RewriteAfterRemoval()
    {
        _baseAppended = _appended;
        _baseDirtyVersion++;
        PublishSnapshot();
        ScheduleSave();
    }

    public Task FlushAsync()
    {
        lock (_lock)
        {
            _saveDebounce?.Dispose();
            _saveDebounce = null;
            if (_buffer == null)
                return Task.CompletedTask;
        }
        return Task.Run(Save);
    }

    private void EnsureLoaded()
    {
        if (_buffer != null) return;

        var events = new List<PlayHistoryEvent>();
        try
        {
            if (File.Exists(_filePath))
            {
                // Streamed: ReadAllText first built the whole file as one string (80 MB of
                // UTF-16 for a 40 MB log) before parsing it.
                using var stream = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
                    1 << 16, FileOptions.SequentialScan);
                events = JsonSerializer.Deserialize<List<PlayHistoryEvent>>(stream) ?? new List<PlayHistoryEvent>();
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Error, "PlayHistory.Load", ex.Message);
            events = new List<PlayHistoryEvent>();
            _baseDirtyVersion++; // replace the unreadable file on the next save, as before
        }

        _baseFileCount = events.Count;
        _baseFileLastTicks = events.Count > 0 ? events[^1].PlayedAtUtc.Ticks : 0;

        var tail = ReadTail();
        if (tail != null)
        {
            events.AddRange(tail);
            _appended = tail.Count;
        }

        // Plays logged before plays had an id get one from their song and time: the same on every
        // load, so it need not be written now (a 250,000-play log is not rewritten for it). Any
        // save that rewrites the event writes it, and the only edit that changes the song, a
        // remap, rewrites the events it changes, so the id never moves.
        foreach (var e in events)
            if (e.Id is not { } id || id == Guid.Empty) e.Id = PlaySync.DerivedId(e.TrackId, e.PlayedAtUtc.Ticks);

        ReadSyncFile();
        ShareStrings(events);

        var keep = Math.Min(events.Count, _maxEvents);
        _buffer = new PlayHistoryEvent[Capacity(keep + 1)];
        CollectionsMarshal.AsSpan(events)[(events.Count - keep)..].CopyTo(_buffer);
        _start = 0;
        _count = keep;
        PublishSnapshot();
        _loaded = true;
    }

    /// <summary>The tail written after play_history.json, or null when there is none or it
    /// extends a different version of that file.</summary>
    private List<PlayHistoryEvent>? ReadTail()
    {
        try
        {
            if (!File.Exists(_tailPath)) return null;
            using var stream = File.OpenRead(_tailPath);
            var tail = JsonSerializer.Deserialize<TailFile>(stream);
            if (tail?.Events == null || tail.Events.Count == 0) return null;
            if (tail.BaseCount != _baseFileCount || tail.BaseLastTicks != _baseFileLastTicks)
            {
                DebugLogger.Warn(DebugLogger.Category.State, "PlayHistory.Load",
                    $"ignored {tail.Events.Count} tail events written after a different play_history.json");
                return null;
            }
            return tail.Events;
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Error, "PlayHistory.LoadTail", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// One string instance per distinct title and artist. Deserializing gives every event
    /// its own copies; the owner's 8,470 events had 1,726 distinct titles and 360 artists.
    /// </summary>
    private static void ShareStrings(List<PlayHistoryEvent> events)
    {
        var pool = new Dictionary<string, string>(StringComparer.Ordinal);
        string Share(string s)
        {
            if (string.IsNullOrEmpty(s)) return s;
            ref var slot = ref CollectionsMarshal.GetValueRefOrAddDefault(pool, s, out var exists);
            if (!exists) slot = s;
            return slot!;
        }
        foreach (var e in events)
        {
            e.Title = Share(e.Title);
            e.Artist = Share(e.Artist);
            if (e.PlaylistName != null) e.PlaylistName = Share(e.PlaylistName);
            if (e.Device != null) e.Device = Share(e.Device);
        }
    }

    /// <summary>play_history.sync.json: the plays removed and the device names. Under _lock.</summary>
    private void ReadSyncFile()
    {
        try
        {
            if (!File.Exists(_syncPath)) return;
            using var stream = File.OpenRead(_syncPath);
            var file = JsonSerializer.Deserialize<SyncFile>(stream);
            if (file == null) return;
            var removed = new List<RemovedPlay>();
            foreach (var r in file.Removed ?? new())
                if (r.Id != Guid.Empty && _removedIds.Add(r.Id)) removed.Add(new RemovedPlay(r.Id, DateTime.SpecifyKind(r.At, DateTimeKind.Utc)));
            _removed = removed;
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (id, name) in file.Devices ?? new())
                if (PlaySync.CleanDevice(id) is { } cleanId && PlaySync.CleanName(name) is { } cleanName) names[cleanId] = cleanName;
            _deviceNames = names;
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Error, "PlayHistory.LoadSync", ex.Message);
        }
    }

    private void ScheduleSave()
    {
        // Called under _lock. Debounce so rapid track changes coalesce into one write.
        _saveDebounce?.Dispose();
        _saveDebounce = new Timer(_ => Save(), null, SaveDebounceMs, Timeout.Infinite);
    }

    // Serializes concurrent Save() calls (debounce timer vs FlushAsync — Dispose
    // doesn't stop an already-running callback), which otherwise race on the
    // shared ".tmp" opened exclusively and drop one write. The state is captured
    // inside it too, so a save that started earlier can't overwrite a newer one.
    private readonly object _saveGate = new();

    private void Save()
    {
        try
        {
            lock (_saveGate)
            {
                IReadOnlyList<PlayHistoryEvent> snapshot;
                int tailCount, dirtyVersion, baseCount, syncVersion;
                long appended, baseLastTicks;
                bool full;
                IReadOnlyList<RemovedPlay> removed;
                IReadOnlyDictionary<string, string> names;
                lock (_lock)
                {
                    if (_buffer == null) return;
                    snapshot = _snapshot;
                    syncVersion = _syncDirtyVersion;
                    removed = _removed;
                    names = _deviceNames;
                    appended = _appended;
                    tailCount = TailCount;
                    dirtyVersion = _baseDirtyVersion;
                    baseCount = _baseFileCount;
                    baseLastTicks = _baseFileLastTicks;
                    full = dirtyVersion != _baseCleanVersion
                           || snapshot.Count <= FullRewriteMaxEvents
                           || tailCount >= CompactAfterTailEvents;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
                if (full)
                {
                    WriteAtomically(_filePath, snapshot);
                    lock (_lock)
                    {
                        _baseAppended = appended;
                        _baseCleanVersion = dirtyVersion;
                        _baseFileCount = snapshot.Count;
                        _baseFileLastTicks = snapshot.Count > 0 ? snapshot[^1].PlayedAtUtc.Ticks : 0;
                    }
                    // Its events are in play_history.json now. A crash before this line leaves
                    // a tail that no longer matches the file, which the next load ignores.
                    if (File.Exists(_tailPath)) File.Delete(_tailPath);
                }
                else if (tailCount > 0)
                {
                    var events = new List<PlayHistoryEvent>(tailCount);
                    for (var i = snapshot.Count - tailCount; i < snapshot.Count; i++)
                        events.Add(snapshot[i]);
                    WriteAtomically(_tailPath, new TailFile
                    {
                        BaseCount = baseCount,
                        BaseLastTicks = baseLastTicks,
                        Events = events
                    });
                }

                if (syncVersion != _syncCleanVersion)
                {
                    if (removed.Count == 0 && names.Count == 0)
                    {
                        if (File.Exists(_syncPath)) File.Delete(_syncPath);
                    }
                    else
                    {
                        WriteAtomically(_syncPath, new SyncFile
                        {
                            Removed = removed.Select(r => new SyncFile.Removal { Id = r.Id, At = r.PlayedAtUtc }).ToList(),
                            Devices = new Dictionary<string, string>(names),
                        });
                    }
                    lock (_lock) _syncCleanVersion = syncVersion;
                }
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Error, "PlayHistory.Save", ex.Message);
        }
    }

    /// <summary>Serializes straight to a temp file (no whole-log string) and swaps it in.</summary>
    private static void WriteAtomically<T>(string path, T value)
    {
        var tmp = path + ".tmp";
        using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16))
            JsonSerializer.Serialize(stream, value);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>play_history.recent.json: the events logged after play_history.json was
    /// written, and which version of that file they follow.</summary>
    private sealed class TailFile
    {
        public int BaseCount { get; set; }
        public long BaseLastTicks { get; set; }
        public List<PlayHistoryEvent> Events { get; set; } = new();
    }

    /// <summary>play_history.sync.json: plays removed (id and when they were played) and the names
    /// of the devices plays came from, by sync device id.</summary>
    private sealed class SyncFile
    {
        public List<Removal>? Removed { get; set; }
        public Dictionary<string, string>? Devices { get; set; }

        public sealed class Removal
        {
            public Guid Id { get; set; }
            public DateTime At { get; set; }
        }
    }
}
