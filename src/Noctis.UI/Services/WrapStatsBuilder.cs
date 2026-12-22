using System.Globalization;
using System.Text.Json.Serialization;
using Noctis.Localization;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>One ranked row in a Wrap top-list.</summary>
public sealed class WrapEntry
{
    public int Rank { get; init; }
    public string Name { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public int Plays { get; init; }
    /// <summary>Cover of the album or song (albums, songs); null when it has none.</summary>
    public string? ArtworkPath { get; init; }
    /// <summary>This row's share of the list's plays, 0-1 (genres: of all genre-tagged plays).</summary>
    public double Share { get; init; }

    /// <summary>Artist portrait from the app's cache, filled in when shown; never stored.</summary>
    [JsonIgnore]
    public string? ImagePath { get; set; }

    /// <summary>Bar length relative to the list's top row (0-1), for proportional bars.</summary>
    [JsonIgnore]
    public double BarFraction { get; set; }

    [JsonIgnore]
    public string PlaysLabel => WrapStatsBuilder.FormatPlays(Plays);

    [JsonIgnore]
    public string ShareLabel => $"{Share * 100:0}%";

    [JsonIgnore]
    public bool HasImage => !string.IsNullOrEmpty(ImagePath);

    [JsonIgnore]
    public bool HasArtwork => !string.IsNullOrEmpty(ArtworkPath);

    /// <summary>First letter of the name, for the placeholder portrait.</summary>
    [JsonIgnore]
    public string Initial => string.IsNullOrWhiteSpace(Name) ? "?" : char.ToUpperInvariant(Name.Trim()[0]).ToString();
}

/// <summary>One bar of the Wrap timeline (a month of a year, a day of a month, a week of a quarter…).</summary>
public sealed class WrapBucket
{
    /// <summary>First day the bucket covers (local date).</summary>
    public DateTime Start { get; init; }
    public int Plays { get; init; }
    public long Minutes { get; init; }
}

/// <summary>Computed listening recap for a period (a week, month, quarter, half, year or all time).</summary>
public sealed class WrapStats
{
    public string PeriodLabel { get; init; } = string.Empty;
    public int TotalPlays { get; init; }
    public long TotalMinutes { get; init; }
    public int UniqueTracks { get; init; }
    public int UniqueArtists { get; init; }
    public int UniqueAlbums { get; init; }
    /// <summary>Percent of resolvable plays that were lossless files (0-100).</summary>
    public double LosslessPercent { get; init; }
    /// <summary>Percent of resolvable plays that were hi-res lossless (0-100).</summary>
    public double HiResPercent { get; init; }
    public string TopGenre { get; init; } = "—";
    public IReadOnlyList<WrapEntry> TopTracks { get; init; } = Array.Empty<WrapEntry>();
    public IReadOnlyList<WrapEntry> TopArtists { get; init; } = Array.Empty<WrapEntry>();
    public IReadOnlyList<WrapEntry> TopAlbums { get; init; } = Array.Empty<WrapEntry>();
    public IReadOnlyList<WrapEntry> TopGenres { get; init; } = Array.Empty<WrapEntry>();
    /// <summary>Artwork of the most-played album, used to tint the share card.</summary>
    public string? TopAlbumArtworkPath { get; init; }

    // ── Report extras (absent from snapshots archived before the 10-09 revamp) ──

