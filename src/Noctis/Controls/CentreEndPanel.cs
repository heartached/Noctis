using System;
using Avalonia;
using Avalonia.Controls;

namespace Noctis.Controls;

/// <summary>
/// One line with its first child in the middle and its second at the trailing end (the artist
/// page's tab strip and its Video | Picture switch, owner 12-17). The middle child stays exactly
/// where it would be alone, whether the end child shows or not. Where the two would come closer
/// than <see cref="Gap"/> (a narrow page, a long language) the end child goes on a line of its own
/// under the first, still at the trailing end, <see cref="LineGap"/> below it. Right-to-left
/// pages mirror it like any panel (the trailing end is then the left).
/// </summary>
public sealed class CentreEndPanel : Panel
{
    public static readonly StyledProperty<double> GapProperty =
        AvaloniaProperty.Register<CentreEndPanel, double>(nameof(Gap), 12);

    public static readonly StyledProperty<double> LineGapProperty =
        AvaloniaProperty.Register<CentreEndPanel, double>(nameof(LineGap), 10);

    static CentreEndPanel() => AffectsMeasure<CentreEndPanel>(GapProperty, LineGapProperty);

    /// <summary>The least room between the middle child and the end child on one line.</summary>
    public double Gap
    {
        get => GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    /// <summary>The room above the end child when it has a line of its own.</summary>
    public double LineGap
    {
        get => GetValue(LineGapProperty);
        set => SetValue(LineGapProperty, value);
    }

    /// <summary>True while the end child stands under the middle one (set by the last measure).</summary>
    public bool IsStacked { get; private set; }

    private Control? Middle => Children.Count > 0 ? Children[0] : null;
    private Control? End => Children.Count > 1 && Children[1].IsVisible ? Children[1] : null;

    /// <summary>Whether the end child fits beside the centred one in <paramref name="width"/>.</summary>
    internal static bool Fits(double width, double middle, double end, double gap)
        => double.IsInfinity(width) || (width - middle) / 2 >= end + gap;

    protected override Size MeasureOverride(Size availableSize)
    {
        var middle = Middle;
        var end = End;
        middle?.Measure(availableSize);
        end?.Measure(availableSize);
        var m = middle?.DesiredSize ?? default;
        if (end == null)
        {
            IsStacked = false;
            return m;
        }
        var e = end.DesiredSize;
        IsStacked = !Fits(availableSize.Width, m.Width, e.Width, Gap);
        return IsStacked
            ? new Size(Math.Max(m.Width, e.Width), m.Height + LineGap + e.Height)
            : new Size(double.IsInfinity(availableSize.Width) ? m.Width + 2 * (e.Width + Gap) : Math.Max(m.Width, availableSize.Width), Math.Max(m.Height, e.Height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var middle = Middle;
        var end = End;
        var m = middle?.DesiredSize ?? default;
        var lineHeight = end == null || IsStacked ? m.Height : Math.Max(m.Height, end.DesiredSize.Height);
        middle?.Arrange(new Rect((finalSize.Width - m.Width) / 2, (lineHeight - m.Height) / 2, m.Width, m.Height));
        if (end != null)
        {
            var e = end.DesiredSize;
            var y = IsStacked ? m.Height + LineGap : (lineHeight - e.Height) / 2;
            end.Arrange(new Rect(finalSize.Width - e.Width, y, e.Width, e.Height));
        }
        // Children past the second are not laid out (the panel holds two).
        for (var i = 2; i < Children.Count; i++) Children[i].Arrange(default);
        return finalSize;
    }
}
