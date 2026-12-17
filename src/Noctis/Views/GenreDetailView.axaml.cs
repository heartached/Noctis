using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// A genre's page (owner's design C, 12-16). Wiring only: the header's fades follow the page
/// colour as the artist page's do (the same brushes, <see cref="ArtistDetailView.HeroFadeBrush"/>
/// and its neighbours), the tiles a line follow the width, Back returns to the scroll position
/// and tab, and the album and song menus are the app's shared v2 menus.
/// </summary>
public partial class GenreDetailView : UserControl
{
    private GenreDetailViewModel? _trackedVm;
    private IBrush? _page;
    private readonly ArtistDetailView.PageColourBrushCache _fade = new(ArtistDetailView.HeroFadeBrush);
    private readonly ArtistDetailView.PageColourBrushCache _afterFade = new(ArtistDetailView.HeroAfterFadeBrush);
    private readonly ArtistDetailView.PageColourBrushCache _nameScrim = new(ArtistDetailView.HeroNameScrimBrush);
    private readonly ArtistDetailView.PageColourBrushCache _wallShade = new(WallShadeBrush);
    private EventHandler? _pendingScrollRestore;
    private AlbumContextMenuBuilder? _albumMenuBuilder;
    private TrackContextMenuBuilder? _trackMenuBuilder;
    private string? _albumMenuCulture, _trackMenuCulture;
    private Control? _menuOwner;

    /// <summary>A header cover and its margin (GenreDetailView.axaml: 200 + 2 × 5).</summary>
    internal const double WallTile = 210;

    public GenreDetailView()
    {
        InitializeComponent();
        this.GetResourceObservable("AppMainBackground").Subscribe(new Avalonia.Reactive.AnonymousObserver<object?>(o =>
        {
            _page = o as IBrush;
            ApplyPageColour();
        }));
    }

    private void ApplyPageColour()
    {
        HeroPageFade.Background = _fade.For(_page);
        HeroAfterFade.Background = _afterFade.For(_page);
        HeroNameScrim.Fill = _nameScrim.For(_page);
        HeroWallShade.Fill = _wallShade.For(_page);
    }