    /// <summary>True for a single month (the timeline is then per day).</summary>
    public bool IsMonth { get; init; }
    /// <summary>Plays started in each hour of the day, 0-23 (the listening clock).</summary>
    public int[] PlaysByHour { get; init; } = new int[24];
    /// <summary>Plays per month (year) or per day (month), covering the whole period.</summary>
    public IReadOnlyList<WrapBucket> Timeline { get; init; } = Array.Empty<WrapBucket>();
    /// <summary>Days with at least one play.</summary>
    public int ActiveDays { get; init; }
    /// <summary>Days the averages are taken over: the period so far, from where recording began.</summary>
    public int DaysCovered { get; init; }
    public double AverageMinutesPerDay { get; init; }
    public DateTime? MostActiveDay { get; init; }
    public int MostActiveDayPlays { get; init; }
    public long MostActiveDayMinutes { get; init; }
    /// <summary>Longest run of consecutive days with a play, inside the period.</summary>
    public int LongestStreakDays { get; init; }
    public DateTime? LongestStreakStart { get; init; }
    /// <summary>Artists first heard in this period; null when the log does not reach back
    /// before the period, so "first heard" cannot be told.</summary>
    public int? NewArtists { get; init; }
    /// <summary>Set when the play log only starts inside the period: the first day it covers.</summary>
    public DateTime? RecordedSince { get; init; }
    /// <summary>The same stretch of the previous period, when the log fully covers it.</summary>
    public WrapComparison? Previous { get; init; }
    /// <summary>Logged plays in the period that the next one cut off within
    /// <see cref="WrapStatsBuilder.MinimumPlay"/>: left out of every figure.</summary>
    public int ShortPlays { get; init; }
}

/// <summary>Totals for the matching stretch of the previous period (Sep 1-9 for Oct 1-9).</summary>
public sealed class WrapComparison
{
    public DateTime Start { get; init; }
    /// <summary>Exclusive end (local).</summary>
    public DateTime End { get; init; }
    public int Plays { get; init; }
    public long Minutes { get; init; }
}

/// <summary>
/// Builds Noctis Wrap recaps from the persistent play log. Pure computation —
/// events in, stats out — so it stays unit-testable.
/// </summary>
public static partial class WrapStatsBuilder
{
    private const int TopCount = 5;

    /// <summary>Average track length assumed for plays whose track left the library.</summary>
    internal static readonly TimeSpan FallbackTrackLength = TimeSpan.FromMinutes(3.5);

    /// <summary>
    /// A logged play the next one cut off sooner than this was never really heard, so the
    /// recap leaves it out (the 30-second rule streaming services count a play by). Noctis
    /// plays one song at a time, so the next play's start is where this one ended at the latest.
    /// The owner's log (10-09) held 8,470 plays of which 4,795 were followed by another within
    /// a second — bursts of hundreds a minute that counted as plays and as full-length minutes.
    /// </summary>
    public static readonly TimeSpan MinimumPlay = TimeSpan.FromSeconds(30);

    /// <summary>"1 play" / "2,513 plays", localized.</summary>
    public static string FormatPlays(int plays) =>
        plays == 1 ? Loc.T("Wrap.OnePlay") : Loc.T("Wrap.PlaysCount", plays.ToString("N0", Loc.Instance.Culture));

    /// <summary>A share (0-100) as a whole percent that never rounds a part away: "&lt;1%" for a
    /// sliver, "99%" for all but a sliver. Rounded plainly, 249 FLAC plays and one MP3 read
    /// "Lossless 100%" (12-19), as the Statistics page's "MP3 0%" did (owner 10-09).</summary>
    public static string FormatShare(double percent)
    {
        if (percent <= 0) return "0%";
        if (percent >= 100) return "100%";
        var rounded = Math.Round(percent);
        if (rounded <= 0) return "<1%";
        return $"{Math.Min(rounded, 99):0}%";
    }

    /// <summary>
    /// Computes the recap for a year, or a month of it. <paramref name="month"/> null = whole year.
    /// See <see cref="Build(IReadOnlyList{PlayHistoryEvent}, IReadOnlyDictionary{Guid, Track}, WrapPeriod, DateTime?)"/>.
    /// </summary>
    public static WrapStats Build(
        IReadOnlyList<PlayHistoryEvent> events,
        IReadOnlyDictionary<Guid, Track> tracksById,
        int year,
        int? month = null,
        DateTime? nowLocal = null) =>
        Build(events, tracksById, month == null
            ? new WrapPeriod(WrapPeriodKind.Year, new DateTime(year, 1, 1))
            : new WrapPeriod(WrapPeriodKind.Month, new DateTime(year, month.Value, 1)), nowLocal);

