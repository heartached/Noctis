using System;
using Avalonia;
using Avalonia.Controls;

namespace Noctis.Controls;

/// <summary>
/// One row with three groups (the playlist page's header row, design D 12-17e): the first child at
/// the leading side, the second in the middle, the third at the trailing end. The middle child
/// stays exactly in the middle; the leading one gets the room left beside it (it trims). Where the
/// end child does not fit beside the middle one (a narrow page, Interface Size 200 %, a long
/// language), the middle child keeps a line of its own and the leading and end children go on a
/// second line under it, <see cref="LineGap"/> below, at their own sides. Right-to-left pages mirror
/// it like any panel (the leading side is then the right).
/// </summary>
public sealed class LeadCentreEndPanel : Panel
{
    public static readonly StyledProperty<double> GapProperty =
        AvaloniaProperty.Register<LeadCentreEndPanel, double>(nameof(Gap), 16);

    public static readonly StyledProperty<double> LineGapProperty =
        AvaloniaProperty.Register<LeadCentreEndPanel, double>(nameof(LineGap), 12);

    static LeadCentreEndPanel() => AffectsMeasure<LeadCentreEndPanel>(GapProperty, LineGapProperty);

    /// <summary>The least room between two groups on one line.</summary>
    public double Gap
    {
        get => GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    /// <summary>The room above the second line when the row folds.</summary>
    public double LineGap
    {
        get => GetValue(LineGapProperty);
        set => SetValue(LineGapProperty, value);
    }

    /// <summary>True while the row is folded onto two lines (set by the last measure).</summary>
    public bool IsStacked { get; private set; }

    private Control? Child(int i) => Children.Count > i && Children[i].IsVisible ? Children[i] : null;

    /// <summary>Whether the end group fits beside the centred one in <paramref name="width"/>.</summary>
    internal static bool Fits(double width, double middle, double end, double gap)
        => double.IsInfinity(width) || (width - middle) / 2 >= end + gap;

    protected override Size MeasureOverride(Size availableSize)
    {
        var lead = Child(0);
        var middle = Child(1);
        var end = Child(2);
        var infinite = new Size(double.PositiveInfinity, availableSize.Height);
        middle?.Measure(infinite);
        end?.Measure(infinite);
        var m = middle?.DesiredSize ?? default;
        var e = end?.DesiredSize ?? default;
        var width = availableSize.Width;
        IsStacked = !Fits(width, m.Width, e.Width, Gap);

        double leadRoom;
        if (double.IsInfinity(width)) leadRoom = double.PositiveInfinity;
        else if (!IsStacked) leadRoom = Math.Max(0, (width - m.Width) / 2 - Gap);
        else leadRoom = Math.Max(0, width - e.Width - (end == null ? 0 : Gap));
        lead?.Measure(new Size(leadRoom, availableSize.Height));
        var l = lead?.DesiredSize ?? default;

        if (!IsStacked)
        {
            var w = double.IsInfinity(width) ? m.Width + 2 * Math.Max(l.Width, e.Width) + 2 * Gap : width;
            return new Size(w, Math.Max(m.Height, Math.Max(l.Height, e.Height)));
        }
        var second = Math.Max(l.Height, e.Height);
        return new Size(width, m.Height + (second > 0 ? LineGap + second : 0));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var lead = Child(0);
        var middle = Child(1);
        var end = Child(2);
        var m = middle?.DesiredSize ?? default;
        var e = end?.DesiredSize ?? default;
        var l = lead?.DesiredSize ?? default;
        if (!IsStacked)
        {
            var h = finalSize.Height;
            middle?.Arrange(new Rect((finalSize.Width - m.Width) / 2, (h - m.Height) / 2, m.Width, m.Height));
            end?.Arrange(new Rect(finalSize.Width - e.Width, (h - e.Height) / 2, e.Width, e.Height));
            lead?.Arrange(new Rect(0, (h - l.Height) / 2, l.Width, l.Height));
        }
        else
        {
            middle?.Arrange(new Rect((finalSize.Width - m.Width) / 2, 0, m.Width, m.Height));
            var top = m.Height + LineGap;
            var second = Math.Max(l.Height, e.Height);
            end?.Arrange(new Rect(Math.Max(0, finalSize.Width - e.Width), top + (second - e.Height) / 2, e.Width, e.Height));
            lead?.Arrange(new Rect(0, top + (second - l.Height) / 2, l.Width, l.Height));
        }
        for (var i = 3; i < Children.Count; i++) Children[i].Arrange(default);
        return finalSize;
    }
}