    /// <summary>The covers darkened as the mockup has them (a black veil, 28 % at the top to 55 %
    /// by the middle) on a dark page; nothing on a light page, where the name's scrim in the page
    /// colour keeps the dark text readable.</summary>
    internal static IBrush? WallShadeBrush(IBrush? page)
    {
        if (page is ISolidColorBrush solid && !Noctis.Services.ThemeDerivation.IsDarkSurface(solid.Color)) return null;
        return new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0x47, 0, 0, 0), 0),
                new GradientStop(Color.FromArgb(0x8C, 0, 0, 0), 0.45),
                new GradientStop(Color.FromArgb(0x8C, 0, 0, 0), 1),
            },
        };
    }

    // ── Width: tiles a line, columns of Top Songs, the header's height and its wall ──

    private void OnPageScrollViewerSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        // The artist page's header height (owner 12-17, design A); the wall fills it.
        var height = ArtistDetailView.HeroHeightFor(e.NewSize.Height, e.NewSize.Width);
        if (Hero.Height != height)
        {
            Hero.Height = height;
            LayoutWall(e.NewSize.Width);
        }
        if (e.WidthChanged) UpdateWidthLayout(e.NewSize.Width);
    }

    private void UpdateWidthLayout(double viewerWidth)
    {
        if (viewerWidth <= 0 || DataContext is not GenreDetailViewModel vm) return;
        // The viewer less the gutter whether or not the bar shows (the artist page's rule: the
        // bar appearing must not change the tiles, or they bounce).
        var width = viewerWidth - ArtistDetailView.ScrollBarGutter;
        var section = width - 64 - 2;
        var columns = AlbumGridMetrics.ComputeColumns(section, vm.AlbumTileSizeAuto, vm.AlbumTileTargetSize);
        var tile = AlbumGridMetrics.ComputeTileSize(section, columns, vm.IsWideAlbumSpacing);
        var savedY = PageScrollViewer.Offset.Y;
        vm.UpdateLayout(columns, tile, section, section);
        vm.TopSongColumns = ArtistDetailView.SongColumnsFor(section);
        LayoutWall(viewerWidth);
        if (savedY > 0)
            Dispatcher.UIThread.Post(() => PageScrollViewer.Offset = new Vector(0,
                Math.Min(savedY, Math.Max(0, PageScrollViewer.Extent.Height - PageScrollViewer.Viewport.Height))), DispatcherPriority.Background);
    }

    /// <summary>The wall's turn (GenreDetailView.axaml, rotate(-5deg)).</summary>
    private const double WallTurn = 5 * Math.PI / 180;

    /// <summary>Covers a line and lines of the header wall: a grid that, turned 5°, still covers
    /// the whole band (its bounding box: w·cos + h·sin across, w·sin + h·cos down), one cover spare.</summary>
    internal static (int Columns, int Rows) WallSizeFor(double bandWidth, double bandHeight)
    {
        var across = bandWidth * Math.Cos(WallTurn) + bandHeight * Math.Sin(WallTurn);
        var down = bandWidth * Math.Sin(WallTurn) + bandHeight * Math.Cos(WallTurn);
        return (Math.Clamp((int)Math.Ceiling(across / WallTile) + 1, 3, 40), Math.Clamp((int)Math.Ceiling(down / WallTile) + 1, 2, 16));
    }

    /// <summary>Sizes the wall for the band and centres it on the band (the turn is about its centre).</summary>
    private void LayoutWall(double bandWidth)
    {
        if (bandWidth <= 0 || DataContext is not GenreDetailViewModel vm) return;
        var bandHeight = Hero.Height;
        var (columns, rows) = WallSizeFor(bandWidth, bandHeight);
        vm.SetHeaderWallSize(columns, rows);
        HeroWallItems.Width = columns * WallTile;
        HeroWallItems.Height = rows * WallTile;
        Canvas.SetLeft(HeroWallItems, (bandWidth - HeroWallItems.Width) / 2);
        Canvas.SetTop(HeroWallItems, (bandHeight - HeroWallItems.Height) / 2);
    }

    // ── Back lands where the page was; a tab switch lands under the header ──

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Track(DataContext as GenreDetailViewModel);
        TryRestoreScroll();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPendingScrollRestore();
        if (_trackedVm != null) _trackedVm.SavedScrollOffset = PageScrollViewer.Offset.Y;
        Track(null);
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        // The same view handed another genre: keep the outgoing page's place, restore the new one's.
        if (_trackedVm != null && !ReferenceEquals(_trackedVm, DataContext))
            _trackedVm.SavedScrollOffset = PageScrollViewer.Offset.Y;
        Track(DataContext as GenreDetailViewModel);
        UpdateWidthLayout(PageScrollViewer.Bounds.Width);
        if (this.IsAttachedToVisualTree()) TryRestoreScroll();
    }

    private void Track(GenreDetailViewModel? vm)
    {
        if (ReferenceEquals(_trackedVm, vm)) return;
        if (_trackedVm != null) _trackedVm.TabChanged -= OnTabChanged;
        _trackedVm = vm;
        if (_trackedVm != null) _trackedVm.TabChanged += OnTabChanged;
    }

    private void OnTabChanged(object? sender, EventArgs e)
    {
        CancelPendingScrollRestore();
        var target = Math.Min(PageScrollViewer.Offset.Y, Math.Max(0, Hero.Bounds.Height + 8));
        PageScrollViewer.Offset = new Vector(0, target);
    }

    private void TryRestoreScroll()
    {
        CancelPendingScrollRestore();
        if (_trackedVm is not { SavedScrollOffset: > 0 } vm)
        {
            PageScrollViewer.Offset = default;
            return;
        }
        var target = vm.SavedScrollOffset;
        var attempts = 0;
        _pendingScrollRestore = (_, _) =>
        {
            attempts++;
            var sv = PageScrollViewer;
            var max = Math.Max(0, sv.Extent.Height - sv.Viewport.Height);
            // The virtualized lines count unseen rows at an estimate: step down a screen so they
            // measure and the extent grows to the real one (the artist page's Songs tab rule).
            if (max < target && attempts < 12)
            {
                if (max > sv.Offset.Y) sv.Offset = new Vector(0, Math.Min(max, sv.Offset.Y + sv.Viewport.Height));
                return;
            }
            sv.Offset = new Vector(0, Math.Min(target, max));
            CancelPendingScrollRestore();
        };
        PageScrollViewer.LayoutUpdated += _pendingScrollRestore;
    }

    private void CancelPendingScrollRestore()
    {
        if (_pendingScrollRestore == null) return;
        PageScrollViewer.LayoutUpdated -= _pendingScrollRestore;
        _pendingScrollRestore = null;
    }

    // ── Album tiles: the shared v2 album menu (the artist page's) ──

    private void OnAlbumTileContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Button tile && OpenAlbumMenu(tile)) e.Handled = true;
    }

    private void OnTileMoreClick(object? sender, RoutedEventArgs e)
    {
        for (var c = sender as Control; c != null; c = c.Parent as Control)
        {
            if (c is Button tile && tile.Classes.Contains("album-tile"))
            {
                OpenAlbumMenu(tile);
                break;
            }
        }
        e.Handled = true;
    }

    private bool OpenAlbumMenu(Button tile)
    {
        if (tile.DataContext is not Album album || DataContext is not GenreDetailViewModel { LibraryAlbumsVm: { } albumsVm }) return false;
        albumsVm.CtrlSelectedAlbums = new List<Album>();
        if (_albumMenuBuilder == null || _albumMenuCulture != Loc.Instance.Culture.Name)
        {
            _albumMenuCulture = Loc.Instance.Culture.Name;
            _albumMenuBuilder = new AlbumContextMenuBuilder();
            _albumMenuBuilder.Build(Loc.T("LibraryAlbums.RemoveFromLibrary"), this, v2: true, removeIsDanger: true);
        }
        _albumMenuBuilder.Bind(
            album,
            playCommand: albumsVm.PlayAlbumCommand,
            shuffleCommand: albumsVm.ShuffleAlbumCommand,
            playNextCommand: albumsVm.PlayNextCommand,
            addToQueueCommand: albumsVm.AddToQueueCommand,
            addToPlaylistCommand: albumsVm.AddToNewPlaylistCommand,
            toggleFavoritesCommand: albumsVm.ToggleAlbumFavoritesCommand,
            openMetadataCommand: albumsVm.OpenMetadataCommand,
            showInExplorerCommand: albumsVm.ShowInExplorerCommand,
            removeCommand: albumsVm.RemoveFromLibraryCommand,
            convertCommand: albumsVm.ConvertAlbumCommand,
            scanReplayGainCommand: albumsVm.ScanAlbumReplayGainCommand,
            snoozeCommand: albumsVm.SnoozeAlbumForMonthCommand);
        _albumMenuBuilder.BindSendToFolder(album, albumsVm.SendAlbumToFolderCommand);
        _albumMenuBuilder.BindFindLyrics(album, albumsVm.FindLyricsAlbumCommand);
        _albumMenuBuilder.BindDiscogsGenres(album, albumsVm.DiscogsGenresAlbumCommand);
        OpenMenu(_albumMenuBuilder.Menu, tile, PlacementMode.Pointer);
        return true;
    }

    // ── Song rows: double click plays, right click / "…" opens the shared track menu ──

    private void OnSongRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control row || row.DataContext is not TopSongRow item) return;
        // A double click on the row's own buttons (the art's Play, "…") belongs to them.
        if (e.Source is Control source && source.FindAncestorOfType<Button>(true) is { } inner && !ReferenceEquals(inner, row)) return;
        (DataContext as GenreDetailViewModel)?.PlaySongCommand.Execute(item.Track);
    }

    private void OnSongContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control owner && OpenTrackMenu(owner, PlacementMode.Pointer)) e.Handled = true;
    }

    private void OnRowMenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control glyph) OpenTrackMenu(glyph, PlacementMode.BottomEdgeAlignedRight);
        e.Handled = true;
    }

    private bool OpenTrackMenu(Control owner, PlacementMode placement)
    {
        if (owner.DataContext is not TopSongRow row || DataContext is not GenreDetailViewModel { LibraryAlbumsVm: { } albumsVm } vm) return false;
        if (_trackMenuBuilder == null || _trackMenuCulture != Loc.Instance.Culture.Name)
        {
            _trackMenuCulture = Loc.Instance.Culture.Name;
            _trackMenuBuilder = new TrackContextMenuBuilder();
            _trackMenuBuilder.Build(Loc.T("LibraryAlbums.RemoveFromLibrary"), null, this, v2: true, removeIsDanger: true);
        }
        _trackMenuBuilder.Bind(
            row.Track,
            playCommand: vm.PlaySongCommand,
            shuffleCommand: vm.ShuffleSongsCommand,
            playNextCommand: albumsVm.PlayNextTrackCommand,
            addToQueueCommand: albumsVm.AddTrackToQueueCommand,
            addToPlaylistCommand: albumsVm.AddTrackToNewPlaylistCommand,
            toggleFavoriteCommand: albumsVm.ToggleTrackFavoriteCommand,
            openMetadataCommand: albumsVm.OpenTrackMetadataCommand,
            searchLyricsCommand: vm.SearchLyricsCommand,
            showInExplorerCommand: albumsVm.ShowInExplorerTrackCommand,
            removeCommand: albumsVm.RemoveTrackFromLibraryCommand);
        OpenMenu(_trackMenuBuilder.Menu, owner, placement);
        return true;
    }

    private void OpenMenu(ContextMenu menu, Control owner, PlacementMode placement)
    {
        ContextMenuCoordinator.NotifyOpening(menu);
        MenuOpenAnimation.CloseNow(menu);
        if (_menuOwner != null && !ReferenceEquals(_menuOwner, owner)) _menuOwner.ContextMenu = null;
        if (menu.Parent is Control prev && !ReferenceEquals(prev, owner)) prev.ContextMenu = null;
        _menuOwner = owner;
        owner.ContextMenu = menu;
        menu.Placement = placement;
        menu.Open(owner);
    }
}
