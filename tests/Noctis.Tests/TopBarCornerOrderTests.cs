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
        "FilterIcon", "SortIcon", "ViewIcon", "ShuffleIcon", "FolderIcon", "CoverFlowIcon",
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
        ("Folders", vm => vm.ShowFoldersActions(Noop, Noop, Noop, Noop)),
        ("Favorites", vm => vm.ShowFavoritesActions(Noop, Noop)),
        ("Playlists", vm => vm.ShowPlaylistActions(Noop, Noop, Noop, Noop, "Default")),
        // Inside Cover Flow (any section): the layout menu and the way back to the library.
        ("CoverFlow", vm =>
        {
            vm.ShowViewModeToggle(Noop, Noop, true, setLayoutCommand: Noop,
                layoutLabel: Noctis.Localization.Loc.T("Main.Carousel"));
            vm.CoverFlowLayoutName = "Carousel";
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
    private static (Window Window, StackPanel Corner) Mount(Action<TopBarViewModel> setup, string? label = null)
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

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Height = 56 };
        if (label != null)
            grid.Children.Add(new TextBlock
            {
                Text = label, FontSize = 20, FontWeight = FontWeight.Bold, Margin = new Thickness(20, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        grid.Children.Add(corner);
        var window = new Window
        {
            Width = 560, Height = 56, Content = grid,
            Background = Application.Current!.TryGetResource("AppMainBackground", Application.Current.ActualThemeVariant, out var bg)
                ? bg as IBrush : null,
        };
        window.Styles.AddRange(styles);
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

    [AvaloniaTheory]
    [InlineData("Home", "CoverFlow")]
    // Discord 12-01 (Halil): View Options wears its own glyph, not the View glyph of the
    // menus that switch a layout.
    [InlineData("Songs", "Filter|Sort|ViewOptions|Pill:Shuffle|CoverFlow")]
    // GitHub #164: Albums wears the grid / album carousel toggle in the Cover Flow icon's place.
    [InlineData("Albums", "Filter|Sort|View|AlbumCarousel")]
    [InlineData("Artists", "Filter|Sort|View|CoverFlow")]
    // 11-23 feedback: Shuffle is the Songs page's accent pill on every page, not a grey icon.
    [InlineData("Folders", "Folder|Sort|Pill:Shuffle|Pill:Play|CoverFlow")]
    [InlineData("Favorites", "Pill:Shuffle|Pill:Play|CoverFlow")]
    [InlineData("Playlists", "Sort|Pill:New|CoverFlow")]
    [InlineData("CoverFlow", "View|GridView")]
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
            Assert.All(buttons.Where(b => b.Classes.Contains("corner-icon")), b => Assert.Equal(34, b.Bounds.Width));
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
    [InlineData("Songs", "ViewOptionsIcon", "Main.ShowViewOptions", null)]
    [InlineData("Albums", "ViewIcon", "Main.Layout", "Main.AlbumGrid")]
    [InlineData("Artists", "ViewIcon", "Main.Layout", "Main.AlbumGrid")]
    [InlineData("CoverFlow", "ViewIcon", "Main.Layout", "Main.Carousel")]
    [InlineData("Artists", "CoverFlowIcon", "Main.SwitchToCoverFlow", null)]
    [InlineData("Albums", "AlbumCarouselIcon", "ArtistDetail.ShowCarousel", null)]
    [InlineData("CoverFlow", "GridViewIcon", "Main.SwitchToLibrary", null)]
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
    public void LayoutTooltips_FollowTheLayoutOn()
    {
        var vm = new TopBarViewModel();
        Assert.Equal(Noctis.Localization.Loc.T("Main.AlbumGrid"), vm.AlbumLayoutLabel);
        vm.IsAlbumCarouselView = true;
        Assert.Equal(Noctis.Localization.Loc.T("Main.AlbumCarousel"), vm.AlbumLayoutLabel);
        Assert.Equal(Noctis.Localization.Loc.T("Main.AlbumGrid"), vm.ArtistLayoutLabel);
        vm.IsArtistListView = true;
        Assert.Equal(Noctis.Localization.Loc.T("Main.ViewList"), vm.ArtistLayoutLabel);
    }

    /// <summary>
    /// Discord 12-01 (Halil): Cover Flow's Carousel / Cascade / Collage menu had no check on the
    /// layout that is on, while the Albums and Artists View menus have one. Same check glyph and
    /// classes (so the same place in the row) as theirs.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("Carousel")]
    [InlineData("Cascade")]
    [InlineData("Collage")]
    public void CoverFlowLayoutMenu_ChecksTheLayoutOn_LikeTheOtherViewMenus(string layout)
    {
        var (window, corner) = Mount(vm =>
        {
            Pages.Single(p => p.Page == "CoverFlow").Setup(vm);
            vm.CoverFlowLayoutName = layout;
        });
        try
        {
            var button = ButtonWith(corner, "ViewIcon");
            var flyout = Assert.IsType<MenuFlyout>(button.Flyout);
            flyout.ShowAt(button);
            Pump();
            var items = flyout.Items.OfType<MenuItem>().ToList();
            Assert.Equal(new[] { "Carousel", "Cascade", "Collage" }, items.Select(i => i.CommandParameter as string));
            Application.Current!.TryGetResource("MenuLineCheck", null, out var check);
            foreach (var item in items)
            {
                var icon = Assert.IsType<Noctis.Controls.LineIcon>(item.Icon);
                Assert.Contains("mv2-icon", icon.Classes);
                Assert.Contains("mv2-check", icon.Classes);
                Assert.Same(check, icon.Data);
                Assert.Equal((string)item.CommandParameter! == layout, icon.IsVisible);
            }
            flyout.Hide();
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

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? AppContext.BaseDirectory;
    }
}
