using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Views;

public partial class LibrarySongsView : UserControl, ITrackSelectionSource
{
    private LibrarySongsViewModel? _vm;
    private EventHandler? _pendingScrollRestore;
    /// <summary>The VM FilterKey the list last reset its scroll for (see OnFilteredTracksChanged).</summary>
    private string? _scrollResetFilterKey;
    // Track selection by the Track itself (not the ListBoxItem container) so
    // virtualization-driven container recycling doesn't drag the visual
    // ctrl-selected class onto a different track when the user scrolls or
    // tabs back to the page. See MultiSelectHelper's "Data-tracked variants".
    private readonly HashSet<Track> _selectedTracks = new();
    /// <summary>The song a Shift+click spans from: the last row clicked (GitHub #226).</summary>
    private Track? _rangeAnchor;
    private DateTime _lastScrollUtc;

    /// <summary>Rows selected or a scroll in the last moment: the list must hold still. One
    /// selected row does not count: a plain click selects a row now (Discord, Luwi 12-04), and
    /// every click would have held the Plays re-rank back until the selection was cleared.</summary>
    private bool IsUserBusy() =>
        _selectedTracks.Count > 1 || _checkMode.IsOn || DateTime.UtcNow - _lastScrollUtc < TimeSpan.FromSeconds(1.5);

    /// <summary>The selection, for window shortcuts (GitHub #131 ReplayGain).</summary>
    public IReadOnlyList<Track> GetSelectedTracks() => _selectedTracks.ToList();

    /// <summary>Checkbox mode (Discord, Mapletic 12-05): "Select" in a row's menu.</summary>
    private readonly TrackCheckMode _checkMode;
    private readonly CommunityToolkit.Mvvm.Input.RelayCommand<Track> _startCheckModeCommand;

    /// <summary>Arrow keys, Home / End, Page Up / Down, Enter (Discord, Luwi 12-17).</summary>
    private readonly TrackListKeys<Track> _listKeys;

    /// <summary>The list's songs as shown (no copy).</summary>
    private IList<Track>? ShownTracks => TrackList.ItemsSource as IList<Track>;

    /// <summary>A drag from a selected row carries the selection, in list order.</summary>
    public IReadOnlyList<Track>? GetDragSelection(Control dragged, object? payload) =>
        TrackSelection.DragSelection(payload, _selectedTracks, TrackList.ItemsSource);
    private TrackContextMenuBuilder? _menuBuilder;
    /// <summary>Culture the menu's strings were read in (they are read once, at Build).</summary>
    private string? _menuCulture;
    private ListBoxItem? _menuOwnerItem;

    /// <summary>The list's columns (GitHub #151), shared by the header and every row.</summary>
    internal ColumnLayout Columns { get; } = LibraryColumns.CreateSongs();
    private IDisposable? _columnsBinding;

