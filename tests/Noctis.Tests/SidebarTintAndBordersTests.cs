using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-15, 1.8.0 on Windows. Duckyvictus ("Sidebar Color 'bug'"): on the Dark theme the
/// sidebar rail became a light grey pill (#1E1E1E at the default Glass Opacity, #2F2F2F at full)
/// on the black page, where 1.7.4 drew it level with the page; and with "Tint window with accent
/// colour" on, the rail (and the bar, the menus, the queue) kept their untinted colours. Halil:
/// one Borders setting for every outline (None, Subtle, Normal, Strong).
/// </summary>
public class SidebarTintAndBordersTests
{
    internal sealed class Themed : IDisposable
    {
        public required Noctis.App App;
        public required Application Host;
        public Avalonia.Styling.ThemeVariant? OldVariant;
        public int Merged;

        public void Dispose()
        {
            while (Host.Resources.MergedDictionaries.Count > Merged)
                Host.Resources.MergedDictionaries.RemoveAt(Host.Resources.MergedDictionaries.Count - 1);
            Host.RequestedThemeVariant = OldVariant;
        }
    }

    /// <summary>The theme laid on the headless application as App.SetTheme lays it in the app.</summary>
    internal static Themed Theme(string theme, string accent = "#2A7FCF")
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var host = Application.Current!;
        var t = new Themed
        {
            App = new Noctis.App { ThemeHost = host }, Host = host,
            OldVariant = host.RequestedThemeVariant, Merged = host.Resources.MergedDictionaries.Count,
        };
        t.App.SetAccent(accent);
        t.App.SetTheme(theme);
        return t;
    }

    private static GlassPanel Glass(SidebarAutoHideTests.Shell s) => s.Window.FindControl<GlassPanel>("SidebarGlass")!;

    private static Color Rail(SidebarAutoHideTests.Shell s) => ((ISolidColorBrush)Glass(s).Background!).Color;

    private static Color Page(Application host) =>
        host.TryGetResource("AppMainBackground", host.ActualThemeVariant, out var v) && v is ISolidColorBrush b ? b.Color : default;

    // ── Item 1: the Dark theme's rail ──

    [AvaloniaTheory]
    [InlineData(0.4, "#FF0C0C0C")] // 1.8.0: #1E1E1E; 1.7.4: #000000 (no shape), its bar #0C0C0C
    [InlineData(1.0, "#FF1E1E1E")] // 1.8.0: #2F2F2F
    [InlineData(0.0, "#FF000000")]
    public void DarkTheme_RailIsMuchDarkerThanIn180_AndStillAPill(double opacity, string expected)
    {
        using var t = Theme("Dark");
        using var s = SidebarAutoHideTests.Start(() => new AppSettings { Theme = "Dark", PlaybackBarBackgroundOpacity = opacity });
        ArtistAboutSheetTests.PumpFor(300);

        Assert.Equal(Colors.Black, Page(t.Host));
        Assert.Equal(Color.Parse(expected), Rail(s));
        Assert.Equal(Color.Parse(expected), s.Window.SidebarSurfaceColor);       // no wash on Dark's rail
        var lift = s.Window.FindControl<Border>("SidebarLift")!;
        Assert.Equal(0, ((ISolidColorBrush)lift.Background!).Color.A);
        // Still the bar's look: its round ends and its white text on the dark rail.
        Assert.Equal(new CornerRadius(30), s.Rail.CornerRadius);
        Assert.False(s.Window.FindControl<Border>("SidebarScope")!.Resources.ContainsKey("IslandForeground"));
    }

    [AvaloniaTheory]
    [InlineData("Gray")]
    [InlineData("Ink")]
    [InlineData("Midnight")]
    public void OtherDarkThemes_RailKeepsTheBarsColourAndWash(string theme)
    {
        using var t = Theme(theme);
        using var s = SidebarAutoHideTests.Start(() => new AppSettings { Theme = theme, PlaybackBarBackgroundOpacity = 0.4 });
        ArtistAboutSheetTests.PumpFor(300);

        Assert.True(s.Window.TryFindResource("IslandBackgroundColor", s.Window.ActualThemeVariant, out var f));
        Assert.Equal(Noctis.Helpers.IslandContrast.Surface(Page(t.Host), (Color)f!, 0.4), Rail(s));
        Assert.True(s.Window.SidebarSurfaceColor!.Value.R > Rail(s).R, "the bar's white wash is gone from the rail");
    }

    // ── Item 2: the accent window tint reaches the rail, like the page ──

    /// <summary>How far <paramref name="to"/> moved from <paramref name="from"/> toward
    /// <paramref name="accent"/>, on the channel where the accent differs most.</summary>
    private static double Step(Color from, Color to, Color accent)
    {
        var d = new[] { (accent.R - from.R, to.R - from.R), (accent.G - from.G, to.G - from.G), (accent.B - from.B, to.B - from.B) }
            .OrderByDescending(p => Math.Abs(p.Item1)).First();
        return (double)d.Item2 / d.Item1;
    }

    [AvaloniaTheory]
    [InlineData("Dark")]
    [InlineData("Gray")]
    [InlineData("Ink")]
    [InlineData("Light")]
    public void TintTurnedOnWhileOpen_ShadesTheRailAsMuchAsThePage(string theme)
    {
        using var t = Theme(theme);
        using var s = SidebarAutoHideTests.Start(() => new AppSettings { Theme = theme, PlaybackBarBackgroundOpacity = 0.4 });
        ArtistAboutSheetTests.PumpFor(300);
        var page = Page(t.Host);
        var rail = s.Window.SidebarSurfaceColor!.Value;

        t.App.SetTintWindowWithAccent(true);
        ArtistAboutSheetTests.PumpFor(300);
        var blue = Color.Parse("#2A7FCF");
        var pageStep = Step(page, Page(t.Host), blue);
        Assert.True(pageStep > 0.02, $"the page took no shade ({pageStep:0.000})");
        var railOn = s.Window.SidebarSurfaceColor!.Value;
        // 1.8.0: the rail showed only what its 60 % see-through fill let through of the page's.
        var expected = ThemeDerivation.Mix(rail, blue, pageStep);
        Assert.True(Math.Abs(railOn.R - expected.R) <= 2 && Math.Abs(railOn.G - expected.G) <= 2 && Math.Abs(railOn.B - expected.B) <= 2,
            $"{theme}: rail {rail} -> {railOn}, expected {expected} (the page's step {pageStep:0.000})");

        // A new accent re-shades it; off brings the theme's own colour back.
        t.App.SetAccent("#E74856");
        ArtistAboutSheetTests.PumpFor(300);
        var red = s.Window.SidebarSurfaceColor!.Value;
        Assert.True(red.R - red.B > railOn.R - railOn.B, $"{red}: the rail kept the old accent's shade");
        t.App.SetTintWindowWithAccent(false);
        ArtistAboutSheetTests.PumpFor(300);
        Assert.Equal(rail, s.Window.SidebarSurfaceColor!.Value);
    }

    [AvaloniaFact]
    public void Tint_ShadesTheBarMenusAndQueue_ByThePagesStep()
    {
        using var t = Theme("Gray");
        Color C(string key) => t.Host.TryGetResource(key, t.Host.ActualThemeVariant, out var v)
            ? v is Color c ? c : ((ISolidColorBrush)v!).Color : default;
        var before = AccentWindowTint.SurfaceKeys.Where(k => k != "SidebarRailColor").ToDictionary(k => k, C);
        var page = C("AppMainBackground");
        t.App.SetTintWindowWithAccent(true);
        var blue = Color.Parse("#2A7FCF");
        var step = Step(page, C("AppMainBackground"), blue);
        foreach (var (key, was) in before)
        {
            var now = C(key);
            Assert.Equal(was.A, now.A);
            var expected = ThemeDerivation.Mix(was, blue, step);
            Assert.True(Math.Abs(now.B - expected.B) <= 2 && Math.Abs(now.R - expected.R) <= 2, $"{key}: {was} -> {now}, expected {expected}");
        }
    }

    // ── Items 3 and 4: Borders ──

    private static Color Ring(Application host) =>
        ((ISolidColorBrush)(host.TryGetResource("IslandOutlineBrush", host.ActualThemeVariant, out var v) ? v! : null!)).Color;

    private static Thickness Width(Application host, string key) =>
        host.TryGetResource(key, host.ActualThemeVariant, out var v) ? (Thickness)v! : default;

    /// <summary>Normal is the theme as drawn, so a default install keeps today's look (the
    /// resources are pinned by ThemeFinalResourcesTests): no ring on the dark built-ins since
    /// 12-07, the white quarter ring on Light, the text-colour ring on a custom theme.</summary>
    [AvaloniaTheory]
    [InlineData("Dark", 0x00)]
    [InlineData("Gray", 0x00)]
    [InlineData("Midnight", 0x00)]
    [InlineData("Ink", 0x00)]
    [InlineData("Smoke", 0x00)]
    [InlineData("Light", 0x40)]
    public void Normal_IsTheThemeAsDrawn(string theme, byte ringAlpha)
    {
        using var t = Theme(theme);
        Assert.Equal(BorderStrength.Normal, t.App.Borders);
        Assert.Equal(ringAlpha, Ring(t.Host).A);
        Assert.Equal(new Thickness(1.5), Width(t.Host, "IslandOutlineThickness"));
        Assert.Equal(new Thickness(1), Width(t.Host, "OutlineThickness"));
        Assert.All(BorderStrength.BrushKeys.Append(BorderStrength.IslandThicknessKey).Append(BorderStrength.ThicknessKey),
            k => Assert.False(t.App.ActiveAccentOverlay!.ContainsKey(k), k));
    }

    [AvaloniaTheory]
    [InlineData("Dark")]
    [InlineData("Light")]
    [InlineData("Smoke")]
    public void Levels_ScaleEveryOutline_AndWidth(string theme)
    {
        using var t = Theme(theme);
        var light = theme == "Light";
        Color Brush(string key)
        {
            Assert.True(t.Host.TryGetResource(key, t.Host.ActualThemeVariant, out var v), key);
            return v switch
            {
                ISolidColorBrush b => Color.FromArgb((byte)Math.Round(b.Color.A * b.Opacity), b.Color.R, b.Color.G, b.Color.B),
                ILinearGradientBrush g => g.GradientStops[0].Color, // the rim's brightest stop
                _ => throw new Xunit.Sdk.XunitException(key + ": " + v),
            };
        }
        var normal = BorderStrength.BrushKeys.ToDictionary(k => k, Brush);

        t.App.SetBorders(BorderStrength.Subtle);
        foreach (var (k, c) in normal)
            Assert.True(Math.Abs(Brush(k).A - c.A / 2.0) <= 1, $"{theme} Subtle {k}: {c} -> {Brush(k)}");
        Assert.Equal(new Thickness(1), Width(t.Host, "IslandOutlineThickness"));

        t.App.SetBorders(BorderStrength.Strong);
        foreach (var (k, c) in normal)
            Assert.True(Brush(k).A >= Math.Min(255, c.A * 2) - 1, $"{theme} Strong {k}: {c} -> {Brush(k)}");
        // The bar's ring comes back on the dark built-ins (1.7.4's quarter-white ring).
        Assert.True(Ring(t.Host).A >= 0x40, Ring(t.Host).ToString());
        Assert.Equal(new Thickness(2), Width(t.Host, "IslandOutlineThickness"));
        Assert.Equal(new Thickness(1.5), Width(t.Host, "OutlineThickness"));

        t.App.SetBorders(BorderStrength.None);
        Color? page = t.Host.TryGetResource("AppMainBackground", t.Host.ActualThemeVariant, out var pv) ? ((ISolidColorBrush)pv!).Color : null;
        foreach (var (k, c) in normal)
        {
            // Where the outline is a surface's only edge on the page it stays at Subtle.
            var keep = BorderStrength.IsOnlyEdge(k, t.Host, t.Host.ActualThemeVariant, page);
            Assert.True(keep ? Math.Abs(Brush(k).A - c.A / 2.0) <= 1 : Brush(k).A == 0, $"{theme} None {k}: {Brush(k)}");
        }
        // Light's menu (#F0F0F0 on the white page, no shadow) is such a surface.
        if (light) Assert.True(BorderStrength.IsOnlyEdge("MenuV2BorderBrush", t.Host, t.Host.ActualThemeVariant, page));
        // The width stays: the bar's content does not shift when its ring goes.
        Assert.Equal(new Thickness(1.5), Width(t.Host, "IslandOutlineThickness"));

        t.App.SetBorders(BorderStrength.Normal);
        foreach (var (k, c) in normal) Assert.Equal(c, Brush(k));
    }

    [AvaloniaFact]
    public void Levels_FollowAThemeSwitch_AndCustomThemes()
    {
        using var t = Theme("Dark");
        t.App.SetBorders(BorderStrength.Strong);
        t.App.CustomThemeResolver = id => new CustomThemeDefinition
        {
            Id = id, Name = "Gold", BaseMode = "Dark", MainBackgroundHex = "#1A1410", SidebarBackgroundHex = "#231B15", AccentHex = "#F4D24B",
        };
        t.App.SetTheme("Custom:gold");
        Assert.Equal(0x80, Ring(t.Host).A); // the custom theme's own 0x40 ring, doubled
        t.App.SetTheme("Light");
        Assert.Equal(0x80, Ring(t.Host).A);
        t.App.SetBorders(BorderStrength.None);
        Assert.Equal(0, Ring(t.Host).A);
    }

    [AvaloniaFact]
    public void BarRingAndRailRing_FollowTheSetting_Live_AndTheRailHasOneOutline()
    {
        using var t = Theme("Light");
        using var s = SidebarAutoHideTests.Start(() => new AppSettings { Theme = "Light", PlaybackBarBackgroundOpacity = 0.4 });
        ArtistAboutSheetTests.PumpFor(300);
        var ringBorders = s.Window.GetVisualDescendants().OfType<Border>()
            .Where(b => b.Name is "IslandBorder" or "IdleIsland"
                        || (b.Parent is Panel p && p.Parent == s.Rail && b.BorderBrush != null))
            .ToList();
        Assert.True(ringBorders.Count >= 2, "bar / idle pill / rail ring not found");
        Assert.Equal(0, Glass(s).EdgeThickness); // #253: no glass edge stacked under the ring

        Assert.All(ringBorders, b => Assert.Equal(0x40, ((ISolidColorBrush)b.BorderBrush!).Color.A));
        t.App.SetBorders(BorderStrength.Strong);
        ArtistAboutSheetTests.PumpFor(100);
        Assert.All(ringBorders, b =>
        {
            Assert.Equal(0x80, ((ISolidColorBrush)b.BorderBrush!).Color.A);
            Assert.Equal(new Thickness(2), b.BorderThickness);
        });
        t.App.SetBorders(BorderStrength.None);
        ArtistAboutSheetTests.PumpFor(100);
        Assert.All(ringBorders, b => Assert.Equal(0, ((ISolidColorBrush)b.BorderBrush!).Color.A));
    }

    [AvaloniaFact]
    public void Settings_Borders_PicksPersistsAndNormalises()
    {
        var vm = new Noctis.ViewModels.SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new FakeHistoryLog());
        Assert.Equal(BorderStrength.Normal, vm.Borders);
        Assert.Equal(BorderStrength.Levels, vm.BordersOptions.Select(o => o.Level));
        Assert.All(vm.BordersOptions, o => Assert.False(string.IsNullOrWhiteSpace(o.Label)));
        vm.SelectedBordersOption = vm.BordersOptions.First(o => o.Level == BorderStrength.None);
        Assert.Equal(BorderStrength.None, vm.Borders);
        vm.SelectedBordersOption = null; // a ComboBox rebuilding its items
        Assert.Equal(BorderStrength.None, vm.Borders);
        vm.Borders = "Thick";
        Assert.Equal(BorderStrength.Normal, vm.Borders);
    }
}
