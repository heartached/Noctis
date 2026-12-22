using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;

namespace Noctis.Views;

public partial class LibraryAlbumsView : UserControl, ITrackSelectionSource
{
    private LibraryAlbumsViewModel? _vm;
    private EventHandler? _pendingScrollRestore;
    /// <summary>The VM FilterKey the grid last reset its scroll for (see OnFilteredRowsChanged).</summary>
    private string? _scrollResetFilterKey;
    // Track selection by the Album itself (not the tile Button) so that row
    // virtualization recycling the tile Buttons on scroll doesn't drop the
    // ctrl-selected highlight. See MultiSelectHelper's "Data-tracked album-tile variants".
    private readonly HashSet<Album> _selectedAlbums = new();
    /// <summary>The album a Shift+click spans from: the last one clicked (GitHub #226).</summary>
    private Album? _rangeAnchor;

    private readonly TileRubberBand<Album> _band;

    /// <summary>The Ctrl-selection, for window shortcuts (GitHub #131 ReplayGain).</summary>
    public IReadOnlyList<Track> GetSelectedTracks() => TrackSelection.FromAlbums(_selectedAlbums);

    /// <summary>A drag from a selected album carries every selected album, in grid order.</summary>
    public IReadOnlyList<Track>? GetDragSelection(Control dragged, object? payload) =>
        TrackSelection.DragSelection(payload, _selectedAlbums, _vm?.CarouselAlbums) is { } albums
            ? TrackSelection.FromAlbums(albums)
            : null;

    public LibraryAlbumsView()
    {
        InitializeComponent();
        AlbumCarousel.AlbumContextRequested += OnCarouselAlbumContextRequested;
        MasonryPanel.ElementPrepared += OnMasonryElementPrepared;

        DataContextChanged += OnDataContextChanged;
        AddHandler(PointerPressedEvent, OnTilePointerPressed, RoutingStrategies.Tunnel);
        // GitHub #226: rubber-band selection from empty space.
        _band = new TileRubberBand<Album>(this, AlbumListBox, BandLayer, BandRect, _selectedAlbums,
            row => (row as AlbumRow)?.Albums, SyncTiles)
        {
            CanStart = () => _vm is { } vm && (vm.IsRowGridView || vm.IsMasonryView),
            OtherLayout = () => _vm?.IsMasonryView == true ? (MasonryScroller, MasonryHits) : null,
        };
        // Forward Ctrl+A from the window so it works without first clicking a tile.
        _ = new WindowKeyForwarder(this, OnViewKeyDown);
        MultiSelectHelper.KeepRowsUnselected(AlbumListBox);
        AlbumsDock.PropertyChanged += (_, e) => { if (e.Property == MarginProperty) UpdateFirstRowRoom(); };
        UpdateFirstRowRoom();
    }

