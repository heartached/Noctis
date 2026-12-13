using System.Text.Json;
using Noctis.Helpers;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>One archived year's Wrap snapshot.</summary>
public sealed class ArchivedWrap
{
    /// <summary>Members a newer Noctis saved that this build does not know, written back
    /// unchanged so an older build sharing the data folder does not erase them (GitHub #230).</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    public int Year { get; set; }
    public WrapStats Stats { get; set; } = new();

    /// <summary>
    /// Earliest event in the log this snapshot was built from. The live log is capped
    /// (10,000 events before 10-09 2026, 250,000 since), so a user whose first Wrap open came
    /// after last year had already been partially trimmed used to have the incomplete numbers
    /// frozen as the permanent record, with nothing recorded to say so. Null for snapshots written before this
    /// field existed — those are treated as unknown coverage and never replaced silently.
    /// </summary>
    public DateTime? SourceLogStartUtc { get; set; }

    /// <summary>
    /// True when the source log reached back past the start of <see cref="Year"/>, i.e. the
    /// snapshot covers the whole year. False means the recap is partial.
    /// </summary>
    public bool IsComplete { get; set; } = true;

    /// <summary>
    /// The year's months, quarters and halves that had plays (12-05, "every month recorded"),
    /// frozen with the year so a past month stays open once the capped log trims its plays.
    /// Null on snapshots written before this field existed: the next archive pass fills it from
    /// whatever the log still holds of that year.
    /// </summary>
    public List<ArchivedPeriod>? Periods { get; set; }
}

/// <summary>A month, quarter or half of an archived year (<see cref="ArchivedWrap.Periods"/>).</summary>
public sealed class ArchivedPeriod
{
    /// <summary>Members a newer Noctis saved that this build does not know (GitHub #230).</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    [System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<WrapPeriodKind>))]
    public WrapPeriodKind Kind { get; set; }
    /// <summary>First local day of the period.</summary>
    public DateTime Start { get; set; }
    public WrapStats Stats { get; set; } = new();
    /// <summary>False when the log this was built from started inside the period.</summary>
    public bool IsComplete { get; set; } = true;
}

public interface IWrapArchiveService
{
    /// <summary>Archived years, newest first.</summary>
    IReadOnlyList<int> ArchivedYears { get; }

    WrapStats? GetYear(int year);

    /// <summary>
    /// False when the snapshot for <paramref name="year"/> was built from a play log that
    /// had already been trimmed past the start of that year, so the recap is incomplete.
    /// True for unarchived and unknown-coverage years.
    /// </summary>
    bool IsYearComplete(int year);

    /// <summary>The saved recap of a finished period: a year, or a month, quarter or half of a
    /// saved year. Null when none was saved (weeks and all time never are). The default knows
    /// years only (test doubles).</summary>
    WrapStats? GetPeriod(WrapPeriod period) =>
        period.Kind == WrapPeriodKind.Year ? GetYear(period.Start.Year) : null;

    /// <summary>False when the saved recap of <paramref name="period"/> was built from a log that
    /// started inside it. True for periods not saved.</summary>
    bool IsPeriodComplete(WrapPeriod period) =>
        period.Kind != WrapPeriodKind.Year || IsYearComplete(period.Start.Year);

    /// <summary>First days of the saved periods of <paramref name="kind"/>, newest first.</summary>
    IReadOnlyList<DateTime> ArchivedStarts(WrapPeriodKind kind) => kind == WrapPeriodKind.Year
        ? ArchivedYears.Select(y => new DateTime(y, 1, 1)).ToArray()
        : Array.Empty<DateTime>();

    /// <summary>Freeze any completed past year that has play data but isn't archived yet,
    /// with its months, quarters and halves, before the capped play log trims those events away.</summary>
    void EnsureArchived(IReadOnlyList<PlayHistoryEvent> events,
                        IReadOnlyDictionary<Guid, Track> tracksById, int currentYear);

