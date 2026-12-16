using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Noctis.Helpers;

namespace Noctis.Services;

/// <summary>
/// Discord 12-15 (Halil): Settings › Appearance › Borders, None | Subtle | Normal | Strong. One
/// strength for every outline the app draws round a surface: the player bar, the idle pill and
/// the sidebar's ring (IslandOutlineBrush), the pop-ups' rim (PillDialogRimBrush), the menus'
/// edge (MenuV2BorderBrush), the Settings / About sheets' edge (SheetOutlineBrush) and the edge of
/// the Liquid Glass panels (GlassEdgeBrush), with their widths (IslandOutlineThickness,
/// OutlineThickness). Normal is the theme as it is drawn and adds nothing. App.SetAccent adds the
/// other levels' brushes to its accent overlay (merged last, so every theme, built-in, custom or
/// pack, and Liquid Glass follow live), next to the accent window tint.
/// </summary>
internal static class BorderStrength
{
    public const string None = "None";
    public const string Subtle = "Subtle";
    public const string Normal = "Normal";
    public const string Strong = "Strong";

    public static readonly string[] Levels = { None, Subtle, Normal, Strong };

    /// <summary>The outline brushes the level scales.</summary>
    internal static readonly string[] BrushKeys =
        { "IslandOutlineBrush", "PillDialogRimBrush", "MenuV2BorderBrush", "SheetOutlineBrush", "GlassEdgeBrush" };

    /// <summary>The outline widths: the island family's ring and every other 1px edge.</summary>
    internal const string IslandThicknessKey = "IslandOutlineThickness";
    internal const string ThicknessKey = "OutlineThickness";

    /// <summary>Below this contrast between a surface and the page, its outline is what tells
    /// them apart: None keeps it at Subtle there (a Light menu, #F0F0F0 on white and no shadow,
    /// 1.14:1; a custom theme's bar as pale as its page). The dark built-ins' bars sit at about
    /// 1.19:1 with no ring at all since 12-07, so that much needs none.</summary>
    internal const double OnlyEdgeContrast = 1.15;

    /// <summary>The Glass Opacity the bar's separation is judged at (the setting's default).</summary>
    private const double DefaultBarOpacity = 0.4;

    /// <summary>The ring Strong gives a bar that has none on its theme (the dark built-ins since
    /// 12-07): 1.7.4's ring, a quarter of the text colour.</summary>
    private const byte StrongRingFloor = 0x40;

    public static string Normalize(string? level) =>
        level != null && Levels.Contains(level, StringComparer.Ordinal) ? level : Normal;

    internal static double AlphaScale(string level) => level switch
    {
        None => 0,
        Subtle => 0.5,
        Strong => 2,
        _ => 1,
    };

    /// <summary>The island ring's width (1.5 as drawn). None keeps the width, only clear, so the
    /// bar's content does not move by a pixel.</summary>
    internal static double IslandWidth(string level) => level switch
    {
        Subtle => 1,
        Strong => 2,
        _ => 1.5,
    };

    /// <summary>The other edges' width (1 as drawn).</summary>
    internal static double Width(string level) => level == Strong ? 1.5 : 1;

    /// <summary>Adds <paramref name="level"/>'s outline brushes and widths, read from
    /// <paramref name="source"/> for <paramref name="variant"/>, to <paramref name="target"/>.
    /// Normal adds nothing; a key the theme lacks is left alone.</summary>
    public static void AddTo(ResourceDictionary target, IResourceNode source, ThemeVariant? variant, bool isLightTheme, string level)
    {
        level = Normalize(level);
        if (level == Normal) return;

        var scale = AlphaScale(level);
        Color? page = Read(source, variant, "AppMainBackground");
        foreach (var key in BrushKeys)
        {
            if (!source.TryGetResource(key, variant, out var value)) continue;
            var s = scale;
            if (s < AlphaScale(Subtle) && IsOnlyEdge(key, source, variant, page)) s = AlphaScale(Subtle);
            var floor = level == Strong && key == "IslandOutlineBrush"
                ? Color.FromArgb(StrongRingFloor, isLightTheme ? (byte)0 : (byte)255, isLightTheme ? (byte)0 : (byte)255, isLightTheme ? (byte)0 : (byte)255)
                : (Color?)null;
            if (Scale(value, s, floor) is { } scaled) target[key] = scaled;
        }
        target[IslandThicknessKey] = new Thickness(IslandWidth(level));
        target[ThicknessKey] = new Thickness(Width(level));
    }

    /// <summary>True where <paramref name="key"/>'s outline is the only thing between its surface
    /// and the page: menus (no shadow) whose fill is close to the page, and an island whose fill
    /// at the default Glass Opacity is.</summary>
    internal static bool IsOnlyEdge(string key, IResourceNode source, ThemeVariant? variant, Color? page)
    {
        if (page is not { } p) return false;
        p = Color.FromRgb(p.R, p.G, p.B);
        switch (key)
        {
            case "MenuV2BorderBrush":
                return Read(source, variant, "AppSidebarBackground") is { } menu
                       && ThemeDerivation.ContrastRatio(AlbumTintPalette.Flatten(menu, p), p) < OnlyEdgeContrast;
            case "IslandOutlineBrush":
                if (!(source.TryGetResource("IslandBackgroundColor", variant, out var f) && f is Color fill)) return false;
                var bar = IslandContrast.Surface(p, fill, DefaultBarOpacity);
                if (Read(source, variant, "IslandLiftBrush") is { } lift) bar = AlbumTintPalette.Flatten(lift, bar);
                return ThemeDerivation.ContrastRatio(bar, p) < OnlyEdgeContrast;
            default:
                return false;
        }
    }

    private static Color? Read(IResourceNode source, ThemeVariant? variant, string key) =>
        source.TryGetResource(key, variant, out var v) && v is ISolidColorBrush b
            ? Color.FromArgb((byte)Math.Round(b.Color.A * Math.Clamp(b.Opacity, 0, 1)), b.Color.R, b.Color.G, b.Color.B)
            : null;

    /// <summary><paramref name="c"/> with its alpha times <paramref name="scale"/> (at most opaque),
    /// at least <paramref name="floor"/> (whose colour it then takes when it had none).</summary>
    internal static Color Scale(Color c, double scale, Color? floor = null)
    {
        var a = (byte)Math.Clamp(Math.Round(c.A * scale), 0, 255);
        if (floor is { } fl && a < fl.A)
            return c.A == 0 ? fl : Color.FromArgb(fl.A, c.R, c.G, c.B);
        return Color.FromArgb(a, c.R, c.G, c.B);
    }

    internal static object? Scale(object? value, double scale, Color? floor = null)
    {
        switch (value)
        {
            case ISolidColorBrush solid:
                // Alpha and Opacity together: the glass edge is White at Opacity 0.22.
                var c = Color.FromArgb((byte)Math.Round(solid.Color.A * Math.Clamp(solid.Opacity, 0, 1)),
                    solid.Color.R, solid.Color.G, solid.Color.B);
                return new SolidColorBrush(Scale(c, scale, floor));
            case ILinearGradientBrush linear:
                var stops = new GradientStops();
                foreach (var stop in linear.GradientStops)
                    stops.Add(new GradientStop(Scale(stop.Color, scale, floor), stop.Offset));
                return new LinearGradientBrush
                {
                    StartPoint = linear.StartPoint,
                    EndPoint = linear.EndPoint,
                    SpreadMethod = linear.SpreadMethod,
                    Opacity = linear.Opacity,
                    GradientStops = stops,
                };
            default:
                return null;
        }
    }
}
