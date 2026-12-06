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
/// Buy Me a Coffee page. It is the fourth brand tile, next to GitHub, Discord and Website.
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
            Assert.Equal(4, tiles.Columns); // one row: no tile wraps under the others
            Assert.All(buttons, b => Assert.Contains("brand-tile", b.Classes));

            var supporter = Assert.Single(buttons, b => ReferenceEquals(b.Command, vm.OpenSupporterCommand));
            Assert.Same(buttons[^1], supporter); // after GitHub, Discord and Website
            Assert.Equal("Become a supporter", AutomationProperties.GetName(supporter));
            Assert.True(supporter.IsEffectivelyVisible);
            Assert.True(supporter.Command!.CanExecute(null));
            // All four tiles share one height and one width.
            Assert.All(buttons, b => Assert.Equal(buttons[0].Bounds.Height, b.Bounds.Height));
            Assert.All(buttons, b => Assert.Equal(buttons[0].Bounds.Width, b.Bounds.Width, 0.5));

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
