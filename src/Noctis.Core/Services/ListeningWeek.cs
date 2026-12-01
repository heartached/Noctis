using Noctis.Models;

namespace Noctis.Services;

/// <summary>The last seven local days of the play log: listening time and plays per day, and the week's totals.</summary>
/// <param name="Days">The seven local dates, oldest first; the last is today.</param>
/// <param name="DayTicks">Time listened on each of <paramref name="Days"/>.</param>
/// <param name="DayPlays">Plays (skips included) on each of <paramref name="Days"/>.</param>
public sealed record ListeningWeek(IReadOnlyList<DateTime> Days, IReadOnlyList<long> DayTicks, IReadOnlyList<int> DayPlays)
{
    public long TotalTicks => DayTicks.Sum();

    public int Plays => DayPlays.Sum();

    public static ListeningWeek Empty(DateTime today) => new(
        Enumerable.Range(-6, 7).Select(i => today.Date.AddDays(i)).ToList(), new long[7], new int[7]);
}

/// <summary>
/// Settings → Listening History's "This Week". A completed play counts the song's length (a
/// song of unknown length counts <see cref="FallbackLength"/>), a skip counts as a play and no
/// time: the Statistics page's rule (ListeningStatsCalculator). Days are the user's local ones.
/// </summary>
public static class ListeningWeekCalculator
{
    public static readonly TimeSpan FallbackLength = PlayListening.FallbackLength;

    /// <param name="events">The log, oldest first.</param>
    /// <param name="lengthOf">A song's length by id; null or zero when unknown.</param>
    public static ListeningWeek Compute(IReadOnlyList<PlayHistoryEvent> events, Func<Guid, TimeSpan?> lengthOf,
        DateTime nowUtc, TimeZoneInfo? zone = null)
    {
        zone ??= TimeZoneInfo.Local;
        var today = TimeZoneInfo.ConvertTimeFromUtc(AsUtc(nowUtc), zone).Date;
        var first = today.AddDays(-6);
        var ticks = new long[7];
        var plays = new int[7];
        // Oldest first, so walk back and stop once past the window (a day's slack covers any zone's offset).
        var stopBefore = AsUtc(first).AddDays(-1);
        for (var i = events.Count - 1; i >= 0; i--)
        {
            var e = events[i];
            var utc = AsUtc(e.PlayedAtUtc);
            if (utc < stopBefore) break;
            var day = (TimeZoneInfo.ConvertTimeFromUtc(utc, zone).Date - first).Days;
            if (day is < 0 or > 6) continue;
            plays[day]++;
            if (e.Skipped) continue;
            ticks[day] += PlayListening.Heard(e, lengthOf(e.TrackId)).Ticks;
        }
        return new ListeningWeek(Enumerable.Range(0, 7).Select(i => first.AddDays(i)).ToList(), ticks, plays);
    }

    /// <summary>The whole kept log by the same rule: the time listened and the play count.</summary>
    /// <param name="lengthOf">A song's length by id; null or zero when unknown.</param>
    public static (long Ticks, int Plays) ComputeAllTime(IReadOnlyList<PlayHistoryEvent> events, Func<Guid, TimeSpan?> lengthOf)
    {
        long ticks = 0;
        foreach (var e in events)
            if (!e.Skipped) ticks += PlayListening.Heard(e, lengthOf(e.TrackId)).Ticks;
        return (ticks, events.Count);
    }

    // The week's texts ("6 h 12 min", "3 min this week", "12 min" ago) are written by the phone
    // in its language (ListeningHistoryViewModel); English copies here were never shown and are
    // gone (11-30).

    private static DateTime AsUtc(DateTime d) => d.Kind == DateTimeKind.Utc ? d : DateTime.SpecifyKind(d, DateTimeKind.Utc);
}