    public LibrarySongsView()
    {
        InitializeComponent();
        // Inherited by the header and every row's ColumnsPanel.
        ColumnsPanel.SetLayout(this, Columns);

        _checkMode = new TrackCheckMode(() => new[] { TrackList }, _selectedTracks,
            () => MultiSelectHelper.ItemsOf<Track>(TrackList),
            () => TrackList.GetVisualDescendants().OfType<ListBoxItem>(), BringIntoView, SyncSelection);
        _listKeys = new TrackListKeys<Track>
        {
            Selected = _selectedTracks,
            Count = () => ShownTracks?.Count ?? 0,
            KeyAt = i => ShownTracks is { } shown && i >= 0 && i < shown.Count ? shown[i] : null,
            IndexOf = t => ShownTracks?.IndexOf(t) ?? -1,
            IsPlayingAt = i => ShownTracks is { } shown && shown[i].IsNowPlaying,
            GetAnchor = () => _rangeAnchor,
            SetAnchor = t => _rangeAnchor = t,
            Rows = () => TrackList.GetRealizedContainers().OfType<ListBoxItem>(),
            KeyOf = row => row.DataContext as Track,
            Lists = () => new[] { TrackList },
            BringIntoView = KeepRowInView,
            ViewportHeight = () => TrackList.Scroll?.Viewport.Height ?? TrackList.Bounds.Height,
            Play = t => (DataContext as LibrarySongsViewModel)?.PlayFromHereCommand.Execute(t),
            Changed = SyncSelection,
            IsSuspended = () => _checkMode.IsOn,
        };
        _startCheckModeCommand = new CommunityToolkit.Mvvm.Input.RelayCommand<Track>(t =>
        {
            if (t == null) return;
            _checkMode.Start(t);
            // The keys of the mode go to the window: take the keyboard back from the menu.
            MenuFocus.FocusAfterClose(_menuBuilder?.Menu, this); // the rows are not focusable
        });
        SelectionBar.AddToPlaylistRequested += async (_, _) => await RunBarAction(vm => vm.AddSelectionToPlaylistAsync);
        SelectionBar.PlayNextRequested += async (_, _) => await RunBarAction(vm => t => { vm.PlaySelectionNext(t); return Task.CompletedTask; });
        SelectionBar.FavoriteRequested += async (_, _) => await RunBarAction(vm => vm.AddSelectionToFavoritesAsync);
        SelectionBar.DoneRequested += (_, _) => EndSelection();

        // Double-click to play from here
        TrackList.DoubleTapped += OnTrackDoubleTapped;
        TrackList.AddHandler(PointerPressedEvent, OnTrackPointerPressed, RoutingStrategies.Tunnel);
        // GitHub #209: a click beside the rows (below the last one, the page margins) clears
        // the selection, as in the queue.
        AddHandler(PointerPressedEvent, OnViewPointerPressed, RoutingStrategies.Tunnel);
        // Forward Ctrl+A from the window so it works without first clicking a row.
        _ = new WindowKeyForwarder(this, OnViewKeyDown);
        // A Plays re-rank waits while the user scrolls (see LibrarySongsViewModel.IsUserBusy).
        TrackList.AddHandler(ScrollViewer.ScrollChangedEvent, (_, e) =>
        {
            if (e.OffsetDelta.Y != 0) _lastScrollUtc = DateTime.UtcNow;
        });

        // Attach context menu to every ListBoxItem so right-click works across the full row
        TrackList.ContainerPrepared += OnTrackContainerPrepared;
        TrackList.ContainerClearing += OnTrackContainerClearing;
        // GitHub #158: shown, the ReplayGain column asks for the rows on screen.
        Columns.Changed += (_, _) => ReadReplayGainOf(TrackList.GetRealizedContainers().Select(c => c.DataContext).OfType<Track>());

        // Wire any containers that were realized before this subscription so
        // right-click works on row padding/edges, not just the inner Grid.
        foreach (var container in TrackList.GetRealizedContainers())
        {
            if (container is ListBoxItem item)
            {
                item.ContextRequested -= OnTrackItemContextRequested;
                item.ContextRequested += OnTrackItemContextRequested;
            }
        }

        DataContextChanged += OnDataContextChanged;
    }

    private void OnTrackPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        var source = e.Source as Control;
        while (source != null && source is not ListBoxItem)
            source = source.Parent as Control;
        if (source is not ListBoxItem item) return;
        if (item.DataContext is not Track track) return;

