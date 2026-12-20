using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace Noctis.Views;

/// <summary>
/// Settings › Statistics' Time listened (owner 12-20, design B): the app's own duration text
/// (DurationText.Short, "5d 0h 53m", "42 min" in the UI language), its numbers large and its units
/// small and quieter. Only the look is split: the words are exactly the page's.
/// </summary>
public class StatsDurationText : TextBlock
{
    public static readonly StyledProperty<string?> ValueProperty =
        AvaloniaProperty.Register<StatsDurationText, string?>(nameof(Value));

    /// <summary>The numbers' size; the units are <see cref="UnitSize"/>.</summary>
    public const double NumberSize = 44;
    public const double UnitSize = 20;

    protected override Type StyleKeyOverride => typeof(TextBlock);

    public StatsDurationText()
    {
        FontSize = NumberSize;
        FontWeight = FontWeight.Bold;
        MaxLines = 1;
        TextWrapping = TextWrapping.NoWrap;
    }

    public string? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ValueProperty) Rebuild();
    }

    private void Rebuild()
    {
        var inlines = Inlines ??= new InlineCollection();
        inlines.Clear();
        foreach (var (text, isNumber) in Split(Value ?? string.Empty))
        {
            var run = new Run(text);
            if (!isNumber)
            {
                run.FontSize = UnitSize;
                run.FontWeight = FontWeight.SemiBold;
                run.Bind(TextElement.ForegroundProperty, this.GetResourceObservable("SystemControlForegroundBaseMediumBrush"));
            }
            inlines.Add(run);
        }
    }

    /// <summary>"5d 0h 53m" → ("5", number) ("d ", unit) ("0", number) ... A digit group separator
    /// between digits ("1,234") stays in its number.</summary>
    internal static List<(string Text, bool IsNumber)> Split(string value)
    {
        var parts = new List<(string, bool)>();
        var group = CultureInfo.CurrentCulture.NumberFormat.NumberGroupSeparator;
        var i = 0;
        while (i < value.Length)
        {
            var start = i;
            var number = char.IsDigit(value[i]);
            while (i < value.Length)
            {
                var digit = char.IsDigit(value[i]);
                if (number && !digit && group.Length > 0 && i > start
                    && string.CompareOrdinal(value, i, group, 0, group.Length) == 0
                    && i + group.Length < value.Length && char.IsDigit(value[i + group.Length]))
                {
                    i += group.Length;
                    continue;
                }
                if (digit != number) break;
                i++;
            }
            parts.Add((value.Substring(start, i - start), number));
        }
        return parts;
    }
}
