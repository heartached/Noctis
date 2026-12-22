using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.ViewModels;
using Microsoft.Extensions.DependencyInjection;

namespace Noctis.Views;

public partial class PlaylistView : UserControl, ITrackSelectionSource
{
    private EventHandler? _pendingScrollRestore;
    // See LibrarySongsView for why this is data-tracked rather than container-tracked. A
    // playlist can list a song twice, so a row is kept as its place (PlaylistRow: the song and
    // which copy), not as the song: a click on one copy lit both (12-06).
    private readonly HashSet<PlaylistRow> _selectedRows = new();
    /// <summary>The place a Shift+click spans from: the last row clicked (GitHub #226).</summary>
    private PlaylistRow? _rangeAnchor;

    /// <summary>The selection, for window shortcuts (GitHub #131 ReplayGain): each song once.</summary>
    public IReadOnlyList<Track> GetSelectedTracks() => SelectionInOrder();

    /// <summary>Checkbox mode (Discord, Mapletic 12-05): "Select" in a row's menu.</summary>
    private readonly TrackCheckMode<PlaylistRow> _checkMode;
    private readonly CommunityToolkit.Mvvm.Input.RelayCommand<Track> _startCheckModeCommand;

    /// <summary>Arrow keys, Home / End, Page Up / Down, Enter (Discord, Luwi 12-17), by place.</summary>
    private readonly TrackListKeys<PlaylistRow> _listKeys;
    private TrackContextMenuBuilder? _menuBuilder;
    /// <summary>Culture the menu's strings were read in (they are read once, at Build).</summary>
    private string? _menuCulture;
    private ListBoxItem? _menuOwnerItem;

    // ── Drag-reorder state (pointer-tracked, liquid motion shared with the queue) ──
    private const double PlaylistDragThreshold = 6.0;
    private Point _dragStartPos;
    private bool _dragActive;
    private Track? _dragTrack;
    private int _dragSourceIndex = -1;
    /// <summary>The page rows a drag from a multi-selection carries (ascending, the grabbed one
    /// among them), lifted out together as the queue's are (LiquidReorder.SourceRows); null for
    /// a one-row drag.</summary>
    private int[]? _dragBlock;
    /// <summary>GitHub #325: how far the card reaches above the held row (the carried rows before
    /// it in the list): the card's top is the held row's top less this.</summary>
    private double _dragCardLead;
    private double _dragRowOffsetY;
    /// <summary>Last pointer during a drag, in the page scroller's coordinates (they don't scroll).</summary>
    private Point _dragPointer;
    private bool _dragFrameQueued;
    private long _dragLastFrameTicks;
    /// <summary>The edge zone of the queue's drag scroll (MainWindow.QueueBandEdge).</summary>
    private const double PlaylistDragEdge = 28.0;
    /// <summary>A plain press landed on a row of the multi-selection: selecting that row alone
    /// (what a plain click does) waits for the release, so a drag from that press carries the
    /// selection.</summary>
    private PlaylistRow? _selectOnRelease;

    public PlaylistView()
    {
        InitializeComponent();

        // The selection, the keys and checkbox mode work on the page on show (pages of 50, 12-17e).
        _checkMode = new TrackCheckMode<PlaylistRow>(() => new[] { TrackList }, _selectedRows,
            () => (DataContext as PlaylistViewModel)?.PageRows() ?? new List<PlaylistRow>(),
            () => TrackList.GetVisualDescendants().OfType<ListBoxItem>(), RowOf, BringIntoView, SyncSelectionToViewModel);
        _listKeys = new TrackListKeys<PlaylistRow>
        {
            Selected = _selectedRows,
            Count = () => (DataContext as PlaylistViewModel)?.PageTracks.Count ?? 0,
            KeyAt = i => (DataContext as PlaylistViewModel)?.PageRowAt(i),
            IndexOf = r => (DataContext as PlaylistViewModel)?.PageIndexOf(r) ?? -1,
            IsPlayingAt = i => DataContext is PlaylistViewModel v && v.IsPlayingRow(v.PageStart + i),
            GetAnchor = () => _rangeAnchor,
            SetAnchor = r => _rangeAnchor = r,
            Rows = () => TrackList.GetRealizedContainers().OfType<ListBoxItem>(),
            KeyOf = RowOf,
            Lists = () => new[] { TrackList },
            BringIntoView = KeepRowInView,
            ViewportHeight = () => Math.Max(0, PageScrollViewer.Viewport.Height - PinnedHeight),
            Play = r => (DataContext as PlaylistViewModel)?.PlayFromRow(r),
            Changed = SyncSelectionToViewModel,
            IsSuspended = () => _checkMode.IsOn,
        };
        _startCheckModeCommand = new CommunityToolkit.Mvvm.Input.RelayCommand<Track>(t =>
        {
            if (t == null || DataContext is not PlaylistViewModel vm) return;
            var row = vm.MenuRow is { } menuRow && ReferenceEquals(menuRow.Track, t) ? menuRow : new PlaylistRow(t, 0);
            _checkMode.Start(row);
            // The keys of the mode go to the window: take the keyboard back from the menu.
            MenuFocus.FocusAfterClose(_menuBuilder?.Menu, this); // the rows are not focusable
        });
        SelectionBar.AddToPlaylistRequested += OnSelectionAddToPlaylistClick;
        SelectionBar.PlayNextRequested += OnSelectionPlayNextClick;
        SelectionBar.FavoriteRequested += OnSelectionFavoriteClick;
        SelectionBar.RemoveRequested += OnSelectionRemoveClick;
        SelectionBar.DoneRequested += (_, _) => EndSelection();

        TrackList.DoubleTapped += OnTrackDoubleTapped;
        TrackList.AddHandler(PointerPressedEvent, OnTrackPointerPressed, RoutingStrategies.Tunnel);
        // A drag's moves and release once the list holds the capture (StartPlaylistDrag).
        TrackList.AddHandler(PointerMovedEvent, OnTrackListDragMoved, RoutingStrategies.Tunnel);
        TrackList.AddHandler(PointerReleasedEvent, OnTrackListDragReleased, RoutingStrategies.Tunnel);
        TrackList.AddHandler(PointerCaptureLostEvent, OnTrackListCaptureLost);
        // A click beside the rows (below the last one, the page margins) clears the selection,
        // as on the Songs page (GitHub #209).
        AddHandler(PointerPressedEvent, OnViewPointerPressed, RoutingStrategies.Tunnel);
        // Forward Ctrl+A from the window so it works without first clicking a row.
        _ = new WindowKeyForwarder(this, OnViewKeyDown);

        TrackList.ContainerPrepared += OnTrackContainerPrepared;
        TrackList.ContainerClearing += OnTrackContainerClearing;

        // Wire any containers that were realized before this subscription.
        // Without this, right-click on row padding/edges (outside the inner Grid's
        // own ContextMenu) silently does nothing because ContextRequested has no
        // listener at the ListBoxItem level.
        foreach (var container in TrackList.GetRealizedContainers())
        {
            if (container is ListBoxItem item)
                WireTrackItem(item);
        }

        DataContextChanged += OnDataContextChanged;

        // The header folds as the page scrolls (UpdateFold), and follows the page's size.
        PageScrollViewer.ScrollChanged += (_, _) => UpdateFold();
        PageScrollViewer.SizeChanged += (_, e) => ApplyPageSize(e.NewSize);
        Header.SizeChanged += (_, _) => { LayoutPicture(); UpdateFold(); };
        ListSection.SizeChanged += (_, _) => UpdateFold();
        HeaderBar.SizeChanged += (_, _) => UpdateFold();
        HeaderPicture.PropertyChanged += (_, e) => { if (e.Property == Image.SourceProperty) LayoutPicture(); };
        // Only keyboard focus moves the page (closing a pop-up gave focus back to a header button
        // and the page scrolled up to it; the artist page's GitHub #223).
        KeyboardFocusScroll.Apply(PageScrollViewer);
        _coverMenu = HeaderBackground.ContextMenu!;
        Header.RenderTransform = _headerShift;
        ColumnHeaderBar.RenderTransform = _columnShift;
        // The fades, the scrim and the pinned row follow the theme's page colour.
        this.GetResourceObservable("AppMainBackground").Subscribe(new Avalonia.Reactive.AnonymousObserver<object?>(o =>
        {
            _page = o as IBrush;
            ApplyPageColour();
        }));
    }

    // ── Design D (owner 12-17e): the header folds into its last row ──

    /// <summary>View Cover / Change Cover: the header background's menu, lent to the pinned cover.</summary>
    private readonly ContextMenu _coverMenu;
    private readonly TranslateTransform _headerShift = new();
    private readonly TranslateTransform _columnShift = new();
    private IBrush? _page;
    private readonly ArtistDetailView.PageColourBrushCache _fade = new(ArtistDetailView.HeroFadeBrush);
    private readonly ArtistDetailView.PageColourBrushCache _afterFade = new(ArtistDetailView.HeroAfterFadeBrush);
    private readonly ArtistDetailView.PageColourBrushCache _nameScrim = new(ArtistDetailView.HeroNameScrimBrush);
    private readonly ArtistDetailView.PageColourBrushCache _wallShade = new(GenreDetailView.WallShadeBrush);

    /// <summary>The page width at or under which the row's buttons sit closer, the Filter is
    /// shorter, Added folds and the margins narrow (the mockup's 1240).</summary>
    internal const double NarrowPageWidth = 1240;

