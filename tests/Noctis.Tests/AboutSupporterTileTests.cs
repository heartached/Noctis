using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-05: Settings › About gets a "Become a supporter" option that opens the
/// Buy Me a Coffee page. It is the fourth brand tile, after GitHub, Discord and Website.
/// Owner 12-06: the four tiles sit two by two, each with one line of text.
/// </summary>
public class AboutSupporterTileTests
{
    [Fact]
    public void TheSupporterLink_IsTheBuyMeACoffeePage()
    {
        Assert.Equal("https://buymeacoffee.com/heartached", SettingsViewModel.SupporterUrl);
    }

    [AvaloniaFact]
    public void AboutTab_HasASupporterTile_NamedAndBoundToItsCommand()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var vm = new SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new FakeHistoryLog());
        vm.SelectedSettingsTab = SettingsViewModel.TabAbout;
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 720, Content = view };
        try
        {
            window.Show();
            for (var i = 0; i < 5; i++) Dispatcher.UIThread.RunJobs();

            var tiles = view.GetVisualDescendants().OfType<UniformGrid>().Single(g => g.Name == "AboutBrandTiles");
            var buttons = tiles.Children.OfType<Button>().ToList();
            Assert.Equal(4, buttons.Count);
            Assert.Equal(2, tiles.Columns); // owner 12-06: two on top, two below
            Assert.All(buttons, b => Assert.Contains("brand-tile", b.Classes));

            var supporter = Assert.Single(buttons, b => ReferenceEquals(b.Command, vm.OpenSupporterCommand));
            Assert.Same(buttons[^1], supporter); // after GitHub, Discord and Website
            Assert.Equal("Become a supporter", AutomationProperties.GetName(supporter));
            Assert.True(supporter.IsEffectivelyVisible);
            Assert.True(supporter.Command!.CanExecute(null));
            // All four tiles share one height and one width.
            Assert.All(buttons, b => Assert.Equal(buttons[0].Bounds.Height, b.Bounds.Height));
            Assert.All(buttons, b => Assert.Equal(buttons[0].Bounds.Width, b.Bounds.Width, 0.5));
            Assert.Equal(buttons[0].Bounds.Top, buttons[1].Bounds.Top);
            Assert.Equal(buttons[2].Bounds.Top, buttons[3].Bounds.Top);
            Assert.True(buttons[2].Bounds.Top >= buttons[0].Bounds.Bottom, "the second pair sits under the first");
            Assert.Equal(buttons[0].Bounds.Left, buttons[2].Bounds.Left);
            // One line of text per tile: its name, no caption under it (owner 12-06).
            Assert.All(buttons, b => Assert.Equal(AutomationProperties.GetName(b),
                Assert.Single(b.GetVisualDescendants().OfType<TextBlock>()).Text));
            // The star is flat: no shadow under it.
            Assert.Null(buttons[0].GetVisualDescendants().OfType<PathIcon>().Single().Effect);
            // Owner 12-07 ("the star is still black"): the star itself is the app's star gold (the
            // dark-theme StarGoldBrush), on a pale gold fill, as the pink heart is on a pale pink
            // one. Fixed colours like the other brand tiles; a pale tile darkens under the pointer.
            static Avalonia.Media.Color Fill(Button tile) => ((Avalonia.Media.ISolidColorBrush)tile.GetVisualDescendants().OfType<Border>()
                .First(b => b.Background is Avalonia.Media.ISolidColorBrush && !b.Classes.Contains("tile-lift")).Background!).Color;
            var star = buttons[0].GetVisualDescendants().OfType<PathIcon>().Single();
            Assert.True(Avalonia.Application.Current!.TryGetResource("StarGoldBrush", Avalonia.Styling.ThemeVariant.Dark, out var gold));
            Assert.Equal(((Avalonia.Media.ISolidColorBrush)gold!).Color, ((Avalonia.Media.ISolidColorBrush)star.Foreground!).Color);
            Assert.Equal(Avalonia.Media.Color.Parse("#F5C518"), ((Avalonia.Media.ISolidColorBrush)star.Foreground!).Color);
            Assert.Equal(Avalonia.Media.Color.Parse("#FFF3C4"), Fill(buttons[0]));
            Assert.NotEqual(((Avalonia.Media.ISolidColorBrush)star.Foreground!).Color, Fill(buttons[0]));
            foreach (var pale in new[] { buttons[0], buttons[3] })
                Assert.Contains("on-light", pale.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("tile-lift")).Classes);
            // The name on a pale tile stays dark.
            Assert.Equal(Avalonia.Media.Color.Parse("#1B1B1B"),
                ((Avalonia.Media.ISolidColorBrush)buttons[0].GetVisualDescendants().OfType<TextBlock>().Single().Foreground!).Color);

            // Explicit only (NOCTIS_TEST_SKIA=1 and NOCTIS_ABOUT_SHOTS=<folder>): a picture of the tab.
            var dir = Environment.GetEnvironmentVariable("NOCTIS_ABOUT_SHOTS");
            if (HeadlessTestApp.RealRendering && !string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
                tiles.BringIntoView();
                for (var i = 0; i < 5; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                }
                window.CaptureRenderedFrame()!.Save(Path.Combine(dir, $"about-{(int)window.Width}.png"));
            }
        }
        finally
        {
            window.Close();
        }
    }
}
