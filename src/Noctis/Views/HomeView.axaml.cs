using System.Collections.Generic;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Views;

public partial class HomeView : UserControl, ITrackSelectionSource
{
    private EventHandler? _pendingScrollRestore;

    private readonly HashSet<Button> _selectedTiles = new();
    /// <summary>The tile a Shift+click spans from: the last one clicked (GitHub #226).</summary>
    private Button? _rangeAnchor;

    /// <summary>The Ctrl-selection, for window shortcuts (GitHub #131 ReplayGain).</summary>
    public IReadOnlyList<Track> GetSelectedTracks() => TrackSelection.FromAlbums(MultiSelectHelper.GetSelectedData<Album>(_selectedTiles));

    /// <summary>A drag from a selected album tile carries every selected album, in page order
    /// (an album shown in two rows once).</summary>
    public IReadOnlyList<Track>? GetDragSelection(Control dragged, object? payload)
    {
        if (dragged is not Button tile || _selectedTiles.Count < 2 || !_selectedTiles.Contains(tile)) return null;
        var albums = new List<Album>(_selectedTiles.Count);
        foreach (var v in this.GetVisualDescendants())
            if (v is Button b && _selectedTiles.Contains(b) && b.DataContext is Album a && !albums.Contains(a))
                albums.Add(a);
        return TrackSelection.FromAlbums(albums);
    }

    /// <summary>Below this width Last Played drops under Most Played.</summary>
    private const double HeroTwoColumnMinWidth = 1100;
    private bool _heroNarrow;

    public HomeView()
    {
        InitializeComponent();
        AddHandler(PointerPressedEvent, OnTilePointerPressed, RoutingStrategies.Tunnel);
        SizeChanged += (_, e) => UpdateHeroLayout(e.NewSize.Width);
        ContinueHero.SizeChanged += (_, e) => { if (e.WidthChanged) UpdateContinueBanner(e.NewSize.Width); };
        // Forward Ctrl+A from the window so it works without first clicking a tile.
        _ = new WindowKeyForwarder(this, OnViewKeyDown);
    }

    /// <summary>The Continue listening banner for a card <paramref name="width"/> wide: its height,
    /// and the width of the picture's side. The picture takes 58 % of the card (the mockup) up to
    /// 2.2 times the height: a cover is square, so on a wide window more would leave only a thin
    /// strip of it. The banner grows with the window in return, 220 to 270 (260 to 380 until
    /// 12-17, owner: smaller).</summary>
    internal static (double Height, double Picture) ContinueBannerSize(double width)
    {
        var height = Math.Round(Math.Clamp(width * 0.16, 220, 270));
        return (height, Math.Round(Math.Min(width * 0.58, height * 2.2)));
    }

    private void UpdateContinueBanner(double width)
    {
        if (width <= 0) return;
        var (height, picture) = ContinueBannerSize(width);
        ContinueHero.Height = height;
        ContinueArtButton.Width = picture;
        ContinueArt.Width = ContinueArt.Height = picture;
        // The cover's colours reach about as far again past the picture, never to the card's left end.
        ContinueGlow.Width = Math.Round(Math.Min(width * 0.8, picture * 2));
        // A little under the cover's top: faces and titles sit in its upper half.
        ContinueArt.Margin = new Thickness(0, -Math.Round((picture - height) * 0.28), 0, 0);
        // The text ends where the picture is still mostly card.
        ContinueText.MaxWidth = Math.Max(200, width - 28 - picture * 0.62);
    }

