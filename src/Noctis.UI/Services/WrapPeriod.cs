using System.Globalization;
using Noctis.Localization;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>How long a Wrap recap runs (Discord 12-05, Mapletic / Duckyvictus: "per week, month,
/// quarter, half, year, all time").</summary>
public enum WrapPeriodKind
{
    Week,
    Month,
    Quarter,
    HalfYear,
    Year,
    AllTime,
}

/// <summary>
/// One Wrap period: its kind and its first local day. Calendar periods (month, quarter, half,
/// year) start on their first day; a week starts on the UI culture's first day of the week (the
/// code base had no rule of its own). All time has no fixed start: <see cref="Start"/> is
/// <see cref="DateTime.MinValue"/> and the recap runs from the first logged play to today.
/// </summary>
public readonly record struct WrapPeriod(WrapPeriodKind Kind, DateTime Start)
{
    public static WrapPeriod AllTime => new(WrapPeriodKind.AllTime, DateTime.MinValue);

    public bool IsAllTime => Kind == WrapPeriodKind.AllTime;

    /// <summary>Exclusive end (local). All time: <see cref="DateTime.MaxValue"/>.</summary>
    public DateTime End => Kind switch
    {
        WrapPeriodKind.Week => Start.AddDays(7),
        WrapPeriodKind.Month => Start.AddMonths(1),
        WrapPeriodKind.Quarter => Start.AddMonths(3),
        WrapPeriodKind.HalfYear => Start.AddMonths(6),
        WrapPeriodKind.Year => Start.AddYears(1),
        _ => DateTime.MaxValue,
    };

    /// <summary>The period of the same kind just before this one (All time: itself).</summary>
    public WrapPeriod Previous => Step(-1);

    /// <summary>The period of the same kind just after this one (All time: itself).</summary>
    public WrapPeriod Next => Step(1);

    private WrapPeriod Step(int n) => Kind switch
    {
        WrapPeriodKind.Week => this with { Start = Start.AddDays(7 * n) },
        WrapPeriodKind.Month => this with { Start = Start.AddMonths(n) },
        WrapPeriodKind.Quarter => this with { Start = Start.AddMonths(3 * n) },
        WrapPeriodKind.HalfYear => this with { Start = Start.AddMonths(6 * n) },
        WrapPeriodKind.Year => this with { Start = Start.AddYears(n) },
        _ => this,
    };

    public bool Contains(DateTime local) => IsAllTime || (local >= Start && local < End);

    /// <summary>The period of <paramref name="kind"/> that holds <paramref name="local"/>.</summary>
    public static WrapPeriod Containing(WrapPeriodKind kind, DateTime local, DayOfWeek firstDayOfWeek)
    {
        var day = local.Date;
        return kind switch
        {
            WrapPeriodKind.Week => new(kind, day.AddDays(-(((int)day.DayOfWeek - (int)firstDayOfWeek + 7) % 7))),
            WrapPeriodKind.Month => new(kind, new DateTime(day.Year, day.Month, 1)),
            WrapPeriodKind.Quarter => new(kind, new DateTime(day.Year, (day.Month - 1) / 3 * 3 + 1, 1)),
            WrapPeriodKind.HalfYear => new(kind, new DateTime(day.Year, day.Month <= 6 ? 1 : 7, 1)),
            WrapPeriodKind.Year => new(kind, new DateTime(day.Year, 1, 1)),
            _ => AllTime,
        };
    }

    /// <summary>The week's first day in the UI language (Sunday in English, Monday in German).</summary>
    public static DayOfWeek FirstDayOfWeek => Loc.Instance.Culture.DateTimeFormat.FirstDayOfWeek;

    /// <summary>The kinds the archive keeps for a finished year beside the year itself: calendar
    /// periods, the same in every language (a week's first day is not).</summary>
    public static readonly WrapPeriodKind[] ArchivedKinds =
        { WrapPeriodKind.Month, WrapPeriodKind.Quarter, WrapPeriodKind.HalfYear };

    // ── Names, in the UI language ──

    /// <summary>"Dec 1 – Dec 7, 2026", "December 2026", "Q4 2026", "Second half of 2026", "2026",
    /// "All time". <paramref name="withYear"/> false drops the year where the name can (a week,
    /// a month): the comparison chip names the previous period beside the current one.</summary>
    public string Label(CultureInfo culture, bool withYear = true) => Kind switch
    {
        WrapPeriodKind.Week => RangeLabel(Start, End.AddDays(-1), culture, withYear),
        WrapPeriodKind.Month => withYear
            ? LocalDateFormat.YearMonth(Start, culture)
            : culture.DateTimeFormat.GetMonthName(Start.Month),
        WrapPeriodKind.Quarter => Loc.T("Wrap.QuarterLabel", (Start.Month - 1) / 3 + 1, Start.Year.ToString(culture)),
        WrapPeriodKind.HalfYear => Loc.T(Start.Month == 1 ? "Wrap.FirstHalfLabel" : "Wrap.SecondHalfLabel",
            Start.Year.ToString(culture)),
        WrapPeriodKind.Year => Start.Year.ToString(culture),
        _ => Loc.T("Wrap.KindAllTime"),
    };

    /// <summary>"Nov 30 – Dec 6, 2026" (two days, inclusive), the year once when both share it.</summary>
    public static string RangeLabel(DateTime first, DateTime last, CultureInfo culture, bool withYear = true)
    {
        var monthDay = culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM");
        if (first.Year != last.Year)
            return $"{LocalDateFormat.Date(first, culture, shortMonth: true)} – {LocalDateFormat.Date(last, culture, shortMonth: true)}";
        var end = withYear ? LocalDateFormat.Date(last, culture, shortMonth: true) : last.ToString(monthDay, culture);
        return $"{first.ToString(monthDay, culture)} – {end}";
    }

    /// <summary>"Dec 14", "14. Dez.": a day with its short month in the culture's order, as
    /// <see cref="RangeLabel"/> writes them (a fixed "MMM d" read "Dez. 14" in German).</summary>
    public static string MonthDay(DateTime day, CultureInfo culture) =>
        day.ToString(culture.DateTimeFormat.MonthDayPattern.Replace("MMMM", "MMM"), culture);

    /// <summary>The kind's own name for the kind picker.</summary>
    public static string KindName(WrapPeriodKind kind) => Loc.T(kind switch
    {
        WrapPeriodKind.Week => "Wrap.KindWeek",
        WrapPeriodKind.Month => "Wrap.KindMonth",
        WrapPeriodKind.Quarter => "Wrap.KindQuarter",
        WrapPeriodKind.HalfYear => "Wrap.KindHalfYear",
        WrapPeriodKind.Year => "Wrap.KindYear",
        _ => "Wrap.KindAllTime",
    });

    /// <summary>Stable text for a file name or a log line ("Week 2026-11-30", "2026-Q4").</summary>
    public override string ToString() => Kind switch
    {
        WrapPeriodKind.Week => $"Week {Start:yyyy-MM-dd}",
        WrapPeriodKind.Month => $"{Start:yyyy-MM}",
        WrapPeriodKind.Quarter => $"{Start.Year}-Q{(Start.Month - 1) / 3 + 1}",
        WrapPeriodKind.HalfYear => $"{Start.Year}-H{(Start.Month - 1) / 6 + 1}",
        WrapPeriodKind.Year => Start.Year.ToString(CultureInfo.InvariantCulture),
        _ => "All time",
    };
}

/// <summary>Which periods of each kind hold at least one counted play.</summary>
public static class WrapPeriodIndex
{
    /// <summary>
    /// Every period (all kinds but All time) with at least one play that counts, i.e. not cut
    /// off by the next play within <see cref="WrapStatsBuilder.MinimumPlay"/>. One pass over the
    /// log (oldest first, as the play log keeps it).
    /// </summary>
    public static Dictionary<WrapPeriodKind, SortedSet<DateTime>> PeriodsWithPlays(
        IReadOnlyList<PlayHistoryEvent> events, DayOfWeek firstDayOfWeek)
    {
        var result = new Dictionary<WrapPeriodKind, SortedSet<DateTime>>();
        foreach (var kind in Enum.GetValues<WrapPeriodKind>())
            if (kind != WrapPeriodKind.AllTime) result[kind] = new SortedSet<DateTime>();

        var log = WrapStatsBuilder.Chronological(events);
        var ends = new WrapStatsBuilder.PlayEnds(log);
        DateTime lastDay = DateTime.MinValue;
        for (var i = 0; i < log.Count; i++)
        {
            if (ends.Ran(i) < WrapStatsBuilder.MinimumPlay) continue;
            var day = log[i].PlayedAtUtc.ToLocalTime().Date;
            if (day == lastDay) continue;
            lastDay = day;
            foreach (var (kind, starts) in result)
                starts.Add(WrapPeriod.Containing(kind, day, firstDayOfWeek).Start);
        }
        return result;
    }
}