    /// <summary>
    /// Room above the first row for Album Hover Zoom (Discord 11-25): 5px above a first-row cover
    /// was less than half its grow, so TileHoverZoom grew it downward by the whole grow, over the
    /// top of its title. The dock's top margin moves inside the scrollers (a negative top margin
    /// on each scroller, as much top padding inside), so the first row rests where it did and
    /// the cover grows round its centre like every other row. A cover big enough to need more
    /// than that (wide windows in Automatic size) gets the rest, which moves the grid down by it.
    /// </summary>
    private void UpdateFirstRowRoom()
    {
        var dockTop = AlbumsDock.Margin.Top;
        // A first-row cover's top inside the scroller content: the row's 1px margin (Masonry:
        // the panel's 1px margin) + the tile's top margin and padding (0 + 4, wide 2 + 6).
        var coverTop = _vm?.IsWideAlbumSpacing == true ? 9 : 5;
        var pad = Math.Max(dockTop, TileHoverZoom.FirstRowTopRoom(_vm?.TileArtworkSize ?? 0, this) - coverTop);
        AlbumListBox.Margin = new Thickness(0, -dockTop, 0, 0);
        AlbumListBox.Padding = new Thickness(0, pad, 0, 115);
        MasonryScroller.Margin = new Thickness(0, -dockTop, 0, 0);
        MasonryContent.Margin = new Thickness(0, pad, 0, 0);
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(LibraryAlbumsViewModel.TileArtworkSize) or nameof(LibraryAlbumsViewModel.IsWideAlbumSpacing))
            UpdateFirstRowRoom();
    }

    private void OnTilePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var source = e.Source as Control;
        while (source != null && !(source is Button b && b.Classes.Contains("album-tile")))
            source = source.Parent as Control;
        if (source is not Button tile)
        {
            // GitHub #209: a click beside the tiles clears the selection, as in the queue.
            if (_selectedAlbums.Count > 0 && MultiSelectHelper.IsPlainBackgroundPress(e, rowsAreLayout: true))
                ClearSelection();
            _band.Arm(e, paddingTile: null);
            return;
        }
        if (tile.DataContext is not Album album) return;

        // GitHub #226: Shift+click spans from the last clicked album, in grid order.
        if (MultiSelectHelper.IsRangePress(e) && _vm != null)
        {
            e.Handled = true;
            _rangeAnchor = MultiSelectHelper.SelectRange(_vm.CarouselAlbums, _rangeAnchor, album,
                e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier), _selectedAlbums);
            SyncTiles();
            Focus();
            return;
        }

        // A drag from the gap between covers draws a rubber band (GitHub #226).
        var inPadding = MultiSelectHelper.IsInTilePadding(tile, e);
        if (inPadding)
            _band.Arm(e, tile);

        // GitHub #209: the gap between two covers is the tiles' own padding. With a selection
        // up, a plain press there is a click beside the albums: it clears the selection and
        // does not open the tile it happens to belong to.
        if (_selectedAlbums.Count > 0 && inPadding
            && e.GetCurrentPoint(null).Properties.IsLeftButtonPressed
            && !e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier)
            && !e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            ClearSelection();
            e.Handled = true;
            return;
        }

        if (e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
            _rangeAnchor = album;

        // A plain press on a tile of a multi-selection keeps it until release, so a drag carries it.
        if (MultiSelectHelper.DeferPlainPressOnSelection(this, album, _selectedAlbums, e, ClearSelection))
            return;
        if (!MultiSelectHelper.HandleAlbumTileClickByData(tile, album, e, _selectedAlbums)
            && !e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier)
            && e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
        {
            // Plain left-click clears any existing selection (mirrors prior behavior).
            MultiSelectHelper.ClearAlbumSelectionsByData(_selectedAlbums, CollectAlbumTiles());
        }

        // Ensure this view has focus so Ctrl+A reaches OnViewKeyDown
        if (_selectedAlbums.Count > 0)
            Focus();
    }

    private void SyncTiles()
    {
        foreach (var tile in CollectAlbumTiles())
            MultiSelectHelper.SyncAlbumTileVisual(tile, _selectedAlbums, animate: true);
    }

    /// <summary>Re-apply the ctrl-selected visual as tiles are (re)realized on scroll.</summary>
    private void OnAlbumTileLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button tile) return;
        MultiSelectHelper.SyncAlbumTileVisual(tile, _selectedAlbums);
        // Album Hover Zoom (GitHub #218): Loaded can fire again on re-attach, so re-subscribe.
        HoverZoom.Attach(tile);
        // A grid row re-used for other albums (TileRow) re-binds its tiles instead of loading them.
        tile.DataContextChanged -= OnAlbumTileRebound;
        tile.DataContextChanged += OnAlbumTileRebound;
    }

    private void OnAlbumTileRebound(object? sender, EventArgs e)
    {
        if (sender is Button tile)
            MultiSelectHelper.SyncAlbumTileVisual(tile, _selectedAlbums);
    }

    // ── Album Hover Zoom (GitHub #218): shared with Favorites, see TileHoverZoom ──
    private TileHoverZoom? _hoverZoom;
    private TileHoverZoom HoverZoom => _hoverZoom ??= new TileHoverZoom(() => _vm?.IsHoverZoom == true, ActiveScroller);

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _selectedAlbums.Count > 0)
        {
            ClearSelection();
            e.Handled = true;
            return;
        }

        var allAlbums = _vm?.FilteredAlbumRows.OfType<AlbumRow>().SelectMany(r => r.Albums) ?? Enumerable.Empty<Album>();
        MultiSelectHelper.HandleAlbumSelectAllByData(e, allAlbums, CollectAlbumTiles(), _selectedAlbums);
    }

    private void ClearSelection()
    {
        MultiSelectHelper.ClearAlbumSelectionsByData(_selectedAlbums, CollectAlbumTiles());
        if (DataContext is LibraryAlbumsViewModel vm) vm.CtrlSelectedAlbums = new List<Album>();
    }

    private List<Button> CollectAlbumTiles()
    {
        var allTiles = new List<Button>();
        foreach (var desc in AlbumListBox.GetVisualDescendants())
        {
            if (desc is Button b && b.Classes.Contains("album-tile"))
                allTiles.Add(b);
        }
        foreach (var c in MasonryPanel.RealizedElements)
            if (c is Button b) allTiles.Add(b);
        return allTiles;
    }

    /// <summary>The scroller of the layout on screen: the row grid's or the Masonry one (#213).</summary>
    private ScrollViewer? ActiveScroller() => _vm?.IsMasonryView == true
        ? MasonryScroller
        : AlbumListBox.FindDescendantOfType<ScrollViewer>();

    /// <summary>A Masonry tile recycled onto another album takes that album's selection at once.</summary>
    private void OnMasonryElementPrepared(object? sender, Control element)
    {
        if (element is Button tile)
            MultiSelectHelper.SyncAlbumTileVisual(tile, _selectedAlbums);
    }

    // ── Artist page Songs section: shared track context menu (same pattern as HomeView) ──

    private TrackContextMenuBuilder? _trackMenuBuilder;
    /// <summary>Culture the track menu's strings were read in (they are read once, at Build).</summary>
    private string? _trackMenuCulture;
    private Control? _menuOwner;

    private void OnArtistSongContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control owner) return;
        // Song pills wrap their Track in a TopSongRow for rank display.
        if (owner.DataContext is not TopSongRow row) return;
        if (DataContext is not LibraryAlbumsViewModel vm) return;

        // v2 layout (10-09 redesign); rebuilt after a live language switch so it follows it.
        if (_trackMenuBuilder == null || _trackMenuCulture != Loc.Instance.Culture.Name)
        {
            _trackMenuCulture = Loc.Instance.Culture.Name;
            _trackMenuBuilder = new TrackContextMenuBuilder();
            _trackMenuBuilder.Build(Loc.T("LibraryAlbums.RemoveFromLibrary"), null, this, v2: true, removeIsDanger: true);
        }

        _trackMenuBuilder.Bind(
            row.Track,
            playCommand: vm.PlayArtistSongCommand,
            shuffleCommand: vm.ShuffleArtistSongsCommand,
            playNextCommand: vm.PlayNextTrackCommand,
            addToQueueCommand: vm.AddTrackToQueueCommand,
            addToPlaylistCommand: vm.AddTrackToNewPlaylistCommand,
            toggleFavoriteCommand: vm.ToggleTrackFavoriteCommand,
            openMetadataCommand: vm.OpenTrackMetadataCommand,
            searchLyricsCommand: vm.SearchLyricsTrackCommand,
            showInExplorerCommand: vm.ShowInExplorerTrackCommand,
            removeCommand: vm.RemoveTrackFromLibraryCommand);

        OpenMenu(_trackMenuBuilder.Menu, owner);
        e.Handled = true;
    }

    private void OpenMenu(ContextMenu menu, Control owner)
    {
        // Close any menu still open from a previous rapid right-click so menus
        // don't stack on top of each other.
        ContextMenuCoordinator.NotifyOpening(menu);
        MenuOpenAnimation.CloseNow(menu);

        // Detach from the previous owner so Open() doesn't throw
        // "Cannot show ContextMenu on a different control".
        if (_menuOwner != null && !ReferenceEquals(_menuOwner, owner))
            _menuOwner.ContextMenu = null;
        if (menu.Parent is Control prev && !ReferenceEquals(prev, owner))
            prev.ContextMenu = null;

        _menuOwner = owner;
        owner.ContextMenu = menu;
        menu.Placement = PlacementMode.Pointer;
        menu.Open(owner);
    }

    // ── Album tiles: one shared v2 menu (10-09 redesign), bound to the tile on open ──
    // Replaces the per-tile XAML ContextMenu: same commands and parameters, plus the
    // album's Lyrics Background Video ▸ and Search Lyrics the XAML menu lacked.

    private AlbumContextMenuBuilder? _albumMenuBuilder;
    /// <summary>Culture the menu's strings were read in (they are read once, at Build).</summary>
    private string? _albumMenuCulture;

    private void OnAlbumTileContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Button tile && OpenAlbumMenu(tile,
                e.TryGetPosition(tile, out var at) ? tile.PointToScreen(at) : null))
            e.Handled = true;
    }

    /// <summary>GitHub #178: the carousel's cards get the grid tile's album menu.</summary>
    private void OnCarouselAlbumContextRequested(object? sender, Album album)
    {
        if (sender is Control owner)
            OpenAlbumMenu(album, owner, null);
    }

    /// <param name="anchor">Screen point the menu grows out of (the click), or null.</param>
    private bool OpenAlbumMenu(Button tile, PixelPoint? anchor) =>
        tile.DataContext is Album album && OpenAlbumMenu(album, tile, anchor);

    private bool OpenAlbumMenu(Album album, Control tile, PixelPoint? anchor)
    {
        if (DataContext is not LibraryAlbumsViewModel vm) return false;

        // Push ctrl-selected albums to ViewModel so commands can operate on all of them
        vm.CtrlSelectedAlbums = _selectedAlbums.ToList();

        // Rebuilt after a live language switch so the menu follows it.
        if (_albumMenuBuilder == null || _albumMenuCulture != Loc.Instance.Culture.Name)
        {
            _albumMenuCulture = Loc.Instance.Culture.Name;
            _albumMenuBuilder = new AlbumContextMenuBuilder();
            _albumMenuBuilder.Build(Loc.T("LibraryAlbums.RemoveFromLibrary"), this, v2: true, removeIsDanger: true);
            // Trial (10-09): this menu alone opens with the "pop" motion instead of the rise-up.
            MenuOpenAnimation.SetPop(_albumMenuBuilder.Menu, true);
        }
        MenuOpenAnimation.SetPopAnchor(_albumMenuBuilder.Menu, anchor);

        _albumMenuBuilder.Bind(
            album,
            playCommand: vm.PlayAlbumCommand,
            shuffleCommand: vm.ShuffleAlbumCommand,
            playNextCommand: vm.PlayNextCommand,
            addToQueueCommand: vm.AddToQueueCommand,
            addToPlaylistCommand: vm.AddToNewPlaylistCommand,
            toggleFavoritesCommand: vm.ToggleAlbumFavoritesCommand,
            openMetadataCommand: vm.OpenMetadataCommand,
            showInExplorerCommand: vm.ShowInExplorerCommand,
            removeCommand: vm.RemoveFromLibraryCommand,
            convertCommand: vm.ConvertAlbumCommand,
            scanReplayGainCommand: vm.ScanAlbumReplayGainCommand,
            snoozeCommand: vm.SnoozeAlbumForMonthCommand);
        _albumMenuBuilder.BindSendToFolder(album, vm.SendAlbumToFolderCommand); // GitHub #121
        _albumMenuBuilder.BindFindLyrics(album, vm.FindLyricsAlbumCommand); // GitHub #195
        _albumMenuBuilder.BindDiscogsGenres(album, vm.DiscogsGenresAlbumCommand); // GitHub #267
        _albumMenuBuilder.BindGroupAlbums(album, vm.GroupIntoOneAlbumCommand); // GitHub #178
        _albumMenuBuilder.BindUndoGroupAlbums(album, vm.CanUndoGrouping(album) ? vm.UndoGroupingCommand : null);
        _albumMenuBuilder.BindCarouselStyle(album, AlbumCarouselStyleOverrides.For(album), vm.IsCarouselAvailable); // GitHub #233

        OpenMenu(_albumMenuBuilder.Menu, tile);
        return true;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm != null)
        {
            _vm.FilteredAlbumRows.CollectionChanged -= OnFilteredRowsChanged;
            _vm.CtrlSelectionConsumed -= OnCtrlSelectionConsumed;
            _vm.PropertyChanged -= OnVmPropertyChanged;
        }

        _vm = DataContext as LibraryAlbumsViewModel;
        if (_vm != null)
        {
            _vm.FilteredAlbumRows.CollectionChanged += OnFilteredRowsChanged;
            _vm.CtrlSelectionConsumed += OnCtrlSelectionConsumed;
            _vm.PropertyChanged += OnVmPropertyChanged;
            _scrollResetFilterKey = _vm.FilterKey;
        }
        UpdateFirstRowRoom();
    }

    /// <summary>A menu command used the selection: drop it here too (GitHub #178).</summary>
    private void OnCtrlSelectionConsumed(object? sender, EventArgs e) =>
        MultiSelectHelper.ClearAlbumSelectionsByData(_selectedAlbums, CollectAlbumTiles());

    private void OnFilteredRowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // A rebuild can replace the Album objects. Selected ones no longer shown can't be seen
        // or unselected, so they must not ride along into the next command (GitHub #178); the
        // ones still shown stay selected under their new objects, matched by album id (GitHub
        // #225: each library update after launch rebuilt the albums and lost the selection).
        if (_vm != null && (_selectedAlbums.Count > 0 || _rangeAnchor != null))
        {
            var shown = new Dictionary<Guid, Album>();
            foreach (var a in _vm.FilteredAlbumRows.OfType<AlbumRow>().SelectMany(r => r.Albums))
                shown.TryAdd(a.Id, a);
            var kept = _selectedAlbums.Select(a => shown.GetValueOrDefault(a.Id)).OfType<Album>().ToList();
            _selectedAlbums.Clear();
            _selectedAlbums.UnionWith(kept);
            _rangeAnchor = _rangeAnchor == null ? null : shown.GetValueOrDefault(_rangeAnchor.Id);
        }

        // Scroll to top when an active filter (search text, chips or artist) changes, not on
        // every rebuild: a library reload or column-count change re-fills the same results
        // and keeps the user's place.
        // BUT skip if a scroll restore is pending (returning from album detail)
        if (_vm == null || _vm.FilterKey == _scrollResetFilterKey)
            return;
        _scrollResetFilterKey = _vm.FilterKey;

        if (!_vm.HasActiveFilter && !_vm.IsPageFiltered)
            return;
        if (_pendingScrollRestore != null)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            var sv = ActiveScroller();
            if (sv != null)
                sv.Offset = new Vector(0, 0);
        }, DispatcherPriority.Background);
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);

        if (e.NewSize.Width <= 0 || DataContext is not LibraryAlbumsViewModel vm)
            return;

        // Column count and tile size (AlbumGridMetrics.TileChrome around each cover) are
        // computed in the view model, which folds in the cover-size setting.
        var usable = GridUsableWidth(e.NewSize.Width);
        // The scroll bar's width is only known once the list has been laid out: settle on
        // the measured value after this pass (a no-op when the guess was right).
        Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is LibraryAlbumsViewModel v && Bounds.Width > 0)
                v.UpdateGridMetrics(GridUsableWidth(Bounds.Width));
        }, DispatcherPriority.Background);

        // Save and restore scroll position so sidebar hover doesn't reset scroll
        var sv = ActiveScroller();
        var savedY = sv?.Offset.Y ?? 0;

        if (!vm.UpdateGridMetrics(usable))
            return;

        if (sv != null && savedY > 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                sv.Offset = new Vector(0, Math.Min(savedY, Math.Max(0, sv.Extent.Height - sv.Viewport.Height)));
            }, DispatcherPriority.Background);
        }
    }

    /// <summary>
    /// The width the tile rows really get: the view less the DockPanel's side margins (12 + 2),
    /// the rows' 1px side margins and the always-shown vertical scroll bar. A flat "- 24" guessed the bar's share and came
    /// out 15px wide at 1400px, so every cover was 3px wider than its slot and ate into the
    /// gap between covers (GitHub #210).
    /// </summary>
    private double GridUsableWidth(double viewWidth)
    {
        var sv = ActiveScroller();
        var bar = sv is { Bounds.Width: > 0, Viewport.Width: > 0 } ? sv.Bounds.Width - sv.Viewport.Width : 10;
        return viewWidth - 16 - bar;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPendingScrollRestore();

        if (DataContext is LibraryAlbumsViewModel vm)
        {
            var sv = ActiveScroller();
            if (sv != null)
                vm.SavedScrollOffset = sv.Offset.Y;
        }
        if (_vm != null)
        {
            _vm.FilteredAlbumRows.CollectionChanged -= OnFilteredRowsChanged;
            _vm.CtrlSelectionConsumed -= OnCtrlSelectionConsumed;
        }

        // Reset multi-selection so it doesn't leak back when the view is revisited.
        _band.Cancel();
        MultiSelectHelper.ClearAlbumSelectionsByData(_selectedAlbums, CollectAlbumTiles());
        _rangeAnchor = null;
        if (DataContext is LibraryAlbumsViewModel selVm) selVm.CtrlSelectedAlbums = new List<Album>();

        base.OnDetachedFromVisualTree(e);
    }

    private void CancelPendingScrollRestore()
    {
        if (_pendingScrollRestore != null)
        {
            LayoutUpdated -= _pendingScrollRestore;
            _pendingScrollRestore = null;
            AlbumListBox.Opacity = 1;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // The cached view comes back with the same DataContext (PageDeck keeps 8 sections; past
        // that it is detached and later attached again), so OnDataContextChanged does not run:
        // hook again what OnDetachedFromVisualTree unhooked. -= first so it is never hooked twice.
        if (_vm != null)
        {
            _vm.FilteredAlbumRows.CollectionChanged -= OnFilteredRowsChanged;
            _vm.CtrlSelectionConsumed -= OnCtrlSelectionConsumed;
            _vm.FilteredAlbumRows.CollectionChanged += OnFilteredRowsChanged;
            _vm.CtrlSelectionConsumed += OnCtrlSelectionConsumed;
        }

        if (DataContext is LibraryAlbumsViewModel vm && vm.SavedScrollOffset > 0)
        {
            var targetOffset = vm.SavedScrollOffset;

            // Restore scroll position after layout without hiding the view.
            // Using a single-shot LayoutUpdated avoids the Opacity=0 blank flash.
            _pendingScrollRestore = (s, args) =>
            {
                var sv = ActiveScroller();
                if (sv == null) return;

                var clampedOffset = Math.Min(targetOffset, Math.Max(0, sv.Extent.Height - sv.Viewport.Height));
                sv.Offset = new Vector(0, clampedOffset);
                CancelPendingScrollRestore();
            };

            LayoutUpdated += _pendingScrollRestore;
        }
        else if (DataContext is LibraryAlbumsViewModel activeVm
                 && (activeVm.IsPageFiltered || activeVm.HasActiveFilter))
        {
            _pendingScrollRestore = (s, args) =>
            {
                var sv = ActiveScroller();
                if (sv == null) return;

                sv.Offset = new Vector(0, 0);
                CancelPendingScrollRestore();
            };

            LayoutUpdated += _pendingScrollRestore;
        }
    }

    /// <summary>The Masonry cards a rubber band meets. The panel takes its own coordinates, and a
    /// genre page's Songs section sits above it in the scroller's content (GitHub #259).</summary>
    private List<Album> MasonryHits(Visual content, Rect band)
    {
        var offset = MasonryPanel.TranslatePoint(default, content) ?? default;
        return MasonryPanel.AlbumsIn(band.Translate(-(Vector)offset).Inflate(0.5));
    }

    /// <summary>Tile hover dots: the same menu a right-click on the tile opens.</summary>
    private void OnTileMoreClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        // Always (re)bind from the tile: a recycled tile may still hold the shared menu
        // bound to the album it showed before. OpenAlbumMenu also pushes the selection.
        for (var c = sender as Control; c != null; c = c.Parent as Control)
        {
            if (c is Button tile && tile.Classes.Contains("album-tile"))
            {
                // Grow out of the dots button's centre.
                var dots = sender as Control;
                OpenAlbumMenu(tile, dots?.PointToScreen(new Point(dots.Bounds.Width / 2, dots.Bounds.Height / 2)));
                break;
            }
        }
        e.Handled = true;
    }
}
