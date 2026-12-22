using System.Linq;
using CommunityToolkit.Mvvm.Input;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Cover Flow is an overlay on the current section, so the section's own action buttons
/// must not show through it. Songs was already gated; Folders / Playlists / Favorites
/// leaked (the "folder options still show in cover flow" report).
/// </summary>
public class TopBarCoverFlowGatingTests
{
    private static readonly RelayCommand Noop = new(() => { });

    [Fact]
    public void Folders_playlists_favorites_actions_hide_in_cover_flow_and_return_after()
    {
        var bar = new TopBarViewModel();
        bar.ShowFoldersActions(Noop, Noop, Noop);
        bar.ShowPlaylistActions(Noop, Noop, Noop, Noop, "Default");
        bar.ShowFavoritesActions(Noop, Noop);

        Assert.True(bar.FoldersActionsVisible);
        Assert.True(bar.PlaylistActionsVisible);
        Assert.True(bar.FavoritesActionsVisible);

        bar.ShowViewModeToggle(Noop, Noop, isCoverFlowMode: true);

        Assert.False(bar.FoldersActionsVisible);
        Assert.False(bar.PlaylistActionsVisible);
        Assert.False(bar.FavoritesActionsVisible);
        // The flags themselves stay set, so leaving Cover Flow brings the buttons back.
        Assert.True(bar.HasFoldersActions);

        bar.ShowViewModeToggle(Noop, Noop, isCoverFlowMode: false);

        Assert.True(bar.FoldersActionsVisible);
        Assert.True(bar.PlaylistActionsVisible);
        Assert.True(bar.FavoritesActionsVisible);
    }

    private static string[] Tiles(TopBarViewModel bar) => bar.ViewTiles.Select(t => t.Key).ToArray();

    /// <summary>Owner 12-17 (design A): one View button on every page. Its tiles are the views
    /// the page really has plus Cover Flow where it is offered; Albums: Grid, Carousel, Cover
    /// Flow; a page with one view of its own: that view and Cover Flow.</summary>
    [Fact]
    public void One_view_menu_lists_the_page_views_and_cover_flow()
    {
        var bar = new TopBarViewModel { ViewSection = "songs" };
        bar.ShowViewModeToggle(Noop, Noop, isCoverFlowMode: false);
        Assert.Equal(new[] { "page", "coverflow" }, Tiles(bar));
        Assert.True(bar.HasViewMenu);
        Assert.Equal("page", bar.ViewTiles.Single(t => t.IsSelected).Key);

        bar.ShowReleaseTypeChips(new(), Noop);
        Assert.Equal(new[] { "grid", "carousel", "coverflow" }, Tiles(bar));
        Assert.Equal("GridViewIcon", bar.ViewIconKey);
        Assert.True(bar.ShowGridOptions);
        Assert.False(bar.ShowCarouselOptions);
        bar.IsAlbumCarouselView = true;
        Assert.Equal("AlbumCarouselIcon", bar.ViewIconKey);
        Assert.True(bar.ShowCarouselOptions);
        Assert.False(bar.ShowGridOptions);

        // In Cover Flow (entered from Albums) the same tiles, Cover Flow ticked, its options.
        bar.ViewSection = "albums";
        bar.ShowViewModeToggle(Noop, Noop, isCoverFlowMode: true);
        bar.HideReleaseTypeChips();
        Assert.Equal(new[] { "grid", "carousel", "coverflow" }, Tiles(bar));
        Assert.Equal("coverflow", bar.ViewTiles.Single(t => t.IsSelected).Key);
        Assert.Equal("CoverFlowIcon", bar.ViewIconKey);
        Assert.True(bar.ShowCoverFlowOptions);
        Assert.False(bar.ShowCarouselOptions);
        Assert.False(bar.ShowGridOptions);
    }

    /// <summary>Album Carousel built-in feature off: its tile goes, the grid and Cover Flow stay.
    /// A page left with one view has no button at all.</summary>
    [Fact]
    public void Album_carousel_off_drops_its_tile_and_a_single_view_hides_the_button()
    {
        var bar = new TopBarViewModel();
        bar.ShowViewModeToggle(Noop, Noop, isCoverFlowMode: false);
        bar.ShowReleaseTypeChips(new(), Noop);
        bar.AlbumCarouselAvailable = false;
        Assert.Equal(new[] { "grid", "coverflow" }, Tiles(bar));

        bar.AlbumCarouselAvailable = true;
        Assert.Equal(new[] { "grid", "carousel", "coverflow" }, Tiles(bar));

        // Artist discography / a page without the Cover Flow toggle: only the grid.
        bar.HideViewModeToggle();
        bar.AlbumCarouselAvailable = false;
        Assert.Equal(new[] { "grid" }, Tiles(bar));
        Assert.False(bar.HasViewMenu);
    }

    /// <summary>Every page tile wears a glyph that exists (an unknown key draws nothing).</summary>
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public void Page_tile_icons_exist()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        foreach (var section in new[] { "home", "songs", "albums", "artists", "folders", "playlists", "favorites", "" })
        {
            var key = TopBarViewModel.SectionIconKey(section);
            // A geometry in Icons.axaml, or one of the sidebar's PNG masks (Folders, 12-18: the tile
            // draws the mask where there is one).
            Assert.True(Noctis.Converters.IconKeyToGeometryConverter.HasKey(key)
                        || (Avalonia.Application.Current!.TryGetResource(key, null, out var g) && g is Avalonia.Media.Geometry), $"{section}: {key}");
        }
    }

    [Fact]
    public void Album_quality_pill_segments_follow_the_label()
    {
        var bar = new TopBarViewModel();
        Assert.True(bar.AlbumQualityAll);

        bar.QualityFilterLabel = "Lossless";
        Assert.False(bar.AlbumQualityAll);
        Assert.True(bar.AlbumQualityLossless);
        Assert.False(bar.AlbumQualityHiRes);

        bar.QualityFilterLabel = "Hi-Res";
        Assert.True(bar.AlbumQualityHiRes);
    }

    [Fact]
    public void Artist_sort_chip_shows_and_hides()
    {
        var bar = new TopBarViewModel();
        bar.ShowArtistSort(Noop, "Song count", "songs", ascending: false);

        Assert.True(bar.HasArtistSort);
        Assert.Equal("Song count", bar.ArtistSortLabel);
        Assert.Equal("songs", bar.ArtistSortMode);
        Assert.True(bar.ArtistSortDescending);

        bar.HideArtistSort();
        Assert.False(bar.HasArtistSort);
    }
}