    /// <summary>
    /// Computes the recap for a period of any kind. Event timestamps are interpreted in local
    /// time, matching the Statistics page. <paramref name="nowLocal"/> (default: now) bounds an
    /// in-progress period for the daily average and the comparison with the previous period of
    /// the same kind (the same stretch of it while this one runs). All time runs from the first
    /// logged play to today and has no previous period.
    /// </summary>
    public static WrapStats Build(
        IReadOnlyList<PlayHistoryEvent> events,
        IReadOnlyDictionary<Guid, Track> tracksById,
        WrapPeriod period,
        DateTime? nowLocal = null)
    {
        var log = Chronological(events);
        var ends = new PlayEnds(log);
        var now = nowLocal ?? DateTime.Now;
        DateTime periodStart, periodEnd;
        if (period.IsAllTime)
        {
            periodStart = log.Count > 0 ? log[0].PlayedAtUtc.ToLocalTime().Date : now.Date;
            periodEnd = now.Date.AddDays(1);
        }
        else
        {
            periodStart = period.Start;
            periodEnd = period.End;
        }
        // Stored with archived snapshots: invariant, as it always was ("2026", "June 2026").
        var periodLabel = period.Kind switch
        {
            WrapPeriodKind.Year => periodStart.Year.ToString(CultureInfo.InvariantCulture),
            WrapPeriodKind.Month => periodStart.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
            _ => period.ToString(),
        };
        var isMonth = period.Kind == WrapPeriodKind.Month;

        // In-progress periods run to the end of today; finished ones to their end.
        var effectiveEnd = now < periodEnd ? now.Date.AddDays(1) : periodEnd;
        if (effectiveEnd < periodStart) effectiveEnd = periodStart;

        // All time has nothing before it to compare with: an empty previous stretch.
        var prevStart = period.IsAllTime ? periodStart : period.Previous.Start;
        var prevEnd = effectiveEnd >= periodEnd ? periodStart : prevStart + (effectiveEnd - periodStart);
        if (prevEnd > periodStart) prevEnd = periodStart;

        var resolver = new TrackResolver(tracksById);
        var artistKeys = new ArtistKeys();

        var inPeriod = new List<(PlayHistoryEvent Event, DateTime Local, Track? Track, double Minutes)>();
        var artistsBefore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var logStart = DateTime.MaxValue;
        int prevPlays = 0, shortPlays = 0;
        double prevMinutes = 0;

        for (var i = 0; i < log.Count; i++)
        {
            var e = log[i];
            var local = e.PlayedAtUtc.ToLocalTime();
            if (local < logStart) logStart = local;

            var inThisPeriod = local >= periodStart && local < periodEnd;
            if (!inThisPeriod && local >= periodStart) continue;

            // How long this play can have run: until its device's next one started (unknown for the last).
            var ran = ends.Ran(i);
            if (ran < MinimumPlay)
            {
                if (inThisPeriod) shortPlays++;
                continue;
            }

            var track = inThisPeriod || (local >= prevStart && local < prevEnd) ? resolver.Resolve(e) : null;
            var minutes = e.Skipped ? 0 : Heard(track, ran).TotalMinutes;
            if (inThisPeriod)
            {
                inPeriod.Add((e, local, track, minutes));
                continue;
            }

            var before = artistKeys.Of(e, track ?? resolver.Resolve(e));
            if (before.Length > 0)
                artistsBefore.Add(before);
            if (local >= prevStart && local < prevEnd)
            {
                prevPlays++;
                prevMinutes += minutes;
            }
        }

        if (inPeriod.Count == 0)
            return new WrapStats { PeriodLabel = periodLabel, IsMonth = isMonth, ShortPlays = shortPlays };

        double totalMinutes = 0;
        int resolvedPlays = 0, losslessPlays = 0, hiResPlays = 0;
        var byHour = new int[24];
        var days = new Dictionary<DateTime, (int Plays, double Minutes)>();
        foreach (var (e, local, track, minutes) in inPeriod)
        {
            totalMinutes += minutes;
            byHour[local.Hour]++;
            days.TryGetValue(local.Date, out var day);
            days[local.Date] = (day.Plays + 1, day.Minutes + minutes);

            if (track == null) continue;
            resolvedPlays++;
            if (track.IsLossless) losslessPlays++;
            if (track.IsHiResLossless) hiResPlays++;
        }

        // Songs: a library track by its id, a play the library can't place by its name — so
        // one song logged under its old and new id counts once.
        // A track's key is made once, not once per play.
        var trackKeys = new Dictionary<Guid, string>();
        string TrackKey(Track track)
        {
            if (!trackKeys.TryGetValue(track.Id, out var key)) trackKeys[track.Id] = key = track.Id.ToString("N");
            return key;
        }
        var trackGroups = inPeriod
            .GroupBy(x => x.Track != null
                ? TrackKey(x.Track)
                : "~" + Normalize(x.Event.Title) + "\u001f" + Normalize(x.Event.Artist))
            .ToList();
        var topTracks = trackGroups
            .Select(g => new { Plays = g.Count(), Latest = g.MaxBy(x => x.Local) })
            .OrderByDescending(x => x.Plays)
            .ThenByDescending(x => x.Latest.Local)
            .Take(TopCount)
            .Select((x, i) => new WrapEntry
            {
                Rank = i + 1,
                Name = x.Latest.Track?.Title ?? x.Latest.Event.Title,
                Subtitle = x.Latest.Track?.Artist ?? x.Latest.Event.Artist,
                Plays = x.Plays,
                ArtworkPath = x.Latest.Track?.AlbumArtworkPath,
                Share = x.Plays / (double)inPeriod.Count,
            })
            .ToList();

        var artistGroups = inPeriod
            .Select(x => artistKeys.Of(x.Event, x.Track))
            .Where(k => k.Length > 0)
            .GroupBy(k => k, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var topArtists = artistGroups
            .OrderByDescending(g => g.Count())
            .Take(TopCount)
            .Select((g, i) => new WrapEntry
            {
                Rank = i + 1,
                Name = g.Key,
                Plays = g.Count(),
                Share = g.Count() / (double)inPeriod.Count,
            })
            .ToList();

        // Albums and genres need the library track for metadata; plays it can't place drop out.
        var resolved = inPeriod.Where(x => x.Track != null).Select(x => x.Track!).ToList();

        var albumGroups = resolved
            .Where(t => Track.IsRealAlbumName(t.Album))
            .GroupBy(t => t.AlbumId)
            .OrderByDescending(g => g.Count())
            .ToList();
        var topAlbums = albumGroups
            .Take(TopCount)
            .Select((g, i) =>
            {
                var first = g.First();
                return new WrapEntry
                {
                    Rank = i + 1,
                    Name = first.Album,
                    Subtitle = string.IsNullOrWhiteSpace(first.AlbumArtist) ? first.Artist : first.AlbumArtist,
                    Plays = g.Count(),
                    ArtworkPath = AlbumCover(g),
                    Share = g.Count() / (double)resolved.Count,
                };
            })
            .ToList();

        // A play of a multi-genre track ("Rock; Pop") counts for each of its genres; shares
        // stay out of the plays that have a genre at all (GitHub #123 follow-up, 2026-10-10).
        // Split once per genre text (the separators and rules apply), not once per play.
        var splitGenres = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string[] GenresOf(string? genre)
        {
            if (string.IsNullOrWhiteSpace(genre)) return Array.Empty<string>();
            if (!splitGenres.TryGetValue(genre, out var split)) splitGenres[genre] = split = Track.SplitGenres(genre);
            return split;
        }
        var genreGroups = resolved
            .SelectMany(t => GenresOf(t.Genre))
            .GroupBy(g => g, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var taggedPlays = resolved.Count(t => !string.IsNullOrWhiteSpace(t.Genre));
        var topGenres = genreGroups
            .OrderByDescending(g => g.Count())
            .Take(TopCount)
            .Select((g, i) => new WrapEntry
            {
                Rank = i + 1,
                Name = g.Key,
                Plays = g.Count(),
                Share = g.Count() / (double)taggedPlays,
            })
            .ToList();

        // Where the averages start: the period's first day when the log reaches back past it,
        // otherwise the first day it recorded anything.
        var coverageStart = logStart < periodStart ? periodStart : logStart.Date;
        var daysCovered = Math.Max(1, (int)Math.Ceiling((effectiveEnd - coverageStart).TotalDays));

        var busiest = days.OrderByDescending(d => d.Value.Plays).ThenBy(d => d.Key).First();
        var (streak, streakStart) = LongestStreak(days.Keys);

        int? newArtists = logStart < periodStart
            ? artistGroups.Count(g => !artistsBefore.Contains(g.Key))
            : null;

        // Only when the log reaches back to the previous stretch's first day: a log that began
        // inside it would compare a partial stretch with a whole one.
        WrapComparison? previous = logStart.Date <= prevStart && prevEnd > prevStart
            ? new WrapComparison
            {
                Start = prevStart,
                End = prevEnd,
                Plays = prevPlays,
                Minutes = (long)Math.Round(prevMinutes),
            }
            : null;

        return new WrapStats
        {
            PeriodLabel = periodLabel,
            TotalPlays = inPeriod.Count,
            TotalMinutes = (long)Math.Round(totalMinutes),
            UniqueTracks = trackGroups.Count,
            UniqueArtists = artistGroups.Count,
            UniqueAlbums = albumGroups.Count,
            LosslessPercent = resolvedPlays > 0 ? losslessPlays * 100.0 / resolvedPlays : 0,
            HiResPercent = resolvedPlays > 0 ? hiResPlays * 100.0 / resolvedPlays : 0,
            TopGenre = topGenres.Count > 0 ? topGenres[0].Name : "—",
            TopTracks = topTracks,
            TopArtists = topArtists,
            TopAlbums = topAlbums,
            TopGenres = topGenres,
            TopAlbumArtworkPath = topAlbums.Count > 0 ? topAlbums[0].ArtworkPath : null,
            IsMonth = isMonth,
            PlaysByHour = byHour,
            Timeline = BuildTimeline(days, periodStart, periodEnd, TimelineStep(period.Kind, periodStart, periodEnd)),
            ActiveDays = days.Count,
            DaysCovered = daysCovered,
            AverageMinutesPerDay = totalMinutes / daysCovered,
            MostActiveDay = busiest.Key,
            MostActiveDayPlays = busiest.Value.Plays,
            MostActiveDayMinutes = (long)Math.Round(busiest.Value.Minutes),
            LongestStreakDays = streak,
            LongestStreakStart = streakStart,
            NewArtists = newArtists,
            // All time starts where the log does: say so.
            RecordedSince = coverageStart > periodStart || period.IsAllTime ? coverageStart : null,
            Previous = previous,
            ShortPlays = shortPlays,
        };
    }

    /// <summary>The song's length, or less when the next play started before it could end.</summary>
    internal static TimeSpan Heard(Track? track, TimeSpan? ran)
    {
        var length = track != null && track.Duration > TimeSpan.Zero ? track.Duration : FallbackTrackLength;
        return ran is { } r && r < length ? r : length;
    }

    /// <summary>
    /// Where each play of a log (oldest first) ended at the latest: where the next play of the
    /// same device started. A device plays one song at a time, but a phone and this computer can
    /// play at once (PlayHistoryEvent.Device): the next play in the whole log cut a play off when
    /// it was the other device's, so with both playing, plays dropped out and lost time (12-19).
    /// </summary>
    internal readonly struct PlayEnds
    {
        private readonly IReadOnlyList<PlayHistoryEvent> _log;
        // Index of the next play of the same device (-1: none); null when one device logged them all.
        private readonly int[]? _next;

        public PlayEnds(IReadOnlyList<PlayHistoryEvent> log)
        {
            _log = log;
            _next = null;
            var first = log.Count > 0 ? log[0].Device : null;
            var mixed = false;
            for (var i = 1; i < log.Count && !mixed; i++)
                mixed = !string.Equals(log[i].Device, first, StringComparison.Ordinal);
            if (!mixed) return;
            var next = new int[log.Count];
            var later = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = log.Count - 1; i >= 0; i--)
            {
                var device = log[i].Device ?? string.Empty;
                next[i] = later.TryGetValue(device, out var n) ? n : -1;
                later[device] = i;
            }
            _next = next;
        }

        /// <summary>How long play <paramref name="i"/> can have run; null for its device's last play.</summary>
        public TimeSpan? Ran(int i)
        {
            var n = _next == null ? (i + 1 < _log.Count ? i + 1 : -1) : _next[i];
            return n < 0 ? null : _log[n].PlayedAtUtc - _log[i].PlayedAtUtc;
        }
    }

    /// <summary>The log oldest first (as PlayHistoryService keeps it; sorted only if not).</summary>
    internal static IReadOnlyList<PlayHistoryEvent> Chronological(IReadOnlyList<PlayHistoryEvent> events)
    {
        DateTime? previous = null;
        foreach (var e in events)
        {
            if (previous > e.PlayedAtUtc)
                return events.OrderBy(x => x.PlayedAtUtc).ToList();
            previous = e.PlayedAtUtc;
        }
        return events;
    }

    internal static string Normalize(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant();

    /// <summary>The album's cover: the artwork most of its played tracks show (a track with
    /// its own embedded cover carries that one instead, see Track.AlbumArtworkPath).</summary>
    private static string? AlbumCover(IEnumerable<Track> tracks) =>
        tracks.Where(t => !string.IsNullOrEmpty(t.AlbumArtworkPath))
            .DistinctBy(t => t.Id)
            .GroupBy(t => t.AlbumArtworkPath!, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .Select(g => g.Key)
            .FirstOrDefault();

    /// <summary>The timeline's bar: a day for a week or a month, a week (from the period's first
    /// day) for a quarter, a month for a half or a year; all time a month, or a year once the log
    /// spans more than two years.</summary>
    internal static Func<DateTime, DateTime> TimelineStep(WrapPeriodKind kind, DateTime start, DateTime end) => kind switch
    {
        WrapPeriodKind.Week or WrapPeriodKind.Month => d => d.AddDays(1),
        WrapPeriodKind.Quarter => d => d.AddDays(7),
        WrapPeriodKind.AllTime when start.AddYears(2) < end => d => d.AddYears(1),
        _ => d => d.AddMonths(1),
    };

    private static IReadOnlyList<WrapBucket> BuildTimeline(
        Dictionary<DateTime, (int Plays, double Minutes)> days, DateTime start, DateTime end, Func<DateTime, DateTime> step)
    {
        // A month or a year bar of all time starts on the first of its month or year.
        if (step(start) == start.AddYears(1)) start = new DateTime(start.Year, 1, 1);
        else if (step(start) == start.AddMonths(1)) start = new DateTime(start.Year, start.Month, 1);
        var buckets = new List<WrapBucket>();
        for (var b = start; b < end; b = step(b))
        {
            var bucketEnd = step(b);
            // A quarter's weeks leave a day or two at its end (92 days): those join the last
            // week rather than stand as a short bar that reads as a drop.
            if (bucketEnd < end && step(bucketEnd) > end && (end - bucketEnd).TotalDays <= 3) bucketEnd = end;
            int plays = 0;
            double minutes = 0;
            foreach (var (day, value) in days)
            {
                if (day < b || day >= bucketEnd) continue;
                plays += value.Plays;
                minutes += value.Minutes;
            }
            buckets.Add(new WrapBucket { Start = b, Plays = plays, Minutes = (long)Math.Round(minutes) });
            if (bucketEnd >= end) break;
        }
        return buckets;
    }

    private static (int Days, DateTime? Start) LongestStreak(IEnumerable<DateTime> activeDays)
    {
        var sorted = activeDays.OrderBy(d => d).ToList();
        if (sorted.Count == 0) return (0, null);
        int best = 1, run = 1;
        DateTime bestStart = sorted[0], runStart = sorted[0];
        for (var i = 1; i < sorted.Count; i++)
        {
            if ((sorted[i] - sorted[i - 1]).Days == 1) run++;
            else { run = 1; runStart = sorted[i]; }
            if (run > best) { best = run; bestStart = runStart; }
        }
        return (best, bestStart);
    }

    /// <summary>
    /// Finds the library track behind a logged play. By id first; a play whose id the library
    /// no longer has falls back to its logged title + artist. Track ids are hashes of the file
    /// path (LibraryService.ComputeFileId), so moving or re-adding the library gives every
    /// track a new id while the log keeps the old one — without the fallback, every play from
    /// before the move dropped out of albums, genres, quality and minutes.
    /// </summary>
    /// <summary>
    /// The artist a counted play is credited to, by the name the Artists page files the song
    /// under: the first artist of the library track's credit as it is tagged now (the Settings
    /// separators and kept-together names, <see cref="Track.PrimaryArtist"/>); the logged credit's
    /// first artist only for a play the library can't place. The logged text alone kept a
    /// retagged song's old plays under its old credit ("Juice WRLD &amp; Marshmello" beside
    /// "Juice WRLD", 12-19). One instance per build: a logged credit is parsed once.
    /// </summary>
    internal sealed class ArtistKeys
    {
        private readonly Dictionary<string, string> _byCredit = new(StringComparer.Ordinal);

        /// <summary>The name, or "" when the play names no artist.</summary>
        public string Of(PlayHistoryEvent e, Track? track)
        {
            if (track != null)
            {
                var primary = track.PrimaryArtist.Trim();
                if (primary.Length > 0) return primary;
            }
            if (string.IsNullOrWhiteSpace(e.Artist)) return string.Empty;
            if (!_byCredit.TryGetValue(e.Artist, out var key)) _byCredit[e.Artist] = key = Track.GetPrimaryArtist(e.Artist).Trim();
            return key;
        }
    }

    internal sealed class TrackResolver
    {
        private readonly IReadOnlyDictionary<Guid, Track> _byId;
        private Dictionary<string, Track>? _byName;
        private readonly Dictionary<Guid, Track?> _resolvedMisses = new();

        public TrackResolver(IReadOnlyDictionary<Guid, Track> byId) => _byId = byId;

        public Track? Resolve(PlayHistoryEvent e)
        {
            if (_byId.TryGetValue(e.TrackId, out var track)) return track;
            if (_resolvedMisses.TryGetValue(e.TrackId, out var cached)
                && (cached == null || Key(cached.Title, cached.Artist) == Key(e.Title, e.Artist)))
                return cached;

            _byName ??= BuildNameIndex();
            _byName.TryGetValue(Key(e.Title, e.Artist), out var match);
            _resolvedMisses[e.TrackId] = match;
            return match;
        }

        private static string Key(string? title, string? artist) => Normalize(title) + "\u001f" + Normalize(artist);

        private Dictionary<string, Track> BuildNameIndex()
        {
            var index = new Dictionary<string, Track>(StringComparer.Ordinal);
            foreach (var t in _byId.Values)
            {
                if (string.IsNullOrWhiteSpace(t.Title)) continue;
                var key = Key(t.Title, t.Artist);
                if (!index.TryGetValue(key, out var held) || IsBetterMatch(t, held))
                    index[key] = t;
            }
            return index;
        }

        /// <summary>Several copies of a song (single and album): credit the album, then the
        /// bigger release, then a stable path order so the pick never changes between runs.</summary>
        private static bool IsBetterMatch(Track candidate, Track held)
        {
            var a = Track.IsRealAlbumName(candidate.Album);
            var b = Track.IsRealAlbumName(held.Album);
            if (a != b) return a;
            if (candidate.TrackCount != held.TrackCount) return candidate.TrackCount > held.TrackCount;
            return string.CompareOrdinal(candidate.FilePath, held.FilePath) < 0;
        }
    }
}
