using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Localization;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Settings layout B (owner 12-19): Appearance in five sub-tabs (Theme, Colours, Window and glass,
/// Scrolling text, Moving artwork) and the new Pages tab filled (Home, Albums, Album page, Artist
/// page, Songs and playlists) with the rows moved in from Appearance, Player and Library
/// (G:/NoctisWT/SETTINGS_B_LAYOUT.md).
/// </summary>
public class SettingsAppearancePages1219Tests : IDisposable
{
    private Window? _window;

    public void Dispose() => _window?.Close();

    private async Task<(SettingsView View, SettingsViewModel Vm)> OpenAsync(string tab, double width = 1100, double height = 800, double scaling = 1)
    {
        AddToPlaylistDialogTests.EnsureAppStyles(); // the icons the pickers' templates use
        var vm = new SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new FakeHistoryLog());
        await vm.LoadAsync();
        vm.SelectedSettingsTab = tab;
        var view = new SettingsView { DataContext = vm };
        _window = new Window { Width = width, Height = height, Content = view };
        if (Math.Abs(scaling - 1) > 1e-9) _window.SetRenderScaling(scaling);
        _window.Show();
        Pump(30);
        return (view, vm);
    }

    private static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static SettingsSubTabPage Page(SettingsView view, string tab, string key) =>
        view.SubTabPagesForTests(tab).Single(p => p.SubTab == key);

    /// <summary>The texts of <paramref name="root"/> in document order (sub-tab titles left out).</summary>
    private static List<string> Texts(Control root) =>
        root.GetLogicalDescendants().OfType<TextBlock>()
            .Where(t => !t.Classes.Contains("subtab-title") && !string.IsNullOrEmpty(t.Text))
            .Select(t => t.Text!).ToList();

    /// <summary>Every key's text is in <paramref name="root"/>, in this order.</summary>
    private static void AssertInOrder(Control root, string where, params string[] keys)
    {
        var texts = Texts(root);
        var at = -1;
        foreach (var key in keys)
        {
            var next = texts.FindIndex(at + 1, t => t == Loc.T(key));
            Assert.True(next > at, $"{where}: '{Loc.T(key)}' ({key}) missing or out of order");
            at = next;
        }
    }

    private static readonly (string Sub, string[] Keys)[] AppearanceLayout =
    {
        (SettingsViewModel.SubAppearanceTheme, new[] { "Settings.Themes", "Settings.AppIcon" }),
        (SettingsViewModel.SubAppearanceColours, new[] { "Settings.AccentColor", "Settings.AccentFollowsArtwork", "Settings.AccentTrackLinks", "Settings.HighlightClickedSong", "Settings.PlayingSongHighlight", "Settings.TintWindowWithAccent", "Settings.Borders" }),
        (SettingsViewModel.SubAppearanceWindow, new[] { "Settings.UiScale", "Settings.TitleBar", "Settings.LiquidGlass", "Settings.PlayerBarOpacity", "Settings.BackgroundBlur", "Settings.TrackBoxOpacity" }),
        (SettingsViewModel.SubAppearanceText, new[]
        {
            "Settings.ControlHowLongText",
            "Settings.PLAYERBAR", "Settings.AnimateLongTrackTitles", "Settings.AnimateLongArtistNames",
            "Settings.COVERFLOW", "Settings.AnimateLongTrackTitles", "Settings.AnimateLongArtistNames", "Settings.AnimateLongAlbumTitles",
            "Settings.LYRICSPAGE", "Settings.AnimateLongTrackTitles", "Settings.AnimateLongArtistAlbum",
            "Settings.MINIPLAYER", "Settings.AnimateLongTrackTitles", "Settings.AnimateLongArtistNames",
        }),
        (SettingsViewModel.SubAppearanceArtwork, new[] { "Settings.AnimatedArtwork", "Settings.AnimArtAutoFetch", "Settings.AnimArtQuality", "Settings.ArtistVideos", "Settings.ArtistVideoQuality", "Settings.AnimArtCacheSize" }),
    };

    private static readonly (string Sub, string[] Keys)[] PagesLayout =
    {
        (SettingsViewModel.SubPagesHome, new[] { "Settings.HomeHeavyRotation", "Settings.HomeHiddenSections" }),
        (SettingsViewModel.SubPagesAlbums, new[]
        {
            "Settings.AlbumsView", "Settings.CarouselCase", "Settings.CarouselGlow", "Settings.AutomaticAlbumCoverSize",
            "Settings.AlbumGridMasonry", "Settings.ShowAlbumSongCount", "Settings.AlbumGridWideSpacing", "Settings.AlbumHoverZoom",
        }),
        (SettingsViewModel.SubPagesAlbumPage, new[]
        {
            "Settings.AlbumPageColour", "Settings.AlbumPageTintStrength", "Settings.AlbumPageTintWholePage", "Settings.AlbumPageTintWholeWindow",
            "Settings.AlbumSongHearts", "Settings.AlbumMissingSongs", "Settings.CollapseAlbumEditions",
        }),
        (SettingsViewModel.SubPagesArtistPage, new[] { "Settings.ArtistPicture", "Settings.ArtistPageColour", "Settings.ArtistLogos", "Settings.ArtistLogoSource", "Settings.ArtistLogoFallback", "Settings.TheAudioDbApiKey" }),
        (SettingsViewModel.SubPagesPlaylists, new[]
        {
            "Settings.ShowStarRatings", "Settings.Sub.Pages.PlaylistPage", "Settings.PlaylistAlbumHeaders", "Settings.PlaylistNewBadge",
            "Settings.PlaylistSideRail", "Settings.PlaylistAddedColumn", "Settings.PlaylistFavoriteColumn",
        }),
    };

    // ── The sub-tabs and their rows ──

    [AvaloniaFact]
    public async Task Appearance_HasItsStrip_AndEachSubTabHoldsTheLayoutsRows_InOrder()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabAppearance);
        Assert.True(vm.IsSubTabStripVisible);
        Assert.Equal(new[] { "Theme", "Colours", "Window", "Text", "Artwork" },
            view.SubTabStripForTests!.Children.OfType<RadioButton>().Select(s => ((TextBlock)s.Content!).Text));
        Assert.Equal(AppearanceLayout.Select(l => l.Sub), view.SubTabPagesForTests(SettingsViewModel.TabAppearance).Select(p => p.SubTab));
        foreach (var (sub, keys) in AppearanceLayout)
            AssertInOrder(Page(view, SettingsViewModel.TabAppearance, sub), sub, keys);

        // Rows that moved out: to Pages, and the two taskbar rows to General.
        var appearance = Texts(view.AppearanceTabPanel);
        foreach (var key in PagesLayout.SelectMany(l => l.Keys).Concat(new[] { "Settings.SongProgressTaskbar", "Settings.MediaControlsTaskbar" }))
            Assert.DoesNotContain(Loc.T(key), appearance);
        // Each scrolling-text switch is its own row; the small headings are the card's.
        var text = Page(view, SettingsViewModel.TabAppearance, SettingsViewModel.SubAppearanceText);
        Assert.Equal(9, text.GetLogicalDescendants().OfType<Border>().Count(b => b.Classes.Contains("setting-row")));
        Assert.Equal(4, text.GetLogicalDescendants().OfType<TextBlock>().Count(t => t.Classes.Contains("card-heading")));
    }

    [AvaloniaFact]
    public async Task Pages_EachSubTabHoldsTheLayoutsRows_InOrder_EachRowOnce()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabPages);
        Assert.True(vm.IsSubTabStripVisible);
        Assert.Equal(new[] { "Home", "Albums", "Album page", "Artist page", "Playlists" },
            view.SubTabStripForTests!.Children.OfType<RadioButton>().Select(s => ((TextBlock)s.Content!).Text));
        foreach (var (sub, keys) in PagesLayout)
            AssertInOrder(Page(view, SettingsViewModel.TabPages, sub), sub, keys);
        var pages = Texts(view.PagesTabPanel);
        foreach (var key in PagesLayout.SelectMany(l => l.Keys))
            Assert.True(pages.Count(t => t == Loc.T(key)) == 1, $"{key} is not in Pages exactly once");
        // One card per sub-tab.
        foreach (var page in view.SubTabPagesForTests(SettingsViewModel.TabPages))
            Assert.Single(page.Children.OfType<Border>(), b => b.Classes.Contains("setting-card"));
    }

    // ── The moved rows still work ──

    private static readonly (string NameKey, string Property)[] PagesSwitches =
    {
        ("Settings.HomeHeavyRotation", nameof(SettingsViewModel.HomeShowHeavyRotation)),
        ("Settings.CarouselGlow", nameof(SettingsViewModel.AlbumCarouselGlow)),
        ("Settings.AutomaticAlbumCoverSize", nameof(SettingsViewModel.AlbumTileSizeAuto)),
        ("Settings.AlbumGridMasonry", nameof(SettingsViewModel.AlbumGridMasonry)),
        ("Settings.ShowAlbumSongCount", nameof(SettingsViewModel.ShowAlbumSongCount)),
        ("Settings.AlbumGridWideSpacing", nameof(SettingsViewModel.AlbumGridWideSpacing)),
        ("Settings.AlbumHoverZoom", nameof(SettingsViewModel.AlbumHoverZoom)),
        ("Settings.AlbumPageColour", nameof(SettingsViewModel.AlbumPageTintEnabled)),
        ("Settings.AlbumPageTintWholePage", nameof(SettingsViewModel.AlbumPageTintWholePage)),
        ("Settings.AlbumPageTintWholeWindow", nameof(SettingsViewModel.AlbumPageTintWholeWindow)),
        ("Settings.AlbumSongHearts", nameof(SettingsViewModel.AlbumShowSongHearts)),
        ("Settings.AlbumMissingSongs", nameof(SettingsViewModel.AlbumShowMissingSongs)),
        ("Settings.CollapseAlbumEditions", nameof(SettingsViewModel.CollapseAlbumEditions)),
        ("Settings.ArtistPageColour", nameof(SettingsViewModel.ArtistPageTintEnabled)),
        ("Settings.ShowStarRatings", nameof(SettingsViewModel.ShowStarRatings)),
        ("Settings.PlaylistAlbumHeaders", nameof(SettingsViewModel.PlaylistShowAlbumHeaders)),
        ("Settings.PlaylistNewBadge", nameof(SettingsViewModel.PlaylistShowNewBadge)),
        ("Settings.PlaylistSideRail", nameof(SettingsViewModel.PlaylistShowSideRail)),
        ("Settings.PlaylistAddedColumn", nameof(SettingsViewModel.PlaylistShowAddedColumn)),
        ("Settings.PlaylistFavoriteColumn", nameof(SettingsViewModel.PlaylistShowFavoriteColumn)),
    };

    [AvaloniaFact]
    public async Task Pages_MovedInRows_AreBound_BothWays()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabPages);
        var controls = view.PagesTabPanel.GetLogicalDescendants().OfType<Control>().ToList();
        T Named<T>(string key) where T : Control => controls.OfType<T>().Single(c => AutomationProperties.GetName(c) == Loc.T(key));
        bool Read(string property) => (bool)typeof(SettingsViewModel).GetProperty(property)!.GetValue(vm)!;

        foreach (var (key, property) in PagesSwitches)
        {
            var toggle = Named<LottieToggle>(key);
            var before = Read(property);
            Assert.Equal(before, toggle.IsChecked == true);
            toggle.IsChecked = !before;
            Assert.True(Read(property) == !before, $"{key}: the switch does not drive {property}");
            toggle.IsChecked = before;
            Assert.Equal(before, Read(property));
        }

        // The Albums View and case pickers follow the setting.
        vm.IsAlbumViewCarousel = true;
        vm.IsAlbumCaseVinyl = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(Named<RadioButton>("Main.AlbumCarousel").IsChecked);
        Assert.True(Named<RadioButton>("Main.CarouselVinyl").IsChecked);

        // The drop-downs drive their settings.
        foreach (var (name, property) in new[] { ("ArtistPictureStyleCombo", nameof(SettingsViewModel.SelectedArtistPictureStyleOption)),
                     ("ArtistLogoSourceCombo", nameof(SettingsViewModel.SelectedArtistLogoSourceOption)),
                     ("ArtistLogoFallbackCombo", nameof(SettingsViewModel.SelectedArtistLogoFallbackOption)),
                     ("PlaylistNewBadgeDaysCombo", nameof(SettingsViewModel.SelectedPlaylistNewBadgeDaysOption)) })
        {
            var combo = view.FindControl<ComboBox>(name)!;
            Assert.Contains(combo, controls);
            var other = combo.ItemsSource!.Cast<object>().First(o => !Equals(o, combo.SelectedItem));
            combo.SelectedItem = other;
            Assert.Equal(other, typeof(SettingsViewModel).GetProperty(property)!.GetValue(vm));
        }

        // The Album Carousel feature off: its two rows go, the first row left draws no hairline.
        vm.AlbumCarouselEnabled = false;
        Dispatcher.UIThread.RunJobs();
        var albums = Page(view, SettingsViewModel.TabPages, SettingsViewModel.SubPagesAlbums);
        var rows = albums.GetLogicalDescendants().OfType<Border>().Where(b => b.Classes.Contains("setting-row")).ToList();
        Assert.False(rows[0].IsVisible); // Albums View
        Assert.False(rows[1].IsVisible); // Glow
        Assert.True(rows[2].Classes.Contains("first"));
        vm.AlbumCarouselEnabled = true;
        Dispatcher.UIThread.RunJobs();
        Assert.True(rows[0].IsVisible && rows[1].IsVisible);
        Assert.False(rows[2].Classes.Contains("first"));
    }

    [AvaloniaFact]
    public async Task Appearance_ScrollingTextSwitches_AreBound_AndTheMiniPlayerRowsFollowTheFeature()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabAppearance);
        var text = Page(view, SettingsViewModel.TabAppearance, SettingsViewModel.SubAppearanceText);
        var toggles = text.GetLogicalDescendants().OfType<LottieToggle>().ToList();
        var properties = new[]
        {
            nameof(SettingsViewModel.TrackTitleMarqueeEnabled), nameof(SettingsViewModel.ArtistMarqueeEnabled),
            nameof(SettingsViewModel.CoverFlowMarqueeEnabled), nameof(SettingsViewModel.CoverFlowArtistMarqueeEnabled), nameof(SettingsViewModel.CoverFlowAlbumMarqueeEnabled),
            nameof(SettingsViewModel.LyricsTitleMarqueeEnabled), nameof(SettingsViewModel.LyricsArtistMarqueeEnabled),
            nameof(SettingsViewModel.MiniPlayerTitleMarqueeEnabled), nameof(SettingsViewModel.MiniPlayerAlbumMarqueeEnabled),
        };
        Assert.Equal(properties.Length, toggles.Count);
        foreach (var (toggle, property) in toggles.Zip(properties))
        {
            var p = typeof(SettingsViewModel).GetProperty(property)!;
            var before = (bool)p.GetValue(vm)!;
            toggle.IsChecked = !before;
            Assert.True((bool)p.GetValue(vm)! == !before, property);
            toggle.IsChecked = before;
        }

        // Mini Player off: its heading and both rows (their row borders too) go.
        var miniRows = text.GetLogicalDescendants().OfType<Border>().Where(b => b.Classes.Contains("setting-row")).TakeLast(2).ToList();
        vm.MiniPlayerEnabled = false;
        Dispatcher.UIThread.RunJobs();
        Assert.False(view.FindControl<TextBlock>("MiniPlayerMarqueeHeader")!.IsVisible);
        Assert.All(miniRows, r => Assert.False(r.IsVisible));
        vm.MiniPlayerEnabled = true;
        Dispatcher.UIThread.RunJobs();
        Assert.All(miniRows, r => Assert.True(r.IsVisible));
    }

    // ── Folds under a switch ──

    [AvaloniaFact]
    public async Task FoldsUnderASwitch_StillOpenAndClose()
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabPages);
        vm.SelectSubTab(SettingsViewModel.TabPages, SettingsViewModel.SubPagesAlbumPage);
        Pump(400);
        await AssertFold(view.PagesTabPanel, "Settings.AlbumPageColour", "Settings.AlbumPageTintStrength");

        vm.SelectedSettingsTab = SettingsViewModel.TabAppearance;
        vm.SelectSubTab(SettingsViewModel.TabAppearance, SettingsViewModel.SubAppearanceArtwork);
        Pump(400);
        await AssertFold(view.AppearanceTabPanel, "Settings.AnimatedArtwork", "Settings.AnimArtAutoFetch");
    }

    private static Task AssertFold(Control panel, string switchKey, string foldedRowKey)
    {
        var toggle = panel.GetLogicalDescendants().OfType<LottieToggle>().Single(t => AutomationProperties.GetName(t) == Loc.T(switchKey));
        var row = panel.GetLogicalDescendants().OfType<TextBlock>().First(t => t.Text == Loc.T(foldedRowKey));
        var fold = row.GetLogicalAncestors().OfType<CollapsibleContent>().First();
        toggle.IsChecked = false;
        Pump(800);
        Assert.False(fold.IsOpen);
        Assert.False(row.IsEffectivelyVisible, $"{foldedRowKey} still shows with {switchKey} off");
        toggle.IsChecked = true;
        Pump(800);
        Assert.True(fold.IsOpen);
        Assert.True(row.IsEffectivelyVisible, $"{foldedRowKey} does not show with {switchKey} on");
        Assert.True(fold.Bounds.Height > 0);
        toggle.IsChecked = false;
        Pump(800);
        Assert.False(row.IsEffectivelyVisible);
        return Task.CompletedTask;
    }

    // ── Search ──

    public static TheoryData<string, string, string> SearchCases => new()
    {
        { SettingsViewModel.TabAppearance, SettingsViewModel.SubAppearanceTheme, "Settings.AppIcon" },
        { SettingsViewModel.TabAppearance, SettingsViewModel.SubAppearanceColours, "Settings.Borders" },
        { SettingsViewModel.TabAppearance, SettingsViewModel.SubAppearanceWindow, "Settings.UiScale" },
        { SettingsViewModel.TabAppearance, SettingsViewModel.SubAppearanceText, "Settings.AnimateLongAlbumTitles" },
        { SettingsViewModel.TabAppearance, SettingsViewModel.SubAppearanceArtwork, "Settings.ArtistVideos" },
        { SettingsViewModel.TabPages, SettingsViewModel.SubPagesHome, "Settings.HomeHeavyRotation" },
        { SettingsViewModel.TabPages, SettingsViewModel.SubPagesAlbums, "Settings.AlbumGridMasonry" },
        { SettingsViewModel.TabPages, SettingsViewModel.SubPagesAlbumPage, "Settings.AlbumSongHearts" },
        { SettingsViewModel.TabPages, SettingsViewModel.SubPagesArtistPage, "Settings.ArtistLogos" },
        { SettingsViewModel.TabPages, SettingsViewModel.SubPagesPlaylists, "Settings.PlaylistAddedColumn" },
    };

    [AvaloniaTheory]
    [MemberData(nameof(SearchCases))]
    public async Task Search_FindsARowInEachSubTab_AndEnterLandsOnIt(string tab, string sub, string titleKey)
    {
        var (view, vm) = await OpenAsync(tab);
        // Start on another sub-tab, so landing proves something.
        var others = vm.SubTabsOf(tab).Select(s => s.Key).Where(k => k != sub).ToList();
        vm.SelectSubTab(tab, others[^1]);
        Pump(50);
        var title = Loc.T(titleKey);
        var row = Page(view, tab, sub).GetLogicalDescendants().OfType<TextBlock>().First(t => t.Text == title);
        Assert.False(row.IsEffectivelyVisible);

        view.SettingsSearchBox.Text = title;
        Pump(50);
        Assert.Equal(tab, vm.SelectedSettingsTab);
        Assert.True(vm.Sections.Single(s => s.Key == tab).MatchCount >= 1);
        Assert.True(row.IsEffectivelyVisible, $"'{title}' is hidden during its own search");

        view.SettingsSearchBox.Focus();
        _window!.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        Pump(50);
        Assert.Equal(sub, vm.SelectedSubTab(tab));

        view.SettingsSearchBox.Text = "";
        Pump(400);
        Assert.True(row.IsEffectivelyVisible, $"'{title}' is not shown after Enter and clearing the search");
    }

    // ── Layout: the smallest window, at 100% and 125% ──

    [AvaloniaTheory]
    [InlineData(732, 1.0)]
    [InlineData(732, 1.25)]
    public async Task NarrowPane_NothingSticksOutOfItsCard_InAnySubTab(double width, double scaling)
    {
        var (view, vm) = await OpenAsync(SettingsViewModel.TabAppearance, width, 900, scaling);
        // Unfold everything that folds, so its rows are measured too.
        vm.EnableAnimatedCovers = true;
        vm.AnimatedArtworkAutoFetch = true;
        vm.ArtistVideos = true;
        vm.AlbumPageTintEnabled = true;
        vm.AlbumTileSizeAuto = false;
        var offenders = new List<string>();
        foreach (var (tab, layout) in new[] { (SettingsViewModel.TabAppearance, AppearanceLayout), (SettingsViewModel.TabPages, PagesLayout) })
        {
            vm.SelectedSettingsTab = tab;
            foreach (var (sub, _) in layout)
            {
                vm.SelectSubTab(tab, sub);
                Pump(500);
                var page = Page(view, tab, sub);
                Assert.True(page.IsEffectivelyVisible, $"{tab} › {sub} not shown");
                foreach (var card in page.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("setting-card") && b.IsEffectivelyVisible))
                {
                    var cardRect = new Rect(card.Bounds.Size);
                    Assert.True(cardRect.Width > 300, $"{tab} › {sub}: card {cardRect.Width} wide");
                    foreach (var c in card.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && c.Bounds.Width > 0 && !c.GetVisualAncestors().OfType<Viewbox>().Any()))
                    {
                        var origin = c.TranslatePoint(default, card);
                        if (origin is null) continue;
                        var r = new Rect(origin.Value, c.Bounds.Size);
                        if (r.Right > cardRect.Right + 0.5 || r.X < -0.5)
                            offenders.Add($"{tab} › {sub}: {c.GetType().Name} '{c.Name}' {(c as TextBlock)?.Text} x={r.X:0.#} right={r.Right:0.#} card={cardRect.Right:0.#}");
                        // A label made to trim (the case picker's "CD Jewel Case", moved from Player as
                        // it was) may; any other long text squeezed to nothing is a fault.
                        if (c is TextBlock { Text.Length: > 10 } t && t.TextTrimming == Avalonia.Media.TextTrimming.None && t.Bounds.Width < 60)
                            offenders.Add($"{tab} › {sub}: squeezed TextBlock '{t.Text}' w={t.Bounds.Width:0.#}");
                    }
                }
            }
        }
        Assert.True(offenders.Count == 0, string.Join("\n", offenders.Distinct().Take(40)));
    }

    // ── Strings ──

    [AvaloniaFact]
    public void PlaylistPageHeading_ExistsInAllThirteenLanguages()
    {
        var dir = Path.Combine(RepoRoot(), "src", "Noctis.UI", "Localization");
        var files = Directory.GetFiles(dir, "Strings*.resx");
        Assert.Equal(13, files.Length);
        foreach (var file in files)
        {
            var value = XDocument.Load(file).Root!.Elements("data")
                .SingleOrDefault(d => (string?)d.Attribute("name") == "Settings.Sub.Pages.PlaylistPage")?.Element("value")?.Value;
            Assert.False(string.IsNullOrWhiteSpace(value), Path.GetFileName(file));
        }
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("repo root not found");
    }
}
