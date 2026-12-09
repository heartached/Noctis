using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-08 (mockup A): the sidebar wears the player bar's look on every theme: the bar's
/// colour at Glass Opacity over the page (opaque, so a rail expanded over the page hides it),
/// round ends, and on a light surface the bar's dark text and icons.
/// </summary>
public class SidebarBarLookTests
{
    [AvaloniaTheory]
    [InlineData("Gray", false)]
    [InlineData("Light", true)]
    public void Rail_TakesTheBarsColourOverThePage_AndItsTextFlipsOnLight(string theme, bool darkText)
    {
        // The headless app does not run the theme loader: set the variant the theme is built on.
        var app = Avalonia.Application.Current!;
        var before = app.RequestedThemeVariant;
        app.RequestedThemeVariant = theme == "Light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark;
        try { Check(theme, darkText); }
        finally { app.RequestedThemeVariant = before; }
    }

    private static void Check(string theme, bool darkText)
    {
        using var s = SidebarAutoHideTests.Start(() => new AppSettings { Theme = theme, PlaybackBarBackgroundOpacity = 0.4 });
        ArtistAboutSheetTests.PumpFor(300);

        var glass = s.Window.FindControl<GlassPanel>("SidebarGlass")!;
        var scope = s.Window.FindControl<Border>("SidebarScope")!;
        Assert.False(glass.EffectiveGlassActive);

        var variant = s.Window.ActualThemeVariant;
        Assert.Equal(theme == "Light" ? Avalonia.Styling.ThemeVariant.Light : Avalonia.Styling.ThemeVariant.Dark, variant);
        Assert.True(Avalonia.Application.Current!.TryGetResource("AppMainBackground", variant, out var p));
        var page = ((ISolidColorBrush)p!).Color;
        Assert.True(s.Window.TryFindResource("IslandBackgroundColor", variant, out var f));
        var fill = (Color)f!;
        var expected = IslandContrast.Surface(page, fill, 0.4);
        var drawn = Assert.IsAssignableFrom<ISolidColorBrush>(glass.Background);
        Assert.Equal(expected, drawn.Color);
        Assert.Equal(255, drawn.Color.A);                                  // opaque: no page through it

        Assert.Equal(new Avalonia.CornerRadius(30), s.Rail.CornerRadius); // round ends at 60 wide
        Assert.Equal(darkText, scope.Resources.ContainsKey("IslandForeground"));
        if (darkText)
        {
            var fg = (ISolidColorBrush)scope.Resources["IslandForeground"]!;
            Assert.Equal(IslandContrast.DarkForeground, fg.Color);
        }
    }
}
