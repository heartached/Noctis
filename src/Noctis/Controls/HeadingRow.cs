using System;
using Avalonia;
using Avalonia.Controls;

namespace Noctis.Controls;

/// <summary>
/// A section heading: the title, then its controls at the line's end (Home's shelves: the Show
/// pill, the arrows, the ⌄ menu). The first child is the title, the last the trailing strip, any
/// in between (Most Played's Show pill) sit between them.
///
/// The title stays whole (owner 12-18: in German at the minimum window with the widest sidebar
/// "Most Played" read "Meistgesp…"): when it does not fit beside everything, the middle children
/// drop to a second line under it first (start-aligned); when it still does not fit beside the
/// strip, the strip drops to that line too, at its end, and the title takes the whole first line.
/// Only then, on a line of its own, may the title trim.
/// </summary>
public sealed class HeadingRow : Panel
{
    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<HeadingRow, double>(nameof(Spacing), 8);

    public static readonly StyledProperty<double> LineSpacingProperty =
        AvaloniaProperty.Register<HeadingRow, double>(nameof(LineSpacing), 8);

    static HeadingRow()
    {
        AffectsMeasure<HeadingRow>(SpacingProperty, LineSpacingProperty);
    }

    /// <summary>Between the title, the middle children and the strip.</summary>
    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    /// <summary>Between the first line and the second.</summary>
    public double LineSpacing
    {
        get => GetValue(LineSpacingProperty);
        set => SetValue(LineSpacingProperty, value);
    }

    /// <summary>0: all on one line. 1: the middle children dropped to a second line. 2: the
    /// strip dropped with them (the title alone on the first line).</summary>
    public int Drop { get; private set; }

    private int _mode;
    private double _firstLine;
    private double _secondLine;

    private Control? Title => Children.Count > 0 ? Children[0] : null;
    private Control? Strip => Children.Count > 1 ? Children[^1] : null;

    private double MiddleWidth()
    {
        double w = 0;
        for (var i = 1; i < Children.Count - 1; i++)
            if (Children[i].IsVisible) w += Children[i].DesiredSize.Width + Spacing;
        return w;
    }

    private double MiddleHeight()
    {
        double h = 0;
        for (var i = 1; i < Children.Count - 1; i++)
            if (Children[i].IsVisible) h = Math.Max(h, Children[i].DesiredSize.Height);
        return h;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (Title is not { } title) return default;
        var infinite = new Size(double.PositiveInfinity, availableSize.Height);
        for (var i = 1; i < Children.Count; i++) Children[i].Measure(infinite);
        title.Measure(infinite);

        var strip = Strip;
        var stripWidth = strip is { IsVisible: true } ? strip.DesiredSize.Width : 0;
        var middle = MiddleWidth();
        var titleWidth = title.DesiredSize.Width;
        var width = availableSize.Width;
        var stripGap = stripWidth > 0 ? Spacing : 0;

        if (double.IsInfinity(width) || titleWidth + middle + stripGap + stripWidth <= width)
            _mode = 0;
        else if (middle > 0 && titleWidth + stripGap + stripWidth <= width)
            _mode = 1;
        else
            _mode = middle > 0 || stripWidth > 0 ? 2 : 0;
        Drop = _mode;

        // The title's room on its line (it trims only past that).
        var titleRoom = _mode switch
        {
            0 => width - middle - stripGap - stripWidth,
            1 => width - stripGap - stripWidth,
            _ => width,
        };
        if (!double.IsInfinity(width)) title.Measure(new Size(Math.Max(0, titleRoom), availableSize.Height));

        var stripHeight = strip is { IsVisible: true } ? strip.DesiredSize.Height : 0;
        var middleHeight = MiddleHeight();
        _firstLine = _mode switch
        {
            0 => Math.Max(title.DesiredSize.Height, Math.Max(middleHeight, stripHeight)),
            1 => Math.Max(title.DesiredSize.Height, stripHeight),
            _ => title.DesiredSize.Height,
        };
        _secondLine = _mode switch
        {
            0 => 0,
            1 => middleHeight,
            _ => Math.Max(middleHeight, stripHeight),
        };
        var height = _firstLine + (_mode == 0 ? 0 : LineSpacing + _secondLine);
        var desiredWidth = _mode == 0
            ? title.DesiredSize.Width + middle + stripGap + stripWidth
            : width;
        return new Size(double.IsInfinity(width) ? desiredWidth : Math.Min(desiredWidth, width), height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Title is not { } title) return finalSize;
        var strip = Strip;
        var width = finalSize.Width;
        // A taller panel (MinHeight) centres a single line in it.
        var first = _mode == 0 ? Math.Max(_firstLine, finalSize.Height) : _firstLine;
        var secondTop = first + LineSpacing;

        Rect Centred(double x, double top, double line, Control c) =>
            new(x, top + (line - c.DesiredSize.Height) / 2, c.DesiredSize.Width, c.DesiredSize.Height);

        var stripWidth = strip is { IsVisible: true } ? strip.DesiredSize.Width : 0;
        if (strip != null)
            strip.Arrange(_mode == 2
                ? Centred(width - stripWidth, secondTop, _secondLine, strip)
                : Centred(width - stripWidth, 0, first, strip));

        // The middle children: just before the strip on one line, else from the start of line two.
        if (_mode == 0)
        {
            var x = width - stripWidth - (stripWidth > 0 ? Spacing : 0);
            for (var i = Children.Count - 2; i >= 1; i--)
            {
                var c = Children[i];
                if (!c.IsVisible) { c.Arrange(default); continue; }
                x -= c.DesiredSize.Width;
                c.Arrange(Centred(x, 0, first, c));
                x -= Spacing;
            }
        }
        else
        {
            double x = 0;
            for (var i = 1; i < Children.Count - 1; i++)
            {
                var c = Children[i];
                if (!c.IsVisible) { c.Arrange(default); continue; }
                c.Arrange(Centred(x, secondTop, _secondLine, c));
                x += c.DesiredSize.Width + Spacing;
            }
        }

        title.Arrange(Centred(0, 0, first, title));
        return finalSize;
    }
}
