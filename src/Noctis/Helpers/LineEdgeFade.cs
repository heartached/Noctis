using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Noctis.Helpers;

/// <summary>
/// A lyrics column's top and bottom edge fade, carried by the lines standing in it (12-14) instead
/// of one mask over the whole column. One mask made the compositor repaint all of the column for
/// any change inside, a sung word included, through an off-screen layer: measured on the owner's
/// GPU with a word-timed song, every frame repainted the 764x980 lyrics page column, 2.02 ms a
/// frame, against one word, 0.42 ms, with the fade carried per line (the same as with no fade).
/// The fade is a function of the height in the column, so each line can carry its own piece of
/// it: the same gradient, placed so that it lines up with the column's. Lines in the
/// full-strength middle (the sung line and its neighbours) and lines out of view carry nothing,
/// and a change in one of them repaints only itself. The picture is the same to the pixel
/// (LyricsEdgeFadePerLineTests), given the column's text is smoothed in greys as it was under the
/// mask (TextOptions.TextRenderingMode on the host).
/// </summary>
internal static class LineEdgeFade
{
    /// <summary>How far past its own box a line may paint into a fade zone and still go without
    /// the fade (a far line's blur, the sung line's swell; each line's box already holds its own
    /// margins). Small on purpose: where a zone meets the full-strength middle the fade is within
    /// a hair of full, so the few pixels this lets through are not changed by it, and the docked
    /// panel's sung line, which stands just under its top zone, stays free of a mask.</summary>
    internal const double Spill = 4;

    /// <summary>
    /// Gives every block of <paramref name="content"/> (the lines of <paramref name="items"/>, and
    /// its other children such as the footer) its piece of <paramref name="mask"/>, a top-to-bottom
    /// gradient over <paramref name="host"/>'s height, or takes it off where the fade is at full
    /// strength or the block is out of view. Null <paramref name="mask"/>: off everywhere. Call
    /// after a layout pass (a scroll step moves the lines in the pass that follows it).
    /// </summary>
    public static void Apply(Control host, Panel content, ItemsControl items, LinearGradientBrush? mask)
    {
        var height = host.Bounds.Height;
        if (height <= 0) mask = null;
        double fullTop = height, fullBottom = 0;
        if (mask != null)
        {
            foreach (var stop in mask.GradientStops)
            {
                if (stop.Color.A != 255) continue;
                fullTop = Math.Min(fullTop, stop.Offset * height);
                fullBottom = Math.Max(fullBottom, stop.Offset * height);
            }
        }
        foreach (var child in content.Children)
        {
            if (ReferenceEquals(child, items) && items.ItemsPanelRoot is { } panel)
            {
                var origin = mask == null ? null : panel.TranslatePoint(default, host);
                foreach (var line in panel.Children)
                    Set(line, mask, origin is { } o ? o.Y + line.Bounds.Y : double.NaN, height, fullTop, fullBottom);
            }
            else
            {
                var at = mask == null ? null : child.TranslatePoint(default, host);
                Set(child, mask, at?.Y ?? double.NaN, height, fullTop, fullBottom);
            }
        }
    }

    private static void Set(Control line, LinearGradientBrush? mask, double top, double height, double fullTop, double fullBottom)
    {
        var bottom = top + line.Bounds.Height;
        var inFade = mask != null && !double.IsNaN(top) && line.IsVisible
                     && bottom + Spill > 0 && top - Spill < height          // in view
                     && (top - Spill < fullTop || bottom + Spill > fullBottom);
        if (!inFade)
        {
            if (line.OpacityMask != null) line.OpacityMask = null;
            return;
        }
        // The column's gradient in this line's own coordinates: it starts |top| above the line.
        var start = new RelativePoint(0, -top, RelativeUnit.Absolute);
        var end = new RelativePoint(0, height - top, RelativeUnit.Absolute);
        if (line.OpacityMask is LinearGradientBrush own && ReferenceEquals(own.GradientStops, mask!.GradientStops))
        {
            if (Math.Abs(own.StartPoint.Point.Y - start.Point.Y) < 0.01 && Math.Abs(own.EndPoint.Point.Y - end.Point.Y) < 0.01) return;
            own.StartPoint = start;
            own.EndPoint = end;
            return;
        }
        line.OpacityMask = new LinearGradientBrush { StartPoint = start, EndPoint = end, GradientStops = mask!.GradientStops };
    }
}
