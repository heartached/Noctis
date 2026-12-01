using System.Globalization;

namespace Noctis.Localization;

/// <summary>
/// A length of time in the UI language's short units: "7d 12h 6m" from a day up, "3h 5m" from
/// an hour, "42 min" below (German "7 T. 12 Std. 6 Min.", Russian "7 д 12 ч 6 мин"). Rounded to
/// the minute, like the Wrap's minutes. The Statistics page and the Settings › Statistics tab
/// show every duration through this one formatter (11-30: the tab said "1d 4h 31m" for the
/// library beside "180h 6m" listened, and the units were English in every language).
/// </summary>
public static class DurationText
{
    public static string Short(TimeSpan span)
    {
        var minutes = (long)Math.Round(Math.Max(0, span.TotalMinutes), MidpointRounding.AwayFromZero);
        if (minutes >= 24 * 60)
            return Loc.T("Duration.DaysHoursMinutes",
                (minutes / (24 * 60)).ToString("N0", CultureInfo.CurrentCulture), minutes % (24 * 60) / 60, minutes % 60);
        if (minutes >= 60)
            return Loc.T("Duration.HoursMinutes", minutes / 60, minutes % 60);
        return Loc.T("Duration.Minutes", minutes);
    }
}
