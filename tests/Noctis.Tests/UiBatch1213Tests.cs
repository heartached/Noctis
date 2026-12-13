using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-13 UI / theme batch: measured fixes for reported Light-theme, contrast and layout bugs.
/// </summary>
public class UiBatch1213Tests
{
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

    public static IEnumerable<object[]> BuiltInThemes() => new[]
    {
        Noctis.App.ThemeGray, Noctis.App.ThemeDark, Noctis.App.ThemeMidnight,
        Noctis.App.ThemeLight, Noctis.App.ThemeInk, Noctis.App.ThemeSmoke,
    }.Select(t => new object[] { t });

    /// <summary>A resolved colour with a brush's Opacity folded into its alpha (gradients: the
    /// mid-point of their stops, as ThemeContrastTests reads them).</summary>
    private static Color R(Noctis.App app, string key)
    {
        Assert.True(app.TryGetResource(key, app.ActualThemeVariant, out var v), $"missing {key}");
        return v switch
        {
            Color c => c,
            ISolidColorBrush b => Color.FromArgb((byte)Math.Round(b.Color.A * b.Opacity), b.Color.R, b.Color.G, b.Color.B),
            IGradientBrush g => Color.FromRgb((byte)g.GradientStops.Average(x => x.Color.R),
                (byte)g.GradientStops.Average(x => x.Color.G), (byte)g.GradientStops.Average(x => x.Color.B)),
            _ => throw new Xunit.Sdk.XunitException($"{key} is a {v?.GetType().Name}"),
        };
    }

    private static Color Over(Color top, Color under) => ViewThemeVisibilityTests.Over(top, under);
    private static double Contrast(Color a, Color b) => ViewThemeVisibilityTests.Contrast(a, b);

    private static Color Page(Noctis.App app) =>
        Over(R(app, "AppMainBackground"), Over(R(app, "AppWindowBackgroundBrush"), Colors.Black));

    // ── 4. Destructive labels ──────────────────────────────────────────────────────────────

    /// <summary>Red "Remove"-style labels (MenuItem.danger, Button.danger-ghost-pill, the plugin
    /// page's uninstall row) clear 4.5:1 on every surface they are drawn on, on every built-in
    /// theme. The raw #E74856 measured 2.92 (Light, a hovered menu row) to 4.79 (Gray menu).</summary>
    [AvaloniaTheory]
    [MemberData(nameof(BuiltInThemes))]
    public void DangerText_ClearsAA_OnPageMenusAndCards(string theme)
    {
        var app = RealApp();
        app.SetAccent("#E74856");
        app.SetTheme(theme);
        var window = Over(R(app, "AppWindowBackgroundBrush"), Colors.Black);
        var page = Over(R(app, "AppMainBackground"), window);
        var sidebar = Over(R(app, "AppSidebarBackground"), window);
        var surfaces = new (string Name, Color Color)[]
        {
            ("page", page),
            ("menu", sidebar),
            ("hovered danger menu row", Over(R(app, "MenuV2DangerHoverBrush"), sidebar)),
            ("settings card", Over(R(app, "SystemControlBackgroundListLowBrush"), page)),
            ("pop-up card", Over(R(app, "SystemControlBackgroundAltHighBrush"), Colors.Black)),
        };
        var red = R(app, "DangerTextBrush");
        var failures = surfaces
            .Select(s => (s.Name, Ratio: Contrast(red, s.Color)))
            .Where(x => x.Ratio < 4.5)
            .Select(x => $"{x.Name}: {x.Ratio:F2}")
            .ToList();
        Assert.True(failures.Count == 0, $"{theme} DangerTextBrush {red}: " + string.Join(", ", failures));
    }

    [Theory]
    [InlineData("src/Noctis.UI/Assets/Styles.axaml", "Selector=\"MenuItem.danger\"")]
    [InlineData("src/Noctis.UI/Assets/Styles.axaml", "Selector=\"MenuItem.danger:pointerover /template/ ContentPresenter#PART_HeaderPresenter\"")]
    [InlineData("src/Noctis.UI/Assets/Styles.axaml", "Selector=\"Button.danger-ghost-pill\"")]
    [InlineData("src/Noctis.UI/Assets/Styles.axaml", "Selector=\"Border.now-playing MenuItem.danger :is(TextBlock)\"")]
    [InlineData("src/Noctis/Views/SettingsView.axaml", "Selector=\"Button.plugin-danger-row\"")]
    public void DangerLabels_UseTheThemedDangerBrush(string file, string anchor) =>
        Assert.Equal("{DynamicResource DangerTextBrush}", ViewThemeVisibilityTests.ReadValue(file, anchor, "Foreground"));
}
