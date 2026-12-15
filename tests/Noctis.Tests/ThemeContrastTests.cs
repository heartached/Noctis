using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// WCAG AA for the six new overlays: every body-text / surface pair the app actually draws
/// (page, sidebar, cards, island, queue drawer, selected sidebar pill, accent buttons, the
/// now-playing row) clears 4.5:1; tertiary text clears 3:1. Translucent surfaces are
/// composited over the window background first, the way the screen shows them.
/// </summary>
public class ThemeContrastTests
{
    public static IEnumerable<object[]> Themes() => ThemeOverlayParityTests.NewThemeNames();

    private static Color ColorOf(ResourceDictionary d, string key)
    {
        Assert.True(d.TryGetValue(key, out var v), $"missing {key}");
        return v switch
        {
            Color c => c,
            ISolidColorBrush b => b.Color,
            // Gradient window backgrounds: use the mid-point of the stops as the reference tone.
            IGradientBrush g => Average(g.GradientStops.Select(s => s.Color)),
            _ => throw new Xunit.Sdk.XunitException($"{key} is a {v?.GetType().Name}, not a colour"),
        };
    }

    private static Color Average(IEnumerable<Color> colors)
    {
        var list = colors.ToList();
        return Color.FromRgb(
            (byte)list.Average(c => c.R), (byte)list.Average(c => c.G), (byte)list.Average(c => c.B));
    }

    /// <summary>Source-over composite of <paramref name="top"/> on an opaque <paramref name="under"/>.</summary>
    private static Color Over(Color top, Color under)
    {
        var a = top.A / 255.0;
        return Color.FromRgb(
            (byte)Math.Round(top.R * a + under.R * (1 - a)),
            (byte)Math.Round(top.G * a + under.G * (1 - a)),
            (byte)Math.Round(top.B * a + under.B * (1 - a)));
    }

