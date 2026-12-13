using System.Globalization;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// One local day of plays as a Wrap recap reads it, saved (<see cref="WrapArchiveService"/>) before
/// the capped play log trims the day, so a week (whose first day follows the UI language) or any
/// other period can still be built from it. Only what a recap needs: the plays that count, their
/// listening time, the plays left out as too short, plays per hour and plays per song.
/// </summary>
public sealed class WrapDay
{
    /// <summary>Members a newer Noctis saved with the day that this build does not know, written
    /// back unchanged (GitHub #230).</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>The local date.</summary>
    public DateTime Date { get; set; }
    /// <summary>Plays that count (not cut off by the next one within <see cref="WrapStatsBuilder.MinimumPlay"/>).</summary>
    public int Plays { get; set; }
    public double Minutes { get; set; }
    public int ShortPlays { get; set; }
    /// <summary>Plays started in each hour, 0-23.</summary>
    public int[] Hours { get; set; } = new int[24];
    /// <summary>Plays per song as logged (id, title, artist), in the order of each one's first play that day.</summary>
    public List<WrapDayTrack> Tracks { get; set; } = new();
}

/// <summary>A song's plays on a <see cref="WrapDay"/>, under the id, title and artist the log has.</summary>
public sealed class WrapDayTrack
{
    public Guid TrackId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public int Plays { get; set; }
    /// <summary>Second of the day of its last play (the newer song first on a tie in the top songs).</summary>
    public int LastSecond { get; set; }
}

public static partial class WrapStatsBuilder
{
    /// <summary>
    /// The log's days before <paramref name="beforeDate"/> (local; null: all) as <see cref="WrapDay"/>,
    /// by the rules <see cref="Build(IReadOnlyList{PlayHistoryEvent}, IReadOnlyDictionary{Guid, Track}, WrapPeriod, DateTime?)"/>
    /// counts plays and minutes. Only <paramref name="onlyDates"/> when given.
    /// </summary>
    public static List<WrapDay> DaysOf(IReadOnlyList<PlayHistoryEvent> events, IReadOnlyDictionary<Guid, Track> tracksById,
        DateTime? beforeDate = null, IReadOnlySet<DateTime>? onlyDates = null)
    {
        var log = Chronological(events);
        var resolver = new TrackResolver(tracksById);
        var days = new Dictionary<DateTime, (WrapDay Day, Dictionary<(Guid, string, string), WrapDayTrack> Entries)>();
        var order = new List<WrapDay>();
        for (var i = 0; i < log.Count; i++)
        {
            var e = log[i];
            var local = e.PlayedAtUtc.ToLocalTime();
            var date = local.Date;
            if (beforeDate is { } before && date >= before) continue;
            if (onlyDates != null && !onlyDates.Contains(date)) continue;
            if (!days.TryGetValue(date, out var slot))
            {
                slot = (new WrapDay { Date = date }, new Dictionary<(Guid, string, string), WrapDayTrack>());
                days[date] = slot;
                order.Add(slot.Day);
            }
            var day = slot.Day;
            TimeSpan? ran = i + 1 < log.Count ? log[i + 1].PlayedAtUtc - e.PlayedAtUtc : null;
            if (ran < MinimumPlay)
            {
                day.ShortPlays++;
                continue;
            }
            var track = resolver.Resolve(e);
            day.Plays++;
            day.Minutes += e.Skipped ? 0 : Heard(track, ran).TotalMinutes;
            day.Hours[local.Hour]++;
            var key = (e.TrackId, e.Title ?? string.Empty, e.Artist ?? string.Empty);
            if (!slot.Entries.TryGetValue(key, out var entry))
            {
                entry = new WrapDayTrack { TrackId = e.TrackId, Title = key.Item2, Artist = key.Item3 };
                slot.Entries[key] = entry;
                day.Tracks.Add(entry);
            }
            entry.Plays++;
            entry.LastSecond = (int)local.TimeOfDay.TotalSeconds;
        }
        order.Sort((a, b) => a.Date.CompareTo(b.Date));
        return order;
    }

    /// <summary>
    /// <see cref="Build(IReadOnlyList{PlayHistoryEvent}, IReadOnlyDictionary{Guid, Track}, WrapPeriod, DateTime?)"/>
    /// with the days saved before the log trimmed them (<paramref name="savedDays"/>): a day the log
    /// no longer holds whole (before its first day, or that day itself when saved) comes from the
    /// saved one, every other day from the log (the days before the period too: the artists heard
    /// before it, where the recording began). A period after which no saved day lies is built from
    /// the log alone, as before. All time is always built from the log.
    /// </summary>
    public static WrapStats Build(IReadOnlyList<PlayHistoryEvent> events, IReadOnlyDictionary<Guid, Track> tracksById,
        WrapPeriod period, DateTime? nowLocal, IReadOnlyList<WrapDay>? savedDays)
    {
        if (period.IsAllTime || savedDays is not { Count: > 0 }) return Build(events, tracksById, period, nowLocal);
        var log = Chronological(events);
        DateTime? logFirst = log.Count > 0 ? log[0].PlayedAtUtc.ToLocalTime().Date : null;
        bool Saved(WrapDay d) => d.Date < period.End && (logFirst is not { } first || d.Date <= first);
        if (!savedDays.Any(Saved)) return Build(events, tracksById, period, nowLocal);

        var saved = savedDays.Where(Saved).ToList();
        var savedDates = saved.Select(d => d.Date).ToHashSet();
        var days = saved.Concat(DaysOf(log, tracksById, period.End).Where(d => !savedDates.Contains(d.Date)))
            .OrderBy(d => d.Date).ToList();
        return BuildFromDays(days, tracksById, period, nowLocal ?? DateTime.Now);
    }

