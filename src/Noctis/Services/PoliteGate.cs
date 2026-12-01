using System.Text.Json;
using System.Text.Json.Serialization;

namespace Noctis.Services;

/// <summary>
/// Pacing for one online source in a long bulk run (whole-library lyrics or animated artwork):
/// requests at least <see cref="MinInterval"/> apart, and after the source answers busy (HTTP
/// 429/503) everything waits out a back-off that doubles each time (from
/// <see cref="FirstBackoff"/> up to <see cref="MaxBackoff"/>) and resets on the next good
/// answer. After <see cref="GiveUpAfter"/> busy answers in a row the source is left alone for
/// the rest of the run. One gate is shared by every worker of a run. GitHub #228: a busy answer
/// also widens the spacing for the rest of the run (doubling, up to <see cref="MaxInterval"/>), so
/// a source that has a per-minute limit is not tripped again at the same pace; a Retry-After the
/// source sent is waited out in full.
/// </summary>
public sealed class PoliteGate
{
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly object _lock = new();
    private readonly Func<DateTime> _now;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private DateTime _next = DateTime.MinValue;
    private TimeSpan _backoff = TimeSpan.Zero;
    private int _busyInARow;
    private TimeSpan _interval;

    public PoliteGate(TimeSpan minInterval, Func<DateTime>? now = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        MinInterval = minInterval;
        _interval = minInterval;
        _now = now ?? (() => DateTime.UtcNow);
        _delay = delay ?? Task.Delay;
    }

