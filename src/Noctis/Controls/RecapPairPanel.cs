using Avalonia;
using Avalonia.Controls;

namespace Noctis.Controls;

/// <summary>
/// Two buttons side by side, each half the width, when both labels fit in a half; otherwise one
/// above the other at full width. The story pop-up's panel is 262 px wide and its labels come in
/// 13 languages ("Save all images" was cut to "Save all ima" in a half), so the pair decides from
/// the labels' own measured width, at whatever font and scaling the window has.
/// </summary>
public sealed class RecapPairPanel : Panel
{
    public static readonly StyledProperty<double> SpacingProperty =
        AvaloniaProperty.Register<RecapPairPanel, double>(nameof(Spacing), 6);

    public double Spacing
    {
        get => GetValue(SpacingProperty);
        set => SetValue(SpacingProperty, value);
    }

    /// <summary>The children are one above the other (a label did not fit in a half).</summary>
    public bool IsStacked { get; private set; }

    private IEnumerable<Control> Shown => Children.Where(c => c.IsVisible);

    protected override Size MeasureOverride(Size availableSize)
    {
        var shown = Shown.ToList();
        if (shown.Count == 0) return default;
        var width = availableSize.Width;
        var half = (width - Spacing * (shown.Count - 1)) / shown.Count;
        // Each child's natural width (its label unconstrained).
        var fits = !double.IsInfinity(width);
        foreach (var c in shown)
        {
            c.Measure(new Size(double.PositiveInfinity, availableSize.Height));
            if (c.DesiredSize.Width > half) fits = false;
        }
        IsStacked = !fits;
        if (!IsStacked)
        {
            double h = 0;
            foreach (var c in shown)
            {
                c.Measure(new Size(half, availableSize.Height));
                h = Math.Max(h, c.DesiredSize.Height);
            }
            return new Size(width, h);
        }
        double total = 0, w = 0;
        foreach (var c in shown)
        {
            c.Measure(new Size(width, double.PositiveInfinity));
            total += c.DesiredSize.Height;
            w = Math.Max(w, c.DesiredSize.Width);
        }
        total += Spacing * (shown.Count - 1);
        return new Size(double.IsInfinity(width) ? w : width, total);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var shown = Shown.ToList();
        if (shown.Count == 0) return finalSize;
        if (!IsStacked)
        {
            var half = (finalSize.Width - Spacing * (shown.Count - 1)) / shown.Count;
            for (var i = 0; i < shown.Count; i++)
                shown[i].Arrange(new Rect(i * (half + Spacing), 0, half, finalSize.Height));
            return finalSize;
        }
        double y = 0;
        foreach (var c in shown)
        {
            c.Arrange(new Rect(0, y, finalSize.Width, c.DesiredSize.Height));
            y += c.DesiredSize.Height + Spacing;
        }
        return finalSize;
    }
}
