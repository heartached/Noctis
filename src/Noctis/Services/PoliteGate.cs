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

        /// <summary>GitHub #283: lookups in a row cut off by a busy or broken source (0 = a complete answer).
        /// Such an entry counts for <see cref="IncompleteWaits"/>[Tries - 1] only.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int Tries { get; init; }
    }

    /// <summary>GitHub #283: how long a song whose lookup was cut off waits before it is asked again, by the
    /// number of such lookups in a row; after the last, the full <see cref="EntryLifetime"/>.</summary>
    public static readonly TimeSpan[] IncompleteWaits = { TimeSpan.FromDays(1), TimeSpan.FromDays(3), TimeSpan.FromDays(7) };

    private TimeSpan LifetimeOf(Entry e) =>
        e.Tries <= 0 ? EntryLifetime : e.Tries <= IncompleteWaits.Length ? IncompleteWaits[e.Tries - 1] : EntryLifetime;

    /// <summary>One line of the journal: an entry recorded since the ledger file was last written whole.</summary>
    private sealed record JournalLine(Guid Id, Entry Entry);

    private static readonly JsonSerializerOptions JournalJson = new() { WriteIndented = false };

    private readonly string? _path;
    private readonly string? _journalPath;
    private readonly Func<DateTime> _now;
    private readonly Dictionary<Guid, Entry> _entries;
    // GitHub #283: entries changed since they were last written (to the journal or the whole file).
    private readonly Dictionary<Guid, Entry> _pending = new();
    private readonly object _gate = new();
    // The files as this ledger last read or wrote them: unchanged, a save need not read them back to
    // merge, and a refresh has nothing to pick up.
    private FilesStamp _stamp;
    private DateTime _lastSave;

    private readonly record struct FilesStamp((long Length, DateTime Written)? Ledger, long Journal)
    {
        public bool Missing => Ledger is null && Journal == 0;
    }

    /// <summary>Whole-file reads and writes of the ledger, journal appends and every byte written (tests, GitHub #283).
    /// Under <see cref="FileLock"/> or the constructor.</summary>
    internal int FileReads { get; private set; }
    internal int FileWrites { get; private set; }
    internal int JournalAppends { get; private set; }
    internal long BytesWritten { get; private set; }

    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(30);

    /// <summary>How long an entry counts (<see cref="MaxAge"/> unless set).</summary>
    public TimeSpan EntryLifetime { get; init; } = MaxAge;

    /// <summary>The current lookup's generation: entries an older lookup recorded do not count, so
    /// what it missed is asked again once the lookup improves (GitHub #229). Stamped on new entries.</summary>
    public int Generation { get; init; }

    /// <summary>GitHub #283: the journal is folded into the ledger file once it is this big, or a quarter of the
    /// ledger file if that is more (null). The journal of a 100,000-entry ledger is folded in every ~25,000 entries.</summary>
    internal long? JournalLimit { get; init; }

    /// <param name="path">The JSON file; null keeps it in memory only. New entries are appended to
    /// <c>path.journal</c> beside it and folded in now and then (<see cref="Compact"/>).</param>
    public BulkRunLedger(string? path, Func<DateTime>? now = null)
    {
        _path = path;
        _journalPath = path is null ? null : path + ".journal";
        _now = now ?? (() => DateTime.UtcNow);
        _stamp = Stamp();
        _entries = Load();
        if (!_stamp.Missing) FileReads++;
        _lastSave = _now();
    }

    private FilesStamp Stamp()
    {
        if (_path is null) return default;
        (long, DateTime)? ledger = null;
        long journal = 0;
        try
        {
            var info = new FileInfo(_path);
            if (info.Exists) ledger = (info.Length, info.LastWriteTimeUtc);
            var j = new FileInfo(_journalPath!);
            if (j.Exists) journal = j.Length;
        }
        catch { /* unreadable: treated as changed or missing */ }
        return new FilesStamp(ledger, journal);
    }

    /// <summary>GitHub #283: picks up what another ledger of the same file saved since this one last read
    /// or wrote it (the newer check of a song wins). One file probe when nothing changed. A long-lived
    /// ledger calls it before each run instead of reading the whole file again.</summary>
    public void Refresh()
    {
        if (_path is null) return;
        lock (FileLock)
        {
            var stamp = Stamp();
            if (stamp == _stamp) return;
            if (stamp.Missing)
            {
                // Deleted (Settings ▸ Reset Everything): forget what it held, as a fresh read would.
                lock (_gate)
                {
                    _entries.Clear();
                    _pending.Clear();
                }
                _stamp = stamp;
                return;
            }
            MergeLocked(Load());
            FileReads++;
            _stamp = stamp;
        }
    }

    private void MergeLocked(Dictionary<Guid, Entry> onDisk)
    {
        lock (_gate)
            foreach (var (id, entry) in onDisk)
                if (!_entries.TryGetValue(id, out var mine) || entry.CheckedUtc > mine.CheckedUtc)
                    _entries[id] = entry;
    }

    /// <summary>The ledger file, then its journal line by line (later lines win). A line that does not
    /// parse (the torn last line of a crash) is skipped.</summary>
    private Dictionary<Guid, Entry> Load()
    {
        var entries = new Dictionary<Guid, Entry>();
        if (_path is null) return entries;
        try
        {
            if (File.Exists(_path))
            {
                // Streamed: a big library's ledger is megabytes, read as one string it was twice that again.
                using var stream = File.OpenRead(_path);
                entries = JsonSerializer.Deserialize<Dictionary<Guid, Entry>>(stream) ?? new();
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Lyrics, "BulkLedger.LoadFailed", ex.Message);
        }
        try
        {
            if (File.Exists(_journalPath))
            {
                using var reader = new StreamReader(new FileStream(_journalPath!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                while (reader.ReadLine() is { } line)
                {
                    JournalLine? item = null;
                    try { item = JsonSerializer.Deserialize<JournalLine>(line, JournalJson); }
                    catch (JsonException) { /* a torn line */ }
                    if (item?.Entry is { } entry) entries[item.Id] = entry;
                }
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Lyrics, "BulkLedger.JournalLoadFailed", ex.Message);
        }
        return entries;
    }

    /// <summary>True when <paramref name="id"/> was checked within <see cref="MaxAge"/> and found
    /// nothing better than <paramref name="currentRank"/> (so asking again is wasted).</summary>
    public bool CheckedRecently(Guid id, int currentRank)
    {
        lock (_gate)
            return _entries.TryGetValue(id, out var e) && !e.NotLookedUp && e.Generation >= Generation
                   && _now() - e.CheckedUtc < LifetimeOf(e) && e.Rank <= currentRank;
    }

    /// <summary>
    /// GitHub #283: a background lookup of <paramref name="id"/> was cut off (a source busy, down or timing
    /// out), with <paramref name="rank"/> the best the song has. It is asked again after 1, 3, then 7 days,
    /// then monthly; the next complete answer (<see cref="Record"/>) starts the count again.
    /// </summary>
    public void RecordIncomplete(Guid id, int rank)
    {
        lock (_gate)
        {
            var tries = _entries.TryGetValue(id, out var e) && e.Tries > 0 && !e.NotLookedUp ? e.Tries + 1 : 1;
            Set(id, new Entry(_now(), rank, Generation) { Tries = tries });
        }
    }

    public void Record(Guid id, int rank)
    {
        lock (_gate)
            Set(id, new Entry(_now(), rank, Generation));
    }

    private void Set(Guid id, Entry entry)
    {
        _entries[id] = entry;
        _pending[id] = entry;
    }

    /// <summary>
    /// GitHub #283: a run passed <paramref name="id"/> because it already has timed lyrics of its own
    /// (<paramref name="rank"/> 2 or 3) that its library row does not show (a sidecar). Remembered so the
    /// daily library sweep stops queuing it, and re-reading its folder and lyrics file, every day and
    /// after every start-up. Not a lookup: <see cref="CheckedRecently"/> ignores it, and a recent lookup's
    /// entry is kept (only marked). Like every entry it lapses after <see cref="EntryLifetime"/>, from the
    /// entry's own date: then the song is queued again and its folder looked at once more.
    /// </summary>
    public void RecordHad(Guid id, int rank)
    {
        lock (_gate)
        {
            var now = _now();
            if (_entries.TryGetValue(id, out var e) && now - e.CheckedUtc < EntryLifetime)
            {
                if (e.Had == rank) return;
                Set(id, e with { Had = rank });
            }
            else Set(id, new Entry(now, 0, Generation) { Had = rank, NotLookedUp = true });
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
            if (_pending.Count == 0 || _now() - _lastSave < interval) return;
        Save();
    }

    /// <summary>
    /// Saves what changed. GitHub #283: the entries recorded since the last save are appended to the
    /// journal beside the ledger file (about 110 bytes each), not the whole file written again; the
    /// journal is folded in when it grows past <see cref="JournalLimit"/> (and by <see cref="Compact"/>).
    /// The first save of a ledger with no file writes the file. What another ledger of the same file
    /// saved meanwhile is kept (the newer check of a song wins): two runs at once each overwrote the
    /// other's entries. Nothing is written when nothing changed.
    /// </summary>
    public void Save() => Write(compact: false);

    /// <summary>Folds the journal into the ledger file (stale entries dropped) and deletes it: at the end of a
    /// whole-library pass, at shutdown, and when the journal outgrows its limit.</summary>
    public void Compact() => Write(compact: true);

    private void Write(bool compact)
    {
        if (_path is null) return;
        List<JournalLine>? lines = null;
        try
        {
            lock (FileLock)
            {
                var stamp = Stamp();
                var theirs = stamp != _stamp && !stamp.Missing;
                if (stamp.Missing && !_stamp.Missing)
                {
                    // Deleted under us (Reset Everything): only what was recorded since is kept.
                    lock (_gate)
                    {
                        _entries.Clear();
                        foreach (var (id, entry) in _pending) _entries[id] = entry;
                    }
                }
                lock (_gate)
                    if (_pending.Count == 0 && !theirs && !(compact && stamp.Journal > 0)) return;
                if (theirs)
                {
                    MergeLocked(Load());
                    FileReads++;
                }
                lock (_gate)
                {
                    lines = _pending.Select(kv => new JournalLine(kv.Key, kv.Value)).ToList();
                    _pending.Clear();
                    _lastSave = _now();
                }
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                if (stamp.Ledger is null && !theirs)
                    compact = true; // no file yet: the first save writes it whole
                else if (lines.Count > 0)
                {
                    // Pending first, even before a fold: should the fold be cut off after the file is
                    // written and before the journal is deleted, the journal's last word on each song
                    // is still the newest.
                    AppendLocked(lines);
                    var limit = JournalLimit ?? Math.Max(1 << 20, (stamp.Ledger?.Length ?? 0) / 4);
                    if (new FileInfo(_journalPath!).Length > limit) compact = true;
                }
                if (compact) CompactLocked();
                _stamp = Stamp();
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Lyrics, "BulkLedger.SaveFailed", ex.Message);
            // What was not written is written next time (unless recorded again since).
            if (lines is not null)
                lock (_gate)
                    foreach (var line in lines)
                        _pending.TryAdd(line.Id, line.Entry);
        }
    }

    private void AppendLocked(List<JournalLine> lines)
    {
        var text = new System.Text.StringBuilder();
        foreach (var line in lines)
            text.Append(JsonSerializer.Serialize(line, JournalJson)).Append('\n');
        var bytes = System.Text.Encoding.UTF8.GetBytes(text.ToString());
        using (var stream = new FileStream(_journalPath!, FileMode.Append, FileAccess.Write, FileShare.Read))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }
        JournalAppends++;
        BytesWritten += bytes.Length;
    }

    private void CompactLocked()
    {
        Dictionary<Guid, Entry> snapshot;
        lock (_gate)
        {
            var cutoff = _now() - EntryLifetime;
            snapshot = _entries.Where(kv => kv.Value.CheckedUtc >= cutoff).ToDictionary(kv => kv.Key, kv => kv.Value);
        }
        var tmp = _path + ".tmp";
        using (var stream = File.Create(tmp))
        {
            JsonSerializer.Serialize(stream, snapshot);
            BytesWritten += stream.Length;
        }
        File.Move(tmp, _path!, overwrite: true);
        try { File.Delete(_journalPath!); } catch { /* folded in again next time; its lines are not newer than the file */ }
        FileWrites++;
    }
}
