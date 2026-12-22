using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17 (design A), in the real shell (MainWindowViewModel + its TopBar): the one View
/// button's tiles on each page, a tile switching the view at once, leaving Cover Flow landing on
/// the page's last view, Cover Flow's title naming what it shows, the Show choice remembered,
/// and the Album Carousel built-in feature hiding its tile.
/// </summary>
public class ViewMenuShell1217Tests
{
    private static string[] Tiles(MainWindowViewModel vm) => vm.TopBar.ViewTiles.Select(t => t.Key).ToArray();
    private static string Selected(MainWindowViewModel vm) => vm.TopBar.ViewTiles.Single(t => t.IsSelected).Key;

    private static void Go(MainWindowViewModel vm, string key)
    {
        vm.NavigateCommand.Execute(key);
        ArtistAboutSheetTests.PumpFor(150);
    }

    private static void Pick(MainWindowViewModel vm, string tile)
    {
        vm.TopBar.SelectViewCommand.Execute(tile);
        ArtistAboutSheetTests.PumpFor(150);
    }

    [AvaloniaFact]
    public void Albums_TilesSwitchAtOnce_LeavingCoverFlowLandsOnTheLastView()
    {
        using var s = SidebarAutoHideTests.Start(() => new AppSettings());
        var vm = s.Vm;
        Go(vm, "albums");
        Assert.Equal(new[] { "grid", "carousel", "coverflow" }, Tiles(vm));
        Assert.Equal("grid", Selected(vm));
        Assert.True(vm.TopBar.HasViewMenu);

        Pick(vm, "carousel");
        Assert.IsType<LibraryAlbumsViewModel>(vm.CurrentView);
        Assert.True(vm.TopBar.IsAlbumCarouselView);
        Assert.Equal("carousel", Selected(vm));
        Assert.True(vm.TopBar.ShowCarouselOptions);

        Pick(vm, "coverflow");
        Assert.IsType<CoverFlowViewModel>(vm.CurrentView);
        Assert.Equal(new[] { "grid", "carousel", "coverflow" }, Tiles(vm)); // the same menu inside
        Assert.Equal("coverflow", Selected(vm));
        Assert.True(vm.TopBar.ShowCoverFlowOptions);
        // The title says what it shows (the queue by default).
        Assert.True(vm.TopBar.IsBackContextTitleVisible);
        Assert.Equal(Loc.T("Queue.UpNext"), vm.TopBar.BackContextTitle);

        // Leaving Cover Flow (Back) returns to the page's last view: the carousel.
        vm.TopBar.BackCommand!.Execute(null);
        ArtistAboutSheetTests.PumpFor(150);
        Assert.IsType<LibraryAlbumsViewModel>(vm.CurrentView);
        Assert.True(vm.TopBar.IsAlbumCarouselView);
        Assert.Equal("carousel", Selected(vm));

        // From Cover Flow, a page view tile leaves it and applies.
        Pick(vm, "coverflow");
        Pick(vm, "grid");
        Assert.IsType<LibraryAlbumsViewModel>(vm.CurrentView);
        Assert.False(vm.TopBar.IsAlbumCarouselView);
        Assert.Equal("grid", Selected(vm));
        Assert.True(vm.TopBar.ShowGridOptions);
    }

    [AvaloniaFact]
    public void Artists_Genres_Songs_OfferTheirOwnViews_CoverFlowWhereItWasOffered()
    {
        using var s = SidebarAutoHideTests.Start(() => new AppSettings());
        var vm = s.Vm;

        Go(vm, "artists");
        Assert.Equal(new[] { "grid", "list", "coverflow" }, Tiles(vm));
        Pick(vm, "list");
        Assert.Equal("list", Selected(vm));
        Pick(vm, "coverflow");
        Assert.IsType<CoverFlowViewModel>(vm.CurrentView);
        Assert.Equal(new[] { "grid", "list", "coverflow" }, Tiles(vm));
        Pick(vm, "grid");
        Assert.IsType<LibraryArtistsViewModel>(vm.CurrentView);
        Assert.Equal("grid", Selected(vm));

        // Genres never offered Cover Flow: its wall and list only.
        Go(vm, "genres");
        Assert.Equal(new[] { "grid", "list" }, Tiles(vm));

        // A page with one view of its own: that view, named after the page, and Cover Flow.
        Go(vm, "songs");
        Assert.Equal(new[] { "page", "coverflow" }, Tiles(vm));
        Assert.Equal(Loc.T("Nav.Songs"), vm.TopBar.ViewTiles[0].Label);
        Pick(vm, "coverflow");
        Assert.Equal(new[] { "page", "coverflow" }, Tiles(vm));
        Pick(vm, "page");
        Assert.IsType<LibrarySongsViewModel>(vm.CurrentView);
    }

