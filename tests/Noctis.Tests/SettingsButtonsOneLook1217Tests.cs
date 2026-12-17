using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17: "why are some buttons a different background shade color and some of them have bold
/// text and some dont ... in the entire settings section". One look for all: the drop-downs' fill,
/// 13 px semibold, 34 high; accent buttons differ in the colour only.
/// </summary>
public class SettingsButtonsOneLook1217Tests
{
    private static readonly string[] Looks = ["pill-action", "pill", "accent-btn", "accent-pill"];

    private static string Source()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "src", "Noctis", "Views", "SettingsView.axaml"))) dir = dir.Parent;
        return File.ReadAllText(Path.Combine(dir!.FullName, "src", "Noctis", "Views", "SettingsView.axaml"));
    }

    /// <summary>No button sets its own text size, weight or neutral fill, and none shows text without a look.</summary>
    [Fact]
    public void NoButton_StylesItsOwnText()
    {
        var bad = new List<string>();
        foreach (Match m in Regex.Matches(Source(), "<Button\\s((?:[^>\"]|\"[^\"]*\")*?)/?>"))
        {
            var a = m.Groups[1].Value;
            var classes = Regex.Match(a, "\\bClasses=\"([^\"]*)\"").Groups[1].Value.Split(' ');
            var looked = classes.Intersect(Looks).Any();
            if (looked && Regex.IsMatch(a, "\\b(FontSize|FontWeight|FontFamily)=")) bad.Add(a);
            // A text button without one of the looks: the bare glyph buttons are transparent.
            if (!looked && classes[0].Length == 0 && Regex.IsMatch(a, "\\bContent=\"\\{loc:T") && !a.Contains("Background=\"Transparent\"")) bad.Add(a);
        }
        Assert.True(bad.Count == 0, string.Join("\n\n", bad));
    }

    [AvaloniaFact]
    public void EveryLook_HasTheSameTextAndHeight_AndTheDropDownsFill()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var view = new SettingsView();
        var win = new Window { Width = 900, Height = 700, Content = view, RequestedThemeVariant = ThemeVariant.Dark };
        Button Make(string classes, object content)
        {
            var b = new Button { Content = content };
            foreach (var c in classes.Split(' ')) b.Classes.Add(c);
            return b;
        }
        var grey = new[] { Make("pill-action", "Text"), Make("pill", "Text"), Make("pill-action", new TextBlock { Text = "Text" }) };
        var accent = new[] { Make("accent-btn", "Text"), Make("accent-pill", "Text"), Make("pill-action accent-btn", "Text") };
        var panel = new StackPanel { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left };
        foreach (var b in grey.Concat(accent)) panel.Children.Add(b);
        // The page's own styles apply to what stands inside it.
        view.Content = panel;
        try
        {
            win.Show();
            win.UpdateLayout();
            Assert.True(view.TryFindResource("PillFieldBackground", ThemeVariant.Dark, out var field));
            Assert.True(view.TryFindResource("AccentButtonBackground", ThemeVariant.Dark, out var red));
            foreach (var b in grey) Assert.Equal(((ISolidColorBrush)field!).Color, AccentTestHarness.ColorOf(b.Background));
            foreach (var b in accent) Assert.Equal(AccentTestHarness.ColorOf(red as IBrush), AccentTestHarness.ColorOf(b.Background));
            foreach (var b in grey.Concat(accent))
            {
                Assert.Equal(34, b.Bounds.Height, 0.5);
                var text = b.GetVisualDescendants().OfType<TextBlock>().Single();
                Assert.Equal(13, text.FontSize);
                Assert.Equal(grey[0].FontFamily, text.FontFamily);
            }
        }
        finally { win.Close(); }
    }
}
