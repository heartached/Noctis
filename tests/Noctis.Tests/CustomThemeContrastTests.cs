using System.Globalization;
using System.Text;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Plugins;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// WCAG AA for custom themes (ThemeDerivation.Derive) and content-pack themes
/// (PackThemeBuilder) the way the app shows them: the base dictionary of the variant, the derived
/// overlay and the accent overlay, every key resolved through the real App.SetTheme like a
/// DynamicResource consumer resolves it. Text on every surface the app draws it on (page, the
/// sidebar colour, which paints every menu, tooltip and the folder pane, the Home / Settings
/// cards, the island, the queue drawer, accent fills) clears 4.5:1 (tertiary / large / icons
/// 3:1); a control whose only cue is a fill or an outline clears 1.3:1. Translucent colours are
/// composited over what lies under them. Set NOCTIS_THEME_MATRIX=&lt;file&gt; to dump every ratio.
/// </summary>
public class CustomThemeContrastTests
{
    private static Noctis.App? s_app;
    private static CustomThemeDefinition? s_custom;
    private static PackTheme? s_pack;

    /// <summary>Name, base mode (follows the page brightness), main, sidebar.</summary>
    public static readonly (string Name, string Mode, string Main, string Sidebar)[] Palettes =
    {
        ("navy", "Dark", "#0E1322", "#1A2238"),
        ("teal", "Dark", "#0E2A2B", "#12332F"),
        ("wine", "Dark", "#2A0E14", "#3A141C"),
        ("black", "Dark", "#000000", "#0A0A0A"),
        ("grey44", "Dark", "#444444", "#3A3A3A"),
        ("grey80", "Light", "#808080", "#8C8C8C"),
        ("cream", "Light", "#FAF1E4", "#F0E5D2"),
        ("paleblue", "Light", "#E6F0FA", "#D6E4F2"),
        ("white", "Light", "#FFFFFF", "#F5F5F5"),
        // The sidebar colour far from the page: it paints every menu and tooltip.
        ("dark+lightside", "Dark", "#121212", "#F0F0F0"),
        ("light+darkside", "Light", "#F5F5F5", "#121212"),
    };

    /// <summary>Crimson (default), Navy and Lemon (the darkest / palest presets), a mid blue.</summary>
    public static readonly string[] Accents = { "#E74856", "#1F2A7A", "#FFE45C", "#2A7FCF" };

    public static IEnumerable<object[]> Cases()
    {
        foreach (var kind in new[] { "custom", "pack" })
        foreach (var p in Palettes)
        foreach (var a in Accents)
            yield return new object[] { kind, p.Name, a };
    }

    private static Noctis.App RealApp()
    {
        if (s_app == null)
        {
            var app = new Noctis.App();
            app.Initialize();
            app.CustomThemeResolver = id => s_custom != null && s_custom.Id == id ? s_custom : null;
            app.PackThemeResolver = key => s_pack != null && s_pack.Key == key ? s_pack : null;
            s_app = app;
        }
        return s_app;
    }

    /// <summary>Applies the palette as a custom or pack theme and returns a resolver for its keys.</summary>
    internal static Func<string, object?> Apply(string kind, string palette, string accent)
    {
        var p = Palettes.Single(x => x.Name == palette);
        var app = RealApp();
        app.SetTintWindowWithAccent(false);
        app.SetAccent(accent);
        if (kind == "custom")
        {
            s_custom = new CustomThemeDefinition
            {
                Id = "m-" + palette, Name = palette, BaseMode = p.Mode,
                MainBackgroundHex = p.Main, SidebarBackgroundHex = p.Sidebar, AccentHex = accent,
            };
            app.SetTheme("Custom:" + s_custom.Id);
        }
        else
        {
            s_pack = new PackTheme("matrixpack", "Matrix Pack", palette, palette, p.Mode == "Light", accent,
                new Dictionary<string, Color>
                {
                    ["AppMainBackground"] = Color.Parse(p.Main),
                    ["AppSidebarBackground"] = Color.Parse(p.Sidebar),
                });
            app.SetTheme(Noctis.App.PackThemePrefix + s_pack.Key);
        }
        return key => app.TryGetResource(key, app.ActualThemeVariant, out var v) ? v : null;
    }