    /// <summary>The page height at or under which the name is a size smaller (the mockup's 820).</summary>
    internal const double ShortPageHeight = 820;

    /// <summary>The header runs under the page's scroll bar (to the window's edge); its text and row
    /// keep clear of it by this much more at the trailing side (PageContent's right margin), so they
    /// centre on the list's column.</summary>
    internal const double HeaderScrollBarRoom = 16;

    /// <summary>The page's side margins: 40, 24 on a narrow page.</summary>
    internal static double SideMarginFor(double width) => width <= NarrowPageWidth ? 24 : 40;

    /// <summary>How far the header moves up before its last row pins: its height less that row's.</summary>
    internal double FoldTravel => Math.Max(1, Header.Bounds.Height - HeaderBar.Bounds.Height);

    /// <summary>What stays pinned over the top of the page once folded: the row and the column names.</summary>
    internal double PinnedHeight => HeaderBar.Bounds.Height + (ColumnHeaderBar.IsVisible ? ColumnHeaderBar.Bounds.Height : 0);

    /// <summary>True while the header's last row is pinned at the top.</summary>
    internal bool IsFolded { get; private set; }

    /// <summary>
    /// The fold, from the scroll offset alone: the artwork fades out over the header's travel and is
    /// gone exactly when the row pins; past that the header is moved down by as much as the page
    /// scrolled (only its row shows, at the top), and the column names stay under it until the list
    /// ends. Render transforms and an opacity only: no layout pass per scroll step. The row and the
    /// column names are painted in the page colour (opaque, a see-through page too) once pinned, so
    /// the rows pass under them.
    /// </summary>
    internal void UpdateFold()
    {
        var y = PageScrollViewer.Offset.Y;
        var travel = FoldTravel;
        HeaderArt.Opacity = 1 - Math.Clamp(y / travel, 0, 1);
        _headerShift.Y = Math.Max(0, y - travel);
        // The column names: their place in the page, held under the pinned row until the list's end.
        var columnTop = ListSection.Bounds.Y + ColumnHeaderBar.Bounds.Y;
        var columnMost = Math.Max(0, ListSection.Bounds.Height - ColumnHeaderBar.Bounds.Bottom);
        _columnShift.Y = Math.Clamp(y + HeaderBar.Bounds.Height - columnTop, 0, columnMost);
        var folded = y >= travel - 0.5;
        if (folded == IsFolded) return;
        IsFolded = folded;
        HeaderBar.Classes.Set("stuck", folded);
        PaintPinned();
    }

    /// <summary>The pinned row: the page colour, opaque (the songs pass under it); clear while the
    /// header is open, over its artwork. The column names always sit on the page colour.</summary>
    private void PaintPinned()
    {
        var solid = _page is ISolidColorBrush page ? new SolidColorBrush(Color.FromRgb(page.Color.R, page.Color.G, page.Color.B)) : null;
        HeaderBar.Background = IsFolded ? solid : null;
        ColumnHeaderBar.Background = solid;
    }

    private void ApplyPageColour()
    {
        HeaderPageFade.Background = _fade.For(_page);
        HeaderAfterFade.Background = _afterFade.For(_page);
        HeaderNameScrim.Fill = _nameScrim.For(_page);
        HeaderWallShade.Fill = _wallShade.For(_page);
        PaintPinned();
    }

    /// <summary>A narrower or shorter page: the mockup's smaller sizes (see the axaml styles).</summary>
    private void ApplyPageSize(Size size)
    {
        if (size.Width <= 0) return;
        var narrow = size.Width <= NarrowPageWidth;
        Header.Classes.Set("narrow", narrow);
        Header.Classes.Set("short", size.Height <= ShortPageHeight);
        TrackList.Classes.Set("narrow", narrow);
        PlaylistDragPreview.Classes.Set("narrow", narrow);
        ColumnHeaderRow.Classes.Set("narrow", narrow);
        Strips.Classes.Set("narrow", narrow);
        var side = SideMarginFor(size.Width);
        HeaderBar.Padding = new Thickness(side, 7, side + HeaderScrollBarRoom, 7);
        HeaderText.Margin = new Thickness(side, 24, side + HeaderScrollBarRoom, 4);
        ListSection.Margin = new Thickness(side, 0);
        Strips.Margin = new Thickness(side, 40, side, 0);
        if (SuggestedStrip.ItemsPanelRoot is Avalonia.Controls.Primitives.UniformGrid grid)
            grid.Columns = SuggestionColumnsFor(size.Width);
        UpdateFold();
    }

    /// <summary>Suggestion cards a line: three, two on a narrow page, one on the narrowest.</summary>
    internal static int SuggestionColumnsFor(double width) => width < 760 ? 1 : width <= NarrowPageWidth ? 2 : 3;

    /// <summary>One picture: as wide as the band up to 1040, at its own shape (never shorter than the
    /// band), cropped from an eighth down (the artist page's single picture,
    /// ArtistDetailView.HeroPictureCropFromTop). Its sides fade (the axaml's OpacityMask).</summary>
    internal const double PictureMaxWidth = 1040;

    private void LayoutPicture()
    {
        var band = Header.Bounds.Height;
        var full = Header.Bounds.Width;
        if (band <= 0 || full <= 0) return;
        // The ground and the blurred copy fill the band (the copy zoomed about its middle).
        HeaderOneGround.Width = HeaderOneGlow.Width = full;
        HeaderOneGround.Height = HeaderOneGlow.Height = band;
        var width = Math.Min(full, PictureMaxWidth);
        var aspect = HeaderPicture.Source is { Size: { Width: > 0, Height: > 0 } natural } ? natural.Width / natural.Height : 1;
        var height = Math.Max(band, width / aspect);
        HeaderPicture.Width = width;
        HeaderPicture.Height = height;
        Canvas.SetLeft(HeaderPicture, (full - width) / 2);
        Canvas.SetTop(HeaderPicture, -(height - band) * ArtistDetailView.HeroPictureCropFromTop);
    }

    /// <summary>Another page of songs: the selection is per page (put down), and when the list's top
    /// has scrolled away the page goes back up to it (the row pinned, the new page's first song
    /// under the column names).</summary>
    private void OnPageChanged(object? sender, EventArgs e)
    {
        EndSelection();
        _listKeys.Reset();
        _listKeys.SyncRing();
        CancelPendingScrollRestore();
        var listTop = FoldTravel;
        if (PageScrollViewer.Offset.Y > listTop) PageScrollViewer.Offset = new Vector(0, listTop);
    }

    // ── View Cover / Change Cover (the "..." menu, a right-click on the header, the pinned cover) ──