    public TimeSpan MinInterval { get; }
    public TimeSpan FirstBackoff { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromMinutes(4);
    public int GiveUpAfter { get; init; } = 4;
    /// <summary>The widest the spacing grows to after busy answers.</summary>
    public TimeSpan MaxInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The source said busy <see cref="GiveUpAfter"/> times in a row: skip it for this run.</summary>
    public bool GaveUp => Volatile.Read(ref _busyInARow) >= GiveUpAfter;

    /// <summary>Waits for this caller's turn: the minimum spacing, and any back-off in force.</summary>
    public async Task WaitTurnAsync(CancellationToken ct)
    {
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Re-read after each wait: a busy answer meanwhile pushes the next turn further out.
            while (true)
            {
                TimeSpan wait;
                lock (_lock)
                {
                    wait = _next - _now();
                    if (wait <= TimeSpan.Zero)
                    {
                        _next = _now() + _interval;
                        return;
                    }
                }
                await _delay(wait, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>The source answered busy: back off before anyone asks it again — at least
    /// <paramref name="retryAfter"/> when it said how long. A wait longer than <see cref="MaxBackoff"/>
    /// leaves the source alone for now (<see cref="GaveUp"/>) rather than holding every song up.</summary>
    public void ReportBusy(TimeSpan? retryAfter = null)
    {
        lock (_lock)
        {
            _busyInARow++;
            _backoff = _backoff == TimeSpan.Zero ? FirstBackoff : TimeSpan.FromTicks(Math.Min(_backoff.Ticks * 2, MaxBackoff.Ticks));
            var wait = retryAfter is { } asked && asked > _backoff ? asked : _backoff;
            if (wait > MaxBackoff) _busyInARow = Math.Max(_busyInARow, GiveUpAfter);
            var until = _now() + wait;
            if (until > _next) _next = until;
            if (_interval < MaxInterval)
                _interval = TimeSpan.FromTicks(Math.Min(Math.Max(_interval.Ticks, 1) * 2, MaxInterval.Ticks));
        }
    }

    /// <summary>
    /// A later pass over the songs the source was busy for (GitHub #228): a source left alone is
    /// asked again, unless the wait it asked for is still longer than <see cref="MaxBackoff"/>. The
    /// widened spacing stays.
    /// </summary>
    public void Reset()
    {
        lock (_lock)
        {
            if (_next - _now() > MaxBackoff) return;
            _busyInARow = 0;
            _backoff = TimeSpan.Zero;
        }
    }

    /// <summary>The source answered (found or not): the back-off is over.</summary>
    public void ReportOk()
    {
        lock (_lock)
        {
            _busyInARow = 0;
            _backoff = TimeSpan.Zero;
        }
    }

    /// <summary>The back-off the next busy answer would start from (tests).</summary>
    internal TimeSpan CurrentBackoff { get { lock (_lock) return _backoff; } }

    /// <summary>The spacing in force now (tests).</summary>
    internal TimeSpan CurrentInterval { get { lock (_lock) return _interval; } }
}

/// <summary>
/// What a bulk run already looked up, so a stopped or interrupted whole-library run picks up
/// where it left off and a second run doesn't ask the servers about the same songs again. Keyed
/// by track (or album) id: when it was checked and the best it found. An entry older than
/// <see cref="MaxAge"/> is looked up again (sources gain lyrics and loops over time).
/// </summary>
public sealed class BulkRunLedger
{
    /// <param name="Generation">The lookup logic that made the check (<see cref="BulkRunLedger.Generation"/>);
    /// 0 in files written before it existed.</param>
    public sealed record Entry(DateTime CheckedUtc, int Rank, int Generation = 0)
    {
        /// <summary>GitHub #283: the timed lyrics the song already had of its own when a run passed it
        /// (a sidecar the library row does not know about; 2 line-synced, 3 word-synced), else 0.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int Had { get; init; }

        /// <summary>The run passed the song for <see cref="Had"/> without asking a source: not a lookup.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool NotLookedUp { get; init; }
    }

    private readonly string? _path;
    private readonly Func<DateTime> _now;
    private readonly Dictionary<Guid, Entry> _entries;
    private readonly object _gate = new();
    // The file as this ledger last read or wrote it (length, write time): unchanged, a save need not
    // read it back to merge, and a refresh has nothing to pick up.
    private (long Length, DateTime Written)? _fileStamp;
    private bool _dirty;
    private DateTime _lastSave;

    /// <summary>Whole-file reads and writes of the ledger so far (tests, GitHub #283). Under <see cref="FileLock"/> or the constructor.</summary>
    internal int FileReads { get; private set; }
    internal int FileWrites { get; private set; }

    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);

    /// <summary>How long an entry counts (<see cref="MaxAge"/> unless set).</summary>
    public TimeSpan EntryLifetime { get; init; } = MaxAge;

    /// <summary>The current lookup's generation: entries an older lookup recorded do not count, so
    /// what it missed is asked again once the lookup improves (GitHub #229). Stamped on new entries.</summary>
    public int Generation { get; init; }

    /// <param name="path">The JSON file; null keeps it in memory only.</param>
    public BulkRunLedger(string? path, Func<DateTime>? now = null)
    {
        _path = path;
        _now = now ?? (() => DateTime.UtcNow);
        var stamp = Stamp(path);
        _entries = Load(path);
        if (stamp is not null) FileReads++;
        _fileStamp = stamp;
        _lastSave = _now();
    }

    private static (long Length, DateTime Written)? Stamp(string? path)
    {
        try
        {
            if (path is null) return null;
            var info = new FileInfo(path);
            return info.Exists ? (info.Length, info.LastWriteTimeUtc) : null;
        }
        catch { return null; }
    }

    /// <summary>GitHub #283: picks up what another ledger of the same file saved since this one last read
    /// or wrote it (the newer check of a song wins). One file probe when nothing changed. A long-lived
    /// ledger calls it before each run instead of reading the whole file again.</summary>
    public void Refresh()
    {
        if (_path is null) return;
        lock (FileLock)
        {
            var stamp = Stamp(_path);
            if (stamp == _fileStamp) return;
            if (stamp is null)
            {
                // Deleted (Settings ▸ Reset Everything): forget what it held, as a fresh read would.
                lock (_gate)
                {
                    _entries.Clear();
                    _dirty = false;
                }
                _fileStamp = null;
                return;
            }
            var onDisk = Load(_path);
            FileReads++;
            lock (_gate)
            {
                foreach (var (id, entry) in onDisk)
                    if (!_entries.TryGetValue(id, out var mine) || entry.CheckedUtc > mine.CheckedUtc)
                        _entries[id] = entry;
            }
            _fileStamp = stamp;
        }
    }

    private static Dictionary<Guid, Entry> Load(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
            {
                // Streamed: a big library's ledger is megabytes, read as one string it was twice that again.
                using var stream = File.OpenRead(path);
                return JsonSerializer.Deserialize<Dictionary<Guid, Entry>>(stream) ?? new();
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Lyrics, "BulkLedger.LoadFailed", ex.Message);
        }
        return new();
    }

    /// <summary>True when <paramref name="id"/> was checked within <see cref="MaxAge"/> and found
    /// nothing better than <paramref name="currentRank"/> (so asking again is wasted).</summary>
    public bool CheckedRecently(Guid id, int currentRank)
    {
        lock (_gate)
            return _entries.TryGetValue(id, out var e) && !e.NotLookedUp && e.Generation >= Generation
                   && _now() - e.CheckedUtc < EntryLifetime && e.Rank <= currentRank;
    }

    public void Record(Guid id, int rank)
    {
        lock (_gate)
        {
            _entries[id] = new Entry(_now(), rank, Generation);
            _dirty = true;
        }
    }

    /// <summary>
    /// GitHub #283: a run passed <paramref name="id"/> because it already has timed lyrics of its own
    /// (<paramref name="rank"/> 2 or 3) that its library row does not show (a sidecar). Remembered so the
    /// daily library sweep stops queuing it, and re-reading its folder and lyrics file, every day and
    /// after every start-up. Not a lookup: <see cref="CheckedRecently"/> ignores it, and a recent lookup's
    /// entry is kept (only marked).
    /// </summary>
    public void RecordHad(Guid id, int rank)
    {
        lock (_gate)
        {
            var now = _now();
            if (_entries.TryGetValue(id, out var e) && now - e.CheckedUtc < EntryLifetime)
            {
                if (e.Had == rank) return;
                _entries[id] = e with { Had = rank };
            }
            else _entries[id] = new Entry(now, 0, Generation) { Had = rank, NotLookedUp = true };
            _dirty = true;
        }
    }

    /// <summary>The song had timed lyrics of its own (<see cref="RecordHad"/>) when a run last passed it, within the entry lifetime.</summary>
    public bool HadTimedLyrics(Guid id)
    {
        lock (_gate)
            return _entries.TryGetValue(id, out var e) && e.Had >= 2 && _now() - e.CheckedUtc < EntryLifetime;
    }

    public int Count { get { lock (_gate) return _entries.Count; } }

    // Ledgers of one file in this process save one at a time.
    private static readonly object FileLock = new();

    /// <summary>GitHub #283: <see cref="Save"/> when something changed and <paramref name="interval"/> has
    /// passed since the last save. A long run used to write the whole file every 25 songs: with a big
    /// library's ledger (100,000 entries, 11 MB) that was a full read, merge and write each time.</summary>
    public void SaveIfDue(TimeSpan interval)
    {
        lock (_gate)
            if (!_dirty || _now() - _lastSave < interval) return;
        Save();
    }

    /// <summary>Writes the ledger (atomically, through a temp file); stale entries are dropped. What
    /// another ledger of the same file saved meanwhile is kept (the newer check of a song wins):
    /// two runs at once (the background lookup and Find Lyrics) each overwrote the other's entries.
    /// Nothing is written when nothing changed; the file is read back only when someone else wrote it.</summary>
    public void Save()
    {
        if (_path is null) return;
        try
        {
            lock (FileLock)
            {
                var stamp = Stamp(_path);
                var theirs = stamp is not null && stamp != _fileStamp;
                lock (_gate)
                    if (!_dirty && !theirs) return;
                var onDisk = theirs ? Load(_path) : null;
                if (theirs) FileReads++;
                Dictionary<Guid, Entry> snapshot;
                lock (_gate)
                {
                    if (onDisk is not null)
                        foreach (var (id, entry) in onDisk)
                            if (!_entries.TryGetValue(id, out var mine) || entry.CheckedUtc > mine.CheckedUtc)
                                _entries[id] = entry;
                    var cutoff = _now() - EntryLifetime;
                    snapshot = _entries.Where(kv => kv.Value.CheckedUtc >= cutoff).ToDictionary(kv => kv.Key, kv => kv.Value);
                    _dirty = false;
                    _lastSave = _now();
                }
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                var tmp = _path + ".tmp";
                using (var stream = File.Create(tmp))
                    JsonSerializer.Serialize(stream, snapshot);
                File.Move(tmp, _path, overwrite: true);
                FileWrites++;
                _fileStamp = Stamp(_path);
            }
        }
        catch (Exception ex)
        {
            lock (_gate) _dirty = true;
            DebugLogger.Warn(DebugLogger.Category.Lyrics, "BulkLedger.SaveFailed", ex.Message);
        }
    }
}