    internal static Color ColorOf(Func<string, object?> r, string key) => r(key) switch
    {
        Color c => c,
        ISolidColorBrush b => Color.FromArgb((byte)Math.Round(b.Color.A * b.Opacity), b.Color.R, b.Color.G, b.Color.B),
        null => throw new Xunit.Sdk.XunitException($"missing {key}"),
        var v => throw new Xunit.Sdk.XunitException($"{key} is a {v.GetType().Name}, not a colour"),
    };

    internal static Color Over(Color top, Color under)
    {
        var a = top.A / 255.0;
        return Color.FromRgb(
            (byte)Math.Round(top.R * a + under.R * (1 - a)),
            (byte)Math.Round(top.G * a + under.G * (1 - a)),
            (byte)Math.Round(top.B * a + under.B * (1 - a)));
    }

    internal static double Contrast(Color fg, Color bg) => ThemeDerivation.ContrastRatio(Over(fg, bg), bg);

    /// <summary>Every checked pair: label, ratio, floor.</summary>
    internal static List<(string Label, double Ratio, double Floor, bool Owned)> Pairs(Func<string, object?> r)
    {
        var black = Colors.Black;
        var window = Over(ColorOf(r, "AppWindowBackgroundBrush"), black);
        var page = Over(ColorOf(r, "AppMainBackground"), window);
        var sidebar = Over(ColorOf(r, "AppSidebarBackground"), page);
        var baseLow = Over(ColorOf(r, "SystemControlBackgroundBaseLowBrush"), page);
        var card = Over(ColorOf(r, "HomeCardBackground"), page);
        var island = Over(ColorOf(r, "IslandBackground"), page);
        var queue = Over(ColorOf(r, "QueueDrawerBackground"), page);
        var accent = Over(ColorOf(r, "AccentColorBrush"), page);
        var nowPlaying = Over(ColorOf(r, "NowPlayingRowBrush"), page);
        var pill = Over(ColorOf(r, "PillFieldBackground"), baseLow);
        var track = Over(ColorOf(r, "ToggleTrackOffBrush"), baseLow);

        var high = ColorOf(r, "SystemControlForegroundBaseHighBrush");
        var medium = ColorOf(r, "SystemControlForegroundBaseMediumBrush");
        var mediumLow = ColorOf(r, "SystemControlForegroundBaseMediumLowBrush");
        var primary = ColorOf(r, "PrimaryTextBrush");
        var secondary = ColorOf(r, "SecondaryTextBrush");
        var tertiary = ColorOf(r, "TertiaryTextBrush");

        var list = new List<(string, double, double, bool)>();
        // Owned = what the custom / pack derivation decides; the rest is the accent overlay's or the
        // base dictionaries' own design (the same numbers on the built-in themes), dumped only.
        void Add(string label, Color fg, Color bg, double floor, bool owned = true) => list.Add((label, Contrast(fg, bg), floor, owned));

        foreach (var (name, surface) in new[] { ("page", page), ("sidebar/menu", sidebar), ("baseLow card", baseLow), ("home card", card) })
        {
            Add($"text high on {name}", high, surface, 4.5);
            Add($"text medium on {name}", medium, surface, 4.5);
            Add($"text mediumHigh on {name}", ColorOf(r, "SystemControlForegroundBaseMediumHighBrush"), surface, 4.5);
            Add($"text mediumLow on {name}", mediumLow, surface, 3.0);
            Add($"PrimaryText on {name}", primary, surface, 4.5);
            Add($"SecondaryText on {name}", secondary, surface, 4.5);
            Add($"TertiaryText on {name}", tertiary, surface, 3.0);
        }
        Add("menu secondary text on sidebar/menu", ColorOf(r, "MenuV2SecondaryBrush"), sidebar, 4.5);
        Add("menu icon on sidebar/menu", ColorOf(r, "MenuV2IconBrush"), sidebar, 3.0);
        Add("text high on pill field", high, pill, 4.5);
        Add("island text", ColorOf(r, "IslandForeground"), island, 4.5);
        Add("island secondary", ColorOf(r, "IslandForegroundSecondary"), island, 4.5);
        Add("island tertiary", ColorOf(r, "IslandForegroundTertiary"), island, 3.0);
        Add("queue drawer text", ColorOf(r, "QueueDrawerForeground"), queue, 4.5);
        Add("accent button text", ColorOf(r, "AccentForegroundBrush"), accent, 4.5, owned: false);
        Add("now-playing row text", ColorOf(r, "NowPlayingRowForegroundBrush"), nowPlaying, 4.5, owned: false);
        Add("AccentText on page", ColorOf(r, "AccentTextBrush"), page, 3.0);
        Add("AccentTextExact on page", ColorOf(r, "AccentTextExactBrush"), page, 3.0);
        Add("AccentTextExact on baseLow card", ColorOf(r, "AccentTextExactBrush"), baseLow, 3.0);
        Add("star gold on page", ColorOf(r, "StarGoldBrush"), page, 3.0, owned: false);
        Add("rank gold on page", ColorOf(r, "RankGoldBrush"), page, 3.0, owned: false);
        // Control cues.
        Add("toggle track (off) vs card", ColorOf(r, "ToggleTrackOffBrush"), baseLow, 1.3);
        Add("toggle knob (off) vs track", ColorOf(r, "ToggleKnobOffBrush"), track, 1.3);
        Add("toggle / slider accent fill vs card", ColorOf(r, "ToggleSwitchFillOn"), baseLow, 1.3, owned: false);
        // An accent pill reads by its fill or, where the fill melts into the page, its outline.
        list.Add(("accent pill (fill or outline) vs page",
            Math.Max(Contrast(accent, page), Contrast(ColorOf(r, "AccentBorderBrush"), page)), 1.3, true));
        list.Add(("accent pill (fill or outline) vs card",
            Math.Max(Contrast(accent, baseLow), Contrast(ColorOf(r, "AccentBorderBrush"), baseLow)), 1.3, true));
        Add("input outline vs page", ColorOf(r, "InputOutlineBrush"), page, 1.3);
        Add("multi-select fill vs page", ColorOf(r, "TrackListMultiSelectBrush"), page, 1.3);
        Add("selection outline vs page", ColorOf(r, "SelectionStrokeBrush"), page, 1.3);
        Add("island slider rest vs island", ColorOf(r, "IslandSliderUnfilled"), island, 1.3);
        return list;
    }

