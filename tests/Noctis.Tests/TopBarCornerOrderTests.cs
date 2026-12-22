using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 11-02: the round buttons at the top-right of every library page follow one order
/// (page option · Filter · Sort · View · Shuffle pill + primary pill · Cover Flow), the same
/// function wears the same glyph on every page, and every button is named. The corner
/// panel is lifted out of an unshown MainWindow (showing it runs app startup) and fed a
/// TopBarViewModel set up the way MainWindowViewModel sets it up for each page.
/// Renders: NOCTIS_TEST_SKIA=1 plus NOCTIS_TOPBAR_SHOTS=&lt;prefix&gt; saves one PNG per page to
/// NOCTIS_TOPBAR_SHOTS_DIR (default: &lt;repo&gt;/renders).
/// </summary>
public class TopBarCornerOrderTests
{
    private readonly ITestOutputHelper _o;
    public TopBarCornerOrderTests(ITestOutputHelper o) => _o = o;

    private static readonly ICommand Noop = new RelayCommand(() => { });

    private static readonly string[] IconKeys =
    {
        "FilterIcon", "SortIcon", "ViewIcon", "ShuffleIcon", "FolderAddIcon", "FolderIcon", "CoverFlowIcon",
        "GridViewIcon", "ListViewIcon", "ViewOptionsIcon", "SettingsIcon",
        "AlbumCarouselIcon", "LayoutIcon",
    };

    internal static readonly (string Page, Action<TopBarViewModel> Setup)[] Pages =
    {
        ("Home", _ => { }),
        ("Songs", vm =>
        {
            vm.ShowPageActions(Noop, Noop, false, true, "Date Added", Noop, Noop, Noop, Noop);
            vm.ShowSongsFilters("", "All", Noop);
        }),
        ("Albums", vm =>
        {
            vm.IsPageTitleVisible = true;
            vm.ShowReleaseTypeChips(new ObservableCollection<ReleaseTypeChip>(), Noop,
                sortCommand: Noop, releaseTypeFilterCommand: Noop, qualityFilterCommand: Noop);
        }),
        ("Artists", vm => vm.ShowArtistSort(Noop, "Name", "name", true, Noop, false)),
        ("Genres", vm => { vm.HideViewModeToggle(); vm.ShowGenreSort(Noop, "Name", "name", true, Noop, false); }),
        ("Folders", vm => vm.ShowFoldersActions(Noop, Noop, Noop, Noop)),
        ("Favorites", vm => vm.ShowFavoritesActions(Noop, Noop)),
        ("Playlists", vm => vm.ShowPlaylistActions(Noop, Noop, Noop, Noop, "Default")),
        // Inside Cover Flow (entered from Albums): the one View button, wearing Cover Flow.
        ("CoverFlow", vm =>
        {
            vm.ViewSection = "albums";
            vm.ShowViewModeToggle(Noop, Noop, true, setLayoutCommand: Noop, layoutName: "Carousel");
        }),
    };

