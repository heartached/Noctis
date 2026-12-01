using System;
using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Noctis.Controls;

namespace Noctis.Views;

/// <summary>A text's own reading direction by its first strong letter
/// (<see cref="TextDirection.FirstStrong"/>): a Persian or Arabic biography reads right to left.</summary>
public sealed class TextFlowConverter : IValueConverter
{
    public static readonly TextFlowConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => TextDirection.FirstStrong(value as string) ?? FlowDirection.LeftToRight;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