    /// <summary>Opaque surfaces the derivation must take from the theme's own colours: a fixed
    /// grey from the Gray / Light base reads as a wrong patch on a tinted or light page.</summary>
    internal static readonly string[] ThemeFollowingSurfaces = { "QueueDrawerBackground", "ArtworkPlaceholderBackground" };

    [AvaloniaTheory]
    [MemberData(nameof(Cases))]
    public void TextAndControlsOnEverySurface_AreReadable(string kind, string palette, string accent)
    {
        var r = Apply(kind, palette, accent);
        try
        {
            var failures = Pairs(r).Where(p => p.Owned && p.Ratio < p.Floor)
                .Select(p => $"{p.Label}: {p.Ratio:0.00} < {p.Floor}").ToList();

            // A theme-following surface stays on the page's side: same polarity, near its tone.
            var page = Over(ColorOf(r, "AppMainBackground"), Colors.Black);
            foreach (var key in ThemeFollowingSurfaces)
            {
                var c = Over(ColorOf(r, key), page);
                var ratio = ThemeDerivation.ContrastRatio(c, page);
                if (ratio > 2.0) failures.Add($"{key} {c} on page {page}: {ratio:0.00} > 2 (not the theme's tone)");
            }
            Assert.True(failures.Count == 0, $"{kind} {palette} accent {accent}:\n  " + string.Join("\n  ", failures));
        }
        finally
        {
            RealApp().SetTheme(Noctis.App.ThemeGray);
        }
    }

