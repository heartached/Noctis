using System.Globalization;
using System.Text.RegularExpressions;

namespace Noctis.Models;

/// <summary>
/// Dates in the reader's language: a day ("14. Mai 2026", "2026年5月14日"), a month and year,
/// with the culture's own order and month names. The culture's long date without its weekday,
/// since a release or birth date never names one; the short form abbreviates the month.
/// </summary>
public static partial class LocalDateFormat
{
    // The weekday with the comma beside it, Latin or Arabic ("dddd\u060C d MMMM yyyy").
    [GeneratedRegex(@"\s*[,\u060C]?\s*dddd\s*[,\u060C]?\s*")]
    private static partial Regex Weekday();

    /// <summary>The culture's long date pattern without the weekday ("MMMM d, yyyy" in English,
    /// "d. MMMM yyyy" in German).</summary>
    public static string LongDatePattern(CultureInfo culture) =>
        Weekday().Replace(culture.DateTimeFormat.LongDatePattern, " ").Trim();

    /// <summary>The same with an abbreviated month ("MMM d, yyyy"); a culture that writes the
    /// month as a number keeps its pattern.</summary>
    public static string ShortDatePattern(CultureInfo culture) =>
        LongDatePattern(culture).Replace("MMMM", "MMM");

    public static string Date(DateTime date, CultureInfo culture, bool shortMonth) =>
        date.ToString(shortMonth ? ShortDatePattern(culture) : LongDatePattern(culture), culture);

    public static string YearMonth(DateTime date, CultureInfo culture) =>
        date.ToString(culture.DateTimeFormat.YearMonthPattern, culture);
}
