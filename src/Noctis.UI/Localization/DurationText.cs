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
    public static string Short(TimeSpan span) => Short(span, Loc.T);

    /// <summary>A playlist's or an artist's total length, never in days: "52h 10m" from an hour
    /// up, "42 min" below, minutes cut rather than rounded (the headers' shape before 11-30, now
    /// in the UI language).</summary>
    public static string HoursMinutes(TimeSpan span) => HoursMinutes(span, Loc.T);

    internal static string HoursMinutes(TimeSpan span, Func<string, object[], string> text)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return span.TotalHours >= 1
            ? text("Duration.HoursMinutes", new object[] { ((long)span.TotalHours).ToString("N0", CultureInfo.CurrentCulture), span.Minutes })
            : text("Duration.Minutes", new object[] { (long)span.TotalMinutes });
    }

    /// <summary>A playlist's length: "3 hr 7 min" from an hour up, "42 min" below, minutes cut
    /// rather than rounded. One form wherever a playlist's length shows (sidebar row, Playlists
    /// page, Add to Playlist, the playlist page): 12-13 the page said "3h 7m" beside the
    /// sidebar's "3 hr 7 min".</summary>
    public static string PlaylistLength(TimeSpan span) => PlaylistLength(span, Loc.T);

    internal static string PlaylistLength(TimeSpan span, Func<string, object[], string> text)
    {
        if (span < TimeSpan.Zero) span = TimeSpan.Zero;
        return span.TotalHours >= 1
            ? text("Count.HoursMinutes", new object[] { ((long)span.TotalHours).ToString("N0", CultureInfo.CurrentCulture), span.Minutes })
            : text("Count.MinutesShort", new object[] { (long)span.TotalMinutes });
    }

    /// <summary><see cref="Short(TimeSpan)"/> with the string lookup given (tests read each
    /// language's strings without switching the app's language).</summary>
    internal static string Short(TimeSpan span, Func<string, object[], string> text)
    {
        var minutes = (long)Math.Round(Math.Max(0, span.TotalMinutes), MidpointRounding.AwayFromZero);
        if (minutes >= 24 * 60)
            return text("Duration.DaysHoursMinutes", new object[]
            {
                (minutes / (24 * 60)).ToString("N0", CultureInfo.CurrentCulture), minutes % (24 * 60) / 60, minutes % 60,
            });
        if (minutes >= 60)
            return text("Duration.HoursMinutes", new object[] { minutes / 60, minutes % 60 });
        return text("Duration.Minutes", new object[] { minutes });
    }
}