    private static double Luminance(Color c)
    {
        static double Lin(byte ch)
        {
            var v = ch / 255.0;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Lin(c.R) + 0.7152 * Lin(c.G) + 0.0722 * Lin(c.B);
    }

    private static double Contrast(Color fg, Color bg)
    {
        var f = Over(fg, bg);
        var hi = Math.Max(Luminance(f), Luminance(bg));
        var lo = Math.Min(Luminance(f), Luminance(bg));
        return (hi + 0.05) / (lo + 0.05);
    }

    [AvaloniaTheory]
    [MemberData(nameof(Themes))]
    public void TextOnEverySurface_MeetsWcagAA(string theme)
    {
        var d = ThemeOverlayParityTests.LoadOverlay(theme);
        var black = Colors.Black;
        var window = Over(ColorOf(d, "AppWindowBackgroundBrush"), black);
        var main = Over(ColorOf(d, "AppMainBackground"), window);
        var sidebar = Over(ColorOf(d, "AppSidebarBackground"), window);
        var card = Over(ColorOf(d, "HomeCardBackground"), main);
        var island = Over(ColorOf(d, "IslandBackground"), main);
        var queue = Over(ColorOf(d, "QueueDrawerBackground"), main);
        var selected = Over(ColorOf(d, "SidebarSelectedBrush"), sidebar);
        var accent = Over(ColorOf(d, "AccentColorBrush"), black);
        var nowPlaying = Over(ColorOf(d, "NowPlayingRowBrush"), black);

        var high = ColorOf(d, "SystemControlForegroundBaseHighBrush");
        var medium = ColorOf(d, "SystemControlForegroundBaseMediumBrush");
        var mediumLow = ColorOf(d, "SystemControlForegroundBaseMediumLowBrush");
        var secondary = ColorOf(d, "SecondaryTextBrush");
        var tertiary = ColorOf(d, "TertiaryTextBrush");

        var failures = new List<string>();
        void Check(string label, Color fg, Color bg, double floor)
        {
            var r = Contrast(fg, bg);
            if (r < floor) failures.Add($"{label}: {r:0.00} < {floor}");
        }

        foreach (var (name, surface) in new[] { ("page", main), ("sidebar", sidebar), ("card", card) })
        {
            Check($"primary text on {name}", high, surface, 4.5);
            Check($"medium text on {name}", medium, surface, 4.5);
            Check($"secondary text on {name}", secondary, surface, 4.5);
            Check($"tertiary text on {name}", tertiary, surface, 3.0);
            Check($"medium-low text on {name}", mediumLow, surface, 3.0);
        }
        Check("island text", ColorOf(d, "IslandForeground"), island, 4.5);
        Check("island secondary", ColorOf(d, "IslandForegroundSecondary"), island, 4.5);
        Check("island tertiary", ColorOf(d, "IslandForegroundTertiary"), island, 3.0);
        Check("queue drawer text", ColorOf(d, "QueueDrawerForeground"), queue, 4.5);
        Check("primary text on selected sidebar pill", high, selected, 4.5);
        Check("accent button text", ColorOf(d, "AccentForegroundBrush"), accent, 4.5);
        Check("now-playing row text", ColorOf(d, "NowPlayingRowForegroundBrush"), nowPlaying, 4.5);
        Check("accent text on page", ColorOf(d, "AccentTextBrush"), main, 3.0);

        Assert.True(failures.Count == 0, $"{theme}:\n  " + string.Join("\n  ", failures));
    }

    // ── All six built-in themes, resolved the way the running app resolves them ──────────
    // (base ThemeDictionary for the variant + the theme overlay + the accent overlay, through a
    // real App's SetAccent / SetTheme), each pair on the surface its consumer really draws it on.

    public static IEnumerable<object[]> BuiltInThemes() => new[]
    {
        Noctis.App.ThemeGray, Noctis.App.ThemeDark, Noctis.App.ThemeMidnight,
        Noctis.App.ThemeLight, Noctis.App.ThemeInk, Noctis.App.ThemeSmoke,
    }.Select(t => new object[] { t });

    /// <summary>The default accent and the presets at both ends of the range (near-white Lemon,
    /// Arctic, Silver; near-black Navy, Plum, Wine).</summary>
    private static readonly string[] ExtremeAccents =
        { "#E74856", "#FFE45C", "#8ED6F8", "#B8BCC4", "#1F2A7A", "#6E2C68", "#8E1B3A" };

    /// <summary>Settings › Glass Opacity's default: the island's fill (IslandBackgroundColor at
    /// this opacity, PlaybackBarView.axaml) over the page.</summary>
    private const double DefaultIslandOpacity = 0.4;

    private static Noctis.App? s_app;

    private static Noctis.App RealApp()
    {
        if (s_app == null)
        {
            var app = new Noctis.App();
            app.Initialize();
            s_app = app;
        }
        return s_app;
    }

    /// <summary>A resolved colour with a brush's Opacity folded into its alpha.</summary>
    private static Color Resolved(Noctis.App app, string key)
    {
        Assert.True(app.TryGetResource(key, app.ActualThemeVariant, out var v), $"missing {key}");
        return v switch
        {
            Color c => c,
            ISolidColorBrush b => Color.FromArgb((byte)Math.Round(b.Color.A * b.Opacity), b.Color.R, b.Color.G, b.Color.B),
            IGradientBrush g => Average(g.GradientStops.Select(s => s.Color)),
            _ => throw new Xunit.Sdk.XunitException($"{key} is a {v?.GetType().Name}, not a colour"),
        };
    }

    private sealed record Surfaces(Color Page, Color Sidebar, Color Card, Color SettingsCard, Color PillCard,
        Color MenuHover, Color Queue, Color IslandPill, Color Island);

    private static Surfaces SurfacesOf(Noctis.App app)
    {
        Color R(string k) => Resolved(app, k);
        var window = Over(R("AppWindowBackgroundBrush"), Colors.Black);
        var page = Over(R("AppMainBackground"), window);
        var sidebar = Over(R("AppSidebarBackground"), window);
        var islandColor = R("IslandBackgroundColor");
        return new Surfaces(
            page,
            sidebar,
            Over(R("HomeCardBackground"), page),
            // Settings cards / rows (SettingsView Border.setting-card, setting-row).
            Over(R("SystemControlBackgroundListLowBrush"), page),
            // Pop-up card (PillDialog.axaml PillDialogHost Background).
            Over(R("SystemControlBackgroundAltHighBrush"), Colors.Black),
            // Menus paint AppSidebarBackground (Styles.axaml ContextMenu / MenuFlyoutPresenter).
            Over(R("MenuV2HoverBrush"), sidebar),
            Over(R("QueueDrawerBackground"), page),
            // Notice / drop pills, the search capsule, the volume pop-up.
            Over(R("IslandBackground"), page),
            Over(Color.FromArgb((byte)Math.Round(255 * DefaultIslandOpacity), islandColor.R, islandColor.G, islandColor.B), page));
    }

    [AvaloniaTheory]
    [MemberData(nameof(BuiltInThemes))]
    public void BuiltInTheme_TextAndControlCues_ReadOnTheSurfacesTheyAreDrawnOn(string theme)
    {
        var app = RealApp();
        app.SetAccent(ExtremeAccents[0]);
        app.SetTheme(theme);
        Color R(string k) => Resolved(app, k);
        var s = SurfacesOf(app);
        var failures = new List<string>();
        void Check(string label, Color fg, Color bg, double floor)
        {
            var r = Contrast(fg, bg);
            if (r < floor) failures.Add($"{label}: {r:0.00} < {floor}");
        }

        foreach (var (name, surface) in new[]
                 {
                     ("page", s.Page), ("sidebar", s.Sidebar), ("card", s.Card),
                     ("settings card", s.SettingsCard), ("pop-up card", s.PillCard),
                 })
        {
            Check($"primary text on {name}", R("SystemControlForegroundBaseHighBrush"), surface, 4.5);
            Check($"secondary text on {name}", R("SystemControlForegroundBaseMediumBrush"), surface, 4.5);
        }
        Check("menu item text", R("MenuFlyoutItemForeground"), s.Sidebar, 4.5);
        Check("menu item text on a hovered row", R("MenuFlyoutItemForeground"), s.MenuHover, 4.5);
        // Shortcut text (MenuItem PART_InputGestureText) and the menu tiles' labels.
        Check("menu shortcut text", R("MenuV2SecondaryBrush"), s.Sidebar, 4.5);
        Check("menu shortcut text on a hovered row", R("MenuV2SecondaryBrush"), s.MenuHover, 4.5);
        Check("menu icon", R("MenuV2IconBrush"), s.MenuHover, 3.0);
        Check("queue drawer text", R("QueueDrawerForeground"), s.Queue, 4.5);
        Check("island-pill text", R("IslandForeground"), s.IslandPill, 4.5);
        Check("island-pill secondary text", R("IslandForegroundSecondary"), s.IslandPill, 4.5);
        Check("island-pill tertiary text", R("IslandForegroundTertiary"), s.IslandPill, 3.0);
        // Lit stars (ratings, favourite artists, starred playlists): on the page and in the sidebar.
        Check("star on page", R("StarGoldBrush"), s.Page, 3.0);
        // The sidebar rail paints IslandBackground (MainWindow's GlassPanel), dark on Light too.
        Check("star in the sidebar rail", R("StarGoldBrush"), s.IslandPill, 3.0);

        // Control cues: a control whose only cue sits under ~1.3:1 is practically invisible.
        Check("text box outline (TextBox.crisp-input) on page", R("InputOutlineBrush"), s.Page, 1.3);
        Check("selected row (TrackListMultiSelectBrush, Genres / Artists lists) on page", R("TrackListMultiSelectBrush"), s.Page, 1.2);
        Check("selected row (TrackListMultiSelectBrush, queue chip) in the queue drawer", R("TrackListMultiSelectBrush"), s.Queue, 1.2);
        // Rail buttons, sidebar rows and the search capsule all sit on IslandBackground.
        Check("rail / search capsule hover (SidebarHoverBrush) on the rail", R("SidebarHoverBrush"), s.IslandPill, 1.1);
        Check("toggle track off (LottieToggle) on a settings card", R("ToggleTrackOffBrush"), s.SettingsCard, 1.3);
        Check("toggle knob off on its track", R("ToggleKnobOffBrush"), Over(R("ToggleTrackOffBrush"), s.SettingsCard), 3.0);

        // The island's own fill on a dark theme: its text reads as the theme set it (a light theme's
        // pill is checked against the page under it at runtime, PlaybackBarView.UpdateSurfaceContrast).
        if (app.ActualThemeVariant != Avalonia.Styling.ThemeVariant.Light)
        {
            Check("island text", R("IslandForeground"), s.Island, 4.5);
            Check("island secondary text", R("IslandForegroundSecondary"), s.Island, 4.5);
        }

        Assert.True(failures.Count == 0, $"{theme}:\n  " + string.Join("\n  ", failures));
    }

    /// <summary>Every accent preset on every built-in theme: the text on an accent fill (accent
    /// buttons, the now-playing row, the toggle knob) and the accent text on the page clear 3:1,
    /// the floor AccentPalette documents for them.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(BuiltInThemes))]
    public void BuiltInTheme_EveryAccentPreset_KeepsAccentTextAndFillsReadable(string theme)
    {
        var app = RealApp();
        var failures = new List<string>();
        try
        {
            foreach (var preset in Noctis.App.AccentPresets)
            {
                app.SetAccent(preset.Hex);
                app.SetTheme(theme);
                Color R(string k) => Resolved(app, k);
                var s = SurfacesOf(app);
                void Check(string label, Color fg, Color bg, double floor)
                {
                    var r = Contrast(fg, bg);
                    if (r < floor) failures.Add($"{preset.Name} {preset.Hex} {label}: {r:0.00} < {floor}");
                }

                Check("accent button text", R("AccentForegroundBrush"), Over(R("AccentButtonBackground"), s.Page), 3.0);
                Check("toggle knob on its accent track", R("AccentForegroundBrush"), Over(R("AccentColorBrush"), s.SettingsCard), 3.0);
                Check("checked toggle-button label", R("ToggleButtonForegroundChecked"), Over(R("AccentColorBrush"), s.Page), 3.0);
                Check("now-playing row text", R("NowPlayingRowForegroundBrush"), Over(R("NowPlayingRowBrush"), s.Page), 3.0);
                Check("accent text on page", R("AccentTextBrush"), s.Page, 3.0);
                Check("accent text on a pop-up card", R("AccentTextBrush"), s.PillCard, 3.0);
            }
        }
        finally
        {
            app.SetAccent(ExtremeAccents[0]);
        }
        Assert.True(failures.Count == 0, $"{theme}:\n  " + string.Join("\n  ", failures));
    }

    /// <summary>The island's seek / volume fill (IslandSliderFilled, the accent) on the island,
    /// for the extreme presets on the dark themes: IslandContrast's own 3:1 for that fill (Navy
    /// on Smoke's island pill was 1.00:1). A light theme's island is checked against its page at
    /// runtime (IslandContrast).</summary>
    [AvaloniaTheory]
    [MemberData(nameof(BuiltInThemes))]
    public void BuiltInTheme_ExtremeAccents_KeepTheIslandSliderFillVisible(string theme)
    {
        var app = RealApp();
        var failures = new List<string>();
        try
        {
            foreach (var accent in ExtremeAccents)
            {
                app.SetAccent(accent);
                app.SetTheme(theme);
                if (app.ActualThemeVariant == Avalonia.Styling.ThemeVariant.Light) return;
                var s = SurfacesOf(app);
                var fill = Resolved(app, "IslandSliderFilled");
                // Settings' sliders (SettingsView) paint the same fill on a settings card: there the
                // bar is a control cue's, practically invisible under ~1.3:1.
                foreach (var (name, surface, floor) in new[] { ("island", s.Island, 3.0), ("island pill", s.IslandPill, 3.0), ("settings card", s.SettingsCard, 1.3) })
                {
                    var r = Contrast(fill, surface);
                    if (r < floor) failures.Add($"{accent} slider fill on {name}: {r:0.00} < {floor}");
                }
            }
        }
        finally
        {
            app.SetAccent(ExtremeAccents[0]);
        }
        Assert.True(failures.Count == 0, $"{theme}:\n  " + string.Join("\n  ", failures));
    }

    /// <summary>Midnight leaves ~50 base keys to the values tuned for Gray (#252525). The opaque
    /// surfaces among them were neutral greys on a navy theme: the island fill (#202020), the
    /// queue drawer (#1C1C1C) and the artwork placeholder (#2E2E2E). They follow the navy
    /// palette now (blue channel clearly above red, like every Midnight surface).</summary>
    [AvaloniaFact]
    public void Midnight_OpaqueSurfacesItInherits_FollowItsNavyPalette()
    {
        var app = RealApp();
        app.SetAccent(ExtremeAccents[0]);
        app.SetTheme(Noctis.App.ThemeMidnight);
        foreach (var key in new[] { "IslandBackgroundColor", "QueueDrawerBackground", "ArtworkPlaceholderBackground" })
        {
            var c = Resolved(app, key);
            Assert.True(c.B - c.R >= 0x10, $"{key} {c} is not navy");
        }
    }
}
