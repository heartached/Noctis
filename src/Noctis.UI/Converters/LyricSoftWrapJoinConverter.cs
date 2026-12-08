using Avalonia.Data.Converters;
using System;
using System.Globalization;

namespace Noctis.Converters;

/// <summary>
/// A lyric line's text without the breaks <c>LrcParser.SoftWrap</c> put in it. SoftWrap halves
/// any line over 25 characters at the space nearest its middle, a balance tuned for the lyrics
/// page's column; it is the only source of a newline inside a line (files are split into lines
/// first). The side panel is narrower and its width drags (Discord 12-08), so a forced half that
/// did not fit wrapped again and left a word alone on a row ("L14 every window / glows / a little
/// brighter"), and widening the panel never joined the halves. Joined, the text wraps once, at
/// the panel's own width.
/// </summary>
public class LyricSoftWrapJoinConverter : IValueConverter
{
    public static readonly LyricSoftWrapJoinConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string text && text.Contains('\n') ? text.Replace('\n', ' ') : value;

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