    private static void Pump(int ms = 0)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (ms > 0) Thread.Sleep(5);
        } while (sw.ElapsedMilliseconds < ms);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Mounts the real corner panel (with MainWindow's corner styles) for one page.</summary>
    private static (Window Window, StackPanel Corner) Mount(Action<TopBarViewModel> setup, string? label = null,
        double width = 560, double height = 56, double scaling = 1)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        // As App does at startup: icon buttons take their accessible name from the tooltip.
        // Without this the "named" assertion only passed when another class ran it first.
        Noctis.Helpers.AccessibleNames.Install();
        var main = new MainWindow();
        var corner = main.FindControl<StackPanel>("CornerActions")!;
        ((Panel)corner.Parent!).Children.Remove(corner);
        var styles = main.Styles.ToList();
        main.Styles.Clear();
        main.Close();

        var vm = new TopBarViewModel();
        vm.ShowViewModeToggle(Noop, Noop, false);
        setup(vm);
        corner.DataContext = vm;
        corner.IsVisible = true;
        corner.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetColumn(corner, 1);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Height = 56, VerticalAlignment = VerticalAlignment.Top };
        if (label != null)
            grid.Children.Add(new TextBlock
            {
                Text = label, FontSize = 20, FontWeight = FontWeight.Bold, Margin = new Thickness(20, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        grid.Children.Add(corner);
        var window = new Window
        {
            Width = width, Height = height, Content = grid,
            Background = Application.Current!.TryGetResource("AppMainBackground", Application.Current.ActualThemeVariant, out var bg)
                ? bg as IBrush : null,
        };
        window.Styles.AddRange(styles);
        // Before Show, as a window opened on a 125% / 150% monitor (Avalonia.Headless).
        if (Math.Abs(scaling - 1) > 1e-9) window.SetRenderScaling(scaling);
        window.Show();
        Pump();
        window.UpdateLayout();
        Pump();
        return (window, corner);
    }

    private static List<Button> VisibleButtons(StackPanel corner)
        => corner.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();

    private static string Kind(Button b)
    {
        if (b.Classes.Contains("corner-primary"))
            return "Pill:" + string.Join("", b.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text));
        var data = b.GetLogicalDescendants().OfType<PathIcon>().FirstOrDefault()?.Data;
        foreach (var key in IconKeys)
            if (Application.Current!.TryGetResource(key, null, out var g) && ReferenceEquals(g, data))
                return key.Replace("Icon", "");
        return "?";
    }

    private static string Name(Button b)
        => ControlAutomationPeer.CreatePeerForElement(b).GetName() ?? "";

    // Owner 12-17 (design A): ONE View button at the corner's end on every page, wearing the
    // icon of the view in use (a page with one view of its own: the View glyph).
    [AvaloniaTheory]
    [InlineData("Home", "View")]
    // Owner 12-18 ("cleaner, less and more organized"): View Options left the corner for the
    // View menu (SongsViewMenu_HoldsTheCountAndViewOptions), four controls where five stood.
    [InlineData("Songs", "Filter|Sort|Pill:Shuffle|View")]
    [InlineData("Albums", "Filter|Sort|GridView")]
    [InlineData("Artists", "Filter|Sort|GridView")]
    [InlineData("Genres", "Sort|GridView")]
    // 11-23 feedback: Shuffle is the Songs page's accent pill on every page, not a grey icon.
    // 12-18: Manage Folders wears the folder with a plus; the plain folder is the page's own.
    [InlineData("Folders", "FolderAdd|Sort|Pill:Shuffle|Pill:Play|View")]
    [InlineData("Favorites", "Pill:Shuffle|Pill:Play|View")]
    [InlineData("Playlists", "Sort|Pill:New|View")]
    [InlineData("CoverFlow", "CoverFlow")]
    public void CornerButtons_OneOrderAndGlyphPerFunction_NamedAndTabbedLeftToRight(string page, string expected)
    {
        var (window, corner) = Mount(Pages.Single(p => p.Page == page).Setup);
        try
        {
            var buttons = VisibleButtons(corner);
            var kinds = buttons.Select(Kind).ToList();
            // The pill's text is localized; compare its word against the resource string.
            var want = expected.Split('|').Select(k => k switch
            {
                "Pill:Shuffle" => "Pill:" + Noctis.Localization.Loc.T("Main.ShuffleTip"),
                "Pill:Play" => "Pill:" + Noctis.Localization.Loc.T("Main.PlayTip"),
                "Pill:New" => "Pill:" + Noctis.Localization.Loc.T("Main.New"),
                _ => k,
            }).ToList();
            Assert.Equal(want, kinds);

            // Every button names itself (explicit name, tooltip, or its text).
            Assert.All(buttons, b => Assert.False(string.IsNullOrWhiteSpace(Name(b)), $"{page}: unnamed {Kind(b)}"));

            // Same size for every round icon, and left-to-right on screen = tree order, with no
            // TabIndex overrides, so Tab walks them in the order they are seen.
            Assert.All(buttons.Where(b => b.Classes.Contains("corner-icon")), b => Assert.Equal(30, b.Bounds.Width));
            var xs = buttons.Select(b => b.TranslatePoint(new Point(0, 0), window)!.Value.X).ToList();
            Assert.Equal(xs.OrderBy(x => x).ToList(), xs);
            Assert.All(buttons, b => Assert.False(b.IsSet(KeyboardNavigation.TabIndexProperty), $"{page}: TabIndex set on {Kind(b)}"));
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Discord 11-26 (Halil): a sort or filter away from its default used to wear a small dot in the
    /// accent colour (red by default) at the button's corner, which read as an unread notification
    /// that never went away. Now the button's own icon takes the accent instead, no corner dot.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("Albums", "SortIcon")]
    [InlineData("Albums", "FilterIcon")]
    [InlineData("Songs", "SortIcon")]
    [InlineData("Songs", "FilterIcon")]
    [InlineData("Artists", "SortIcon")]
    [InlineData("Artists", "FilterIcon")]
    [InlineData("Playlists", "SortIcon")]
    [InlineData("Folders", "SortIcon")]
    public void ChangedSortOrFilter_TintsTheIcon_NoNotificationDot(string page, string iconKey)
    {
        Action<TopBarViewModel> changed = vm =>
        {
            switch (page)
            {
                case "Albums": vm.AlbumSortMode = "random"; vm.QualityFilterLabel = "Lossless"; break;
                case "Songs": vm.PageSortColumn = "Title"; vm.PageShowOnlyFavorites = true; break;
                case "Artists": vm.ArtistSortMode = "songs"; vm.IsArtistSmallFilterActive = true; break;
                case "Playlists": vm.PlaylistSortMode = "name"; break;
                case "Folders": vm.FoldersSortMode = "modified-newest"; break;
            }
        };
        var setup = Pages.Single(p => p.Page == page).Setup;

        foreach (var active in new[] { false, true })
        {
            var (window, corner) = Mount(vm =>
            {
                setup(vm);
                if (page == "Songs") vm.PageSortAscending = false; // Date Added, newest first = the default
                if (active) changed(vm);
            });
            try
            {
                Assert.DoesNotContain(corner.GetVisualDescendants().OfType<Border>(),
                    b => b.Classes.Contains("corner-dot") && b.IsEffectivelyVisible);
                Application.Current!.TryGetResource(iconKey, null, out var glyph);
                var button = VisibleButtons(corner).Single(b =>
                    ReferenceEquals(b.GetLogicalDescendants().OfType<PathIcon>().FirstOrDefault()?.Data, glyph));
                var icon = button.GetLogicalDescendants().OfType<PathIcon>().First();
                var accent = (icon.TryFindResource("AccentColorBrush", icon.ActualThemeVariant, out var a) ? a : null) as ISolidColorBrush;
                var isAccent = icon.Foreground is ISolidColorBrush fg && accent != null && fg.Color == accent.Color;
                Assert.Equal(active, button.Classes.Contains("active"));
                Assert.True(active == isAccent, $"{page} {iconKey}: icon {icon.Foreground} vs accent {accent}");
            }
            finally { window.Close(); }
        }
    }

    /// <summary>The tooltip a corner button shows: its text, or a TextBlock's runs once bound.</summary>
    private static string TipText(Button b)
    {
        var tip = ToolTip.GetTip(b);
        if (tip is string text) return text;
        var block = Assert.IsType<TextBlock>(tip);
        // The runs bind to the corner's view model, as they do once the tooltip shows.
        block.DataContext ??= b.DataContext;
        Pump();
        return block.Inlines is { Count: > 0 } inlines
            ? string.Concat(inlines.OfType<Avalonia.Controls.Documents.Run>().Select(r => r.Text))
            : block.Text ?? "";
    }

    private static Button ButtonWith(StackPanel corner, string iconKey)
    {
        Application.Current!.TryGetResource(iconKey, null, out var glyph);
        return VisibleButtons(corner).Single(b =>
            ReferenceEquals(b.GetLogicalDescendants().OfType<PathIcon>().FirstOrDefault()?.Data, glyph));
    }

    /// <summary>
    /// Discord 12-01 (Halil): "the exact same icon opens a column settings modal in one place and
    /// quick layout menus everywhere else (with different tooltips)". Each corner button now says
    /// what it does, and the three layout menus say it the same way: "Layout: …" with the
    /// layout that is on.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("Albums", "GridViewIcon", "Main.Layout", "Main.AlbumGrid")]
    [InlineData("Artists", "GridViewIcon", "Main.Layout", "Main.AlbumGrid")]
    [InlineData("Genres", "GridViewIcon", "Main.Layout", "Main.AlbumGrid")]
    [InlineData("CoverFlow", "CoverFlowIcon", "Main.Layout", "TopBar.CoverFlow")]
    public void CornerButtons_TooltipSaysWhatTheButtonDoes(string page, string iconKey, string key, string? layoutKey)
    {
        var (window, corner) = Mount(Pages.Single(p => p.Page == page).Setup);
        try
        {
            var want = Noctis.Localization.Loc.T(key)
                       + (layoutKey == null ? "" : " " + Noctis.Localization.Loc.T(layoutKey));
            Assert.Equal(want, TipText(ButtonWith(corner, iconKey)));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void LayoutTooltips_FollowTheLayoutOn_AndTheViewButtonNamesTheViewOn()
    {
        var vm = new TopBarViewModel();
        Assert.Equal(Noctis.Localization.Loc.T("Main.AlbumGrid"), vm.AlbumLayoutLabel);
        vm.IsAlbumCarouselView = true;
        Assert.Equal(Noctis.Localization.Loc.T("Main.AlbumCarousel"), vm.AlbumLayoutLabel);
        Assert.Equal(Noctis.Localization.Loc.T("Main.AlbumGrid"), vm.ArtistLayoutLabel);
        vm.IsArtistListView = true;
        Assert.Equal(Noctis.Localization.Loc.T("Main.ViewList"), vm.ArtistLayoutLabel);

        vm.ShowArtistSort(Noop, "Name", "name", true, Noop, isListView: true);
        Assert.Equal(Noctis.Localization.Loc.T("Main.ViewList"), vm.ViewLabel);
        Assert.Equal("ListViewIcon", vm.ViewIconKey);
    }

    /// <summary>Opens the View button's menu and returns its card (pumped, laid out).</summary>
    private static (Flyout Flyout, Border Card) OpenViewMenu(StackPanel corner)
    {
        var button = corner.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ViewMenuButton");
        Assert.True(button.IsEffectivelyVisible);
        var flyout = Assert.IsType<Flyout>(button.Flyout);
        flyout.ShowAt(button);
        Pump(400);
        var card = Assert.IsType<Border>(flyout.Content);
        return (flyout, card);
    }

    private static List<Button> Tiles(Border card)
        => card.GetVisualDescendants().OfType<Button>()
            .Where(b => b.Classes.Contains("view-tile") && b.IsEffectivelyVisible).ToList();

    private static string Label(Button b) => b.GetVisualDescendants().OfType<TextBlock>().First().Text ?? "";

    /// <summary>
    /// Owner 12-17 (design A): the View menu is the same on every page, a View row of picture
    /// tiles (the page's views + Cover Flow), then only the options of the view in use. Inside
    /// Cover Flow: Show (Up Next | Albums) and Layout (Classic | Cascade | Collage), the one
    /// on ticked by the accent ring (the "selected" class).
    /// </summary>
    [AvaloniaTheory]
    [InlineData("Carousel")]
    [InlineData("Cascade")]
    [InlineData("Collage")]
    public void CoverFlowViewMenu_TilesThenShowAndLayout_TheOnesOnTicked(string layout)
    {
        var (window, corner) = Mount(vm =>
        {
            Pages.Single(p => p.Page == "CoverFlow").Setup(vm);
            vm.CoverFlowLayoutName = layout;
            vm.CoverFlowSourceName = "Albums";
        });
        try
        {
            var (flyout, card) = OpenViewMenu(corner);
            var tiles = Tiles(card);
            var L = (Func<string, string>)Noctis.Localization.Loc.T;
            Assert.Equal(new[] { L("Main.AlbumGrid"), L("Main.AlbumCarousel"), L("TopBar.CoverFlow"),
                                 L("Main.Carousel"), L("Main.Cascade"), L("Main.Collage") },
                tiles.Select(Label));
            Assert.Equal(new[] { false, false, true }, tiles.Take(3).Select(t => t.Classes.Contains("selected")));
            Assert.Equal(new[] { "Carousel", "Cascade", "Collage" }, tiles.Skip(3).Select(t => (string)t.CommandParameter!));
            Assert.All(tiles.Skip(3), t => Assert.Equal((string)t.CommandParameter! == layout, t.Classes.Contains("selected")));
            // Cover Flow's own tile: its two-tone drawing (owner 12-18, in the layout glyphs'
            // family), not the one-colour PathIcon the top bar's button keeps.
            {
                var glyph = tiles[2].GetVisualDescendants().OfType<Avalonia.Controls.Primitives.TemplatedControl>()
                    .Single(c => c.Classes.Contains("view-glyph"));
                Assert.True(glyph.IsEffectivelyVisible);
                Assert.True(Application.Current!.TryGetResource("CoverFlowGlyph", null, out var template));
                Assert.Same(template, glyph.Template);
                // 12-18 later ("make sure the carousel icon and the cover flow icon is different"):
                // a square cover and two leaning covers each side, five shapes on 36 x 24.
                Assert.Equal(new Size(36, 24), glyph.Bounds.Size);
                Assert.Equal(5, glyph.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>().Count());
                Assert.DoesNotContain(tiles[2].GetVisualDescendants().OfType<PathIcon>(), i => i.IsEffectivelyVisible);
            }
            // Grid and Carousel (owner 12-18: "copy the one from settings"): the drawings Settings >
            // Albums View shows, from the one definition in Icons.axaml, at Settings' 28 px.
            foreach (var (tile, key) in tiles.Take(2).Zip(new[] { "GridViewGlyph", "AlbumCarouselGlyph" }))
            {
                var glyph = tile.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.TemplatedControl>()
                    .Single(c => c.Classes.Contains("view-glyph"));
                Assert.True(glyph.IsEffectivelyVisible);
                Assert.True(Application.Current!.TryGetResource(key, null, out var template));
                Assert.Same(template, glyph.Template);
                Assert.Equal(new Size(28, 28), glyph.Bounds.Size);
                Assert.DoesNotContain(tile.GetVisualDescendants().OfType<PathIcon>(), i => i.IsEffectivelyVisible);
            }
            // Three different pictures: no two tiles share a drawing.
            Assert.Equal(3, tiles.Take(3).Select(t => t.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.TemplatedControl>()
                .Single(c => c.Classes.Contains("view-glyph")).Template).Distinct().Count());
            // The layout tiles wear the glyphs Settings > Cover Flow Layout shows (owner 12-18):
            // the one drawing in Icons.axaml, at its own 28 px.
            foreach (var (tile, name) in tiles.Skip(3).Zip(new[] { "Classic", "Cascade", "Collage" }))
            {
                var glyph = tile.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.TemplatedControl>()
                    .Single(c => c.Classes.Contains("layout-glyph"));
                Assert.True(Application.Current!.TryGetResource($"CoverFlow{name}Glyph", null, out var template));
                Assert.Same(template, glyph.Template);
                Assert.Equal(new Size(28, 28), glyph.Bounds.Size);
                Assert.NotEmpty(glyph.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Rectangle>());
                Assert.Empty(tile.GetVisualDescendants().OfType<PathIcon>());
            }

            var segs = card.GetVisualDescendants().OfType<Button>()
                .Where(b => b.Classes.Contains("view-seg-item") && b.IsEffectivelyVisible).ToList();
            Assert.Equal(new[] { "UpNext", "Albums" }, segs.Select(b => (string)b.CommandParameter!));
            Assert.Equal(new[] { false, true }, segs.Select(b => b.Classes.Contains("selected")));
            // Not the Albums page's options.
            Assert.DoesNotContain(card.GetVisualDescendants().OfType<Button>(),
                b => b.Classes.Contains("view-row") && b.IsEffectivelyVisible);
            flyout.Hide();
        }
        finally { window.Close(); }
    }

    /// <summary>Albums: Grid, Carousel, Cover Flow; the grid's options are its two independent
    /// switches, the carousel's its four case styles. A tile applies at once and the menu stays
    /// open; Escape closes it.</summary>
    [AvaloniaFact]
    public void AlbumsViewMenu_ATileAppliesAtOnce_MenuStaysOpen_OptionsFollow_EscapeCloses()
    {
        var picked = new List<string>();
        TopBarViewModel? bar = null;
        var (window, corner) = Mount(vm =>
        {
            bar = vm;
            Pages.Single(p => p.Page == "Albums").Setup(vm);
            vm.AlbumViewCommand = new RelayCommand<string>(k => { picked.Add(k!); vm.IsAlbumCarouselView = k == "carousel"; });
            vm.IsAlbumMasonry = true;
        });
        try
        {
            var (flyout, card) = OpenViewMenu(corner);
            var rows = card.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("view-row") && b.IsEffectivelyVisible).ToList();
            Assert.Equal(2, rows.Count); // Masonry and Wider Spacing
            Assert.True(rows[0].GetVisualDescendants().OfType<Noctis.Controls.LineIcon>().Single().IsVisible);
            Assert.False(rows[1].GetVisualDescendants().OfType<Noctis.Controls.LineIcon>().Single().IsVisible);

            var carousel = Tiles(card).Single(t => (string)t.CommandParameter! == "carousel");
            carousel.Command!.Execute(carousel.CommandParameter);
            Pump(50);
            Assert.Equal(new[] { "carousel" }, picked);
            Assert.True(flyout.IsOpen);
            Assert.True(carousel.Classes.Contains("selected"));
            Assert.Same(Application.Current!.TryGetResource("AlbumCarouselIcon", null, out var carouselGlyph) ? carouselGlyph : null,
                corner.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ViewMenuButton")
                    .GetLogicalDescendants().OfType<PathIcon>().First().Data);
            var cases = card.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("view-seg-item") && b.IsEffectivelyVisible).ToList();
            Assert.Equal(new[] { "Cover", "JewelCase", "Vinyl", "Cassette" }, cases.Select(b => (string)b.CommandParameter!));
            Assert.DoesNotContain(card.GetVisualDescendants().OfType<Button>(), b => b.Classes.Contains("view-row") && b.IsEffectivelyVisible);

            // Escape closes it (the drop-down motion fades it out first).
            carousel.Focus();
            // The menu sits in the window's overlay layer: the key goes to the focused tile.
            Assert.Same(window, TopLevel.GetTopLevel(card));
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Pump(600);
            Assert.False(flyout.IsOpen);
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Discord 12-01 (Halil): Albums had a "Carousel" view and Cover Flow a "Carousel" layout,
    /// two different modes with one name. Cover Flow's reads "Classic" in every language (menu,
    /// tooltip and Settings); the stored setting keeps the name Carousel (no migration).
    /// </summary>
    [Fact]
    public void CoverFlowCarousel_ReadsClassic_AndNeverSharesTheAlbumsCarouselName()
    {
        Assert.Equal("Classic", Noctis.Localization.Loc.T("Main.Carousel"));
        Assert.Equal("Classic", Noctis.Localization.Loc.T("Settings.Carousel"));
        Assert.Equal("Carousel", Noctis.Localization.Loc.T("Main.AlbumCarousel"));
        Assert.Equal("Carousel", Noctis.Models.CoverFlowLayouts.DefaultSetting);
        Assert.Equal(Noctis.Models.CoverFlowLayout.Carousel, Noctis.Models.CoverFlowLayouts.Parse("Carousel"));

        var dir = Path.Combine(FindRepoRoot(), "src", "Noctis.UI", "Localization");
        var files = Directory.GetFiles(dir, "Strings*.resx");
        Assert.True(files.Length >= 11, $"{files.Length} language files");
        foreach (var f in files)
        {
            var values = System.Xml.Linq.XDocument.Load(f).Root!.Elements("data")
                .ToDictionary(d => (string)d.Attribute("name")!, d => (string?)d.Element("value") ?? "");
            var name = Path.GetFileName(f);
            Assert.NotEqual(values["Main.AlbumCarousel"], values["Main.Carousel"]);
            Assert.Equal(values["Main.Carousel"], values["Settings.Carousel"]);
            Assert.False(string.IsNullOrWhiteSpace(values["Main.Carousel"]), name);
            if (name != "Strings.resx")
                Assert.NotEqual("Classic", values["Main.Carousel"]);
        }
    }

    [Fact]
    public void ArtistsViewMenu_PicksALayout_TogglingOnlyWhenItDiffers()
    {
        var toggles = 0;
        var vm = new TopBarViewModel();
        vm.ShowArtistSort(Noop, "Name", "name", true, new RelayCommand(() => toggles++), isListView: false);

        vm.SetArtistViewCommand.Execute("grid");
        Assert.Equal(0, toggles);
        vm.SetArtistViewCommand.Execute("list");
        Assert.Equal(1, toggles);

        vm.IsArtistListView = true; // MainWindowViewModel mirrors the artists VM's ViewMode
        vm.SetArtistViewCommand.Execute("list");
        Assert.Equal(1, toggles);
        vm.SetArtistViewCommand.Execute("grid");
        Assert.Equal(2, toggles);
    }

    [AvaloniaFact]
    public void Shots_SaveOneHeaderPerPage()
    {
        var prefix = Environment.GetEnvironmentVariable("NOCTIS_TOPBAR_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(prefix)) return;
        var dir = Environment.GetEnvironmentVariable("NOCTIS_TOPBAR_SHOTS_DIR") ?? Path.Combine(FindRepoRoot(), "renders");
        Directory.CreateDirectory(dir);
        AccentTestHarness.WithAccent("#E74856", ThemeVariant.Dark, () =>
        {
            foreach (var (page, setup) in Pages)
            {
                var (window, _) = Mount(setup, page);
                try
                {
                    Pump(300);
                    var path = Path.Combine(dir, $"{prefix}-{page.ToLowerInvariant()}.png");
                    window.CaptureRenderedFrame()!.Save(path);
                    _o.WriteLine(path);
                }
                finally { window.Close(); }
            }
        });
    }

    /// <summary>NOCTIS_TEST_SKIA=1 + NOCTIS_VIEWMENU_SHOTS=&lt;dir&gt;: the View menu open on each kind of
    /// page (12-17), dark and light, saved as built-coverflow-menu-*.png.</summary>
    [AvaloniaFact]
    public void Shots_ViewMenu()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_VIEWMENU_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var cases = new (string Name, string Page, Action<TopBarViewModel> Extra)[]
        {
            ("albums-grid", "Albums", vm => vm.IsAlbumMasonry = true),
            ("albums-carousel", "Albums", vm => { vm.IsAlbumCarouselView = true; vm.AlbumCarouselStyle = "Vinyl"; }),
            ("coverflow", "CoverFlow", vm => { vm.CoverFlowSourceName = "UpNext"; vm.CoverFlowLayoutName = "Carousel"; }),
            ("artists", "Artists", _ => { }),
            ("songs", "Songs", vm => vm.ViewSection = "songs"),
        };
        foreach (var variant in new[] { ThemeVariant.Dark, ThemeVariant.Light })
            AccentTestHarness.WithAccent("#E74856", variant, () =>
            {
                foreach (var (name, page, extra) in cases)
                {
                    var (window, corner) = Mount(vm =>
                    {
                        Pages.Single(p => p.Page == page).Setup(vm);
                        // As the main window wires them (a Button bound to a null command is disabled).
                        vm.AlbumMasonryCommand = vm.AlbumWideSpacingCommand = vm.AlbumCarouselStyleCommand = Noop;
                        vm.SetCoverFlowSourceCommand = vm.SetCoverFlowLayoutCommand = Noop;
                        extra(vm);
                    }, page, width: 720, height: 520);
                    window.RequestedThemeVariant = variant;
                    if (Application.Current!.TryGetResource("AppMainBackground", variant, out var bg) && bg is IBrush brush)
                        window.Background = brush;
                    try
                    {
                        var (flyout, _) = OpenViewMenu(corner);
                        Pump(500);
                        var path = Path.Combine(dir, $"built-coverflow-menu-{name}-{variant.ToString().ToLowerInvariant()}.png");
                        window.CaptureRenderedFrame()!.Save(path);
                        _o.WriteLine(path);
                        flyout.Hide();
                    }
                    finally { window.Close(); }
                }
            });
    }

    /// <summary>
    /// Owner 12-17: the Songs layout (the View button and its Songs tile) showed a single note
    /// with a flag, the sidebar's Songs a double note with a beam. A page's own view now wears
    /// the very icon the sidebar draws for that page: the same PNG mask instance from the same
    /// converter, by the sidebar's own key (Home, Favorites and Playlists alike); a view with no
    /// sidebar mask (Albums grid) keeps its geometry.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("Songs", "songs")]
    [InlineData("Home", "home")]
    [InlineData("Favorites", "favorites")]
    [InlineData("Playlists", "playlists")]
    [InlineData("Folders", "folders")] // 12-18: it wore the generic View glyph
    public void PageView_WearsTheSidebarsOwnIcon_InTheButtonAndItsTile(string page, string section)
    {
        // The sidebar's key for the page, and the bitmap its rail draws for it (SidebarView: a
        // MaskIcon fed by IconKeyToGeometry where IconKeyConverter.IsBitmap says so).
        var sidebarKey = section == "favorites" ? "FavoritesIcon" : SidebarViewModel.PageIcon(section);
        Assert.Equal(sidebarKey, TopBarViewModel.SectionIconKey(section));
        Assert.True(Noctis.Converters.IconKeyToGeometryConverter.HasKey(sidebarKey));
        var sidebarMask = new Noctis.Converters.IconKeyToGeometryConverter()
            .Convert(sidebarKey, typeof(object), null, System.Globalization.CultureInfo.InvariantCulture);
        Assert.NotNull(sidebarMask);

        var (window, corner) = Mount(vm =>
        {
            Pages.Single(p => p.Page == page).Setup(vm);
            vm.ViewSection = section;
        });
        try
        {
            var button = corner.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ViewMenuButton");
            void AssertSidebarIcon(Control host)
            {
                var mask = host.GetVisualDescendants().OfType<Noctis.Controls.MaskIcon>().Single();
                Assert.True(mask.IsEffectivelyVisible);
                Assert.Same(sidebarMask, mask.Source);
                Assert.True(mask.Bounds.Width > 0 && mask.Bounds.Height > 0);
                Assert.DoesNotContain(host.GetVisualDescendants().OfType<PathIcon>(), p => p.IsEffectivelyVisible);
            }
            AssertSidebarIcon(button);

            var (flyout, card) = OpenViewMenu(corner);
            var tile = Tiles(card).Single(t => (string)t.CommandParameter! == "page");
            AssertSidebarIcon(tile);
            flyout.Hide();
        }
        finally { window.Close(); }

        // A view with no sidebar mask keeps its geometry.
        (window, corner) = Mount(Pages.Single(p => p.Page == "Albums").Setup);
        try
        {
            var button = corner.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ViewMenuButton");
            Assert.False(button.GetVisualDescendants().OfType<Noctis.Controls.MaskIcon>().Single().IsVisible);
            Assert.True(button.GetVisualDescendants().OfType<PathIcon>().Single().IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Owner 12-18: the Favorites heart was not dead centre in its round View button. The disc is
    /// 34 px and the page's PNG mask was drawn in a 17 px box: an odd box in an even disc cannot
    /// sit on whole pixels in its middle, so layout rounding put it half a pixel up and to the
    /// left (the owner's screenshot: the heart's ink box (-0.5,-0.5) px off the disc's middle).
    /// The heart's own ink is centred in the PNG (rows 5-42, columns 2-45 of 48). On device
    /// pixels at 100%, 125% and 150%: the box drawn is whole, and its middle is the disc's.
    /// With NOCTIS_TEST_SKIA=1 the drawn heart's pixels too.
    /// 12-18 later: the discs are 30 px and the mask box 14 (owner: "make the icons to the right
    /// smaller"), the same parity at every scaling. Home alone sits one device pixel higher
    /// (owner: "center/middle the home icon ... NEEDS TO BE PERFECT"): its ink box was dead
    /// centre already, but the house's weight lies 3.8 of the PNG's 48 rows under the box's
    /// middle, so it read as sitting low.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("Favorites", "favorites", 1.0)]
    [InlineData("Favorites", "favorites", 1.25)]
    [InlineData("Favorites", "favorites", 1.5)]
    [InlineData("Favorites", "favorites", 2.0)]
    [InlineData("Home", "home", 1.0)]
    [InlineData("Home", "home", 1.25)]
    [InlineData("Songs", "songs", 1.0)]
    [InlineData("Songs", "songs", 1.25)]
    [InlineData("Songs", "songs", 1.5)]
    [InlineData("Playlists", "playlists", 1.0)]
    [InlineData("Playlists", "playlists", 1.25)]
    [InlineData("Playlists", "playlists", 1.5)]
    [InlineData("Playlists", "playlists", 2.0)]
    public void ViewButton_PageIcon_SitsDeadCentreInTheDisc(string page, string section, double scale)
    {
        var (window, corner) = Mount(vm =>
        {
            Pages.Single(p => p.Page == page).Setup(vm);
            vm.ViewSection = section;
        }, scaling: scale);
        try
        {
            Assert.Equal(scale, window.RenderScaling);
            var button = corner.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ViewMenuButton");
            var mask = button.GetVisualDescendants().OfType<Noctis.Controls.MaskIcon>().Single();
            Assert.True(mask.IsEffectivelyVisible);

            // The disc, and the square MaskIcon.Render draws (centred, snapped to device pixels), in device pixels.
            var disc = new Rect(button.TranslatePoint(default, window)!.Value, button.Bounds.Size) * scale;
            var origin = mask.TranslatePoint(default, window)!.Value * scale;
            var side = Math.Min(mask.Bounds.Width, mask.Bounds.Height);
            var n = Math.Max(1, (int)Math.Round(side * scale));
            var x = Math.Round(origin.X + (mask.Bounds.Width - side) / 2 * scale);
            var y = Math.Round(origin.Y + (mask.Bounds.Height - side) / 2 * scale);
            var dx = x + n / 2.0 - disc.Center.X;
            var dy = y + n / 2.0 - disc.Center.Y;
            _o.WriteLine($"{page} at {scale:P0}: disc {disc}, icon {n} px at ({x},{y}), off ({dx:+0.##;-0.##;0},{dy:+0.##;-0.##;0}) px");
            Assert.Equal(30, button.Bounds.Width, 0.5);
            Assert.Equal(14, mask.Bounds.Width, 0.5);
            var lift = page == "Home" ? -1 : 0; // the house, one device pixel up
            // The two notes, one device pixel left (owner 12-18: "same thing with the songs icon";
            // their weight lies 2.7 of the PNG's 48 columns right of the box's middle).
            var shift = page == "Songs" ? -1 : 0;
            Assert.True(Math.Abs(dx - shift) < 0.01 && Math.Abs(dy - lift) < 0.01,
                $"{page} at {scale:P0}: the {n} px icon's middle is ({dx:+0.##;-0.##},{dy:+0.##;-0.##}) px off the {disc.Width:0.#} px disc's");

            if (HeadlessTestApp.RealRendering && Math.Abs(scale - 1) < 1e-9 && window.CaptureRenderedFrame() is { } frame)
            {
                var (px, py) = RoundGlyphCentring1212Tests.ContentOffset(frame, button.TranslatePoint(default, window)!.Value, button.Bounds.Size, inset: 6);
                _o.WriteLine($"   drawn ink off ({px:+0.##;-0.##;0},{py:+0.##;-0.##;0}) px");
                // 12-18: the Playlists picture too (its PNG's ink sat one source pixel of 48 low, half a
                // pixel in the disc; the PNG is re-centred).
                if (page is "Favorites" or "Playlists")
                    Assert.True(Math.Abs(px) <= 0.01 && Math.Abs(py) <= 0.01, $"drawn {page} icon off the middle by ({px},{py}) px");
            }
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// 12-18: the plain icons in the round corner buttons (Filter, Sort, View Options, Folder, and the
    /// View button's geometry: Grid, Cover Flow) sat in a 15 px box in the 34 px disc. An odd box in an
    /// even disc lands on half a device pixel, and layout rounding put it half a pixel off the middle;
    /// inside the icon, rounding put a glyph narrower than tall (Sort) up to half a pixel left.
    /// On device pixels at 100%, 125%, 150% and 200%: every icon's box has the disc's middle. With
    /// NOCTIS_TEST_SKIA=1 the drawn pixels too (the ink's box, as RoundGlyphCentring1212Tests).
    /// </summary>
    [AvaloniaTheory]
    [InlineData("Songs", 1.0)]
    [InlineData("Songs", 1.25)]
    [InlineData("Songs", 1.5)]
    [InlineData("Songs", 2.0)]
    [InlineData("Albums", 1.0)]
    [InlineData("Albums", 1.25)]
    [InlineData("Albums", 1.5)]
    [InlineData("Albums", 2.0)]
    [InlineData("Folders", 1.0)]
    [InlineData("Folders", 1.25)]
    [InlineData("Folders", 1.5)]
    [InlineData("Folders", 2.0)]
    [InlineData("CoverFlow", 1.0)]
    [InlineData("CoverFlow", 1.25)]
    [InlineData("CoverFlow", 1.5)]
    [InlineData("CoverFlow", 2.0)]
    [InlineData("Artists", 1.0)]
    [InlineData("Artists", 1.25)]
    [InlineData("Genres", 1.5)]
    [InlineData("Playlists", 1.0)]
    [InlineData("Playlists", 1.25)]
    public void CornerButtons_PlainIcons_SitDeadCentreInTheDisc(string page, double scale)
    {
        var (window, corner) = Mount(Pages.Single(p => p.Page == page).Setup, scaling: scale);
        try
        {
            Assert.Equal(scale, window.RenderScaling);
            var frame = HeadlessTestApp.RealRendering ? window.CaptureRenderedFrame() : null;
            var buttons = VisibleButtons(corner).Where(b => b.Classes.Contains("corner-icon")).ToList();
            var checkedIcons = 0;
            foreach (var button in buttons)
            {
                var icon = button.GetVisualDescendants().OfType<PathIcon>().SingleOrDefault(i => i.IsEffectivelyVisible);
                if (icon == null) continue; // the View button's PNG mask: ViewButton_PageIcon_SitsDeadCentreInTheDisc
                checkedIcons++;
                var name = Kind(button);
                var disc = new Rect(button.TranslatePoint(default, window)!.Value, button.Bounds.Size) * scale;
                // The layout box (TranslatePoint would take in the icon's own render scale).
                var box = new Rect(icon.GetVisualParent()!.TranslatePoint(icon.Bounds.Position, window)!.Value, icon.Bounds.Size) * scale;
                var dx = box.Center.X - disc.Center.X;
                var dy = box.Center.Y - disc.Center.Y;
                var line = $"{page} {name} at {scale:P0}: disc {disc.Width:0.##} px, icon {box.Width:0.##} px, box off ({dx:+0.##;-0.##;0},{dy:+0.##;-0.##;0}) px";
                double px = 0, py = 0;
                if (frame != null)
                {
                    (px, py) = RoundGlyphCentring1212Tests.ContentOffset(frame, disc.TopLeft, disc.Size, inset: 6 * scale);
                    line += $", drawn ink off ({px:+0.##;-0.##;0},{py:+0.##;-0.##;0}) px";
                }
                _o.WriteLine(line);
                // Drawn at 12.6 px in the 30 px disc (12-18 later; 14 in 34 before): the glyph fills the
                // icon's Width, times its render scale.
                Assert.Equal(12.6, icon.Width * icon.RenderTransform!.Value.M11, 2);
                Assert.Equal(12.6, icon.Height * icon.RenderTransform!.Value.M22, 2);
                Assert.True(Math.Abs(dx) < 0.01 && Math.Abs(dy) < 0.01, line);
                Assert.True(Math.Abs(px) < 0.01 && Math.Abs(py) < 0.01, line);
            }
            Assert.True(checkedIcons > 0, $"{page}: no plain corner icon");
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Owner 12-18 (Songs): "decide if we should leave or move the songs and hours count ... like
    /// inside of an option on the top right" and "buttons on the top right ... cleaner, less and
    /// more organized". The count and View Options are the Songs view's own section of the View
    /// menu: the view's name with the count beside it, then a View Options row that closes the
    /// menu and runs the dialog's command.
    /// </summary>
    [AvaloniaFact]
    public void SongsViewMenu_HoldsTheCountAndViewOptions()
    {
        var opened = 0;
        var (window, corner) = Mount(vm =>
        {
            vm.ViewSection = "songs";
            vm.ShowPageActions(Noop, Noop, false, true, "Date Added", Noop, Noop, Noop, new RelayCommand(() => opened++));
            vm.ShowSongsFilters("4,333 songs \u00B7 263 hours", "All", Noop);
        });
        try
        {
            var (flyout, card) = OpenViewMenu(corner);
            var section = card.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "SongsViewSection");
            Assert.True(section.IsEffectivelyVisible);
            var heads = section.GetVisualDescendants().OfType<TextBlock>().Where(t => t.Classes.Contains("view-menu-head")).ToList();
            var top = (TopBarViewModel)corner.DataContext!;
            Assert.False(string.IsNullOrEmpty(top.ViewLabel));
            Assert.Contains(heads, t => t.Text == top.ViewLabel && t.Name != "SongsSummaryLine");
            var count = heads.Single(t => t.Name == "SongsSummaryLine");
            Assert.Equal("4,333 songs \u00B7 263 hours", count.Text);
            Assert.True(count.IsEffectivelyVisible && count.Bounds.Width > 0);

            var row = section.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "SongsViewOptionsRow");
            Assert.Equal(Noctis.Localization.Loc.T("SongsViewOptions.ViewOptions"), Name(row));
            // A click: the Click handlers run (the menu closes), then the button's command.
            row.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            row.Command!.Execute(row.CommandParameter);
            Pump(400);
            Assert.Equal(1, opened);
            Assert.False(flyout.IsOpen);

            // No other page's menu has the section.
            top.HideSongsFilters();
            Pump(50);
            Assert.False(top.ShowSongsOptions);
        }
        finally { window.Close(); }
    }

    /// <summary>With Cover Flow switched off (Built-in Features) the Songs page still has its View
    /// button: View Options live in its menu.</summary>
    [AvaloniaFact]
    public void SongsViewButton_Stays_WithoutCoverFlow()
    {
        var (window, corner) = Mount(vm =>
        {
            vm.HideViewModeToggle();
            vm.ShowPageActions(Noop, Noop, false, true, "Date Added", Noop, Noop, Noop, Noop);
            vm.ShowSongsFilters("67 songs", "All", Noop);
        });
        try
        {
            var vm = (TopBarViewModel)corner.DataContext!;
            Assert.True(vm.HasViewMenu);
            Assert.True(vm.ShowSongsOptions);
            Assert.Equal("SongsIcon", vm.ViewIconKey);
            Assert.Equal(new[] { "page" }, vm.ViewTiles.Select(t => t.Key));
            var button = corner.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ViewMenuButton");
            Assert.True(button.IsEffectivelyVisible);
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Owner 12-18: "organize the filters with the lines as well" (the Songs Sort menu was one run
    /// of sixteen fields). Four groups divided by lines: names, what the file is, how it was
    /// played, dates; then the direction, then the way back. The View Options dialog lists the
    /// fields in the same order.
    /// </summary>
    [AvaloniaFact]
    public void SongsSortMenu_IsGroupedByLines()
    {
        var (window, corner) = Mount(vm =>
        {
            Pages.Single(p => p.Page == "Songs").Setup(vm);
            vm.ShowStarRatings = true;
        });
        try
        {
            var sort = ButtonWith(corner, "SortIcon");
            var menu = Assert.IsType<MenuFlyout>(sort.Flyout);
            var groups = new List<List<string>> { new() };
            foreach (var item in menu.Items)
            {
                if (item is Separator) { groups.Add(new()); continue; }
                if (item is MenuItem { CommandParameter: string key }) groups[^1].Add(key);
            }
            Assert.Equal(new[]
            {
                "Title,Artist,Album,Album Artist,Genre",
                "Time,Year,Bpm,Bitrate,SampleRate,ReplayGain,Format",
                "Plays,IsFavorite,Rating",
                "Date Added,Date Modified",
                "Ascending,Descending",
                "Reset",
            }, groups.Select(g => string.Join(",", g)));

            // The dialog's "Sort by" list, the same order.
            var (songsVm, settings) = SongsViewOptionsDialogTests.Shell();
            using var options = new SongsViewOptionsViewModel(songsVm, settings);
            Assert.Equal(groups.Take(4).SelectMany(g => g), options.SortOptions.Select(o => o.Key));
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Owner 12-18 (Artists, Genres, Folders, Playlists): the sort menus organised with lines like
    /// the Songs one. What a thing is called, then what it counts (albums before songs, as the
    /// list's columns and the tiles show them), then when it changed; then the direction.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("Artists", "name,genre|albums,songs,time,plays|Ascending,Descending")]
    [InlineData("Genres", "name|albums,songs,time|Ascending,Descending")]
    [InlineData("Playlists", "default|name,tracks|created,modified")]
    [InlineData("Folders", "default|modified-newest,modified-oldest")]
    public void SortMenus_AreGroupedByLines(string page, string expected)
    {
        var (window, corner) = Mount(Pages.Single(p => p.Page == page).Setup);
        try
        {
            var menu = Assert.IsType<MenuFlyout>(ButtonWith(corner, "SortIcon").Flyout);
            var groups = new List<List<string>> { new() };
            foreach (var item in menu.Items)
            {
                if (item is Separator) { groups.Add(new()); continue; }
                if (item is MenuItem { CommandParameter: string key }) groups[^1].Add(key);
            }
            Assert.Equal(expected, string.Join("|", groups.Select(g => string.Join(",", g))));
        }
        finally { window.Close(); }
    }

    /// <summary>
    /// Owner 12-18: "making sure the icons are the right icons and in sync, high quality and
    /// unique". The List tile (Artists, Genres) wears a drawing of the Grid's family, three rows of
    /// a cover and its line, and no two tiles of a View row share a drawing.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("Artists")]
    [InlineData("Genres")]
    public void ListTile_WearsItsOwnDrawing_OfTheGridsFamily(string page)
    {
        var (window, corner) = Mount(Pages.Single(p => p.Page == page).Setup);
        try
        {
            var (flyout, card) = OpenViewMenu(corner);
            var tiles = Tiles(card);
            var glyphs = tiles.Select(t => t.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.TemplatedControl>()
                .Single(c => c.Classes.Contains("view-glyph"))).ToList();
            Assert.All(glyphs, g => Assert.True(g.IsEffectivelyVisible));
            Assert.All(tiles, t => Assert.DoesNotContain(t.GetVisualDescendants().OfType<PathIcon>(), i => i.IsEffectivelyVisible));
            Assert.True(Application.Current!.TryGetResource("GridViewGlyph", null, out var grid));
            Assert.True(Application.Current!.TryGetResource("ListViewGlyph", null, out var list));
            Assert.Same(grid, glyphs[0].Template);
            Assert.Same(list, glyphs[1].Template);
            Assert.Equal(new Size(28, 28), glyphs[1].Bounds.Size);
            Assert.Equal(6, glyphs[1].GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Rectangle>().Count());
            Assert.Equal(glyphs.Count, glyphs.Select(g => g.Template).Distinct().Count());
            flyout.Hide();
        }
        finally { window.Close(); }
    }

    /// <summary>12-18: the Artists and Genres sort icon takes the accent for Name Z to A too (it
    /// only looked at the field, so a reversed list sat under a grey icon; the Songs page counts
    /// a reversed default, GitHub #156).</summary>
    [Fact]
    public void ArtistAndGenreSortIcon_CountsAReversedDefault()
    {
        var vm = new TopBarViewModel();
        Assert.False(vm.IsArtistSortActive);
        Assert.False(vm.IsGenreSortActive);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        vm.ArtistSortAscending = false;
        vm.GenreSortAscending = false;
        Assert.True(vm.IsArtistSortActive);
        Assert.True(vm.IsGenreSortActive);
        Assert.Contains(nameof(TopBarViewModel.IsArtistSortActive), raised);
        Assert.Contains(nameof(TopBarViewModel.IsGenreSortActive), raised);
        vm.ArtistSortAscending = true;
        vm.GenreSortAscending = true;
        Assert.False(vm.IsArtistSortActive);
        vm.ArtistSortMode = "plays";
        Assert.True(vm.IsArtistSortActive);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? AppContext.BaseDirectory;
    }
}
