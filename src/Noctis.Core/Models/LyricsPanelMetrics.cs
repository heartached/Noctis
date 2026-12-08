namespace Noctis.Models;

/// <summary>
/// Width of the lyrics side panel (Discord 12-08): its left edge drags like the queue drawer's,
/// within <see cref="Min"/>..<see cref="Max"/>, and with "Keep the Lyrics Panel Open" on the page
/// makes room for it as long as <see cref="MinPageWidth"/> is left beside it.
/// </summary>
public static class LyricsPanelMetrics
{
    /// <summary>The fixed panel width before the drag (unchanged for existing installs).</summary>
    public const double Default = 340;

    /// <summary>Narrowest: a short lyric line at the panel's 25 px still fits a few words.</summary>
    public const double Min = 280;

    /// <summary>Widest: past this the lines get too long to read at a glance.</summary>
    public const double Max = 600;

    /// <summary>The room the panel takes at the window's right edge beyond its own width: the
    /// wrapper's 8 px gutter on both sides of the panel and its 8 px margin to the edge.</summary>
    public const double Chrome = 24;

    /// <summary>The page keeps at least this width beside a kept-open panel; a narrower window
    /// lays the panel over the page instead, as with the setting off.</summary>
    public const double MinPageWidth = 480;

    /// <summary>A stored or dragged width, in range and on whole pixels; NaN / infinity read
    /// as the default.</summary>
    public static double Clamp(double width) =>
        double.IsFinite(width) ? Math.Clamp(Math.Round(width), Min, Max) : Default;

    /// <summary>The room a panel of <paramref name="width"/> takes from the page.</summary>
    public static double Outer(double width) => Clamp(width) + Chrome;

    /// <summary>Whether a content column <paramref name="hostWidth"/> wide holds the page and a
    /// panel of <paramref name="width"/> side by side. An unknown width (0, NaN: not laid out
    /// yet) counts as room.</summary>
    public static bool FitsBesidePage(double hostWidth, double width) =>
        !double.IsFinite(hostWidth) || hostWidth <= 0 || hostWidth - Outer(width) >= MinPageWidth;

    /// <summary>The widest a drag may make the panel in a content column
    /// <paramref name="hostWidth"/> wide: the page keeps <see cref="MinPageWidth"/>, never under
    /// <see cref="Min"/>.</summary>
    public static double MaxForHost(double hostWidth) =>
        !double.IsFinite(hostWidth) || hostWidth <= 0
            ? Max
            : Math.Clamp(Math.Floor(hostWidth - Chrome - MinPageWidth), Min, Max);
}