        // GitHub #226: Shift+click spans from the last clicked row, in list order.
        if (MultiSelectHelper.IsRangePress(e))
        {
            _rangeAnchor = MultiSelectHelper.HandleTrackRangeClickByData(MultiSelectHelper.ItemsOf<Track>(TrackList),
                _rangeAnchor, track, e, _selectedTracks, MultiSelectHelper.RealizedRows(TrackList));
            _checkMode.Clicked(track);
            _listKeys.Clicked(track);
            SyncSelection();
            Focus();
            return;
        }
        var left = e.GetCurrentPoint(null).Properties.IsLeftButtonPressed;
        // A plain press on the row's heart, "...", links or stars is theirs: the selection stays.
        if (left && !e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier) && MultiSelectHelper.IsRowControlPress(e.Source))
            return;
        if (left)
        {
            _rangeAnchor = track;
            _listKeys.Clicked(track);
        }

        // A plain press on a row of a multi-selection keeps it until release, so a drag carries it.
        if (!_checkMode.IsOn && MultiSelectHelper.DeferPlainPressOnSelection(this, track, _selectedTracks, e, () => SelectOnly(track)))
            return;
        MultiSelectHelper.HandleTrackRowClickByData(item, track, e, _selectedTracks, toggle: _checkMode.IsOn);
        if (left) _checkMode.Clicked(track);
        SyncSelection();

        if (_selectedTracks.Count > 0)
            Focus();
    }

    private void SelectOnly(Track track)
    {
        MultiSelectHelper.SelectOnly(track, _selectedTracks, TrackList.GetVisualDescendants().OfType<ListBoxItem>());
        SyncSelection();
    }

    private void OnViewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Checkbox mode ends with Done / Esc only: a stray click must not drop the checks.
        if (_selectedTracks.Count > 0 && !_checkMode.IsOn && MultiSelectHelper.IsPlainBackgroundPress(e))
            ClearSelection();
    }

    private void ClearSelection()
    {
        MultiSelectHelper.ClearTrackSelectionsByData(_selectedTracks, TrackList);
        if (DataContext is LibrarySongsViewModel vm) vm.CtrlSelectedTracks = new List<Track>();
        SyncSelection();
    }

    /// <summary>Done, Esc, the bar's clear button, or an action of the bar: leave checkbox mode
    /// and clear the selection.</summary>
    private void EndSelection()
    {
        if (_checkMode.IsOn) _checkMode.End();
        else ClearSelection();
    }

    /// <summary>The bar's count and mode follow the selection.</summary>
    private void SyncSelection()
    {
        if (DataContext is not LibrarySongsViewModel vm) return;
        vm.Selection.Count = _selectedTracks.Count;
        vm.Selection.IsCheckMode = _checkMode.IsOn;
        _listKeys.SyncRing();
        ColumnHeader.Margin = _checkMode.HeaderMargin(new Thickness(1, 0, 9, 8));
    }

    /// <summary>The selection in list order (a bulk action keeps the list's order).</summary>
    private List<Track> SelectionInOrder() => MultiSelectHelper.InListOrder(TrackList.ItemsSource, _selectedTracks);

    /// <summary>A bar button: its action on the selection, then the selection ends.</summary>
    private async Task RunBarAction(Func<LibrarySongsViewModel, Func<IReadOnlyList<Track>, Task>> action)
    {
        // async void callers: an escaped exception would crash the app.
        try
        {
            if (DataContext is not LibrarySongsViewModel vm || _selectedTracks.Count == 0) return;
            var tracks = SelectionInOrder();
            EndSelection();
            await action(vm)(tracks);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[LibrarySongsView] Selection bar action failed: {ex.Message}");
        }
    }

    private void BringIntoView(Track track)
    {
        var index = MultiSelectHelper.ItemsOf<Track>(TrackList).IndexOf(track);
        if (index >= 0) TrackList.ScrollIntoView(index);
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        // Checkbox mode owns Up / Down / Space / Enter / Esc (Space would play / pause).
        if (_checkMode.HandleKey(e)) return;

        if (e.Key == Key.Escape && _selectedTracks.Count > 0)
        {
            ClearSelection();
            e.Handled = true;
            return;
        }

        if (MultiSelectHelper.HandleTrackSelectAllByData(e, TrackList, _selectedTracks))
        {
            SyncSelection();
            return;
        }

        _listKeys.HandleKey(e, this);
    }

    /// <summary>The keys moved to a row: the list brings it into view, clear of the playback island.</summary>
    private void KeepRowInView(int index)
    {
        TrackList.ScrollIntoView(index);
        if (TrackList.ContainerFromIndex(index) is { } row && TrackList.Scroll is ScrollViewer viewer)
            TrackListKeys<Track>.KeepClearOfIsland(viewer, row);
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

        if (DataContext is not LibrarySongsViewModel) return new ContextMenu();

        // v2 layout (10-09 redesign): quick tiles, grouped rows, Tools ▸.
        _menuBuilder = new TrackContextMenuBuilder();
        _menuCulture = culture;
        return _menuBuilder.Build(Noctis.Localization.Loc.T("LibraryAlbums.RemoveFromLibrary"), null, this, v2: true, removeIsDanger: true);
    }

    private void BindContextMenuToTrack(Track track)
    {
        GetOrCreateContextMenu();
        var vm = DataContext as LibrarySongsViewModel;
        if (vm == null || _menuBuilder == null) return;

        _menuBuilder.Bind(
            track,
            playCommand: vm.PlayFromHereCommand,
            shuffleCommand: vm.ShuffleAllCommand,
            playNextCommand: vm.PlayNextCommand,
            addToQueueCommand: vm.AddToQueueCommand,
            addToPlaylistCommand: vm.AddToNewPlaylistCommand,
            toggleFavoriteCommand: vm.ToggleFavoriteCommand,
            openMetadataCommand: vm.OpenMetadataCommand,
            searchLyricsCommand: vm.SearchLyricsCommand,
            showInExplorerCommand: vm.ShowInExplorerCommand,
            removeCommand: vm.RemoveFromLibraryCommand,
            convertCommand: vm.ConvertTracksCommand,
            scanReplayGainCommand: vm.ScanReplayGainCommand,
            startRadioCommand: vm.StartRadioCommand,
            snoozeCommand: vm.SnoozeForMonthCommand,
            rateCommand: vm.RateTrackCommand,
            fetchLyricsCommand: vm.FetchLyricsCommand,
            lyricsStudioCommand: vm.OpenLyricsStudioCommand,
            removeLyricsCommand: vm.RemoveLyricsCommand,
            sendToFolderCommand: vm.SendToFolderCommand,
            moveToAlbumCommand: vm.MoveToAlbumCommand); // GitHub #239
        _menuBuilder.BindDiscogsGenres(track, vm.DiscogsGenresCommand); // GitHub #267
        // Discord (Mapletic 12-05): Select starts checkbox mode with this row checked.
        _menuBuilder.Select.Command = _startCheckModeCommand;
        _menuBuilder.Select.CommandParameter = track;
        _menuBuilder.Select.IsVisible = !_checkMode.IsOn;
    }

    /// <summary>Click on a row's stars: rate that track (or the whole Ctrl-selection it belongs to).</summary>
    private void OnRowRated(object? sender, int stars)
    {
        if (sender is RatingStars stars1 && stars1.DataContext is Track track && DataContext is LibrarySongsViewModel vm)
        {
            // The live selection: the view model's copy is the one taken when a menu last
            // opened, and rating from it hit rows no longer selected (as the album page).
            vm.CtrlSelectedTracks = _selectedTracks.ToList();
            _ = vm.RateAsync(track, stars);
        }
    }

    /// <summary>A row's heart (its Command runs after this): the live selection, as for the stars.
    /// The view model's copy was the one taken when a menu last opened, so a heart clicked after
    /// the selection moved favourited rows no longer selected.</summary>
    private void OnRowHeartClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is LibrarySongsViewModel vm)
            vm.CtrlSelectedTracks = SelectionInOrder();
    }

    private void OnTrackContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is ListBoxItem item)
        {
            // A row parked by the list's RetainingVirtualizingStackPanel is prepared again
            // without being cleared: subscribe once.
            item.ContextRequested -= OnTrackItemContextRequested;
            item.ContextRequested += OnTrackItemContextRequested;
            // Re-apply ctrl-selected visual based on the data set so recycled
            // containers reflect the right state after a scroll.
            MultiSelectHelper.SyncContainerVisual(item, _selectedTracks);
            _checkMode.SyncCursor(item);
            if (item.DataContext is Track track) ReadReplayGainOf(new[] { track });
        }
    }

    /// <summary>
    /// GitHub #158: a song whose ReplayGain tags were never read (a library from before the
    /// column) showed a blank cell until the startup pass reached its file, minutes later on
    /// a big library. While the column is shown, rows coming on screen are read right away.
    /// </summary>
    private void ReadReplayGainOf(IEnumerable<Track> tracks)
    {
        if (_vm != null && Columns.IsVisible("ReplayGain"))
            _vm.ReadReplayGainSoon(tracks);
    }

    private void OnTrackContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (e.Container is ListBoxItem item)
        {
            item.ContextRequested -= OnTrackItemContextRequested;
            item.ContextMenu = null;
            // Strip the visual class so the recycled container doesn't display
            // a stale selection on its next track.
            MultiSelectHelper.SetSelectedVisual(item, false, animate: false);
        }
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

    private void OnTrackItemContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not ListBoxItem item) return;
        if (item.DataContext is not Track track) return;
        if (DataContext is LibrarySongsViewModel vm)
            vm.CtrlSelectedTracks = SelectionInOrder();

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

    private void OnOptionsButtonClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        if (btn.Tag is not Track track) return;
        if (DataContext is LibrarySongsViewModel vm)
            vm.CtrlSelectedTracks = SelectionInOrder();

        BindContextMenuToTrack(track);
        var menu = GetOrCreateContextMenu();

        if (menu.IsOpen) { menu.Close(); return; }

        // Detach from previous owner and attach to the button so Open() doesn't
        // throw "Cannot show ContextMenu on a different control".
        DetachMenuFromOwner();
        btn.ContextMenu = menu;
        _menuOwnerItem = null;

        menu.Placement = PlacementMode.BottomEdgeAlignedRight;
        menu.Open(btn);
        e.Handled = true;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm != null)
        {
            _vm.FilteredTracks.CollectionChanged -= OnFilteredTracksChanged;
            _vm.PropertyChanged -= OnVmRevealChanged;
            _vm.IsUserBusy = null;
        }

        _vm = DataContext as LibrarySongsViewModel;
        if (_vm != null)
        {
            _vm.FilteredTracks.CollectionChanged += OnFilteredTracksChanged;
            _vm.PropertyChanged += OnVmRevealChanged;
            _scrollResetFilterKey = _vm.FilterKey;
            _vm.IsUserBusy = IsUserBusy;
        }

        // Reset shared menu so it picks up new VM commands
        _menuBuilder?.Reset();
        _menuBuilder = null;
    }

    private void OnFilteredTracksChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // GitHub #225: a refill (library update, filter) keeps the selected songs that are
        // still in the library, matched by id: a scan that re-read a file hands back a new
        // Track for it. Songs gone from the library leave the selection, so no command acts
        // on them; songs a search hides stay selected, as before.
        if (_vm != null && e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset
            && (_selectedTracks.Count > 0 || _rangeAnchor != null))
        {
            var listed = new Dictionary<Guid, Track>();
            foreach (var t in _vm.AllTracks) listed.TryAdd(t.Id, t);
            var kept = _selectedTracks.Select(t => listed.GetValueOrDefault(t.Id)).OfType<Track>().ToList();
            _selectedTracks.Clear();
            _selectedTracks.UnionWith(kept);
            _rangeAnchor = _rangeAnchor == null ? null : listed.GetValueOrDefault(_rangeAnchor.Id);
            _checkMode.Remap(t => listed.GetValueOrDefault(t.Id));
            SyncSelection();
        }

        // Scroll to top only when the filter itself changed: a library reload (metadata
        // save, scan tick, analysis pass) re-fills the same results and keeps the user's place.
        if (_vm == null || _vm.FilterKey == _scrollResetFilterKey)
            return;
        _scrollResetFilterKey = _vm.FilterKey;

        if (!_vm.HasActiveFilter)
            return;
        if (_pendingScrollRestore != null)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            var sv = TrackList.FindDescendantOfType<ScrollViewer>();
            if (sv != null)
                sv.Offset = new Vector(0, 0);
        }, DispatcherPriority.Background);
    }

    private void OnTrackDoubleTapped(object? sender, TappedEventArgs e)
    {
        // Ignore double-taps on the row's own controls (3-dots, heart, links, stars): the stars
        // take their press, so the list's selection stayed on the row clicked before and a
        // double-click to rate played that song.
        if (MultiSelectHelper.IsRowControlPress(e.Source))
            return;
        // In checkbox mode a click checks a row: a quick second one must not play it.
        if (_checkMode.IsOn) return;
        if (DataContext is not LibrarySongsViewModel vm) return;
        if (TrackList.SelectedItem is Track track)
        {
            vm.PlayFromHereCommand.Execute(track);
        }
    }

    /// <summary>Child lookups for <see cref="OnTitleCellLayoutUpdated"/>, resolved once
    /// per cell and stashed in Tag: LayoutUpdated fires after EVERY window layout pass,
    /// and a template cell's children never change (recycling reuses the same Grid).</summary>
    private sealed record TitleCellChildren(TextBlock Title, Border? ExplicitBadge, Border? ArtThumb, TextBlock? LyricSnippet);

    private static void OnTitleCellLayoutUpdated(object? sender, EventArgs e)
    {
        if (sender is not Grid titleCell)
            return;

        if (titleCell.Tag is not TitleCellChildren children)
        {
            var title = titleCell.Children.OfType<TextBlock>().FirstOrDefault();
            if (title == null)
                return;

            // Select by class: the cell holds two Borders (leading artwork thumb, trailing
            // explicit badge) and each reserves its own width from the title's budget.
            var explicitBadge = titleCell.Children.OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("explicit-badge"));
            var artThumb = titleCell.Children.OfType<Border>()
                .FirstOrDefault(b => b.Classes.Contains("row-art"));
            var snippet = titleCell.Children.OfType<TextBlock>()
                .FirstOrDefault(t => t.Classes.Contains("lyric-snippet"));
            children = new TitleCellChildren(title, explicitBadge, artThumb, snippet);
            titleCell.Tag = children;
        }

        var reservedWidth = 0.0;

        if (children.ExplicitBadge?.IsVisible == true)
            reservedWidth += ReservedWidth(children.ExplicitBadge);
        if (children.ArtThumb?.IsVisible == true)
            reservedWidth += ReservedWidth(children.ArtThumb);

        var maxTitleWidth = Math.Max(0, titleCell.Bounds.Width - reservedWidth);
        if (Math.Abs(children.Title.MaxWidth - maxTitleWidth) > 0.5)
            children.Title.MaxWidth = maxTitleWidth;
        // The lyric snippet sits under the title and the badge: only the artwork reserves room.
        if (children.LyricSnippet is { } lyricSnippet)
        {
            var art = children.ArtThumb?.IsVisible == true ? ReservedWidth(children.ArtThumb) : 0;
            var maxSnippetWidth = Math.Max(0, titleCell.Bounds.Width - art);
            if (Math.Abs(lyricSnippet.MaxWidth - maxSnippetWidth) > 0.5)
                lyricSnippet.MaxWidth = maxSnippetWidth;
        }

        static double ReservedWidth(Border element)
        {
            var width = element.Bounds.Width > 0
                ? element.Bounds.Width
                : element.DesiredSize.Width;
            return width + element.Margin.Left + element.Margin.Right;
        }
    }

    private void OnQueueButtonClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var mainWindow = this.FindLogicalAncestorOfType<MainWindow>();
        if (mainWindow?.DataContext is MainWindowViewModel mainVm)
        {
            mainVm.NavigateCommand.Execute("queue");
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPendingScrollRestore();
        _columnsBinding?.Dispose();
        _columnsBinding = null;

        if (DataContext is LibrarySongsViewModel vm)
        {
            var sv = TrackList.FindDescendantOfType<ScrollViewer>();
            if (sv != null)
                vm.SavedScrollOffset = sv.Offset.Y;
        }
        if (_vm != null)
        {
            _vm.FilteredTracks.CollectionChanged -= OnFilteredTracksChanged;
            _vm.PropertyChanged -= OnVmRevealChanged;
        }
        _cancelReveal?.Invoke();
        _cancelReveal = null;

        // Reset multi-selection so it doesn't leak back when the view is revisited.
        _checkMode.End();
        _selectedTracks.Clear();
        _listKeys.Reset();
        foreach (var child in TrackList.GetVisualDescendants())
            if (child is ListBoxItem li) MultiSelectHelper.SetSelectedVisual(li, false, animate: false);
        if (DataContext is LibrarySongsViewModel selVm) selVm.CtrlSelectedTracks = new List<Track>();
        SyncSelection();

        base.OnDetachedFromVisualTree(e);
    }

    private void CancelPendingScrollRestore()
    {
        if (_pendingScrollRestore != null)
        {
            TrackList.LayoutUpdated -= _pendingScrollRestore;
            _pendingScrollRestore = null;
        }
    }

    // ── "Playing from …" (Discord 11-24, sina): the page was opened for the playing song ──

    /// <summary>Room the floating island takes at the list's bottom (as the album page).</summary>
    private const double RevealBottomInset = 82;
    private Action? _cancelReveal;

    private void OnVmRevealChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(LibrarySongsViewModel.RevealTrackId)) StartRevealIfAsked();
    }

    /// <summary>Glides the list to <see cref="LibrarySongsViewModel.RevealTrackId"/>'s row and
    /// washes it (RowReveal.RevealInList), once; the scroll restore gives way to it.</summary>
    private void StartRevealIfAsked()
    {
        if (_vm?.RevealTrackId is not { } id || VisualRoot == null) return;
        _vm.RevealTrackId = null;
        CancelPendingScrollRestore();
        _cancelReveal?.Invoke();
        _cancelReveal = RowReveal.RevealInList(TrackList, id, RevealBottomInset);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // Column visibility, order and widths live in Settings (no window VM in tests: defaults).
        _columnsBinding?.Dispose();
        // GitHub #281: a Statistics format list shows each song's format and bitrate, without
        // changing which columns the Songs page shows (the list owns those two).
        var ownColumns = DataContext as FormatSongsViewModel;
        _columnsBinding = TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel { Settings: { } settings }
            ? LibraryColumns.BindSongs(Columns, settings, ownColumns)
            : null;
        if (_columnsBinding == null && ownColumns != null)
            foreach (var key in FormatSongsViewModel.ShownColumns)
                Columns.SetVisible(key, ownColumns.IsShown(key));

        if (_vm != null)
        {
            _vm.FilteredTracks.CollectionChanged -= OnFilteredTracksChanged;
            _vm.FilteredTracks.CollectionChanged += OnFilteredTracksChanged;
            _vm.PropertyChanged -= OnVmRevealChanged;
            _vm.PropertyChanged += OnVmRevealChanged;
            _scrollResetFilterKey = _vm.FilterKey;
        }

        if (DataContext is LibrarySongsViewModel vm && vm.SavedScrollOffset > 0)
        {
            var targetOffset = vm.SavedScrollOffset;

            _pendingScrollRestore = (s, args) =>
            {
                var sv = TrackList.FindDescendantOfType<ScrollViewer>();
                if (sv == null) return;

                var clampedOffset = Math.Min(targetOffset, Math.Max(0, sv.Extent.Height - sv.Viewport.Height));
                sv.Offset = new Vector(0, clampedOffset);
                CancelPendingScrollRestore();
            };

            TrackList.LayoutUpdated += _pendingScrollRestore;
        }
        StartRevealIfAsked();
    }

}