    /// <summary>The recap of <paramref name="period"/> from whole days (oldest first): the same
    /// figures, lists and order as the log's own build.</summary>
    private static WrapStats BuildFromDays(List<WrapDay> days, IReadOnlyDictionary<Guid, Track> tracksById, WrapPeriod period, DateTime now)
    {
        var periodStart = period.Start;
        var periodEnd = period.End;
        var periodLabel = period.Kind switch
        {
            WrapPeriodKind.Year => periodStart.Year.ToString(CultureInfo.InvariantCulture),
            WrapPeriodKind.Month => periodStart.ToString("MMMM yyyy", CultureInfo.InvariantCulture),
            _ => period.ToString(),
        };
        var isMonth = period.Kind == WrapPeriodKind.Month;
        var effectiveEnd = now < periodEnd ? now.Date.AddDays(1) : periodEnd;
        if (effectiveEnd < periodStart) effectiveEnd = periodStart;
        var prevStart = period.Previous.Start;
        var prevEnd = effectiveEnd >= periodEnd ? periodStart : prevStart + (effectiveEnd - periodStart);
        if (prevEnd > periodStart) prevEnd = periodStart;

        var resolver = new TrackResolver(tracksById);
        var primaryArtists = new Dictionary<string, string>(StringComparer.Ordinal);
        string PrimaryArtistKey(string artist)
        {
            if (!primaryArtists.TryGetValue(artist, out var primary))
            {
                primary = Track.GetPrimaryArtist(artist).Trim();
                primaryArtists[artist] = primary;
            }
            return primary;
        }

        var logStart = days.Count > 0 ? days[0].Date : DateTime.MaxValue;
        var inPeriod = new List<WrapDay>();
        var artistsBefore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int prevPlays = 0, shortPlays = 0;
        double prevMinutes = 0;
        foreach (var day in days)
        {
            if (day.Date >= periodEnd) continue;
            if (day.Date >= periodStart)
            {
                shortPlays += day.ShortPlays;
                if (day.Plays > 0) inPeriod.Add(day);
                continue;
            }
            foreach (var entry in day.Tracks)
                if (!string.IsNullOrWhiteSpace(entry.Artist)) artistsBefore.Add(PrimaryArtistKey(entry.Artist));
            if (day.Date >= prevStart && day.Date < prevEnd)
            {
                prevPlays += day.Plays;
                prevMinutes += day.Minutes;
            }
        }

        if (inPeriod.Count == 0)
            return new WrapStats { PeriodLabel = periodLabel, IsMonth = isMonth, ShortPlays = shortPlays };

        double totalMinutes = 0;
        int totalPlays = 0, resolvedPlays = 0, losslessPlays = 0, hiResPlays = 0, taggedPlays = 0;
        var byHour = new int[24];
        var dayTotals = new Dictionary<DateTime, (int Plays, double Minutes)>();
        var trackGroups = new List<(string Key, int Plays, DateTime Latest, WrapDayTrack Entry, Track? Track)>();
        var trackIndex = new Dictionary<string, int>(StringComparer.Ordinal);
        var artistGroups = new List<(string Key, int Plays)>();
        var artistIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var albumGroups = new List<(Guid AlbumId, int Plays, List<Track> Tracks)>();
        var albumIndex = new Dictionary<Guid, int>();
        var genreGroups = new List<(string Key, int Plays)>();
        var genreIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var day in inPeriod)
        {
            totalMinutes += day.Minutes;
            totalPlays += day.Plays;
            for (var h = 0; h < 24 && h < day.Hours.Length; h++) byHour[h] += day.Hours[h];
            dayTotals[day.Date] = (day.Plays, day.Minutes);
            foreach (var entry in day.Tracks)
            {
                var n = entry.Plays;
                if (n <= 0) continue;
                var track = resolver.Resolve(new PlayHistoryEvent { TrackId = entry.TrackId, Title = entry.Title, Artist = entry.Artist });
                var latest = day.Date.AddSeconds(entry.LastSecond);

                var key = track != null ? track.Id.ToString("N") : "~" + Normalize(entry.Title) + "\u001f" + Normalize(entry.Artist);
                if (trackIndex.TryGetValue(key, out var ti))
                {
                    var g = trackGroups[ti];
                    trackGroups[ti] = latest > g.Latest ? (g.Key, g.Plays + n, latest, entry, track) : g with { Plays = g.Plays + n };
                }
                else
                {
                    trackIndex[key] = trackGroups.Count;
                    trackGroups.Add((key, n, latest, entry, track));
                }

                if (!string.IsNullOrWhiteSpace(entry.Artist))
                {
                    var artist = PrimaryArtistKey(entry.Artist);
                    if (artistIndex.TryGetValue(artist, out var ai)) artistGroups[ai] = artistGroups[ai] with { Plays = artistGroups[ai].Plays + n };
                    else
                    {
                        artistIndex[artist] = artistGroups.Count;
                        artistGroups.Add((artist, n));
                    }
                }

                if (track == null) continue;
                resolvedPlays += n;
                if (track.IsLossless) losslessPlays += n;
                if (track.IsHiResLossless) hiResPlays += n;
                if (Track.IsRealAlbumName(track.Album))
                {
                    if (albumIndex.TryGetValue(track.AlbumId, out var bi))
                    {
                        var g = albumGroups[bi];
                        g.Tracks.Add(track);
                        albumGroups[bi] = g with { Plays = g.Plays + n };
                    }
                    else
                    {
                        albumIndex[track.AlbumId] = albumGroups.Count;
                        albumGroups.Add((track.AlbumId, n, new List<Track> { track }));
                    }
                }
                if (!string.IsNullOrWhiteSpace(track.Genre)) taggedPlays += n;
                foreach (var genre in Track.SplitGenres(track.Genre))
                {
                    if (genreIndex.TryGetValue(genre, out var gi)) genreGroups[gi] = genreGroups[gi] with { Plays = genreGroups[gi].Plays + n };
                    else
                    {
                        genreIndex[genre] = genreGroups.Count;
                        genreGroups.Add((genre, n));
                    }
                }
            }
        }