    /// <summary>
    /// Plays logged between <paramref name="fromUtc"/> and <paramref name="toUtc"/> were removed
    /// from the log (play history: remove a play, a day, everything). Every saved year, month,
    /// quarter and half that overlaps the range is built again from <paramref name="events"/>
    /// (the log after the removal), or dropped when no play of it is left, so Wrap stops counting
    /// the removed plays. A period the capped log had already partly trimmed keeps only what the
    /// log still holds (and says it is partial). The default does nothing (test doubles).
    /// </summary>
    /// <param name="onlyIfLogCovers">Plays that came in from a linked computer: a saved year the
    /// log no longer holds from its first day is left as it is (rebuilding it from a trimmed log
    /// would drop the plays only the snapshot still has).</param>
    void PlaysRemoved(DateTime fromUtc, DateTime toUtc, IReadOnlyList<PlayHistoryEvent> events,
        IReadOnlyDictionary<Guid, Track> tracksById, bool onlyIfLogCovers = false) { }

    /// <summary>Forgets every archived year and deletes the file (Settings › Reset Everything).
    /// The default does nothing (test doubles).</summary>
    void Clear() { }

    /// <summary>The days saved before the capped play log trimmed them (<see cref="ArchiveDays"/>),
    /// oldest first: what a week, or any period, the log no longer holds is built from
    /// (<see cref="WrapStatsBuilder.Build(IReadOnlyList{PlayHistoryEvent}, IReadOnlyDictionary{Guid, Track}, WrapPeriod, DateTime?, IReadOnlyList{WrapDay}?)"/>).
    /// The default has none (test doubles).</summary>
    IReadOnlyList<WrapDay> Days => Array.Empty<WrapDay>();

    /// <summary>Which of <paramref name="dates"/> (local) are not saved yet. The default: none (test doubles).</summary>
    IReadOnlyList<DateTime> MissingDays(IEnumerable<DateTime> dates) => Array.Empty<DateTime>();

    /// <summary>
    /// Saves <paramref name="dates"/> (local days) from <paramref name="log"/>, the log as it was
    /// before the cap trimmed them: per day, the plays and listening time, the short plays, plays
    /// per hour and plays per song. A day already saved is kept as it is. The default does nothing
    /// (test doubles).
    /// </summary>
    void ArchiveDays(IReadOnlyList<PlayHistoryEvent> log, IReadOnlyDictionary<Guid, Track> tracksById, IReadOnlyCollection<DateTime> dates) { }

    /// <summary>
    /// <paramref name="removed"/> left the log (play history's remove, or a linked computer's), which
    /// is now <paramref name="events"/>. A saved day they were on (a day the cap had trimmed part
    /// of, its other plays still in the log) takes them out: plays, minutes, short plays, plays per
    /// hour and per song. The default does nothing (test doubles).
    /// </summary>
    void PlaysLeftSavedDays(IReadOnlyList<PlayHistoryEvent> removed, IReadOnlyList<PlayHistoryEvent> events,
        IReadOnlyDictionary<Guid, Track> tracksById) { }
}

/// <summary>
/// JSON-file-backed archive of yearly Wrap recaps under the Noctis data directory.
/// The live play log is capped (PlayHistoryService.MaxEvents), so finished years are
/// snapshotted here to survive long-term, with their months, quarters and halves. Weeks are
/// not (their first day follows the UI language): the days the cap trims are saved instead, one
/// record per day in wrap_archive.days.json (<see cref="ArchiveDays"/>), and a week the log no
/// longer holds is built from them, whichever day it starts on. A separate file, so
/// wrap_archive.json keeps the shape every build reads.
/// </summary>
public sealed class WrapArchiveService : IWrapArchiveService
{
    private readonly object _lock = new();
    private readonly string _filePath;
    private List<ArchivedWrap>? _entries;

    private readonly string _daysPath;
    private List<WrapDay>? _days;
    private Dictionary<string, JsonElement>? _daysFileExtra;
    private HashSet<DateTime>? _dayDates;

    public WrapArchiveService(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(AppPaths.DataRoot, "wrap_archive.json");
        _daysPath = Path.ChangeExtension(_filePath, ".days.json");
    }

    public IReadOnlyList<int> ArchivedYears
    {
        get
        {
            lock (_lock)
            {
                EnsureLoaded();
                return _entries!.Select(e => e.Year).OrderByDescending(y => y).ToArray();
            }
        }
    }

    public WrapStats? GetYear(int year)
    {
        lock (_lock)
        {
            EnsureLoaded();
            return _entries!.FirstOrDefault(e => e.Year == year)?.Stats;
        }
    }