    /// <summary>
    /// Two equal columns (Most Played | Last Played) when there is room; one column with
    /// Last Played underneath otherwise. Only touches the grid when the mode actually flips.
    /// </summary>
    private void UpdateHeroLayout(double width)
    {
        var narrow = width > 0 && width < HeroTwoColumnMinWidth;
        if (narrow == _heroNarrow) return;
        _heroNarrow = narrow;

        if (narrow)
        {
            HeroGrid.ColumnDefinitions[1].Width = new GridLength(0);
            HeroGrid.ColumnDefinitions[2].Width = new GridLength(0);
            Grid.SetColumn(LastPlayedPanel, 0);
            Grid.SetRow(LastPlayedPanel, 2);
            LastPlayedPanel.Margin = new Thickness(0, 32, 0, 0);
        }
        else
        {
            HeroGrid.ColumnDefinitions[1].Width = new GridLength(28);
            HeroGrid.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
            Grid.SetColumn(LastPlayedPanel, 2);
            Grid.SetRow(LastPlayedPanel, 1);
            LastPlayedPanel.Margin = default;
        }
    }

    // ── Album row order (GitHub #159) ──

    private HomeViewModel? _orderVm;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_orderVm != null) _orderVm.PropertyChanged -= OnVmPropertyChangedForOrder;
        _orderVm = DataContext as HomeViewModel;
        if (_orderVm != null) _orderVm.PropertyChanged += OnVmPropertyChangedForOrder;
        ApplyAlbumSectionOrder();
    }

    private void OnVmPropertyChangedForOrder(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(HomeViewModel.NewAlbumsFirst)) ApplyAlbumSectionOrder();
    }

    /// <summary>Settings › Home › New in Library First: the two adjacent album rows swap
    /// places in the page stack. Only touches the tree when the order actually flips.</summary>
    internal void ApplyAlbumSectionOrder()
    {
        if (RecentAlbumsSection?.Parent is not Panel page) return;
        var newFirst = _orderVm?.NewAlbumsFirst ?? false;
        var kids = page.Children;
        var recent = kids.IndexOf(RecentAlbumsSection);
        var added = kids.IndexOf(NewInLibrarySection);
        if (recent < 0 || added < 0 || (added < recent) == newFirst) return;
        kids.RemoveAt(added);
        kids.Insert(kids.IndexOf(RecentAlbumsSection) + (newFirst ? 0 : 1), NewInLibrarySection);
    }

    /// <summary>
    /// Albums row covers follow the Albums-page tile size for the row's own width. The
    /// row measures itself rather than the page: the page width minus margins ignored the
    /// scroll viewer's bar, so five tiles came out a few pixels too wide and the fifth
    /// wrapped (09-13). The layout scale lets the maths budget for layout rounding, which a
    /// flat 2px slack did not cover at 125% with wide spacing (GitHub #242).
    /// </summary>
    private void OnAlbumsRowSizeChanged(object? sender, SizeChangedEventArgs e)
        => (DataContext as HomeViewModel)?.UpdateAlbumTileSize(e.NewSize.Width,
            Avalonia.Layout.LayoutHelper.GetLayoutScale((Avalonia.Layout.Layoutable)sender!));

    private void OnTilePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var source = e.Source as Control;
        while (source != null && !(source is Button b && b.Classes.Contains("album-tile")))
            source = source.Parent as Control;
        if (source is not Button tile)
        {
            // GitHub #209: a click beside the tiles clears the selection, as in the queue.
            if (_selectedTiles.Count > 0 && MultiSelectHelper.IsPlainBackgroundPress(e))
                ClearSelection();
            return;
        }

        // GitHub #226: Shift+click spans from the last clicked album of the same row.
        if (MultiSelectHelper.IsRangePress(e))
        {
            e.Handled = true;
            var rowTiles = SectionTiles(tile);
            var anchor = _rangeAnchor != null && rowTiles.Contains(_rangeAnchor) ? _rangeAnchor : null;
            if (!e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier))
                MultiSelectHelper.ClearAlbumSelections(_selectedTiles);
            _rangeAnchor = MultiSelectHelper.SelectRange(rowTiles, anchor, tile, additive: true, _selectedTiles);
            foreach (var t in _selectedTiles)
                MultiSelectHelper.SetSelectedVisual(t, true);
            Focus();
            return;
        }
        if (e.GetCurrentPoint(null).Properties.IsLeftButtonPressed)
            _rangeAnchor = tile;

        // A plain press on a tile of a multi-selection keeps it until release, so a drag carries it.
        if (MultiSelectHelper.DeferPlainPressOnSelection(this, tile, _selectedTiles, e, ClearSelection))
            return;
        MultiSelectHelper.HandleAlbumTileClick(tile, e, _selectedTiles);

        // Ensure this view has focus so Ctrl+A reaches OnViewKeyDown
        if (_selectedTiles.Count > 0)
            Focus();
    }

    /// <summary>The tiles of <paramref name="tile"/>'s album section in album order: a wrapped
    /// row's in visual order, a Masonry panel's by the album's place in its list (pooled tiles
    /// sit in the panel in no particular order, GitHub #259).</summary>
    private static List<Button> SectionTiles(Button tile)
    {
        static bool IsTile(Control c) => c is Button b && b.Classes.Contains("album-tile");
        if (tile.FindAncestorOfType<MasonryAlbumPanel>() is { Albums: { } albums } masonry)
            return masonry.RealizedElements.OfType<Button>().Where(IsTile)
                .Select(b => (Tile: b, Index: b.DataContext is Album a ? IndexOf(albums, a) : -1))
                .Where(x => x.Index >= 0).OrderBy(x => x.Index).Select(x => x.Tile).ToList();
        return tile.FindAncestorOfType<ItemsControl>()?.GetVisualDescendants().OfType<Button>()
            .Where(IsTile).ToList() ?? new List<Button> { tile };
    }

    private static int IndexOf(IReadOnlyList<Album> albums, Album album)
    {
        for (var i = 0; i < albums.Count; i++)
            if (ReferenceEquals(albums[i], album)) return i;
        return -1;
    }

    /// <summary>A Masonry tile re-bound to another album (the section refilled) drops the
    /// selection it showed for the album before.</summary>
    private void OnMasonryTilePrepared(object? sender, Control element)
    {
        if (element is Button tile && _selectedTiles.Remove(tile))
            MultiSelectHelper.SetSelectedVisual(tile, false, animate: false);
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && _selectedTiles.Count > 0)
        {
            ClearSelection();
            e.Handled = true;
        }
        // GitHub #209: no Ctrl+A here. Home mixes albums, songs and mixes, and select-all
        // only ever caught the two album rows; Ctrl+click still builds a selection.
    }

    private void ClearSelection()
    {
        MultiSelectHelper.ClearAlbumSelections(_selectedTiles);
        if (DataContext is HomeViewModel vm) vm.CtrlSelectedAlbums = new List<Album>();
    }

    // ── Context menus (shared builders, v2 layout as on the Albums and album pages) ──

    private TrackContextMenuBuilder? _trackMenuBuilder;
    private AlbumContextMenuBuilder? _albumMenuBuilder;
    /// <summary>Culture each menu's strings were read in (they are read once, at Build).</summary>
    private string? _trackMenuCulture, _albumMenuCulture;
    private Control? _menuOwner;

    // Most Played and Last Played share one row template; the row says which list it is in.
    private static bool IsLastPlayedRow(Control? c) => c?.DataContext is TopSongRow { IsLastPlayed: true };

    /// <summary>A chart row plays on DOUBLE click (user ask 09-14), like every flat track
    /// list in the app; a single click leaves the row alone. Taps that land on a button
    /// inside the row belong to that button.</summary>
    private void OnChartRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is not Control row || row.DataContext is not TopSongRow item) return;
        if (e.Source is Control source && source.FindAncestorOfType<Button>(true) is { } inner
            && !ReferenceEquals(inner, row)) return;
        if (DataContext is not HomeViewModel vm) return;
        vm.PlayChartRowCommand.Execute(item);
    }

    // View Artist ▸ shows each artist's picture in every Home menu (owner 10-09 charts,
    // 10-10 everywhere).
    private void OnChartRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (IsLastPlayedRow(sender as Control))
            OpenTrackMenu(sender, e, static vm => vm.PlayLastPlayedCommand, static vm => vm.ShuffleLastPlayedCommand);
        else
            OpenTrackMenu(sender, e, static vm => vm.PlayTopSongCommand, static vm => vm.ShuffleTopSongsCommand);
    }


    private void OnTimeRotationContextRequested(object? sender, ContextRequestedEventArgs e)
        => OpenTrackMenu(sender, e, static vm => vm.PlayTimeRotationCommand, static vm => vm.ShuffleTimeRotationCommand);

    private void OnHeavyRotationContextRequested(object? sender, ContextRequestedEventArgs e)
        => OpenTrackMenu(sender, e, static vm => vm.PlayHeavyRotationCommand, static vm => vm.ShuffleHeavyRotationCommand);

    private void OnRediscoveredContextRequested(object? sender, ContextRequestedEventArgs e)
        => OpenTrackMenu(sender, e, static vm => vm.PlayRediscoveredCommand, static vm => vm.ShuffleRediscoveredCommand);

    // GitHub #177: a Last.fm mix pill; Play / Shuffle act on its own mix (the ItemsControl's Tag).
    private void OnLastFmMixContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((sender as Control)?.FindAncestorOfType<ItemsControl>()?.Tag is not LastFmMixRow row) return;
        OpenTrackMenu(sender, e, _ => row.PlayCommand, _ => row.ShuffleCommand);
    }

    private void OpenTrackMenu(object? sender, ContextRequestedEventArgs e,
        Func<HomeViewModel, ICommand> playCommand, Func<HomeViewModel, ICommand> shuffleCommand)
    {
        if (OpenTrackMenu(sender as Control, playCommand, shuffleCommand))
            e.Handled = true;
    }

    private bool OpenTrackMenu(Control? owner,
        Func<HomeViewModel, ICommand> playCommand, Func<HomeViewModel, ICommand> shuffleCommand)
    {
        if (owner == null) return false;
        // Top-song rows wrap their Track in a TopSongRow for rank/bar display.
        var track = owner.DataContext switch
        {
            Track t => t,
            TopSongRow r => r.Track,
            _ => null,
        };
        if (track == null) return false;
        if (DataContext is not HomeViewModel vm) return false;

        // v2 layout (10-09 redesign); rebuilt after a live language switch so it follows it.
        if (_trackMenuBuilder == null || _trackMenuCulture != Loc.Instance.Culture.Name)
        {
            _trackMenuCulture = Loc.Instance.Culture.Name;
            _trackMenuBuilder = new TrackContextMenuBuilder();
            _trackMenuBuilder.Build(Loc.T("LibraryAlbums.RemoveFromLibrary"), null, this, v2: true, removeIsDanger: true);
        }

        _trackMenuBuilder.Bind(
            track,
            playCommand: playCommand(vm),
            shuffleCommand: shuffleCommand(vm),
            playNextCommand: vm.PlayNextCommand,
            addToQueueCommand: vm.AddToQueueCommand,
            addToPlaylistCommand: vm.AddTrackToNewPlaylistCommand,
            toggleFavoriteCommand: vm.ToggleTrackFavoriteCommand,
            openMetadataCommand: vm.OpenTrackMetadataCommand,
            searchLyricsCommand: vm.SearchLyricsTrackCommand,
            showInExplorerCommand: vm.ShowInExplorerTrackCommand,
            removeCommand: vm.RemoveTrackFromLibraryCommand,
            convertCommand: vm.ConvertTrackCommand,
            scanReplayGainCommand: vm.ScanTrackReplayGainCommand,
            startRadioCommand: vm.StartRadioCommand,
            snoozeCommand: vm.SnoozeForMonthCommand,
            viewAlbumCommand: vm.ViewAlbumFromTrackCommand,
            viewArtistCommand: vm.ViewArtistCommand,
            artistPhotoSource: vm.CachedArtistPhoto);

        OpenMenu(_trackMenuBuilder.Menu, owner);
        return true;
    }

    private void OnRecentAlbumContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Control owner && OpenAlbumMenu(owner))
            e.Handled = true;
    }

    private bool OpenAlbumMenu(Control owner)
    {
        // The rail's featured card sits on the page VM and carries its Album in Tag.
        var album = owner.DataContext as Album ?? owner.Tag as Album;
        if (album == null) return false;
        if (DataContext is not HomeViewModel vm) return false;

        // Push ctrl-selected albums to ViewModel so commands can operate on all of them
        vm.CtrlSelectedAlbums = MultiSelectHelper.GetSelectedData<Album>(_selectedTiles);

        if (_albumMenuBuilder == null || _albumMenuCulture != Loc.Instance.Culture.Name)
        {
            _albumMenuCulture = Loc.Instance.Culture.Name;
            _albumMenuBuilder = new AlbumContextMenuBuilder();
            _albumMenuBuilder.Build(Loc.T("LibraryAlbums.RemoveFromLibrary"), this, v2: true, removeIsDanger: true);
        }

        _albumMenuBuilder.Bind(
            album,
            playCommand: vm.PlayAlbumCommand,
            shuffleCommand: vm.ShuffleAlbumCommand,
            playNextCommand: vm.PlayNextAlbumCommand,
            addToQueueCommand: vm.AddAlbumToQueueCommand,
            addToPlaylistCommand: vm.AddAlbumToNewPlaylistCommand,
            toggleFavoritesCommand: vm.ToggleAlbumFavoritesCommand,
            openMetadataCommand: vm.OpenMetadataCommand,
            showInExplorerCommand: vm.ShowInExplorerAlbumCommand,
            removeCommand: vm.RemoveFromLibraryCommand,
            convertCommand: vm.ConvertAlbumCommand,
            scanReplayGainCommand: vm.ScanAlbumReplayGainCommand,
            snoozeCommand: vm.SnoozeAlbumForMonthCommand);
        _albumMenuBuilder.BindSendToFolder(album, vm.SendAlbumToFolderCommand); // GitHub #121
        _albumMenuBuilder.BindFindLyrics(album, vm.FindLyricsAlbumCommand); // GitHub #195
        _albumMenuBuilder.BindDiscogsGenres(album, vm.DiscogsGenresAlbumCommand); // GitHub #267

        OpenMenu(_albumMenuBuilder.Menu, owner);
        return true;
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

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPendingScrollRestore();

        if (DataContext is HomeViewModel vm)
        {
            var sv = this.FindDescendantOfType<ScrollViewer>();
            if (sv != null)
                vm.SavedScrollOffset = sv.Offset.Y;
        }

        // Reset multi-selection so it doesn't leak back when the view is revisited.
        MultiSelectHelper.ClearAlbumSelections(_selectedTiles);
        _rangeAnchor = null;
        if (DataContext is HomeViewModel selVm) selVm.CtrlSelectedAlbums = new List<Album>();

        base.OnDetachedFromVisualTree(e);
    }

    private void CancelPendingScrollRestore()
    {
        if (_pendingScrollRestore != null)
        {
            LayoutUpdated -= _pendingScrollRestore;
            _pendingScrollRestore = null;
            Opacity = 1;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (DataContext is HomeViewModel vm && vm.SavedScrollOffset > 0)
        {
            Opacity = 0;
            var targetOffset = vm.SavedScrollOffset;
            var attempts = 0;

            _pendingScrollRestore = (s, args) =>
            {
                attempts++;
                var sv = this.FindDescendantOfType<ScrollViewer>();
                if (sv == null) return;

                if (sv.Extent.Height < targetOffset && attempts < 10)
                    return;

                var clampedOffset = Math.Min(targetOffset, Math.Max(0, sv.Extent.Height - sv.Viewport.Height));
                sv.Offset = new Vector(0, clampedOffset);
                Opacity = 1;
                CancelPendingScrollRestore();
            };

            LayoutUpdated += _pendingScrollRestore;
        }
    }

    /// <summary>Tile hover dots: the same menu a right-click on the tile opens, bound
    /// afresh (the tile may still hold the shared menu from an older language or album).</summary>
    private void OnTileMoreClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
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
}