    /// <summary>Writes every ratio of every case to NOCTIS_THEME_MATRIX (a report, never fails).</summary>
    [AvaloniaFact]
    public void DumpMatrix()
    {
        var path = Environment.GetEnvironmentVariable("NOCTIS_THEME_MATRIX");
        if (string.IsNullOrEmpty(path)) return;
        var sb = new StringBuilder("kind\tpalette\taccent\tpair\tratio\tfloor\tok\n");
        string[] valueKeys =
        {
            "AppMainBackground", "AppSidebarBackground", "SystemControlBackgroundBaseLowBrush", "HomeCardBackground",
            "SystemControlForegroundBaseHighBrush", "SystemControlForegroundBaseMediumHighBrush",
            "SystemControlForegroundBaseMediumBrush", "SystemControlForegroundBaseMediumLowBrush",
            "SystemControlForegroundBaseLowBrush", "PrimaryTextBrush", "SecondaryTextBrush", "TertiaryTextBrush",
            "MenuV2SecondaryBrush", "MenuV2IconBrush", "QueueDrawerBackground", "QueueDrawerForeground",
            "ArtworkPlaceholderBackground", "InputOutlineBrush", "TrackListMultiSelectBrush", "AccentTextBrush",
            "AccentTextExactBrush", "SelectionStrokeBrush", "AccentBorderBrush", "ToggleTrackOffBrush", "StarGoldBrush",
        };
        void Values(string label, Func<string, object?> r)
        {
            foreach (var k in valueKeys)
                sb.Append(CultureInfo.InvariantCulture, $"value\t{label}\t\t{k}\t{(r(k) is { } v ? ColorOf(r, k).ToString() : "missing")}\t\t\n");
        }
        try
        {
            var app = RealApp();
            foreach (var builtIn in new[] { Noctis.App.ThemeGray, Noctis.App.ThemeLight, Noctis.App.ThemeInk })
            {
                app.SetAccent(Accents[0]);
                app.SetTheme(builtIn);
                Values(builtIn, key => app.TryGetResource(key, app.ActualThemeVariant, out var v) ? v : null);
            }
            foreach (var p in Palettes)
                Values("custom " + p.Name, Apply("custom", p.Name, Accents[0]));

            foreach (var c in Cases())
            {
                var (kind, palette, accent) = ((string)c[0], (string)c[1], (string)c[2]);
                var r = Apply(kind, palette, accent);
                foreach (var p in Pairs(r))
                    sb.Append(CultureInfo.InvariantCulture, $"{kind}\t{palette}\t{accent}\t{p.Label}\t{p.Ratio:0.00}\t{p.Floor}\t{(p.Ratio >= p.Floor ? "ok" : p.Owned ? "FAIL" : "fail-not-owned")}\n");
                var page = Over(ColorOf(r, "AppMainBackground"), Colors.Black);
                foreach (var key in ThemeFollowingSurfaces)
                {
                    var col = Over(ColorOf(r, key), page);
                    var ratio = ThemeDerivation.ContrastRatio(col, page);
                    sb.Append(CultureInfo.InvariantCulture, $"{kind}\t{palette}\t{accent}\t{key} {col} vs page\t{ratio:0.00}\t<=2\t{(ratio <= 2 ? "ok" : "FAIL")}\n");
                }
            }
        }
        finally
        {
            RealApp().SetTheme(Noctis.App.ThemeGray);
        }
        File.WriteAllText(path, sb.ToString());
    }
}