    public bool IsYearComplete(int year)
    {
        lock (_lock)
        {
            EnsureLoaded();
            return _entries!.FirstOrDefault(e => e.Year == year)?.IsComplete ?? true;
        }
    }

    public WrapStats? GetPeriod(WrapPeriod period)
    {
        if (period.Kind == WrapPeriodKind.Year) return GetYear(period.Start.Year);
        lock (_lock)
        {
            EnsureLoaded();
            return FindPeriod(period)?.Stats;
        }
    }

    public bool IsPeriodComplete(WrapPeriod period)
    {
        if (period.Kind == WrapPeriodKind.Year) return IsYearComplete(period.Start.Year);
        lock (_lock)
        {
            EnsureLoaded();
            return FindPeriod(period)?.IsComplete ?? true;
        }
    }

    public IReadOnlyList<DateTime> ArchivedStarts(WrapPeriodKind kind)
    {
        lock (_lock)
        {
            EnsureLoaded();
            if (kind == WrapPeriodKind.Year)
                return _entries!.Select(e => new DateTime(e.Year, 1, 1)).OrderByDescending(d => d).ToArray();
            return _entries!.SelectMany(e => e.Periods ?? Enumerable.Empty<ArchivedPeriod>())
                .Where(p => p.Kind == kind)
                .Select(p => p.Start)
                .Distinct()
                .OrderByDescending(d => d)
                .ToArray();
        }
    }

    private ArchivedPeriod? FindPeriod(WrapPeriod period) =>
        _entries!.FirstOrDefault(e => e.Year == period.Start.Year)?.Periods?
            .FirstOrDefault(p => p.Kind == period.Kind && p.Start == period.Start);

