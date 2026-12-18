using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17 (evening), the artist page made clean and organised: the "…" menu in groups, the
/// Video | Picture switch on the tab row, no About / Facts / In your library at the end, a tab
/// pill that slides, and Sort joined to the carousel button.
/// </summary>
public class ArtistPageTidy1217eTests
{
    internal static Album MakeAlbum(string name, string artist, int year, bool favourite = false, int trackCount = 3)
    {
        var id = Guid.NewGuid();
        var album = new Album { Id = id, Name = name, Artist = artist, Year = year, Tracks = new List<Track>() };
        for (var i = 1; i <= trackCount; i++)
        {
            var t = new Track
            {
                Id = Guid.NewGuid(), Title = $"{name} {i}", Artist = artist, AlbumArtist = artist, Album = name,
                AlbumId = id, TrackNumber = i, DiscNumber = 1, Year = year, Duration = TimeSpan.FromMinutes(3),
                PlayCount = trackCount - i, Genre = "Alternative",
            };
            t.IsFavorite = favourite && i == 1;
            album.Tracks.Add(t);
        }
        album.TrackCount = trackCount;
        return album;
    }

    internal static (ArtistDetailView View, Window Win, ArtistDetailViewModel Vm) Mount(
        int width = 1280, Action<ArtistDetailViewModel>? before = null, bool rtl = false, params Album[] albums)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        ((List<Album>)lib.Albums).AddRange(albums);
        foreach (var a in albums) lib.TrackList.AddRange(a.Tracks);
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel("Chase Atlantic", lib, player) { ArtistVideoFetcherProvider = () => null };
        before?.Invoke(vm);
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window
        {
            Width = width, Height = 900, Content = view,
            RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark,
            FlowDirection = rtl ? Avalonia.Media.FlowDirection.RightToLeft : Avalonia.Media.FlowDirection.LeftToRight,
        };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        win.UpdateLayout();
        return (view, win, vm);
    }

    // ── 2. The "…" menu in groups ──

    /// <summary>The menu as it shows: each visible row's header, "|" for a visible line.</summary>
    private static List<string> Shown(MenuFlyout menu)
        => menu.Items.OfType<Control>().Where(c => c.IsVisible)
            .Select(c => c is Separator ? "|" : (c as MenuItem)?.Header?.ToString() ?? "?")
            .ToList();

    private static List<string> OpenOptions(ArtistDetailView view, Window win)
    {
        var dots = view.FindControl<Button>("HeroOptionsButton")!;
        var menu = Assert.IsType<MenuFlyout>(dots.Flyout);
        menu.ShowAt(dots);
        Dispatcher.UIThread.RunJobs();
        var shown = Shown(menu);
        menu.Hide();
        Dispatcher.UIThread.RunJobs();
        return shown;
    }

    private static void AssertNoStrayLines(List<string> shown)
    {
        Assert.NotEqual("|", shown[0]);
        Assert.NotEqual("|", shown[^1]);
        for (var i = 1; i < shown.Count; i++)
            Assert.False(shown[i] == "|" && shown[i - 1] == "|", $"two lines in a row: {string.Join(", ", shown)}");
    }

    [AvaloniaFact]
    public void OptionsMenu_FiveGroups_InTheOwnersOrder()
    {
        var (view, win, vm) = Mount(albums: MakeAlbum("Phases", "Chase Atlantic", 2019, favourite: true));
        try
        {
            vm.ImagePath = Path.Combine(Path.GetTempPath(), "NoctisTests", "no-such-picture.jpg");
            vm.ArtistVideoPath = Path.Combine(Path.GetTempPath(), "NoctisTests", "no-such-artist-video.mp4");
            vm.HasArtistInfoPick = true;
            Dispatcher.UIThread.RunJobs();
            var shown = OpenOptions(view, win);
            AssertNoStrayLines(shown);
            static string T(string key) => Noctis.Localization.Loc.T(key);
            var groups = string.Join(" ", shown).Split('|').Select(g => g.Trim()).ToList();
            Assert.Equal(5, groups.Count);
            Assert.Equal(string.Join(" ", T("ArtistDetail.PlayNext"), T("ArtistDetail.AddQueue"), T("ArtistDetail.AddPlaylist")), groups[0]);
            Assert.Equal(string.Join(" ", T("ArtistDetail.ShufflePopular"), T("ArtistDetail.ShuffleFavorites")), groups[1]);
            Assert.StartsWith(vm.ShowAllReleasesHeader + " " + T("Menu.Snooze"), groups[2]);
            Assert.EndsWith(T("SendTo.Title"), groups[2]);
            Assert.Equal(string.Join(" ", T("ArtistDetail.ChoosePictureFromFile"), T("ArtistDetail.FindPictureOnline"),
                T("ArtistDetail.RemoveArtistVideo"), T("ArtistDetail.RemovePicture")), groups[3]);
            Assert.Equal(string.Join(" ", T("ArtistDetail.SearchArtistInfo"), T("ArtistDetail.UseAutomaticArtistInfo")), groups[4]);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void OptionsMenu_NoLeadingTrailingOrDoubleLine_WhicheverRowsHide()
    {
        // Nothing optional: no releases, favourites, picture, video, pick or similar service.
        var (view, win, vm) = Mount();
        try
        {
            var bare = OpenOptions(view, win);
            AssertNoStrayLines(bare);
            Assert.Equal(4, bare.Count(s => s == "|"));

            // Each optional row on its own, then all of them, then gone again.
            var states = new List<Action>
            {
                () => vm.ImagePath = Path.Combine(Path.GetTempPath(), "NoctisTests", "no-such-picture.jpg"),
                () => vm.ArtistVideoPath = Path.Combine(Path.GetTempPath(), "NoctisTests", "no-such-artist-video.mp4"),
                () => vm.HasArtistInfoPick = true,
                () => { vm.ImagePath = null; vm.ArtistVideoPath = null; },
                () => vm.HasArtistInfoPick = false,
            };
            foreach (var change in states)
            {
                change();
                Dispatcher.UIThread.RunJobs();
                var shown = OpenOptions(view, win);
                AssertNoStrayLines(shown);
                Assert.Equal(4, shown.Count(s => s == "|"));
            }
        }
        finally { win.Close(); }
    }

    [Fact]
    public void ArtistsPageMenu_HasTheSameGroups_RemovePictureLastInThePictureGroup()
    {
        var none = new RelayCommand<Artist>(_ => { });
        var menu = new LibraryArtistsView.ArtistTileMenu(new Border(), none, none, none, none, none, useAlbumCover: none);
        menu.Bind(new Artist { Id = Guid.NewGuid(), Name = "Nova", ImagePath = "x.jpg" });
        menu.BindSelection(new Artist { Id = Guid.NewGuid(), Name = "Nova" }, none, none, false);
        menu.BindSendToFolder(new Artist { Id = Guid.NewGuid(), Name = "Nova" }, none);
        var rows = menu.Menu.Items.OfType<Control>().Where(c => c.IsVisible).ToList();
        object?[] expected =
        {
            menu.Select, menu.AddToPlaylist, menu.Favorite, null,
            menu.SnoozeForMonth, menu.SendToFolder, null,
            menu.ChooseImage, menu.FindImage, menu.UseAlbumCover, menu.RemoveImage,
        };
        Assert.Equal(expected.Length, rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            if (expected[i] == null) Assert.IsType<Separator>(rows[i]);
            else Assert.Same(expected[i], rows[i]);
        }
        Assert.Contains("danger", menu.RemoveImage.Classes);
    }

    // ── 1. Video | Picture on the tab row ──

    private static Rect InWindow(Visual v, Window win) => new(v.TranslatePoint(new Point(0, 0), win)!.Value, v.Bounds.Size);

    private static string LongName(string seed) => seed + " and the Extraordinarily Long Named Orchestra";

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void Switch_AtTheTabRowsTrailingEnd_InTheStripsHeight_TheStripDoesNotMove(bool rtl)
    {
        var (view, win, vm) = Mount(rtl: rtl, albums: MakeAlbum("Phases", "Chase Atlantic", 2019));
        try
        {
            var bubble = view.FindControl<Border>("TabBubble")!;
            var row = view.FindControl<Noctis.Controls.CentreEndPanel>("TabRow")!;
            var pill = view.FindControl<Border>("HeroVideoSwitch")!;
            var hero = view.FindControl<Grid>("Hero")!;
            Assert.False(pill.IsVisible);
            var stripAlone = bubble.Bounds;

            vm.ArtistVideoPath = Path.Combine(Path.GetTempPath(), "NoctisTests", "no-such-artist-video.mp4");
            vm.CanSwitchArtistVideo = true;
            Dispatcher.UIThread.RunJobs();
            win.UpdateLayout();
            Assert.True(pill.IsVisible);
            // Off the picture: on the tab row, which is under the hero.
            Assert.Same(row, pill.GetVisualParent());
            Assert.False(hero.GetVisualDescendants().Contains(pill));
            // The strip stays where it was; the switch is at the row's trailing end (layout space:
            // a right-to-left page mirrors the whole row, so its trailing end is the left there).
            Assert.Equal(stripAlone, bubble.Bounds);
            Assert.False(row.IsStacked);
            Assert.Equal(row.Bounds.Width - 8, pill.Bounds.Right, 0.5);
            Assert.True(pill.Bounds.X >= bubble.Bounds.Right + row.Gap - 0.5);
            // The same pill look and height, on the strip's centre line.
            Assert.Equal(bubble.Bounds.Height, pill.Bounds.Height, 0.5);
            Assert.Equal(bubble.Bounds.Center.Y, pill.Bounds.Center.Y, 0.5);
            Assert.Equal(bubble.CornerRadius, pill.CornerRadius);
            Assert.Equal(bubble.Padding, pill.Padding);
            // On screen, the trailing end is the right in LTR and the left in RTL.
            var r = InWindow(row, win);
            var p = InWindow(pill, win);
            if (!rtl) Assert.True(p.Center.X > r.Center.X, $"pill {p} row {r}");

            // Gone again: the strip does not move either.
            vm.CanSwitchArtistVideo = false;
            Dispatcher.UIThread.RunJobs();
            win.UpdateLayout();
            Assert.Equal(stripAlone, bubble.Bounds);
        }
        finally { win.Close(); }
    }

    /// <summary>The narrowest page (MainWindow's MinWidth is 780 and the page has less, with the
    /// sidebar; Interface Size 200 % halves it again): the switch goes under the strip, at the
    /// same end, and never lies over a tab.</summary>
    [AvaloniaTheory]
    [InlineData(520, "en")]
    [InlineData(780, "en")]
    [InlineData(780, "de")]
    [InlineData(1280, "ru")]
    [InlineData(2400, "en")]
    public void Switch_NeverOverlapsTheStrip_GoingUnderItWhereTheyWouldMeet(int width, string culture)
    {
        Noctis.Localization.Loc.Instance.SetCulture(culture);
        var (view, win, vm) = Mount(width: width, albums: new[]
        {
            MakeAlbum("Phases", "Chase Atlantic", 2019), MakeAlbum("Swim", "Chase Atlantic", 2022, trackCount: 1),
        });
        try
        {
            vm.ArtistVideoPath = Path.Combine(Path.GetTempPath(), "NoctisTests", "no-such-artist-video.mp4");
            vm.CanSwitchArtistVideo = true;
            Dispatcher.UIThread.RunJobs();
            win.UpdateLayout();
            var row = view.FindControl<Noctis.Controls.CentreEndPanel>("TabRow")!;
            var bubble = InWindow(view.FindControl<Border>("TabBubble")!, win);
            var pill = InWindow(view.FindControl<Border>("HeroVideoSwitch")!, win);
            Assert.False(pill.Intersects(bubble), $"pill {pill} over the strip {bubble} at {width}px ({culture})");
            foreach (var tab in view.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("page-tab") && b.IsEffectivelyVisible))
                Assert.False(pill.Intersects(InWindow(tab, win)));
            if (row.IsStacked) Assert.True(pill.Y >= bubble.Bottom);
            else Assert.Equal(bubble.Center.Y, pill.Center.Y, 0.5);
            if (width >= 1280) Assert.False(row.IsStacked);
            if (width <= 520) Assert.True(row.IsStacked);
        }
        finally
        {
            win.Close();
            Noctis.Localization.Loc.Instance.SetCulture("en");
        }
    }

    [Fact]
    public void CentreEndPanel_Fits_OnlyWithTheGapClearOnBothSides()
    {
        Assert.True(Noctis.Controls.CentreEndPanel.Fits(1000, 600, 188, 12));
        Assert.False(Noctis.Controls.CentreEndPanel.Fits(1000, 600, 189, 12));
        Assert.True(Noctis.Controls.CentreEndPanel.Fits(double.PositiveInfinity, 600, 500, 12));
    }

    // ── 4. The sliding tab pill ──

    private static Noctis.Controls.SlidingPillStrip Strip(Control view) => view.FindControl<Noctis.Controls.SlidingPillStrip>("TabStrip")!;

    private static Button Tab(Control view, string parameter)
        => view.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("page-tab") && (string?)b.CommandParameter == parameter);

    private static void Click(Button tab) => tab.Command!.Execute(tab.CommandParameter);

    private static Album[] ThreeTabsWorth() => new[]
    {
        MakeAlbum("Phases", "Chase Atlantic", 2019, trackCount: 12),
        MakeAlbum("Beauty in Death", "Chase Atlantic", 2021, trackCount: 10),
        MakeAlbum("Swim", "Chase Atlantic", 2022, trackCount: 1),
    };

    [AvaloniaFact]
    public void Pill_IsUnderTheSelectedTab_FromTheFirstLayout_NoSlideIn()
    {
        var (view, win, _) = Mount(albums: ThreeTabsWorth());
        try
        {
            // No render tick has run: a slide would still be at its start (0 wide at 0).
            var strip = Strip(view);
            Assert.Equal(Tab(view, "overview").Bounds, strip.IndicatorRect);
            Assert.True(strip.IndicatorRect.Width > 0);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Pill_OpenedOnAnotherTab_IsThereAtOnce()
    {
        var (view, win, _) = Mount(before: vm => vm.SelectTabCommand.Execute("songs"), albums: ThreeTabsWorth());
        try
        {
            var strip = Strip(view);
            Assert.Equal(Tab(view, "songs").Bounds, strip.IndicatorRect);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Pill_SlidesToTheClickedTab_GrowingToItsWidth()
    {
        var (view, win, _) = Mount(albums: ThreeTabsWorth());
        try
        {
            var strip = Strip(view);
            var from = Tab(view, "overview").Bounds;
            var songs = Tab(view, "songs");
            Click(songs);
            // On its way: between the two tabs, and between their widths, for a while.
            var between = 0;
            for (var i = 0; i < 30 && strip.IndicatorRect != songs.Bounds; i++)
            {
                ArtistOverviewShotsTests.Pump(8);
                Assert.Equal(songs.Bounds, strip.TargetRect);
                var x = strip.IndicatorX;
                if (x > from.X + 0.5 && x < songs.Bounds.X - 0.5) between++;
                Assert.InRange(x, from.X - 0.01, songs.Bounds.X + 0.01);
                Assert.InRange(strip.IndicatorWidth, Math.Min(from.Width, songs.Bounds.Width) - 0.01, Math.Max(from.Width, songs.Bounds.Width) + 0.01);
            }
            Assert.True(between >= 2, $"the pill jumped ({between} frames on the way)");
            // Arrived, at the tab's own width.
            ArtistOverviewShotsTests.Pump(400);
            Assert.Equal(songs.Bounds, strip.IndicatorRect);
            // And back.
            Click(Tab(view, "overview"));
            ArtistOverviewShotsTests.Pump(400);
            Assert.Equal(from, strip.IndicatorRect);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Pill_QuickClicks_CarryOnFromWhereItIs_NeverJumpingBack()
    {
        var (view, win, _) = Mount(albums: ThreeTabsWorth());
        try
        {
            var strip = Strip(view);
            var xs = new List<double> { strip.IndicatorX };
            foreach (var tab in new[] { "albums", "singles", "songs" })
            {
                Click(Tab(view, tab));
                for (var i = 0; i < 3; i++)
                {
                    ArtistOverviewShotsTests.Pump(20);
                    xs.Add(strip.IndicatorX);
                }
            }
            ArtistOverviewShotsTests.Pump(400);
            xs.Add(strip.IndicatorX);
            for (var i = 1; i < xs.Count; i++)
                Assert.True(xs[i] >= xs[i - 1] - 0.01, $"went back from {xs[i - 1]} to {xs[i]}: {string.Join(", ", xs.Select(x => x.ToString("0.0")))}");
            Assert.Equal(Tab(view, "songs").Bounds, strip.IndicatorRect);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Pill_FollowsTheTabAtOnce_AfterAResize_ALanguage_OrATabComingBeforeIt()
    {
        var (view, win, vm) = Mount(albums: ThreeTabsWorth());
        try
        {
            var strip = Strip(view);
            Click(Tab(view, "songs"));
            ArtistOverviewShotsTests.Pump(400);
            var songs = Tab(view, "songs");

            win.Width = 900;
            Dispatcher.UIThread.RunJobs();
            win.UpdateLayout();
            Assert.Equal(songs.Bounds, strip.IndicatorRect);

            Noctis.Localization.Loc.Instance.SetCulture("de");
            Dispatcher.UIThread.RunJobs();
            win.UpdateLayout();
            Assert.Equal(songs.Bounds, strip.IndicatorRect);

            // A tab before it goes (as Live Albums or Compilations do when the library changes).
            var singles = Tab(view, "singles");
            singles.IsVisible = false;
            win.UpdateLayout();
            Assert.Equal(songs.Bounds, strip.IndicatorRect);
            singles.IsVisible = true;
            win.UpdateLayout();
            Assert.Equal(songs.Bounds, strip.IndicatorRect);
        }
        finally
        {
            win.Close();
            Noctis.Localization.Loc.Instance.SetCulture("en");
        }
    }

    [AvaloniaFact]
    public void Pill_RightToLeft_AndTheKeyboard_LandUnderTheTab()
    {
        var (view, win, _) = Mount(rtl: true, albums: ThreeTabsWorth());
        try
        {
            var strip = Strip(view);
            Assert.Equal(Tab(view, "overview").Bounds, strip.IndicatorRect);
            // Keyboard: focus the tab and press Enter (a Button runs its command).
            var albums = Tab(view, "albums");
            albums.Focus(Avalonia.Input.NavigationMethod.Tab);
            win.KeyPressQwerty(Avalonia.Input.PhysicalKey.Enter, Avalonia.Input.RawInputModifiers.None);
            ArtistOverviewShotsTests.Pump(400);
            Assert.Contains("selected", albums.Classes);
            Assert.Equal(albums.Bounds, strip.IndicatorRect);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Pill_Transitions_AreTheSlide_AndTheLabelsCrossFade()
    {
        var (view, win, _) = Mount(albums: ThreeTabsWorth());
        try
        {
            var strip = Strip(view);
            var slide = strip.Transitions!.OfType<Avalonia.Animation.DoubleTransition>().ToList();
            Assert.Equal(new[] { Noctis.Controls.SlidingPillStrip.IndicatorXProperty, Noctis.Controls.SlidingPillStrip.IndicatorWidthProperty },
                slide.Select(t => t.Property));
            Assert.All(slide, t =>
            {
                Assert.InRange(t.Duration.TotalMilliseconds, 200, 250);
                Assert.IsType<Noctis.Helpers.CubicBezierEase>(t.Easing);
                // Ease-out, no bounce: never past the end on the way.
                for (var p = 0.0; p <= 1.0; p += 0.05) Assert.InRange(t.Easing.Ease(p), 0, 1);
                Assert.True(t.Easing.Ease(0.5) > 0.5);
            });
            Assert.Contains(Tab(view, "albums").Transitions!.OfType<Avalonia.Animation.BrushTransition>(), t => t.Property == Avalonia.Controls.Primitives.TemplatedControl.ForegroundProperty);
            // The selected tab paints no fill of its own (the pill is the strip's).
            Assert.Equal(Avalonia.Media.Colors.Transparent, Assert.IsAssignableFrom<Avalonia.Media.ISolidColorBrush>(Tab(view, "overview").Background).Color);
            // The same strip on the Video | Picture switch.
            var switchStrip = view.FindControl<Border>("HeroVideoSwitch")!.Child;
            Assert.IsType<Noctis.Controls.SlidingPillStrip>(switchStrip);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void GenrePage_TabsSlideToo()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var view = new GenreDetailView();
        var strip = view.FindControl<Noctis.Controls.SlidingPillStrip>("TabStrip");
        Assert.NotNull(strip);
        Assert.Contains(strip!.Children, c => c.Classes.Contains("page-tab"));
    }

    // ── 5, 7, 8, 9. Sort joined to its neighbour, no zoom ──

    private static Avalonia.Media.Color PresenterFill(Button b)
        => AccentTestHarness.ColorOf(b.GetVisualDescendants().OfType<Avalonia.Controls.Presenters.ContentPresenter>().First().Background);

    [AvaloniaTheory]
    [InlineData("albums", "AlbumsPanel")]
    [InlineData("singles", "SinglesPanel")]
    [InlineData("songs", "SongsPanel")]
    public void SortAndItsNeighbour_AreOnePill_EachHalfWorks_NoZoom(string tab, string panelName)
    {
        var (view, win, vm) = Mount(albums: ThreeTabsWorth());
        try
        {
            vm.SelectTabCommand.Execute(tab);
            ArtistOverviewShotsTests.Pump(300);
            var panel = view.FindControl<StackPanel>(panelName)!;
            var pill = panel.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("joined-pill") && b.IsEffectivelyVisible);
            var halves = pill.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("joined-half")).ToList();
            Assert.Equal(2, halves.Count);
            var (sort, other) = (halves[0], halves[1]);
            Assert.Contains("sort-pill", sort.Classes);
            Assert.Single(pill.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("joined-divider") && b.IsVisible);
            // One pill: the grey pill's fill, round ends, both halves its height, side by side.
            Assert.Equal(34, pill.Bounds.Height, 0.5);
            Assert.Equal(new CornerRadius(17), pill.CornerRadius);
            Assert.True(pill.ClipToBounds);
            Assert.True(view.TryFindResource("ChipBackground", win.ActualThemeVariant, out var chip));
            Assert.Equal(AccentTestHarness.ColorOf(chip as Avalonia.Media.IBrush), AccentTestHarness.ColorOf(pill.Background));
            Assert.All(halves, h => Assert.Equal(pill.Bounds.Height, h.Bounds.Height, 0.5));
            Assert.True(sort.Bounds.Right <= other.Bounds.X);
            Assert.False(string.IsNullOrEmpty(Avalonia.Automation.AutomationProperties.GetName(other)));

            // The Sort half opens its menu under itself; the other half runs its command.
            var flyout = Assert.IsType<MenuFlyout>(sort.Flyout);
            var at = sort.TranslatePoint(new Point(sort.Bounds.Width / 2, sort.Bounds.Height / 2), win)!.Value;
            win.MouseDown(at, Avalonia.Input.MouseButton.Left);
            win.MouseUp(at, Avalonia.Input.MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(flyout.IsOpen);
            Assert.Same(sort, flyout.Target);
            flyout.Hide();
            Dispatcher.UIThread.RunJobs();
            if (tab == "songs") Assert.Same(vm.ShuffleAllCommand, other.Command);
            else
            {
                var before = tab == "albums" ? vm.IsAlbumsCarousel : vm.IsSinglesCarousel;
                other.Command!.Execute(other.CommandParameter);
                Assert.NotEqual(before, tab == "albums" ? vm.IsAlbumsCarousel : vm.IsSinglesCarousel);
            }

            // Under the pointer: no zoom (the glide taken off so the style's value shows at once),
            // and only the hovered half lights up.
            foreach (var b in halves) b.Transitions = null;
            Assert.True(view.TryFindResource("HomeCardHoverBackground", win.ActualThemeVariant, out var hover));
            foreach (var (half, rest) in new[] { (sort, other), (other, sort) })
            {
                win.MouseMove(half.TranslatePoint(new Point(half.Bounds.Width / 2, half.Bounds.Height / 2), win)!.Value);
                ArtistOverviewShotsTests.Pump(300);
                Assert.True(half.IsPointerOver);
                Assert.Equal(Matrix.Identity, half.RenderTransform!.Value);
                Assert.Equal(AccentTestHarness.ColorOf(hover as Avalonia.Media.IBrush), PresenterFill(half));
                Assert.Equal(0, PresenterFill(rest).A);
            }
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void HoverZoomProbe_StillSeesTheHeroPlaysZoom()
    {
        var (view, win, _) = Mount(albums: ThreeTabsWorth());
        try
        {
            var play = view.FindControl<Button>("HeroPlayButton")!;
            play.Transitions = null;
            win.MouseMove(play.TranslatePoint(new Point(play.Bounds.Width / 2, play.Bounds.Height / 2), win)!.Value);
            ArtistOverviewShotsTests.Pump(200);
            Assert.True(play.IsPointerOver);
            Assert.NotEqual(Matrix.Identity, play.RenderTransform!.Value);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void SongsTab_NoRedShuffle_TopFavoritesHasNoButton_TheMenuShufflesFavorites()
    {
        var (view, win, vm) = Mount(albums: MakeAlbum("Phases", "Chase Atlantic", 2019, favourite: true));
        try
        {
            vm.SelectTabCommand.Execute("songs");
            ArtistOverviewShotsTests.Pump(300);
            var songs = view.FindControl<StackPanel>("SongsPanel")!;
            Assert.True(vm.HasFavorites);
            Assert.DoesNotContain(songs.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("see-all-pill") || b.Classes.Contains("accent-btn"));
            var favourites = view.FindControl<ItemsControl>("FavoritesSongList")!.GetVisualParent<StackPanel>()!;
            var header = favourites.Children[0];
            Assert.Empty(header.GetVisualDescendants().OfType<Button>());
            // Sort | Shuffle, then the filter, one group at the row's start.
            var shuffle = view.FindControl<Button>("SongsShuffleButton")!;
            var sort = view.FindControl<Button>("SongSortPill")!;
            var filter = view.FindControl<TextBox>("SongFilterBox")!;
            Assert.Same(sort.GetVisualParent(), shuffle.GetVisualParent());
            Assert.True(InWindow(shuffle, win).Right < InWindow(filter, win).X);
            // The "…" menu's Shuffle Favorites is there for this artist.
            var dots = view.FindControl<Button>("HeroOptionsButton")!;
            var menu = Assert.IsType<MenuFlyout>(dots.Flyout);
            menu.ShowAt(dots);
            Dispatcher.UIThread.RunJobs();
            var row = menu.Items.OfType<MenuItem>().Single(i => (string?)i.Header == Noctis.Localization.Loc.T("ArtistDetail.ShuffleFavorites"));
            Assert.True(row.IsVisible);
            Assert.Same(vm.ShuffleFavoritesCommand, row.Command);
            menu.Hide();
        }
        finally { win.Close(); }
    }
    // ── 3. No About / Facts / In your library at the end ──

    [AvaloniaFact]
    public void TheOverview_EndsWithItsSections_NoAboutFactsOrLibraryBlocks()
    {
        var (view, win, vm) = Mount(albums: ThreeTabsWorth());
        try
        {
            vm.About = ArtistOverviewShotsTests.FullAbout();
            ArtistOverviewShotsTests.Pump(100);
            foreach (var gone in new[] { "AboutRow", "AboutCard", "AboutCardButton", "BioText", "FactsList", "LibraryFacts", "FactGenreLink", "InLibrarySinceText" })
                Assert.Null(view.FindControl<Control>(gone));
            var overview = view.FindControl<StackPanel>("OverviewPanel")!;
            var texts = overview.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToList();
            Assert.DoesNotContain("Facts", texts);
            Assert.DoesNotContain("In your library", texts);
            Assert.DoesNotContain(texts, t => t?.StartsWith("About ") == true);
            Assert.DoesNotContain(vm.About!.Bio, texts);
            // The biography stays one click away: the header's ⓘ opens the About pop-up.
            var about = view.FindControl<Button>("HeroAboutButton")!;
            Assert.True(about.IsEffectivelyEnabled);
            Assert.Same(vm.OpenAboutCommand, about.Command);
            // The last section (Appears On) ends the page; no room is kept for the blocks below it.
            var last = overview.Children.Last();
            Assert.Contains(last.GetVisualDescendants().OfType<TextBlock>(), t => t.Text == Noctis.Localization.Loc.T("ArtistDetail.Appears"));
        }
        finally { win.Close(); }
    }

    [Fact]
    public void WhatOnlyFedTheBlocks_IsGone_TheFanCountLookupToo()
    {
        foreach (var gone in new[] { "FanCount", "FansNumber", "FansDisplay", "HasFans", "MainGenre", "HasFactsList", "IsAboutLoading",
                     "ShowNoBiography", "BioOverflows", "MostPlayedTitle", "InLibrarySince", "InLibrarySinceDate", "ReleaseCount", "TotalLengthDisplay" })
            Assert.Null(typeof(ArtistDetailViewModel).GetProperty(gone));
        Assert.Null(typeof(ArtistDetailViewModel).GetMethod("LoadFansAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic));
        // What other surfaces use stays: the About pop-up's facts and genre links, the Songs title.
        foreach (var kept in new[] { "About", "HasAboutFacts", "GenreFactLinks", "GenreFact", "CanOpenAbout", "SongCount" })
            Assert.NotNull(typeof(ArtistDetailViewModel).GetProperty(kept));
    }
}