    private void OnChangeCoverClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlaylistViewModel vm) vm.ChangeCoverCommand.Execute(this);
    }

    /// <summary>The pinned row's cover: its menu opens under it (the header cover tile's click, 11-23).</summary>
    private void OnPinnedCoverClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        var menu = _coverMenu;
        // A second click closes it; a showing on the header still fading out is cut short.
        if (menu.IsOpen && ReferenceEquals(PinnedCover.ContextMenu, menu)) { menu.Close(); return; }
        MenuOpenAnimation.CloseNow(menu);
        HeaderBackground.ContextMenu = null;
        PinnedCover.ContextMenu = menu;
        menu.Placement = PlacementMode.BottomEdgeAlignedLeft;
        menu.Closed -= OnPinnedCoverMenuClosed;
        menu.Closed += OnPinnedCoverMenuClosed;
        menu.Open(PinnedCover);
    }

    private void OnPinnedCoverMenuClosed(object? sender, RoutedEventArgs e)
    {
        // A close of the header's own showing that lands late (its closing fade) is not this one.
        if (_coverMenu.IsOpen) return;
        _coverMenu.Closed -= OnPinnedCoverMenuClosed;
        PinnedCover.ContextMenu = null;
        _coverMenu.Placement = PlacementMode.Pointer;
        HeaderBackground.ContextMenu = _coverMenu;
    }

    private void OnFilterClearClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is PlaylistViewModel vm) vm.FilterText = string.Empty;
        FilterBox.Focus();
        e.Handled = true;
    }

    private void WireTrackItem(ListBoxItem item)
    {
        item.ContextRequested -= OnTrackItemContextRequested;
        item.ContextRequested += OnTrackItemContextRequested;
        item.RemoveHandler(PointerPressedEvent, OnTrackRowPointerPressed);
        item.AddHandler(PointerPressedEvent, OnTrackRowPointerPressed, RoutingStrategies.Tunnel);
        item.RemoveHandler(PointerMovedEvent, OnTrackRowPointerMoved);
        item.AddHandler(PointerMovedEvent, OnTrackRowPointerMoved, RoutingStrategies.Tunnel);
        item.RemoveHandler(PointerReleasedEvent, OnTrackRowPointerReleased);
        item.AddHandler(PointerReleasedEvent, OnTrackRowPointerReleased, RoutingStrategies.Tunnel);
    }

    private PlaylistViewModel? _observedVm;

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        // Reset shared menu so it picks up new VM commands
        _menuBuilder?.Reset();
        _menuBuilder = null;

        // Avalonia reuses this view when one playlist opens straight into another (no
        // detach fires), so drop the previous playlist's Ctrl-selection here too or its
        // songs are what the next menu action in the new playlist acts on.
        _checkMode.End();
        ClearRows();
        _listKeys.Reset();
        _listKeys.SyncRing();

        if (_observedVm != null)
        {
            _observedVm.CtrlSelectedTracks = new List<Track>();
            _observedVm.CtrlSelectedRows = new List<PlaylistRow>();
            _observedVm.Selection.Count = 0;
            _observedVm.Selection.IsCheckMode = false;
            Unobserve(_observedVm);
        }
        _observedVm = DataContext as PlaylistViewModel;
        if (_observedVm != null) Observe(_observedVm);
        StartRevealIfAsked(); // one playlist opened straight into another: no attach
    }

    private void Observe(PlaylistViewModel vm)
    {
        vm.PropertyChanged += OnVmPropertyChanged;
        vm.Tracks.CollectionChanged += OnTracksCollectionChanged;
        vm.PageTracks.CollectionChanged += OnTracksCollectionChanged;
        vm.PageChanged += OnPageChanged;
    }

    private void Unobserve(PlaylistViewModel vm)
    {
        vm.PropertyChanged -= OnVmPropertyChanged;
        vm.Tracks.CollectionChanged -= OnTracksCollectionChanged;
        vm.PageTracks.CollectionChanged -= OnTracksCollectionChanged;
        vm.PageChanged -= OnPageChanged;
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlaylistViewModel.RevealTrackId)) StartRevealIfAsked();
        if (e.PropertyName == nameof(PlaylistViewModel.PlayingCopy)) StampPlayingRows();

        // Focus + select the inline rename box once it becomes visible.
        if (e.PropertyName == nameof(PlaylistViewModel.IsRenamingName)
            && _observedVm?.IsRenamingName == true)
        {
            Dispatcher.UIThread.Post(() =>
            {
                RenameBox.Focus();
                RenameBox.SelectAll();
            }, DispatcherPriority.Render);
        }
    }

    // ── Row number + repeated-album dimming ──
    // The # cell and album-run dim depend on the row's position, which a
    // virtualized item template can't know. Containers are stamped here on
    // realize/recycle and re-stamped whenever the displayed order changes.

    private void OnTracksCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Dispatcher.UIThread.Post(RefreshAllRowVisuals, DispatcherPriority.Loaded);
        // A refill (library update, sync) keeps the places still listed; rows moved or removed
        // here change which container shows which place: paint again once they are laid out.
        if (e.Action == NotifyCollectionChangedAction.Reset && _selectedRows.Count > 0 && DataContext is PlaylistViewModel vm)
        {
            // Still listed, and on the page on show (the selection is per page).
            var listed = vm.PlacesOf(_selectedRows).Where(p => p.Index >= vm.PageStart && p.Index < vm.PageStart + vm.PageTracks.Count).ToList();
            if (listed.Count < _selectedRows.Count)
            {
                _selectedRows.IntersectWith(listed.Select(p => p.Row).ToList());
                SyncSelectionToViewModel();
            }
        }
        if (_selectedRows.Count > 0 || _checkMode.IsOn)
            Dispatcher.UIThread.Post(PaintRows, DispatcherPriority.Loaded);
    }

    // ── GitHub #74: Settings → Library → Playlist page → Album headers ──
    // The header is stamped per realized row, so a toggle flip re-stamps them all.
    private SettingsViewModel? _settingsVm;

    private static bool AlbumHeadersEnabled =>
        App.Services?.GetService<MainWindowViewModel>()?.Settings.PlaylistShowAlbumHeaders ?? true;

    private void HookSettings()
    {
        if (_settingsVm != null) return;
        _settingsVm = App.Services?.GetService<MainWindowViewModel>()?.Settings;
        if (_settingsVm != null) _settingsVm.PropertyChanged += OnSettingsPropertyChanged;
    }

    private void UnhookSettings()
    {
        if (_settingsVm != null) _settingsVm.PropertyChanged -= OnSettingsPropertyChanged;
        _settingsVm = null;
    }

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.PlaylistShowAlbumHeaders))
            Dispatcher.UIThread.Post(RefreshAllRowVisuals, DispatcherPriority.Loaded);
    }

    /// <summary>The playing row's fill on the one row that plays (a song listed twice is one
    /// Track: binding its IsNowPlaying lit both copies). Every song start comes here.</summary>
    private void StampPlayingRows()
    {
        if (DataContext is not PlaylistViewModel vm) return;
        foreach (var container in TrackList.GetRealizedContainers())
        {
            if (container is not ListBoxItem item) continue;
            var index = TrackList.IndexFromContainer(item);
            if (index < 0) continue;
            item.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("row-body"))
                ?.Classes.Set("now-playing", vm.IsPlayingRow(vm.PageStart + index));
        }
    }

    private void RefreshAllRowVisuals()
    {
        foreach (var container in TrackList.GetRealizedContainers())
            if (container is ListBoxItem item)
                UpdateRowIndexVisuals(item);
    }

    /// <param name="knownIndex">Index on the page supplied by ContainerPrepared. Pass -1 to look
    /// it up: <see cref="ItemsControl.IndexFromContainer"/> is NOT yet valid while that
    /// event is being raised, but is fine once the container is registered.</param>
    /// <returns>true when the row's template was realized and the stamp applied.</returns>
    private bool UpdateRowIndexVisuals(ListBoxItem item, int knownIndex = -1)
    {
        if (DataContext is not PlaylistViewModel vm) return false;
        var onPage = knownIndex >= 0 ? knownIndex : TrackList.IndexFromContainer(item);
        if (onPage < 0) return false;
        // The row's place in the whole (sorted, filtered) list: numbers carry on across pages.
        var index = vm.PageStart + onPage;
        if (index >= vm.Tracks.Count) return false;

        var descendants = item.GetVisualDescendants().ToList();

        var indexText = descendants.OfType<TextBlock>()
            .FirstOrDefault(t => t.Classes.Contains("row-index"));
        if (indexText != null)
            indexText.Text = (index + 1).ToString();

        var album = vm.Tracks[index].Album;
        var sameAsPrevious = index > 0
                             && !string.IsNullOrEmpty(album)
                             && string.Equals(album, vm.Tracks[index - 1].Album,
                                 StringComparison.OrdinalIgnoreCase);

        var albumBtn = descendants.OfType<Button>()
            .FirstOrDefault(b => b.Classes.Contains("album-btn"));
        // Class, not a local Opacity value: a local set beats every style, so the
        // :pointerover rule that un-dims the link could never win against it.
        albumBtn?.Classes.Set("repeat-dim", sameAsPrevious);

        // No zebra stripes since 12-17e (a hairline under each row, Border.row-line).
        var rowBody = descendants.OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("row-body"));
        rowBody?.Classes.Set("now-playing", vm.IsPlayingRow(index));

        return UpdateAlbumRunHeader(descendants, vm, index, album, isRunStart: !sameAsPrevious);
    }

    /// <summary>Shows "ALBUM · N TRACKS" above the first row of each consecutive
    /// same-album run of two or more songs, mirroring the approved mockup. Hidden while a filter is
    /// active (the filtered list no longer reflects real runs).</summary>
    /// <returns>false when the row's template has not been realized yet, so the caller
    /// can retry rather than leave the header unstamped.</returns>
    private static bool UpdateAlbumRunHeader(List<Avalonia.Visual> descendants,
        PlaylistViewModel vm, int index, string album, bool isRunStart)
    {
        var header = descendants.OfType<StackPanel>()
            .FirstOrDefault(p => p.Classes.Contains("album-run-header"));
        if (header == null) return false;

        // A run of one song gets no header (12-01): its album is in the row's Album column, and
        // a playlist of mixed songs read "ALBUM · 1 TRACK" above every row.
        var runLength = 1;
        if (isRunStart && !string.IsNullOrEmpty(album))
            while (index + runLength < vm.Tracks.Count
                   && string.Equals(vm.Tracks[index + runLength].Album, album,
                       StringComparison.OrdinalIgnoreCase))
                runLength++;

        var show = isRunStart
                   && runLength > 1
                   && !string.IsNullOrEmpty(album)
                   && string.IsNullOrWhiteSpace(vm.SearchText)
                   && AlbumHeadersEnabled;
        header.IsVisible = show;
        if (!show) return true;

        // Tighter gap for the very first header; breathing room between runs.
        header.Margin = index == 0 ? new Thickness(8, 4, 8, 6) : new Thickness(8, 18, 8, 6);

        var albumText = header.Children.OfType<TextBlock>()
            .FirstOrDefault(t => t.Classes.Contains("run-album"));
        if (albumText != null)
            albumText.Text = album.ToUpperInvariant();

        var countText = header.Children.OfType<TextBlock>()
            .FirstOrDefault(t => t.Classes.Contains("run-count"));
        if (countText != null)
            // The song count in the UI language (it read "N TRACKS" in every language; 12-13
            // "songs", as the header and the sidebar say).
            countText.Text = "·  " + Localization.Loc.Plural("Count.Songs", runLength).ToUpper(Localization.Loc.Instance.Culture);

        return true;
    }

    // ── Inline title rename ──

    private async void OnRenameBoxKeyDown(object? sender, KeyEventArgs e)
    {
        // async void: an escaped exception would crash the app.
        try
        {
            if (DataContext is not PlaylistViewModel vm) return;
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                await vm.CommitRenameAsync();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                vm.CancelRename();
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[PlaylistView] Rename failed: {ex.Message}");
        }
    }

    private async void OnRenameBoxLostFocus(object? sender, RoutedEventArgs e)
    {
        // async void: an escaped exception would crash the app.
        try
        {
            // Only commit when the edit is still active — Enter/Escape already
            // ended it before the focus moved away.
            if (DataContext is PlaylistViewModel vm && vm.IsRenamingName)
                await vm.CommitRenameAsync();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[PlaylistView] Rename failed: {ex.Message}");
        }
    }

    // ── Selection and the floating selection bar ──

    /// <summary>The place a realized row shows (null: not a row of this list).</summary>
    private PlaylistRow? RowOf(ListBoxItem item) => RowOf(item, TrackList.IndexFromContainer(item));

    /// <param name="index">The row's place on the page.</param>
    private PlaylistRow? RowOf(ListBoxItem item, int index) =>
        item.DataContext is Track && DataContext is PlaylistViewModel vm ? vm.PageRowAt(index) : null;

    /// <summary>Paints every realized row from the selection (a row's place follows its index).</summary>
    private void PaintRows()
    {
        foreach (var item in TrackList.GetVisualDescendants().OfType<ListBoxItem>())
        {
            var row = RowOf(item);
            MultiSelectHelper.SetSelectedVisual(item, row != null && _selectedRows.Contains(row));
            _checkMode.SyncCursor(item, row);
        }
    }

    private void ClearRows()
    {
        _selectedRows.Clear();
        foreach (var item in TrackList.GetVisualDescendants().OfType<ListBoxItem>())
            MultiSelectHelper.SetSelectedVisual(item, false);
    }

    /// <summary>The selected places in list order (a bulk action keeps the playlist's order).</summary>
    private List<PlaylistRow> RowsInOrder()
    {
        if (DataContext is not PlaylistViewModel vm) return _selectedRows.ToList();
        // One pass over the list (PlacesOf); a place not shown right now goes last, as before.
        var rows = vm.PlacesOf(_selectedRows).Select(p => p.Row).ToList();
        if (rows.Count < _selectedRows.Count)
        {
            var listed = new HashSet<PlaylistRow>(rows);
            rows.AddRange(_selectedRows.Where(r => !listed.Contains(r)));
        }
        return rows;
    }

    /// <summary>The selected songs in list order, each once (Add to Playlist, Play Next, Favorites).</summary>
    private List<Track> SelectionInOrder()
    {
        var seen = new HashSet<Track>(ReferenceEqualityComparer.Instance);
        return RowsInOrder().Select(r => r.Track).Where(seen.Add).ToList();
    }

    private void SyncSelectionToViewModel()
    {
        if (DataContext is not PlaylistViewModel vm) return;
        var rows = RowsInOrder();
        var seen = new HashSet<Track>(ReferenceEqualityComparer.Instance);
        vm.CtrlSelectedTracks = rows.Select(r => r.Track).Where(seen.Add).ToList();
        vm.CtrlSelectedRows = rows;
        vm.Selection.Count = _selectedRows.Count;
        vm.Selection.IsCheckMode = _checkMode.IsOn;
        _listKeys.SyncRing();
        ColumnHeaderRow.Margin = _checkMode.HeaderMargin(new Thickness(1, 0, 9, 0));
    }

    private void ClearSelectionState()
    {
        ClearRows();
        SyncSelectionToViewModel();
    }

    /// <summary>Done, Esc, the bar's clear button, or an action of the bar: leave checkbox mode
    /// and clear the selection.</summary>
    private void EndSelection()
    {
        if (_checkMode.IsOn) _checkMode.End();
        else ClearSelectionState();
    }

    private void BringIntoView(PlaylistRow row)
    {
        var index = (DataContext as PlaylistViewModel)?.PageIndexOf(row) ?? -1;
        if (index >= 0) KeepRowInView(index);
    }

    private async void OnSelectionAddToPlaylistClick(object? sender, EventArgs e)
    {
        // async void: an escaped exception would crash the app.
        try
        {
            if (DataContext is not PlaylistViewModel vm || _selectedRows.Count == 0) return;
            var tracks = SelectionInOrder();
            EndSelection();
            await vm.AddSelectionToPlaylistAsync(tracks);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[PlaylistView] Selection add-to-playlist failed: {ex.Message}");
        }
    }

    private void OnSelectionPlayNextClick(object? sender, EventArgs e)
    {
        if (DataContext is not PlaylistViewModel vm || _selectedRows.Count == 0) return;
        var tracks = SelectionInOrder();
        EndSelection();
        vm.PlaySelectionNext(tracks);
    }

    private async void OnSelectionFavoriteClick(object? sender, EventArgs e)
    {
        // async void: an escaped exception would crash the app.
        try
        {
            if (DataContext is not PlaylistViewModel vm || _selectedRows.Count == 0) return;
            var tracks = SelectionInOrder();
            EndSelection();
            await vm.AddSelectionToFavoritesAsync(tracks);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[PlaylistView] Selection favorite failed: {ex.Message}");
        }
    }

    private async void OnSelectionRemoveClick(object? sender, EventArgs e)
    {
        // async void: an escaped exception would crash the app.
        try
        {
            if (DataContext is not PlaylistViewModel vm || _selectedRows.Count == 0) return;
            var rows = RowsInOrder();
            EndSelection();
            await vm.RemoveSelectionAsync(rows);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[PlaylistView] Selection remove failed: {ex.Message}");
        }
    }

    private void OnViewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Checkbox mode ends with Done / Esc only: a stray click must not drop the checks.
        if (_selectedRows.Count > 0 && !_checkMode.IsOn && MultiSelectHelper.IsPlainBackgroundPress(e))
            ClearSelectionState();
    }

    private void OnTrackPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var source = e.Source as Control;
        while (source != null && source is not ListBoxItem)
            source = source.Parent as Control;
        if (source is not ListBoxItem item) return;
        if (DataContext is not PlaylistViewModel vm) return;
        // Places on the page on show (the selection is per page).
        var index = TrackList.IndexFromContainer(item);
        if (vm.PageRowAt(index) is not { } row) return;
        _selectOnRelease = null;

        // GitHub #226: Shift+click spans from the last clicked row, in list order (by place).
        if (MultiSelectHelper.IsRangePress(e))
        {
            e.Handled = true;
            var anchorAt = _rangeAnchor == null ? -1 : vm.PageIndexOf(_rangeAnchor);
            if (anchorAt < 0) { anchorAt = index; _rangeAnchor = row; }
            MultiSelectHelper.ForgetClickPick(_selectedRows);
            if (!e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier)) _selectedRows.Clear();
            for (var i = Math.Min(anchorAt, index); i <= Math.Max(anchorAt, index); i++)
                if (vm.PageRowAt(i) is { } spanned) _selectedRows.Add(spanned);
            PaintRows();
            _checkMode.Clicked(row);
            _listKeys.Clicked(row, index);
            SyncSelectionToViewModel();
            Focus();
            return;
        }
        var left = e.GetCurrentPoint(null).Properties.IsLeftButtonPressed;
        var primary = e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier);
        // A plain press on the row's heart, "...", links or stars is theirs: the selection stays.
        if (left && !primary && MultiSelectHelper.IsRowControlPress(e.Source)) return;
        if (left)
        {
            _rangeAnchor = row;
            _listKeys.Clicked(row, index);
        }

        // GitHub #125: this tunnel runs before the row's drag handler, and changing the
        // selection here emptied it before a drag could begin, so dragging a selected row
        // only ever moved that one row. OnTrackRowPointerReleased selects the row on a click.
        if (!_checkMode.IsOn && left && !primary
            && _selectedRows.Count > 1 && _selectedRows.Contains(row)
            && vm.CanReorder)
        {
            _selectOnRelease = row;
            return;
        }

        // A plain press selects the row alone (and is left to run on, so the ListBox tracks the
        // row a double click plays and a drag can start); Ctrl, or a press in checkbox mode,
        // toggles it (MultiSelectHelper.HandleTrackRowClickByData, by place).
        if (left)
        {
            if (!_checkMode.IsOn && !primary)
            {
                _selectedRows.Clear();
                _selectedRows.Add(row);
                MultiSelectHelper.NoteClickPick(_selectedRows, row);
                PaintRows();
            }
            else
            {
                e.Handled = true;
                MultiSelectHelper.ForgetClickPick(_selectedRows);
                if (!_selectedRows.Remove(row)) _selectedRows.Add(row);
                MultiSelectHelper.SetSelectedVisual(item, _selectedRows.Contains(row));
            }
            _checkMode.Clicked(row);
        }
        SyncSelectionToViewModel();

        if (_selectedRows.Count > 0)
            Focus();
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        // Escape during a row drag cancels it, as the queue's does (GitHub #325): the rows go back,
        // nothing moves and the selection stays. It cleared the selection and the drop still moved the rows.
        if (e.Key == Key.Escape && _dragActive)
        {
            _selectOnRelease = null;
            ResetPlaylistDragState();
            e.Handled = true;
            return;
        }

        // Checkbox mode owns Up / Down / Space / Enter / Esc (Space would play / pause).
        if (_checkMode.HandleKey(e)) return;

        if (e.Key == Key.Escape && _selectedRows.Count > 0)
        {
            ClearSelectionState();
            e.Handled = true;
            return;
        }

        if (DataContext is not PlaylistViewModel vm || vm.IsDescriptionOpen)
            return;
        if (HandleEditKey(e, vm))
        {
            e.Handled = true;
            return;
        }
        // Ctrl+A: every row of the page on show (the selection is per page, 12-17e), or none when
        // all are selected already.
        if (e.Key == Key.A && e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier))
        {
            e.Handled = true;
            var all = vm.PageRows();
            var allSelected = all.Count > 0 && all.All(_selectedRows.Contains);
            MultiSelectHelper.ForgetClickPick(_selectedRows);
            _selectedRows.Clear();
            if (!allSelected) _selectedRows.UnionWith(all);
            PaintRows();
            SyncSelectionToViewModel();
            return;
        }

        _listKeys.HandleKey(e, this);
    }

    /// <summary>The keys moved to a row (its place on the page): the page brings it into view,
    /// clear of the pinned row and column names at the top and the playback island at the bottom.</summary>
    private void KeepRowInView(int index)
    {
        TrackList.ScrollIntoView(index);
        if (TrackList.ContainerFromIndex(index) is { } row)
            TrackListKeys<PlaylistRow>.KeepClearOfIsland(PageScrollViewer, row, topInset: PinnedHeight);
    }

    // ── Delete, Undo, Redo (Discord, Luwi 12-04) ──

    internal enum EditKey { None, Remove, Undo, Redo }

    /// <summary>
    /// The playlist page's edit keys: Delete (also Backspace on macOS, the Mac "delete" key)
    /// removes the selected songs from the playlist; Ctrl+Z undoes a remove or move; Ctrl+Y and
    /// Ctrl+Shift+Z redo it (⌘ on macOS). These are fixed keys like Ctrl+A / Esc: Settings ›
    /// Shortcuts keeps them off its defaults (ShortcutDefaultsTests).
    /// </summary>
    internal static EditKey ClassifyEditKey(Key key, KeyModifiers modifiers, bool isMac)
    {
        var primary = isMac ? KeyModifiers.Meta : KeyModifiers.Control;
        if (modifiers == KeyModifiers.None && (key == Key.Delete || (isMac && key == Key.Back)))
            return EditKey.Remove;
        if (key == Key.Z && modifiers == primary) return EditKey.Undo;
        if ((key == Key.Z && modifiers == (primary | KeyModifiers.Shift)) || (key == Key.Y && modifiers == primary))
            return EditKey.Redo;
        return EditKey.None;
    }

    /// <summary>Runs an edit key. False leaves the key alone: nothing to act on (no selection,
    /// a smart playlist, nothing to undo), or the user bound that chord to a shortcut in
    /// Settings, which wins.</summary>
    private bool HandleEditKey(KeyEventArgs e, PlaylistViewModel vm)
    {
        var key = ClassifyEditKey(e.Key, e.KeyModifiers, PlatformHelper.IsMacOS);
        if (key == EditKey.None) return false;
        if (TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel { Settings.ShortcutService: { } shortcuts }
            && shortcuts.TryMatch(e) != null)
            return false;

        switch (key)
        {
            case EditKey.Remove:
                // Only a normal playlist, only its songs: never the files, never the library.
                if (!vm.IsManualPlaylist || _selectedRows.Count == 0) return false;
                var rows = RowsInOrder();
                EndSelection();
                _ = vm.RemoveRowsAsync(rows);
                return true;
            case EditKey.Undo:
                if (!vm.CanUndo) return false;
                EndSelection();
                _ = vm.UndoAsync();
                return true;
            case EditKey.Redo:
                if (!vm.CanRedo) return false;
                EndSelection();
                _ = vm.RedoAsync();
                return true;
        }
        return false;
    }

    private ContextMenu GetOrCreateContextMenu()
    {
        var culture = Noctis.Localization.Loc.Instance.Culture.Name;
        if (_menuBuilder != null && _menuCulture == culture) return _menuBuilder.Menu;
        // A live language switch while this page is open: rebuild so the menu follows it.
        if (_menuBuilder != null)
        {
            DetachMenuFromOwner();
            _menuBuilder = null;
        }

        if (DataContext is not PlaylistViewModel) return new ContextMenu();

        // v2 layout (10-09 redesign). Remove only takes the song out of this playlist (the
        // file and the library entry stay), so it is a plain row, not a red one.
        _menuBuilder = new TrackContextMenuBuilder();
        _menuCulture = culture;
        var menu = _menuBuilder.Build(Noctis.Localization.Loc.T("Playlist.Remove"), null, this, v2: true, removeIsDanger: false);
        // Owner 12-12: the Queue's "list with an ×" (take it off this list; the file stays). The
        // old list-with-a-minus read as four lines; the bin stays for deleting.
        _menuBuilder.Remove.Icon = MenuV2.LineIcon(this, "MenuLineQueueRemove");
        return menu;
    }

    private void BindContextMenuToTrack(Track track)
    {
        GetOrCreateContextMenu();
        var vm = DataContext as PlaylistViewModel;
        if (vm == null || _menuBuilder == null) return;

        _menuBuilder.Bind(
            track,
            playCommand: vm.PlayFromCommand,
            shuffleCommand: vm.ShuffleAllCommand,
            playNextCommand: vm.PlayNextCommand,
            addToQueueCommand: vm.AddToQueueCommand,
            addToPlaylistCommand: vm.AddToNewPlaylistCommand,
            toggleFavoriteCommand: vm.ToggleFavoriteCommand,
            openMetadataCommand: vm.OpenMetadataCommand,
            searchLyricsCommand: vm.SearchLyricsCommand,
            showInExplorerCommand: vm.ShowInExplorerCommand,
            removeCommand: vm.RemoveTrackCommand,
            convertCommand: vm.ConvertTracksCommand,
            scanReplayGainCommand: vm.ScanReplayGainCommand,
            startRadioCommand: vm.StartRadioCommand,
            snoozeCommand: vm.SnoozeForMonthCommand,
            rateCommand: vm.RateTrackCommand,
            fetchLyricsCommand: vm.FetchLyricsCommand,
            lyricsStudioCommand: vm.OpenLyricsStudioCommand,
            removeLyricsCommand: vm.RemoveLyricsCommand,
            sendToFolderCommand: vm.SendToFolderCommand,
            badgeCommand: vm.SetBadgeCommand,
            badgeNames: vm.BadgeNames,
            moveToAlbumCommand: vm.MoveToAlbumCommand); // GitHub #239
        // Same gate as the selection bar's Remove: smart playlists are rule-driven.
        _menuBuilder.Remove.IsVisible = vm.IsManualPlaylist;
        // Discord (Mapletic 12-05): Select starts checkbox mode with this row checked.
        _menuBuilder.Select.Command = _startCheckModeCommand;
        _menuBuilder.Select.CommandParameter = track;
        _menuBuilder.Select.IsVisible = !_checkMode.IsOn;
        // Bind settled the separators with Remove still shown; the views open the menu with
        // Open(), which never raises Opening, so settle them again here.
        MenuV2.RefreshLayout(_menuBuilder.Menu.Items);
    }

    private void DetachMenuFromOwner()
    {
        if (_menuOwnerItem != null)
        {
            _menuOwnerItem.ContextMenu = null;
            _menuOwnerItem = null;
        }
        // Also detach from any button that previously owned the menu
        if (_menuBuilder?.Menu?.Parent is Control parent)
        {
            parent.ContextMenu = null;
        }
    }

    private void OnOptionsButtonClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        if (btn.Tag is not Track track) return;
        if (DataContext is PlaylistViewModel vm)
        {
            SyncSelectionToViewModel();
            vm.MenuRow = btn.FindAncestorOfType<ListBoxItem>() is { } owner ? RowOf(owner) : null;
        }

        BindContextMenuToTrack(track);
        var menu = GetOrCreateContextMenu();

        if (menu.IsOpen) { menu.Close(); return; }

        // Detach from previous owner and attach to the button so Open() doesn't
        // throw "Cannot show ContextMenu on a different control".
        DetachMenuFromOwner();
        btn.ContextMenu = menu;
        _menuOwnerItem = null; // btn is not a ListBoxItem — track via ContextMenu directly

        menu.Placement = PlacementMode.BottomEdgeAlignedRight;
        menu.Open(btn);
        e.Handled = true;
    }

    private void OnTrackContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is ListBoxItem item)
        {
            WireTrackItem(item);
            // e.Index: IndexFromContainer is not valid yet while this event is raised.
            var row = RowOf(item, e.Index);
            MultiSelectHelper.SetSelectedVisual(item, row != null && _selectedRows.Contains(row), animate: false);
            _checkMode.SyncCursor(item, row);

            // Stamp BEFORE the row is first measured. The album-run header changes the
            // row's height, so deciding it a dispatcher cycle later (this used to post
            // at DispatcherPriority.Loaded) re-heights a row that was already drawn and
            // shoves every row below it — measured at 29px of content movement on 68 of
            // 149 scroll steps, which is the scroll stutter. See
            // PlaylistRowStampGeometryTests.ContentJump_AcrossHeaderModes.
            //
            // Template children genuinely don't exist at prepare time, so realize them
            // up front. e.Index is authoritative here: IndexFromContainer is not yet
            // valid while this event is being raised.
            item.ApplyTemplate();
            item.Presenter?.UpdateChild();
            if (!UpdateRowIndexVisuals(item, e.Index))
            {
                // Template still not realized — fall back to the old timing so a row
                // can never end up unstamped (stale index/zebra/run header).
                Dispatcher.UIThread.Post(
                    () => UpdateRowIndexVisuals(item, e.Index), DispatcherPriority.Loaded);
            }
        }
    }

    private void OnTrackContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (e.Container is ListBoxItem item)
        {
            item.ContextRequested -= OnTrackItemContextRequested;
            item.ContextMenu = null;
            MultiSelectHelper.SetSelectedVisual(item, false, animate: false);
            item.RemoveHandler(PointerPressedEvent, OnTrackRowPointerPressed);
            item.RemoveHandler(PointerMovedEvent, OnTrackRowPointerMoved);
            item.RemoveHandler(PointerReleasedEvent, OnTrackRowPointerReleased);
        }
    }

    /// <summary>
    /// Gives the row title an explicit width budget so it can ellipsize.
    ///
    /// The title cell packs title + explicit badge + NEW badge into Auto columns so the
    /// badges hug the end of the title. Auto measures with infinite width, so the title
    /// would otherwise report its full text width and paint over the Album column
    /// (issue #30). Same approach as LibrarySongsView.OnTitleCellLayoutUpdated: hand the
    /// title whatever the cell has left once the visible badges have taken their share.
    /// </summary>
    /// <summary>Child lookups for <see cref="OnTitleCellLayoutUpdated"/>, resolved once
    /// per cell and stashed in Tag: LayoutUpdated fires after EVERY window layout pass,
    /// and a template cell's children never change (recycling reuses the same Grid).</summary>
    private sealed record TitleCellChildren(TextBlock Title, Control[] Badges);

    private static void OnTitleCellLayoutUpdated(object? sender, EventArgs e)
    {
        if (sender is not Grid titleCell)
            return;

        if (titleCell.Tag is not TitleCellChildren children)
        {
            var title = titleCell.Children.OfType<TextBlock>().FirstOrDefault();
            if (title == null)
                return;

            // Every other child of this cell is a badge (a LazyCell: built when it first shows).
            children = new TitleCellChildren(title, titleCell.Children.Where(c => c != title).ToArray());
            titleCell.Tag = children;
        }

        // Each badge reserves its own width (plus margin) from the title's budget
        // only while it is actually shown.
        var reservedWidth = 0.0;
        foreach (var badge in children.Badges)
        {
            if (!badge.IsVisible)
                continue;
            var width = badge.Bounds.Width > 0 ? badge.Bounds.Width : badge.DesiredSize.Width;
            reservedWidth += width + badge.Margin.Left + badge.Margin.Right;
        }

        var maxTitleWidth = Math.Max(0, titleCell.Bounds.Width - reservedWidth);
        // Threshold keeps this from re-entering layout forever on sub-pixel churn.
        if (Math.Abs(children.Title.MaxWidth - maxTitleWidth) > 0.5)
            children.Title.MaxWidth = maxTitleWidth;
    }

    private void OnTrackItemContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not ListBoxItem item) return;
        if (item.DataContext is not Track track) return;
        if (DataContext is PlaylistViewModel vm)
        {
            SyncSelectionToViewModel();
            vm.MenuRow = RowOf(item);
        }

        BindContextMenuToTrack(track);
        var menu = GetOrCreateContextMenu();
        MenuOpenAnimation.CloseNow(menu);

        DetachMenuFromOwner();
        _menuOwnerItem = item;
        item.ContextMenu = menu;
        menu.Placement = PlacementMode.Pointer;
        menu.Open(item);
        e.Handled = true;
    }

    /// <summary>The row's play button: from this row's place (a song listed twice played from
    /// its first copy).</summary>
    private void OnRowPlayButtonClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: Track track } button || DataContext is not PlaylistViewModel vm) return;
        if (button.FindAncestorOfType<ListBoxItem>() is { } item && RowOf(item) is { } row)
            vm.PlayFromRow(row);
        else
            vm.PlayFromCommand.Execute(track);
        e.Handled = true;
    }

    private void OnTrackDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Ignore double-taps on the 3-dot options button — it should only open the menu
        if (e.Source is Control source && source.FindAncestorOfType<Button>() != null)
            return;
        // In checkbox mode a click checks a row: a quick second one must not play it.
        if (_checkMode.IsOn) return;
        if (DataContext is not PlaylistViewModel vm) return;
        // By place: the second copy of a song listed twice plays from its own row.
        if (vm.PageRowAt(TrackList.SelectedIndex) is { } row)
            vm.PlayFromRow(row);
    }

    // ── Drag-reorder handlers (pointer-tracked, same liquid motion as the queue) ──
    //
    // The dragged row is rendered as a floating card (#PlaylistDragPreview) that lifts and
    // springs after the pointer; its own slot stays empty and the rows in between slide
    // apart to open a gap where it will land (LiquidReorder). On release the card glides
    // into the gap and then vm.MoveTrack / vm.MoveTracks commits. No DragDrop.DoDragDrop.

    private LiquidReorder? _liquid;

    private LiquidReorder? Liquid
    {
        get
        {
            if (_liquid != null) return _liquid;
            var preview = this.FindControl<Border>("PlaylistDragPreview");
            if (preview == null) return null;
            return _liquid = new LiquidReorder(this, TrackList, preview, () =>
            {
                preview.DataContext = null;
                ClearPlaylistDragCardRows();
            });
        }
    }

    /// <summary>A row's slot is its body: rows that open an album run also carry the run
    /// header above the body, which must not count toward where the card lands.</summary>
    private static Rect RowBodySlot(Control container)
    {
        var body = container.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("row-body"));
        if (body?.TranslatePoint(new Point(0, 0), container) is not { } p)
            return new Rect(0, 0, container.Bounds.Width, container.Bounds.Height);
        return new Rect(0, p.Y, body.Bounds.Width, body.Bounds.Height);
    }

    /// <summary>How far the rows between the lifted row and its target slide: the room one row
    /// takes in the list (its container, chrome included), without an album-run header above its
    /// body. The body alone was 2 DIPs short of the rows' spacing, so the rows that made room
    /// stopped 2 DIPs off their new places and jumped there when the drop committed.</summary>
    private static double RowPitch(Control container)
    {
        var header = container.GetVisualDescendants().OfType<StackPanel>()
            .FirstOrDefault(p => p.Classes.Contains("album-run-header"));
        var headerRoom = header is { IsVisible: true } ? header.Bounds.Height + header.Margin.Top + header.Margin.Bottom : 0;
        return container.Bounds.Height - headerRoom;
    }

    private void OnTrackRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not ListBoxItem item) return;
        if (!e.GetCurrentPoint(item).Properties.IsLeftButtonPressed) return;
        if (DataContext is not PlaylistViewModel vm) return;
        if (vm.IsSmartPlaylist) return;
        // Checkbox mode: a press checks the row; nothing is dragged.
        if (_checkMode.IsOn) return;
        // No reordering while a search filter is active: indexes refer to the
        // filtered view, and persisting from it would drop the hidden tracks.
        if (!string.IsNullOrWhiteSpace(vm.SearchText)) return;
        // No reordering while a non-Manual sort is active (displayed order != saved order).
        if (vm.SortMode != PlaylistSortMode.Manual) return;
        if (item.DataContext is not Track track) return;

        // A new press lands before the last drop's glide finished: commit it now.
        Liquid?.FinishNow();

        _dragTrack = track;
        // The pressed row's own position: IndexOf found the first copy of a song listed twice.
        _dragSourceIndex = TrackList.IndexFromContainer(item);
        // Grab offset measured from the row BODY, which is what the card mirrors.
        _dragRowOffsetY = e.GetPosition(item).Y - RowBodySlot(item).Y;
        _dragStartPos = e.GetPosition(this);
        _dragActive = false;
    }

    /// <summary>Moves on the pressed row until the drag starts; from then on the list holds the
    /// capture and its moves go to <see cref="OnTrackListDragMoved"/>.</summary>
    private void OnTrackRowPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragActive || _dragTrack == null || Liquid is not { IsSettling: false } liquid) return;
        if (sender is not ListBoxItem item) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var pos = e.GetPosition(this);
        if (Math.Abs(pos.X - _dragStartPos.X) < PlaylistDragThreshold &&
            Math.Abs(pos.Y - _dragStartPos.Y) < PlaylistDragThreshold)
            return;

        StartPlaylistDrag(item, e, liquid);
        PlaylistDragMoved(e, liquid);
    }

    /// <summary>Moves while the drag runs. The list holds the capture (StartPlaylistDrag), as the
    /// queue's does, so they keep coming when the pointer leaves the row, or the row its container
    /// (the edge scroll recycles the rows).</summary>
    private void OnTrackListDragMoved(object? sender, PointerEventArgs e)
    {
        if (!_dragActive || _dragTrack == null || Liquid is not { IsDragging: true } liquid) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        PlaylistDragMoved(e, liquid);
    }

    private void PlaylistDragMoved(PointerEventArgs e, LiquidReorder liquid)
    {
        _dragPointer = e.GetPosition(PageScrollViewer);
        UpdatePlaylistDragTarget(liquid);
        PlaylistDragFrameRequest();
    }

    /// <summary>The card under the pointer and the drop index from the rows as laid out now; re-read
    /// on every move and edge-scroll step (the page moved the rows under a pointer held still).</summary>
    private void UpdatePlaylistDragTarget(LiquidReorder liquid)
    {
        if (PageScrollViewer.TranslatePoint(_dragPointer, TrackListWrapper) is not { } pointer) return;
        var cardTop = pointer.Y - _dragRowOffsetY;
        liquid.MoveCardTo(cardTop - _dragCardLead);
        var target = LiquidReorder.NearestSlot(TrackList, TrackListWrapper, cardTop + liquid.Pitch / 2, RowBodySlot);
        if (target >= 0) liquid.TargetIndex = PlaylistDropIndex(target);
    }

    private void OnTrackListDragReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_dragActive) return;
        _selectOnRelease = null;
        BeginPlaylistSettle();
        e.Pointer.Capture(null);
        e.Handled = true;
    }

    private void OnTrackListCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!ReferenceEquals(e.Source, sender) || !_dragActive) return;
        // Releasing the capture on drop raises this too; the glide owns cleanup then.
        if (Liquid is { IsSettling: true }) return;
        // Otherwise lost capture is a cancel: restore visuals without performing the move.
        ResetPlaylistDragState();
    }

    private void PlaylistDragFrameRequest()
    {
        if (!_dragActive || _dragFrameQueued || TopLevel.GetTopLevel(this) is not { } top) return;
        _dragFrameQueued = true;
        _dragLastFrameTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        top.RequestAnimationFrame(PlaylistDragFrame);
    }

    /// <summary>
    /// The queue's edge scroll (QueueBandAutoScroll: faster the deeper the pointer is; it stops with
    /// the drag), on the page's scroller: while the card is held near the top of the rows on show
    /// (under the pinned row and the column names) or their bottom (over the playback island). It
    /// scrolls only over the list (not up into the header nor down past the page's last row), the
    /// card moves with the page so it stays under the pointer, and the drop index is re-read off the
    /// rows at the new offset (a row scrolled in may be a recycled container; LiquidReorder hides
    /// and moves the rows by index every frame).
    /// </summary>
    private void PlaylistDragFrame(TimeSpan _)
    {
        _dragFrameQueued = false;
        if (!_dragActive || _liquid is not { IsDragging: true } liquid || TopLevel.GetTopLevel(this) is not { } top) return;

        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        // Real elapsed time, clamped so a stalled UI thread can't produce one giant jump.
        var dt = Math.Min((now - _dragLastFrameTicks) / (double)System.Diagnostics.Stopwatch.Frequency, 0.1);
        _dragLastFrameTicks = now;
        var viewer = PageScrollViewer;
        var rowsTop = PinnedHeight;
        var rowsBottom = viewer.Viewport.Height - TrackListKeys<PlaylistRow>.BottomInset;
        var delta = QueueBandAutoScroll.Step(_dragPointer.Y - rowsTop, Math.Max(0, rowsBottom - rowsTop), PlaylistDragEdge, dt);
        if (delta != 0 && TrackListWrapper.TranslatePoint(default, PageContent) is { } listAt)
        {
            var offset = viewer.Offset.Y;
            var least = Math.Min(offset, listAt.Y - rowsTop);
            var most = Math.Max(offset, Math.Min(listAt.Y + TrackListWrapper.Bounds.Height - rowsBottom,
                viewer.Extent.Height - viewer.Viewport.Height));
            var next = Math.Clamp(offset + delta, least, most);
            if (Math.Abs(next - offset) > 0.01)
            {
                viewer.Offset = viewer.Offset.WithY(next);
                // Realize/arrange the rows at the new offset before measuring off them.
                TrackList.UpdateLayout();
                liquid.ShiftCard(viewer.Offset.Y - offset);
                UpdatePlaylistDragTarget(liquid);
            }
        }
        _dragFrameQueued = true;
        top.RequestAnimationFrame(PlaylistDragFrame);
    }

    /// <summary>The page rows a drag from <paramref name="source"/> carries (ascending): the
    /// selection when the grabbed row is one of several selected rows (the selection is per page),
    /// else null (its row alone).</summary>
    private int[]? PlaylistDragBlock(PlaylistViewModel vm, int source)
    {
        if (_selectedRows.Count < 2 || vm.PageRowAt(source) is not { } dragged || !_selectedRows.Contains(dragged))
            return null;
        var start = vm.PageStart;
        var rows = vm.PlacesOf(_selectedRows).Select(p => p.Index - start)
            .Where(i => i >= 0 && i < vm.PageTracks.Count).ToArray();
        return rows.Length > 1 && Array.IndexOf(rows, source) >= 0 ? rows : null;
    }

    /// <summary>The drop index for the card over page row <paramref name="slot"/>: that row, or for
    /// a carried block where its first row lands so the grabbed row sits under the card (the
    /// queue's rule, in the list without the block).</summary>
    private int PlaylistDropIndex(int slot)
    {
        if (_dragBlock is not { } block) return slot;
        var rank = Math.Max(0, Array.IndexOf(block, _dragSourceIndex));
        var count = (DataContext as PlaylistViewModel)?.PageTracks.Count ?? 0;
        return Math.Clamp(slot - rank, 0, Math.Max(0, count - block.Length));
    }

    private void OnTrackRowPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        // Only a drag took the capture (StartPlaylistDrag). This handler tunnels, so on a
        // plain click it runs BEFORE the row's buttons see the release: dropping the
        // capture there reset the pressed Button and its Click never fired, killing the
        // artist/album links, heart, art play and "..." menu (Discord Luwi 2026-10-03).
        var selectOnly = _selectOnRelease;
        _selectOnRelease = null;
        if (_dragActive)
        {
            BeginPlaylistSettle();
            e.Pointer.Capture(null);
        }
        else
        {
            ResetPlaylistDragState();
            if (selectOnly != null)
            {
                _selectedRows.Clear();
                _selectedRows.Add(selectOnly);
                MultiSelectHelper.NoteClickPick(_selectedRows, selectOnly);
                PaintRows();
                SyncSelectionToViewModel();
            }
        }
    }

    private void StartPlaylistDrag(ListBoxItem rowItem, PointerEventArgs e, LiquidReorder liquid)
    {
        _dragActive = true;
        // The list, not the row: the edge scroll parks and re-binds rows, the grabbed one too.
        e.Pointer.Capture(TrackList);

        var preview = this.FindControl<Border>("PlaylistDragPreview");
        if (preview == null || _dragTrack == null) return;
        preview.DataContext = _dragTrack;
        // GitHub #74: a row of a multi-selection carries the selection; the rows are lifted out
        // together (all their slots empty) and the others close up around one gap the block's size.
        _dragBlock = DataContext is PlaylistViewModel vm ? PlaylistDragBlock(vm, _dragSourceIndex) : null;
        var carried = _dragBlock?.Length ?? 1;
        PlaylistDragCount.IsVisible = carried > 1;
        PlaylistDragCountText.Text = carried > 1 ? Noctis.Localization.Loc.Plural("Playlist.DragCount", carried) : null;

        var body = RowBodySlot(rowItem);
        liquid.Pitch = RowPitch(rowItem);
        _dragCardLead = FillPlaylistDragCard(preview, body.Height, liquid.Pitch);
        liquid.SourceIndex = _dragSourceIndex;
        liquid.SourceRows = _dragBlock;
        // Before the first move the block keeps its place (contiguous rows don't shift).
        liquid.TargetIndex = PlaylistDropIndex(_dragSourceIndex);
        // Start exactly over the grabbed row's body so the lift reads as the row rising.
        var rowTop = rowItem.TranslatePoint(new Point(0, body.Y), TrackListWrapper)?.Y
                     ?? e.GetPosition(TrackListWrapper).Y - _dragRowOffsetY;
        liquid.Begin(rowTop - _dragCardLead);
    }

    /// <summary>
    /// The card is the row lifted: exactly the row's height (its cells are the row's). GitHub #325:
    /// with a selection it carries every row of the block, in list order, stacked at the list's row
    /// pitch, so each song sits over its own slot of the gap (only the held row showed, the rest of
    /// the gap read as empty space). Rows farther from the held one than the page is tall are left
    /// out, as on the queue's card. Returns how far the card reaches above the held row.
    /// </summary>
    private double FillPlaylistDragCard(Border preview, double bodyHeight, double pitch)
    {
        ClearPlaylistDragCardRows();
        var slot = Math.Max(0, bodyHeight - preview.Padding.Top - preview.Padding.Bottom);
        var rowHeight = Math.Max(0, slot - PlaylistDragRow.Margin.Top - PlaylistDragRow.Margin.Bottom);
        PlaylistDragRow.Height = rowHeight;
        preview.Height = bodyHeight;
        if (_dragBlock is not { } block || pitch <= 0 || DataContext is not PlaylistViewModel vm
            || preview.Resources["PlaylistDragCardRow"] is not Avalonia.Controls.Templates.IDataTemplate template)
            return 0;
        var rank = Array.IndexOf(block, _dragSourceIndex);
        if (rank < 0) return 0;
        PlaylistDragRows.Spacing = Math.Max(0, pitch - slot);
        var reach = (int)Math.Ceiling(PageScrollViewer.Viewport.Height / pitch) + 1;
        var first = Math.Max(0, rank - reach);
        var last = Math.Min(block.Length - 1, rank + reach);
        for (var k = first; k <= last; k++)
        {
            if (k == rank) continue;
            var song = vm.PageTracks[block[k]];
            if (template.Build(song) is not { } row) continue;
            row.DataContext = song;
            row.Height = rowHeight;
            if (k < rank) PlaylistDragRows.Children.Insert(k - first, row);
            else PlaylistDragRows.Children.Add(row);
        }
        preview.Height = bodyHeight + (last - first) * pitch;
        return (rank - first) * pitch;
    }

    /// <summary>Takes the carried rows off the card, leaving the held row.</summary>
    private void ClearPlaylistDragCardRows()
    {
        for (var i = PlaylistDragRows.Children.Count - 1; i >= 0; i--)
            if (!ReferenceEquals(PlaylistDragRows.Children[i], PlaylistDragRow)) PlaylistDragRows.Children.RemoveAt(i);
    }

    /// <summary>Release: glide the card into the open gap; the move commits when it lands.</summary>
    private void BeginPlaylistSettle()
    {
        if (DataContext is not PlaylistViewModel vm || _dragTrack == null || Liquid is not { } liquid)
        {
            ResetPlaylistDragState();
            return;
        }

        // Places on the page (the rows the list shows): a drag moves a song within its page, and
        // the move is written at its place in the whole list (PageStart on).
        var track = _dragTrack;
        var from = _dragSourceIndex;
        if (from < 0 || from >= vm.PageTracks.Count || !ReferenceEquals(vm.PageTracks[from], track) || liquid.TargetIndex < 0)
        {
            ResetPlaylistDragState();
            return;
        }
        var start = vm.PageStart;
        int to, insertIndex, landingRow;
        List<int>? block = null;
        if (_dragBlock is { } rows)
        {
            // GitHub #74: the carried selection, by place. TargetIndex is where its first row lands
            // in the list without it; MoveRows takes an INSERTION index in the current rows, so it
            // is mapped back (the queue's MoveQueueRows contract).
            var blockAt = Math.Clamp(liquid.TargetIndex, 0, Math.Max(0, vm.PageTracks.Count - rows.Length));
            liquid.SourceRows = rows;
            liquid.TargetIndex = blockAt;
            insertIndex = start + LiquidReorder.InsertIndexFor(rows, blockAt);
            // The card is the grabbed row: it lands at its own place in the block.
            landingRow = blockAt + Math.Max(0, Array.IndexOf(rows, from));
            to = blockAt;
            block = rows.Select(i => start + i).ToList();
        }
        else
        {
            to = Math.Clamp(liquid.TargetIndex, 0, Math.Max(0, vm.PageTracks.Count - 1));
            liquid.SourceRows = null;
            liquid.TargetIndex = to;
            insertIndex = start + to;
            landingRow = to;
        }
        liquid.SourceIndex = from;

        // GitHub #325: the card reaches above the held row by the carried rows before it.
        var landing = LiquidReorder.SlotTop(TrackList, landingRow, TrackListWrapper, RowBodySlot) is { } top
            ? top - _dragCardLead
            : liquid.CardY;
        _dragActive = false;
        _dragTrack = null;
        _dragSourceIndex = -1;
        _dragBlock = null;
        liquid.Settle(landing, () => _ = CommitPlaylistMoveAsync(vm, track, start + from, start + to, block, insertIndex));
    }

    private async System.Threading.Tasks.Task CommitPlaylistMoveAsync(
        PlaylistViewModel vm, Track track, int from, int to, List<int>? block, int insertIndex)
    {
        try
        {
            // The selected places by position before the move, to follow them after it (a copy
            // of a song listed twice may pass the other copy, which renumbers the copies).
            var selectedAt = vm.PlacesOf(_selectedRows).Select(p => p.Index).ToList();
            Func<int, int>? moved = null;
            if (block != null)
            {
                if (await vm.MoveRows(block, insertIndex) is { } map) moved = i => map[i];
            }
            else if (from != to && from < vm.Tracks.Count && ReferenceEquals(vm.Tracks[from], track))
            {
                await vm.MoveTrack(from, to);
                moved = i => PlaylistViewModel.MovedIndex(i, from, to);
            }
            if (moved == null || selectedAt.Count == 0 || !ReferenceEquals(DataContext, vm)) return;
            _selectedRows.Clear();
            foreach (var i in selectedAt)
                if (vm.RowAt(moved(i)) is { } row) _selectedRows.Add(row);
            PaintRows();
            SyncSelectionToViewModel();
        }
        catch (Exception ex)
        {
            // Fire-and-forget from the animation frame: an escaped exception would be lost.
            System.Diagnostics.Debug.WriteLine($"[PlaylistView] Drop commit failed: {ex.Message}");
        }
    }

    private void ResetPlaylistDragState()
    {
        Liquid?.Cancel();
        _dragActive = false;
        _dragTrack = null;
        _dragSourceIndex = -1;
        _dragBlock = null;
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPendingScrollRestore();
        _cancelReveal?.Invoke();
        _cancelReveal = null;
        ResetPlaylistDragState();
        UnhookSettings();

        // Unsubscribe VM events: DataContextChanged never fires for a view the
        // presenter discards, so these would pin the view alive via a VM that
        // navigation history retains.
        if (_observedVm != null)
        {
            Unobserve(_observedVm);
            _observedVm = null;
        }

        if (DataContext is PlaylistViewModel vm)
            vm.SavedScrollOffset = PageScrollViewer.Offset.Y;

        // Reset multi-selection so it doesn't leak back when the view is revisited.
        _checkMode.End();
        _selectedRows.Clear();
        _listKeys.Reset();
        _listKeys.SyncRing();
        foreach (var child in TrackList.GetVisualDescendants())
            if (child is ListBoxItem li) MultiSelectHelper.SetSelectedVisual(li, false, animate: false);
        if (DataContext is PlaylistViewModel selVm)
        {
            selVm.CtrlSelectedTracks = new List<Track>();
            selVm.CtrlSelectedRows = new List<PlaylistRow>();
            selVm.Selection.Count = 0;
            selVm.Selection.IsCheckMode = false;
        }

        Localization.Loc.Instance.CultureChanged -= OnCultureChanged;
        base.OnDetachedFromVisualTree(e);
    }

    private void CancelPendingScrollRestore()
    {
        if (_pendingScrollRestore != null)
        {
            PageScrollViewer.LayoutUpdated -= _pendingScrollRestore;
            _pendingScrollRestore = null;
        }
    }

    // ── "Playing from …" (Discord 11-24, sina): the page was opened for the playing song ──

    /// <summary>Room the floating island takes at the list's bottom (as the album page).</summary>
    private const double RevealBottomInset = 82;
    private Action? _cancelReveal;

    /// <summary>Glides the list to <see cref="PlaylistViewModel.RevealTrackId"/>'s row and
    /// washes it (RowReveal.RevealInList), once; the scroll restore gives way to it.</summary>
    private void StartRevealIfAsked()
    {
        if (_observedVm?.RevealTrackId is not { } id || VisualRoot == null) return;
        _observedVm.RevealTrackId = null;
        CancelPendingScrollRestore();
        _cancelReveal?.Invoke();
        // The song's page first (pages of 50); the page scrolls, not the list.
        var at = -1;
        for (var i = 0; i < _observedVm.Tracks.Count && at < 0; i++)
            if (_observedVm.Tracks[i].Id == id) at = i;
        if (at >= 0 && (at < _observedVm.PageStart || at >= _observedVm.PageStart + _observedVm.PageTracks.Count))
            _observedVm.ShowPageOfIndex(at);
        _cancelReveal = RowReveal.RevealInList(TrackList, id, RevealBottomInset, PageScrollViewer);
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
        // The language can be set off the UI thread (the artist page's rule).
        if (!CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnCultureChanged(sender, e));
            return;
        }
        (DataContext as PlaylistViewModel)?.RefreshLocalizedTexts();
        RefreshAllRowVisuals(); // the album-run headers' track counts
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HookSettings();
        // The header length is written in the UI language: re-read it after a switch made while
        // the playlist was away, and on a switch while it is up.
        (DataContext as PlaylistViewModel)?.RefreshLocalizedTexts();
        Localization.Loc.Instance.CultureChanged += OnCultureChanged;

        // Re-subscribe on re-attach (detach unsubscribed; DataContextChanged
        // won't fire again when the DataContext is unchanged).
        if (_observedVm == null && DataContext is PlaylistViewModel observed)
        {
            _observedVm = observed;
            Observe(_observedVm);
        }

        if (DataContext is PlaylistViewModel vm && vm.SavedScrollOffset > 0)
        {
            var targetOffset = vm.SavedScrollOffset;
            var attempts = 0;
            _pendingScrollRestore = (s, args) =>
            {
                attempts++;
                var sv = PageScrollViewer;
                var max = Math.Max(0, sv.Extent.Height - sv.Viewport.Height);
                // The rows realize as they come into view: wait for the page to be tall enough,
                // but never forever (the artist page's restore).
                if (max < targetOffset && attempts < 12)
                {
                    if (max > sv.Offset.Y) sv.Offset = new Vector(0, Math.Min(max, sv.Offset.Y + sv.Viewport.Height));
                    return;
                }
                sv.Offset = new Vector(0, Math.Min(targetOffset, max));
                CancelPendingScrollRestore();
            };

            PageScrollViewer.LayoutUpdated += _pendingScrollRestore;
        }
        StartRevealIfAsked();
    }

}