    public void EnsureArchived(IReadOnlyList<PlayHistoryEvent> events,
                               IReadOnlyDictionary<Guid, Track> tracksById, int currentYear)
    {
        lock (_lock)
        {
            EnsureLoaded();

            if (events.Count == 0) return;

            // How far back the live log still reaches. Everything before this was trimmed
            // by the cap, so a year whose January 1st is after this point can only be
            // snapshotted partially.
            var logStartUtc = events.Min(e => e.PlayedAtUtc);

            var pastYears = events
                .Select(e => e.PlayedAtUtc.ToLocalTime().Year)
                .Where(y => y < currentYear)
                .Distinct()
                .ToList();

            var changed = false;
            foreach (var year in pastYears)
            {
                var yearStartUtc = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Local).ToUniversalTime();
                var isComplete = logStartUtc <= yearStartUtc;

                var existing = _entries!.FirstOrDefault(e => e.Year == year);
                if (existing != null)
                {
                    // Only replace a snapshot we know to be partial, and only with one that
                    // genuinely covers more of the year (a restored play_history.json, say).
                    // Anything else — including an unknown-coverage legacy entry — is left
                    // alone: the archive is the long-term record and the live log only
                    // shrinks.
                    var improves = !existing.IsComplete
                                   && existing.SourceLogStartUtc is { } prev
                                   && logStartUtc < prev;
                    if (!improves)
                    {
                        // A year saved before months were: its months, quarters and halves
                        // once, from what the log still holds of it.
                        if (existing.Periods == null)
                        {
                            existing.Periods = BuildPeriods(events, tracksById, year, logStartUtc);
                            changed = true;
                        }
                        continue;
                    }
                }

                var stats = WrapStatsBuilder.Build(events, tracksById, year);
                if (stats.TotalPlays == 0) continue;

                var entry = new ArchivedWrap
                {
                    Year = year,
                    Stats = stats,
                    SourceLogStartUtc = logStartUtc,
                    IsComplete = isComplete,
                    Periods = BuildPeriods(events, tracksById, year, logStartUtc),
                };

                if (existing != null) _entries!.Remove(existing);
                _entries!.Add(entry);
                changed = true;
            }

            if (changed) Save();
        }
    }

    /// <summary>The finished year's months, quarters and halves that have plays in the log.</summary>
    private static List<ArchivedPeriod> BuildPeriods(IReadOnlyList<PlayHistoryEvent> events,
        IReadOnlyDictionary<Guid, Track> tracksById, int year, DateTime logStartUtc)
    {
        var periods = new List<ArchivedPeriod>();
        var yearEnd = new DateTime(year + 1, 1, 1);
        foreach (var kind in WrapPeriod.ArchivedKinds)
        {
            for (var p = new WrapPeriod(kind, new DateTime(year, 1, 1)); p.Start < yearEnd; p = p.Next)
            {
                var stats = WrapStatsBuilder.Build(events, tracksById, p, nowLocal: yearEnd);
                if (stats.TotalPlays == 0) continue;
                periods.Add(new ArchivedPeriod
                {
                    Kind = kind,
                    Start = p.Start,
                    Stats = stats,
                    IsComplete = logStartUtc <= DateTime.SpecifyKind(p.Start, DateTimeKind.Local).ToUniversalTime(),
                });
            }
        }
        return periods;
    }

    public void PlaysRemoved(DateTime fromUtc, DateTime toUtc, IReadOnlyList<PlayHistoryEvent> events,
        IReadOnlyDictionary<Guid, Track> tracksById, bool onlyIfLogCovers = false)
    {
        lock (_lock)
        {
            EnsureLoaded();
            DateTime? logStartUtc = events.Count > 0 ? events.Min(e => e.PlayedAtUtc) : null;
            bool Overlaps(DateTime startLocal, DateTime endLocal) =>
                ToUtc(startLocal) <= toUtc && ToUtc(endLocal) > fromUtc;
            bool Complete(DateTime startLocal) => logStartUtc is { } s && s <= ToUtc(startLocal);

            var changed = false;
            foreach (var entry in _entries!.ToList())
            {
                var yearStart = new DateTime(entry.Year, 1, 1);
                if (!Overlaps(yearStart, yearStart.AddYears(1))) continue;
                if (onlyIfLogCovers && !Complete(yearStart)) continue;
                changed = true;

                // Its months, quarters and halves that held removed plays.
                var periods = entry.Periods ?? new List<ArchivedPeriod>();
                foreach (var saved in periods.ToList())
                {
                    var p = new WrapPeriod(saved.Kind, saved.Start);
                    if (!Overlaps(p.Start, p.End)) continue;
                    var rebuilt = WrapStatsBuilder.Build(events, tracksById, p, nowLocal: yearStart.AddYears(1));
                    if (rebuilt.TotalPlays == 0) { periods.Remove(saved); continue; }
                    saved.Stats = rebuilt;
                    saved.IsComplete = Complete(p.Start);
                }

                var year = WrapStatsBuilder.Build(events, tracksById, entry.Year);
                if (year.TotalPlays == 0)
                {
                    _entries.Remove(entry);
                    continue;
                }
                entry.Stats = year;
                entry.SourceLogStartUtc = logStartUtc;
                entry.IsComplete = Complete(yearStart);
            }
            if (changed) Save();
        }
    }

    private static DateTime ToUtc(DateTime local) => DateTime.SpecifyKind(local, DateTimeKind.Local).ToUniversalTime();

    public void Clear()
    {
        lock (_lock)
        {
            // Held in memory once loaded, so deleting only the file kept the old years (and the
            // next archive pass wrote them back).
            _entries = new List<ArchivedWrap>();
            _days = new List<WrapDay>();
            _dayDates = new HashSet<DateTime>();
            try
            {
                File.Delete(_filePath);
                File.Delete(_daysPath);
            }
            catch (Exception ex) { DebugLogger.Error(DebugLogger.Category.Error, "WrapArchive.Clear", ex.Message); }
        }
    }

    // ── Days the capped log trimmed (weeks are built from them) ──

    public IReadOnlyList<WrapDay> Days
    {
        get
        {
            lock (_lock)
            {
                EnsureDaysLoaded();
                return _days!.ToArray();
            }
        }
    }

    public IReadOnlyList<DateTime> MissingDays(IEnumerable<DateTime> dates)
    {
        lock (_lock)
        {
            EnsureDaysLoaded();
            return dates.Select(d => d.Date).Distinct().Where(d => !_dayDates!.Contains(d)).ToList();
        }
    }

    public void ArchiveDays(IReadOnlyList<PlayHistoryEvent> log, IReadOnlyDictionary<Guid, Track> tracksById, IReadOnlyCollection<DateTime> dates)
    {
        if (dates.Count == 0 || log.Count == 0) return;
        lock (_lock)
        {
            EnsureDaysLoaded();
            var wanted = dates.Select(d => d.Date).Where(d => !_dayDates!.Contains(d)).ToHashSet();
            if (wanted.Count == 0) return;
            var added = false;
            foreach (var day in WrapStatsBuilder.DaysOf(log, tracksById, onlyDates: wanted))
            {
                if (!_dayDates!.Add(day.Date)) continue;
                _days!.Add(day);
                added = true;
            }
            if (!added) return;
            _days!.Sort((a, b) => a.Date.CompareTo(b.Date));
            SaveDays();
        }
    }

    /// <summary>
    /// The saved day keeps the plays the log no longer holds, so it is not built again: what the
    /// log's part of the day gave before the removal (the log now plus the removed plays) is taken
    /// off it and what that part gives now is added. Exact but for one case: a removed play that was
    /// the first of the day still in the log lengthens the trimmed play before it, which the saved
    /// day cannot show (its minutes and short-play mark stay as saved). A song left without plays
    /// that day goes; one whose plays in the log all left keeps its saved time of last play.
    /// </summary>
    public void PlaysLeftSavedDays(IReadOnlyList<PlayHistoryEvent> removed, IReadOnlyList<PlayHistoryEvent> events,
        IReadOnlyDictionary<Guid, Track> tracksById)
    {
        if (removed.Count == 0) return;
        lock (_lock)
        {
            EnsureDaysLoaded();
            var dates = removed.Select(e => e.PlayedAtUtc.ToLocalTime().Date).Where(_dayDates!.Contains).ToHashSet();
            if (dates.Count == 0) return;
            var left = new HashSet<Guid>(events.Where(e => e?.Id is not null).Select(e => e.Id!.Value));
            var before = events.Concat(removed.Where(e => e.Id is not { } id || !left.Contains(id))).ToList();
            var was = WrapStatsBuilder.DaysOf(before, tracksById, onlyDates: dates).ToDictionary(d => d.Date);
            var now = WrapStatsBuilder.DaysOf(events, tracksById, onlyDates: dates).ToDictionary(d => d.Date);
            var changed = false;
            foreach (var day in _days!)
            {
                if (!dates.Contains(day.Date)) continue;
                was.TryGetValue(day.Date, out var w);
                now.TryGetValue(day.Date, out var n);
                if (w == null && n == null) continue;
                Apply(day, w, -1);
                Apply(day, n, +1);
                foreach (var entry in day.Tracks)
                    if (n?.Tracks.FirstOrDefault(t => SameEntry(t, entry)) is { } current) entry.LastSecond = current.LastSecond;
                day.Tracks.RemoveAll(t => t.Plays <= 0);
                changed = true;
            }
            if (changed) SaveDays();
        }
    }

    private static bool SameEntry(WrapDayTrack a, WrapDayTrack b) =>
        a.TrackId == b.TrackId && a.Title == b.Title && a.Artist == b.Artist;

    /// <summary>Adds (<paramref name="sign"/> +1) or takes off (-1) <paramref name="part"/>'s figures, never below zero.</summary>
    private static void Apply(WrapDay day, WrapDay? part, int sign)
    {
        if (part == null) return;
        day.Plays = Math.Max(0, day.Plays + sign * part.Plays);
        day.Minutes = Math.Max(0, day.Minutes + sign * part.Minutes);
        day.ShortPlays = Math.Max(0, day.ShortPlays + sign * part.ShortPlays);
        if (day.Hours is not { Length: 24 }) day.Hours = new int[24];
        for (var h = 0; h < 24 && h < part.Hours.Length; h++) day.Hours[h] = Math.Max(0, day.Hours[h] + sign * part.Hours[h]);
        foreach (var t in part.Tracks)
        {
            var entry = day.Tracks.FirstOrDefault(e => SameEntry(e, t));
            if (entry == null)
            {
                if (sign < 0) continue;
                entry = new WrapDayTrack { TrackId = t.TrackId, Title = t.Title, Artist = t.Artist, LastSecond = t.LastSecond };
                day.Tracks.Add(entry);
            }
            entry.Plays = Math.Max(0, entry.Plays + sign * t.Plays);
        }
    }

    private void EnsureDaysLoaded()
    {
        if (_days != null) return;
        _days = new List<WrapDay>();
        _dayDates = new HashSet<DateTime>();
        try
        {
            if (!File.Exists(_daysPath)) return;
            var file = JsonSerializer.Deserialize<DaysFile>(File.ReadAllText(_daysPath));
            _daysFileExtra = file?.ExtensionData;
            if (file?.Days == null) return;
            var tracks = file.Tracks ?? new List<string[]>();
            foreach (var d in file.Days)
            {
                if (d == null || !DateTime.TryParseExact(d.D, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var parsed)) continue;
                // A local date, as the log's days are (PlayedAtUtc.ToLocalTime().Date).
                var date = DateTime.SpecifyKind(parsed, DateTimeKind.Local);
                if (!_dayDates.Add(date)) continue;
                var day = new WrapDay { Date = date, Plays = d.P, Minutes = d.M, ShortPlays = d.S, ExtensionData = d.ExtensionData };
                if (d.H is { Length: 24 } hours) day.Hours = hours;
                foreach (var t in d.T ?? new List<int[]>())
                {
                    if (t is not { Length: >= 3 } || t[0] < 0 || t[0] >= tracks.Count || tracks[t[0]] is not { Length: >= 3 } info) continue;
                    day.Tracks.Add(new WrapDayTrack
                    {
                        TrackId = Guid.TryParse(info[0], out var id) ? id : Guid.Empty,
                        Title = info[1] ?? string.Empty,
                        Artist = info[2] ?? string.Empty,
                        Plays = t[1],
                        LastSecond = t[2],
                    });
                }
                _days.Add(day);
            }
            _days.Sort((a, b) => a.Date.CompareTo(b.Date));
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Error, "WrapArchive.LoadDays", ex.Message);
        }
    }

    /// <summary>Compact on disk: each song (id, title, artist) once in a table, a day's songs as
    /// [table index, plays, second of the last play].</summary>
    private void SaveDays()
    {
        try
        {
            var table = new List<string[]>();
            var index = new Dictionary<(Guid, string, string), int>();
            var file = new DaysFile { ExtensionData = _daysFileExtra, Version = 1, Tracks = table, Days = new List<DayRecord>(_days!.Count) };
            foreach (var day in _days!)
            {
                var record = new DayRecord
                {
                    ExtensionData = day.ExtensionData,
                    D = day.Date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    P = day.Plays,
                    M = day.Minutes,
                    S = day.ShortPlays,
                    H = day.Hours,
                    T = new List<int[]>(day.Tracks.Count),
                };
                foreach (var t in day.Tracks)
                {
                    var key = (t.TrackId, t.Title, t.Artist);
                    if (!index.TryGetValue(key, out var i))
                    {
                        i = table.Count;
                        index[key] = i;
                        table.Add(new[] { t.TrackId.ToString("N"), t.Title, t.Artist });
                    }
                    record.T.Add(new[] { i, t.Plays, t.LastSecond });
                }
                file.Days.Add(record);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_daysPath)!);
            var tmp = _daysPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(file));
            File.Move(tmp, _daysPath, overwrite: true);
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Error, "WrapArchive.SaveDays", ex.Message);
        }
    }

    private sealed class DaysFile
    {
        [System.Text.Json.Serialization.JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }
        public int Version { get; set; }
        public List<string[]>? Tracks { get; set; }
        public List<DayRecord>? Days { get; set; }
    }

    private sealed class DayRecord
    {
        [System.Text.Json.Serialization.JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtensionData { get; set; }
        public string D { get; set; } = string.Empty;
        public int P { get; set; }
        public double M { get; set; }
        public int S { get; set; }
        public int[]? H { get; set; }
        public List<int[]>? T { get; set; }
    }

    private void EnsureLoaded()
    {
        if (_entries != null) return;
        try
        {
            if (File.Exists(_filePath))
            {
                var json = File.ReadAllText(_filePath);
                _entries = JsonSerializer.Deserialize<List<ArchivedWrap>>(json) ?? new List<ArchivedWrap>();
                return;
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Error, "WrapArchive.Load", ex.Message);
        }
        _entries = new List<ArchivedWrap>();
    }

    private void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            var tmp = _filePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_entries));
            File.Move(tmp, _filePath, overwrite: true);
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.Error, "WrapArchive.Save", ex.Message);
        }
    }
}
