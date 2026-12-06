using System.Globalization;

namespace Noctis.Helpers;

/// <summary>
/// A culture's formats on the Gregorian calendar. Persian ("fa", "fa-IR") counts years on the
/// Persian calendar, Thai on the Buddhist one, "ar-SA" on Umm al-Qura: formatted with such a
/// culture, an album tagged 2012 read "آذر 24, 1391" next to the "2012" the tag shows, a
/// file name stamp read "14050224", and "2026-07-23" typed into a rule parsed as the year 2647.
/// A music library's dates are Gregorian, so the app formats with the same culture on the
/// Gregorian calendar: the language's own month names ("دسامبر"), Gregorian years.
/// </summary>
public static class GregorianCulture
{
    /// <summary><paramref name="culture"/> itself when its calendar is Gregorian (or it offers no
    /// Gregorian calendar), else a read-only copy of it set to its localized Gregorian calendar.</summary>
    public static CultureInfo For(CultureInfo culture)
    {
        if (culture.DateTimeFormat.Calendar is GregorianCalendar) return culture;
        GregorianCalendar? gregorian = null;
        foreach (var calendar in culture.OptionalCalendars)
        {
            if (calendar is not GregorianCalendar g) continue;
            if (gregorian is null || g.CalendarType == GregorianCalendarTypes.Localized) gregorian = g;
            if (g.CalendarType == GregorianCalendarTypes.Localized) break;
        }
        if (gregorian is null) return culture;
        var copy = (CultureInfo)culture.Clone();
        copy.DateTimeFormat.Calendar = gregorian;
        return CultureInfo.ReadOnly(copy);
    }

    /// <summary>
    /// Puts the process's formatting culture (the OS regional format: every ToString and
    /// string interpolation without a provider) on the Gregorian calendar, for this thread and
    /// every thread started later. Numbers, month names and patterns stay the user's own.
    /// Call first thing at startup. Returns whether it changed anything.
    /// </summary>
    public static bool ApplyToProcess()
    {
        var current = CultureInfo.CurrentCulture;
        var gregorian = For(current);
        if (ReferenceEquals(gregorian, current)) return false;
        CultureInfo.DefaultThreadCurrentCulture = gregorian;
        CultureInfo.CurrentCulture = gregorian;
        return true;
    }
}
