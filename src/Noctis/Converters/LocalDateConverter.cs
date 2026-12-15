using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia.Data.Converters;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.Converters;

/// <summary>
/// A date in the UI language (Loc.Instance.Culture, not the OS's): an album's release date
/// ("long" or "short" month, the year without a full date), a MusicBrainz partial date
/// ("partial": BORN / FORMED) or a month ("yearmonth": In library since). The first value is
/// the album, the ISO text or the date; the second is any Loc indexer binding, there only so a
/// language switch re-runs the conversion.
/// </summary>
public sealed class LocalDateConverter : IMultiValueConverter
{
    public static readonly LocalDateConverter Instance = new();

    public object Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        var ui = Loc.Instance.Culture;
        var mode = parameter as string;
        return values.Count > 0 ? values[0] switch
        {
            Album album => album.FormatReleaseDate(ui, shortMonth: mode == "short"),
            string iso when mode == "partial" => ArtistInfo.FormatPartialDate(iso, ui),
            DateTime date when mode == "yearmonth" => LocalDateFormat.YearMonth(date, ui),
            _ => string.Empty,
        } : string.Empty;
    }
}
