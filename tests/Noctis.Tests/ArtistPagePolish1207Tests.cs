using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-07, the artist page: the Video | Picture pill is the tab strip's bubble; the star and
/// the dots beside Play and Shuffle are two round buttons of one size; the About card's title is
/// not underlined under the pointer.
/// </summary>
public class ArtistPagePolish1207Tests
{
    private static (ArtistDetailView View, Window Win, ArtistDetailViewModel Vm) Mount(bool light, int width = 1280)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel("Gracie Abrams", lib, player) { ArtistVideoFetcherProvider = () => null };
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window { Width = width, Height = 900, Content = view, RequestedThemeVariant = light ? ThemeVariant.Light : ThemeVariant.Dark };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        return (view, win, vm);
    }

    private static Color ColourOf(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheVideoPicturePill_IsTheTabStripsBubble_OnTheOpaquePageColour(bool light)
    {
        var (view, win, vm) = Mount(light);
        try
        {
            vm.CanSwitchArtistVideo = true;
            vm.ShowsArtistPicture = true;
            Dispatcher.UIThread.RunJobs();
            win.UpdateLayout();
            var pill = view.FindControl<Border>("HeroVideoSwitch")!;
            var tabs = view.FindControl<Border>("TabBubble")!;
            Assert.True(pill.IsVisible);

            // The same bubble: the chip surface, the same corners and inner room.
            var bubble = Assert.IsType<Border>(pill.Child);
            Assert.Contains("tab-bubble", bubble.Classes);
            Assert.Equal(ColourOf(tabs.Background), ColourOf(bubble.Background));
            Assert.Equal((tabs.CornerRadius, tabs.Padding), (bubble.CornerRadius, bubble.Padding));
            Assert.Equal(tabs.CornerRadius, pill.CornerRadius);
            Assert.Equal(default, pill.BorderThickness);
            // Under it the page colour, opaque, so it looks like the tab strip over any video.
            Assert.True(view.TryFindResource("AppMainBackground", win.ActualThemeVariant, out var page));
            var under = ColourOf(pill.Background);
            var pageColour = ColourOf(page as IBrush);
            Assert.Equal(Color.FromRgb(pageColour.R, pageColour.G, pageColour.B), under);

            // The segments are tabs: the picked one the accent pill, the other plain text.
            var picked = view.FindControl<RadioButton>("HeroPictureSegment")!;
            var other = view.FindControl<RadioButton>("HeroVideoSegment")!;
            var tabButtons = tabs.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("page-tab")).ToList();
            var selectedTab = tabButtons.Single(b => b.Classes.Contains("selected"));
            var plainTab = tabButtons.First(b => !b.Classes.Contains("selected"));
            Assert.True(picked.IsChecked);
            foreach (var seg in new[] { picked, other })
                Assert.Equal((plainTab.FontSize, plainTab.FontWeight, plainTab.Padding), (seg.FontSize, seg.FontWeight, seg.Padding));
            Assert.Equal(ColourOf(selectedTab.Background), ColourOf(picked.Background));
            Assert.Equal(ColourOf(selectedTab.Foreground), ColourOf(picked.Foreground));
            Assert.Equal(Colors.Transparent, ColourOf(other.Background));
            Assert.Equal(ColourOf(plainTab.Foreground), ColourOf(other.Foreground));
            Assert.Equal(1, other.Opacity);
            Assert.Equal(selectedTab.Bounds.Height, picked.Bounds.Height, 0.5);
            Assert.Equal(tabs.Bounds.Height, pill.Bounds.Height, 0.5);
        }
        finally { win.Close(); }
    }

    [Fact]
    public void ThePillsUnderlay_IsThePageColourWithoutItsTransparency()
    {
        var glass = new SolidColorBrush(Color.Parse("#99202428"));
        Assert.Equal(Color.Parse("#FF202428"), ColourOf(ArtistDetailView.HeroSwitchUnderBrush(glass)));
        var gradient = new LinearGradientBrush();
        Assert.Same(gradient, ArtistDetailView.HeroSwitchUnderBrush(gradient));
        Assert.Null(ArtistDetailView.HeroSwitchUnderBrush(null));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheStarAndTheDots_AreTwoRoundButtonsOfOneSize_OnTheChipSurface(bool light)
    {
        var (view, win, _) = Mount(light);
        try
        {
            win.UpdateLayout();
            var star = view.FindControl<Button>("HeroFavoriteButton")!;
            var dots = view.FindControl<Button>("HeroOptionsButton")!;
            var shuffle = view.FindControl<Button>("HeroShuffleButton")!;
            var actions = view.FindControl<StackPanel>("HeroActions")!;
            var chip = ColourOf(view.FindControl<Border>("TabBubble")!.Background);
            Assert.True(view.TryFindResource("SystemControlForegroundBaseHighBrush", win.ActualThemeVariant, out var text));
            foreach (var b in new[] { shuffle, star, dots })
            {
                Assert.Equal(new Size(38, 38), b.Bounds.Size);
                Assert.Equal(new CornerRadius(19), b.CornerRadius);
                Assert.Equal(chip, ColourOf(b.Background));
                Assert.False(string.IsNullOrEmpty(Avalonia.Automation.AutomationProperties.GetName(b)));
            }
            // Owner 12-09: the round Shuffle chip, Play, then the star and the dots, on one line.
            var order = actions.Children.OfType<Button>().ToList();
            Assert.Equal(4, order.Count);
            Assert.Same(shuffle, order[0]);
            Assert.Equal(new[] { star, dots }, order.Skip(2));
            Assert.Equal(shuffle.Bounds.Center.Y, order[1].Bounds.Center.Y, 0.5);
            Assert.Equal(star.Bounds.Center.Y, dots.Bounds.Center.Y, 0.5);
            Assert.Equal(order[0].Bounds.Center.Y, star.Bounds.Center.Y, 0.5);
            Assert.True(dots.Bounds.X - star.Bounds.Right is >= 8 and <= 12);
            // The dots in the text colour like the star (they were the accent beside a grey star).
            var glyph = dots.GetVisualDescendants().OfType<PathIcon>().Single();
            Assert.Equal(ColourOf(text as IBrush), ColourOf(glyph.Foreground));
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void TheAboutTitle_IsNotUnderlinedUnderThePointer()
    {
        var (view, win, _) = Mount(light: false);
        try
        {
            var selectors = view.Styles.OfType<Style>().Select(s => s.Selector?.ToString() ?? "").Where(s => s.Contains("about-title-text")).ToList();
            Assert.Single(selectors);
            Assert.Contains(":focus-visible", selectors[0]);
            Assert.DoesNotContain(selectors, s => s.Contains(":pointerover"));
            var title = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("about-title-text"));
            Assert.Null(title.TextDecorations);
        }
        finally { win.Close(); }
    }
}