    [AvaloniaFact]
    public void TheShowChoice_IsRemembered_AndNamesThePage()
    {
        using var s = SidebarAutoHideTests.Start(() => new AppSettings { CoverFlowSource = "Albums" });
        var vm = s.Vm;
        Go(vm, "albums");
        Pick(vm, "coverflow");
        var flow = Assert.IsType<CoverFlowViewModel>(vm.CurrentView);
        Assert.Equal(CoverFlowSource.Albums, flow.Source);   // read from the settings
        Assert.True(vm.TopBar.IsCoverFlowAlbums);
        Assert.Equal(Loc.T("Nav.Albums"), vm.TopBar.BackContextTitle);

        vm.TopBar.SetCoverFlowSourceCommand!.Execute("UpNext");
        ArtistAboutSheetTests.PumpFor(100);
        Assert.Equal(CoverFlowSource.UpNext, flow.Source);
        Assert.Equal("UpNext", vm.Settings.CoverFlowSource);   // written back (saved with the settings)
        Assert.Equal(Loc.T("Queue.UpNext"), vm.TopBar.BackContextTitle);
    }

    [AvaloniaFact]
    public void AlbumCarouselSwitchedOff_ItsTileGoes()
    {
        using var s = SidebarAutoHideTests.Start(() => new AppSettings());
        var vm = s.Vm;
        Go(vm, "albums");
        vm.Settings.AlbumCarouselEnabled = false;
        ArtistAboutSheetTests.PumpFor(100);
        Assert.Equal(new[] { "grid", "coverflow" }, Tiles(vm));
        vm.Settings.AlbumCarouselEnabled = true;
        ArtistAboutSheetTests.PumpFor(100);
        Assert.Equal(new[] { "grid", "carousel", "coverflow" }, Tiles(vm));
    }

    /// <summary>Space is play / pause everywhere, but on Cover Flow (focused) it plays the
    /// middle cover, as a click on it does.</summary>
    [AvaloniaFact]
    public void SpaceOnCoverFlow_PlaysTheMiddleCover()
    {
        using var s = SidebarAutoHideTests.Start(() => new AppSettings(),
            w => w.DataTemplates.Insert(0, new Noctis.Controls.CachedViewLocator(new Dictionary<Type, Func<Avalonia.Controls.Control>>
            {
                [typeof(CoverFlowViewModel)] = () => new Noctis.Views.CoverFlowView(),
            })));
        var vm = s.Vm;
        var t = Enumerable.Range(0, 4).Select(i => new Track { Title = $"t{i}", FilePath = $"t{i}.mp3" }).ToArray();
        vm.Player.ReplaceQueueAndPlay(t, 0);
        Go(vm, "albums");
        Pick(vm, "coverflow");
        var flow = Assert.IsType<CoverFlowViewModel>(vm.CurrentView);
        var view = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(s.Window).OfType<Noctis.Views.CoverFlowView>().Single();
        view.Focus();
        flow.BrowseBy(2);
        s.Window.KeyPress(Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Space, null);
        ArtistAboutSheetTests.PumpFor(100);
        Assert.Same(t[2], vm.Player.CurrentTrack);
        Assert.True(vm.Player.IsPlaying);
        s.Window.KeyPress(Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Space, null);
        ArtistAboutSheetTests.PumpFor(100);
        Assert.Same(t[2], vm.Player.CurrentTrack);
        Assert.False(vm.Player.IsPlaying);
    }
}