        var topTracks = trackGroups
            .OrderByDescending(x => x.Plays)
            .ThenByDescending(x => x.Latest)
            .Take(TopCount)
            .Select((x, i) => new WrapEntry
            {
                Rank = i + 1,
                Name = x.Track?.Title ?? x.Entry.Title,
                Subtitle = x.Track?.Artist ?? x.Entry.Artist,
                Plays = x.Plays,
                ArtworkPath = x.Track?.AlbumArtworkPath,
                Share = x.Plays / (double)totalPlays,
            })
            .ToList();
        var topArtists = artistGroups
            .OrderByDescending(g => g.Plays)
            .Take(TopCount)
            .Select((g, i) => new WrapEntry { Rank = i + 1, Name = g.Key, Plays = g.Plays, Share = g.Plays / (double)totalPlays })
            .ToList();
        var topAlbums = albumGroups
            .OrderByDescending(g => g.Plays)
            .Take(TopCount)
            .Select((g, i) =>
            {
                var first = g.Tracks[0];
                return new WrapEntry
                {
                    Rank = i + 1,
                    Name = first.Album,
                    Subtitle = string.IsNullOrWhiteSpace(first.AlbumArtist) ? first.Artist : first.AlbumArtist,
                    Plays = g.Plays,
                    ArtworkPath = AlbumCover(g.Tracks),
                    Share = g.Plays / (double)resolvedPlays,
                };
            })
            .ToList();
        var topGenres = genreGroups
            .OrderByDescending(g => g.Plays)
            .Take(TopCount)
            .Select((g, i) => new WrapEntry { Rank = i + 1, Name = g.Key, Plays = g.Plays, Share = g.Plays / (double)taggedPlays })
            .ToList();

        var coverageStart = logStart < periodStart ? periodStart : logStart.Date;
        var daysCovered = Math.Max(1, (int)Math.Ceiling((effectiveEnd - coverageStart).TotalDays));
        var busiest = dayTotals.OrderByDescending(d => d.Value.Plays).ThenBy(d => d.Key).First();
        var (streak, streakStart) = LongestStreak(dayTotals.Keys);
        int? newArtists = logStart < periodStart ? artistGroups.Count(g => !artistsBefore.Contains(g.Key)) : null;
        WrapComparison? previous = logStart.Date <= prevStart && prevEnd > prevStart
            ? new WrapComparison { Start = prevStart, End = prevEnd, Plays = prevPlays, Minutes = (long)Math.Round(prevMinutes) }
            : null;

        return new WrapStats
        {
            PeriodLabel = periodLabel,
            TotalPlays = totalPlays,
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
            Timeline = BuildTimeline(dayTotals, periodStart, periodEnd, TimelineStep(period.Kind, periodStart, periodEnd)),
            ActiveDays = dayTotals.Count,
            DaysCovered = daysCovered,
            AverageMinutesPerDay = totalMinutes / daysCovered,
            MostActiveDay = busiest.Key,
            MostActiveDayPlays = busiest.Value.Plays,
            MostActiveDayMinutes = (long)Math.Round(busiest.Value.Minutes),
            LongestStreakDays = streak,
            LongestStreakStart = streakStart,
            NewArtists = newArtists,
            RecordedSince = coverageStart > periodStart ? coverageStart : null,
            Previous = previous,
            ShortPlays = shortPlays,
        };
    }
}
