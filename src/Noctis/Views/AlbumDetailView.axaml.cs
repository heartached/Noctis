using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.Controls.Presenters;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;

namespace Noctis.Views;

public partial class AlbumDetailView : UserControl, ITrackSelectionSource
{
    private EventHandler? _pendingScrollRestore;
    private System.ComponentModel.PropertyChangedEventHandler? _bgHandler;
    private AlbumDetailViewModel? _trackedVm;
    // Multi-select tracked by Track (data) so it survives container recycling.
    private readonly HashSet<Track> _selectedTracks = new();
    /// <summary>The song a Shift+click spans from: the last row clicked (GitHub #226).</summary>
    private Track? _rangeAnchor;

    /// <summary>The selection, for window shortcuts (GitHub #131 ReplayGain).</summary>
    public IReadOnlyList<Track> GetSelectedTracks() => _selectedTracks.ToList();

    /// <summary>Checkbox mode (Discord, Mapletic 12-05): "Select" in a row's menu.</summary>
    private readonly TrackCheckMode _checkMode;
    private readonly CommunityToolkit.Mvvm.Input.RelayCommand<Track> _startCheckModeCommand;

    /// <summary>The album's tracks in page order (across discs).</summary>
    private List<Track> AlbumOrder() => (DataContext as AlbumDetailViewModel)?.Tracks.ToList() ?? new List<Track>();

    /// <summary>Every disc's realized rows.</summary>
    private IEnumerable<ListBoxItem> AllRows() => DiscGroupList.GetVisualDescendants().OfType<ListBoxItem>();

    /// <summary>Arrow keys, Home / End, Page Up / Down, Enter (Discord, Luwi 12-17): the discs
    /// are one list, so Up / Down go on from one disc into the next.</summary>
    private readonly TrackListKeys<Track> _listKeys;

    /// <summary>The disc lists, in page order (no walk of the rows).</summary>
    private IEnumerable<ListBox> DiscLists()
    {
        for (var d = 0; d < DiscGroupList.ItemCount; d++)
            if (DiscList(d) is { } lb) yield return lb;
    }

    private ListBox? DiscList(int disc) =>
        DiscGroupList.ContainerFromIndex(disc) is ContentPresenter cp ? cp.FindDescendantOfType<ListBox>() : null;

    /// <summary>The disc and the place on it of the row at <paramref name="index"/> (rows counted
    /// across the discs as shown); (-1, -1) outside the page.</summary>
    private (int Disc, int At) DiscPlace(int index)
    {
        if (DataContext is not AlbumDetailViewModel vm || index < 0) return (-1, -1);
        for (var d = 0; d < vm.DiscGroups.Count; d++)
        {
            var n = vm.DiscGroups[d].Tracks.Count;
            if (index < n) return (d, index);
            index -= n;
        }
        return (-1, -1);
    }

    private int ShownCount() =>
        DataContext is AlbumDetailViewModel vm ? vm.DiscGroups.Sum(g => g.Tracks.Count) : 0;

    private Track? ShownAt(int index) =>
        DiscPlace(index) is ( >= 0 and var d, var at) && DataContext is AlbumDetailViewModel vm ? vm.DiscGroups[d].Tracks[at] : null;

    /// <summary>The keys moved to a row: the page scrolls it into view, clear of the playback island.</summary>
    private void KeepRowInView(int index)
    {
        var (disc, at) = DiscPlace(index);
        if (disc >= 0 && DiscList(disc)?.ContainerFromIndex(at) is { } row)
            TrackListKeys<Track>.KeepClearOfIsland(TrackScrollViewer, row);
    }

    /// <summary>A drag from a selected row carries the selection, in album order.</summary>
    public IReadOnlyList<Track>? GetDragSelection(Control dragged, object? payload) =>
        TrackSelection.DragSelection(payload, _selectedTracks, (DataContext as AlbumDetailViewModel)?.Tracks);

    // One shared track menu for the whole page, bound to a row on open — the
    // per-row XAML menus (context menu + 3-dot flyout, ~35 items and ~14 bitmap
    // decodes per row) were the dominant cost of realizing this non-virtualized
    // list: the shared Unknown-Album bucket froze the app for minutes and ran
    // it out of memory at WAV-rip library scale. Same pattern as LibrarySongsView.
    private TrackContextMenuBuilder? _menuBuilder;
    /// <summary>Culture the menu's strings were read in (they are read once, at Build).</summary>
    private string? _menuCulture;
    private ListBoxItem? _menuOwnerItem;

    public AlbumDetailView()
    {
        InitializeComponent();
        // Closing a modal editor gave focus back to a header button and the page scrolled
        // up to it (GitHub #223); only keyboard focus moves the page now.
        KeyboardFocusScroll.Apply(TrackScrollViewer);

        DiscGroupList.ContainerPrepared += OnDiscGroupContainerPrepared;
        DiscGroupList.ContainerClearing += OnDiscGroupContainerClearing;

        DataContextChanged += OnAlbumDataContextChanged;
        TrackScrollViewer.PropertyChanged += (_, e) =>
        {
            if (e.Property == ScrollViewer.ViewportProperty) UpdateAlbumBlockLayout();
        };
        TrackScrollViewer.ScrollChanged += (_, _) => UpdateTintUnderPlayerBar();
        AlbumTintBg.PropertyChanged += (_, e) =>
        {
            if (e.Property == BoundsProperty) UpdateTintUnderPlayerBar();
        };

        OtherVersionsScroll.ScrollChanged += (_, _) => UpdateHScrollArrows(OtherVersionsScroll, OtherVersionsLeft, OtherVersionsRight);
        OtherVersionsScroll.LayoutUpdated += (_, _) => UpdateHScrollArrows(OtherVersionsScroll, OtherVersionsLeft, OtherVersionsRight);
        MoreByArtistScroll.ScrollChanged += (_, _) => UpdateHScrollArrows(MoreByArtistScroll, MoreByArtistLeft, MoreByArtistRight);
        MoreByArtistScroll.LayoutUpdated += (_, _) => UpdateHScrollArrows(MoreByArtistScroll, MoreByArtistLeft, MoreByArtistRight);

        _checkMode = new TrackCheckMode(() => DiscGroupList.GetVisualDescendants().OfType<ListBox>(), _selectedTracks,
            AlbumOrder, AllRows, BringRowIntoView, SyncSelection);
        _listKeys = new TrackListKeys<Track>
        {
            Selected = _selectedTracks,
            Count = ShownCount,
            KeyAt = ShownAt,
            IsPlayingAt = i => ShownAt(i)?.IsNowPlaying == true,
            GetAnchor = () => _rangeAnchor,
            SetAnchor = t => _rangeAnchor = t,
            Rows = () => DiscLists().SelectMany(lb => lb.GetRealizedContainers()).OfType<ListBoxItem>(),
            KeyOf = row => row.DataContext as Track,
            Lists = DiscLists,
            BringIntoView = KeepRowInView,
            ViewportHeight = () => TrackScrollViewer.Viewport.Height,
            Play = t => (DataContext as AlbumDetailViewModel)?.PlayFromCommand.Execute(t),
            Changed = SyncSelection,
            IsSuspended = () => _checkMode.IsOn || DataContext is AlbumDetailViewModel { IsAlbumDescriptionOpen: true },
        };
        _startCheckModeCommand = new CommunityToolkit.Mvvm.Input.RelayCommand<Track>(t =>
        {
            if (t == null) return;
            _checkMode.Start(t);
            // The keys of the mode go to the window: take the keyboard back from the menu.
            MenuFocus.FocusAfterClose(_menuBuilder?.Menu, AllRows().FirstOrDefault(r => ReferenceEquals(r.DataContext, t)));
        });
        SelectionBar.AddToPlaylistRequested += async (_, _) => await RunBarAction(vm => vm.AddSelectionToPlaylistAsync);
        SelectionBar.PlayNextRequested += async (_, _) => await RunBarAction(vm => t => { vm.PlaySelectionNext(t); return Task.CompletedTask; });
        SelectionBar.FavoriteRequested += async (_, _) => await RunBarAction(vm => vm.AddSelectionToFavoritesAsync);
        SelectionBar.DoneRequested += (_, _) => EndSelection();

        AddHandler(InputElement.PointerPressedEvent, OnOptionsFlyoutButtonPointerPressed, RoutingStrategies.Tunnel);
        if (AlbumOptionsButton.Flyout is MenuFlyout optionsFlyout)
            optionsFlyout.Opening += (_, _) => _optionsMenuOpening = System.Diagnostics.Stopwatch.GetTimestamp();
        // Forward Ctrl+A from the window so it works without first clicking a row.
        _ = new WindowKeyForwarder(this, OnViewKeyDown);
    }

    /// <summary>Space the floating player bar covers at the bottom of the page.</summary>
    private const double PlayerBarClearance = 115;
    /// <summary>The footer's own bottom margin (XAML), already part of that clearance.</summary>
    private const double FooterBottomMargin = 28;

    /// <summary>
    /// A tinted album block is at least one viewport tall, so the colour runs to the
    /// bottom of the window and the docked footer facts sit at its foot (Discord NJZ
    /// 09-22: the colour stopping mid-screen looked awkward). The block also carries the
    /// player-bar clearance whenever it is tinted or ends the page, so the footer never
    /// sits under the bar and the colour never gives way to a strip of app background.
    /// With Tint whole page (Discord "Album Page Redesign") the colour runs on under the
    /// related sections instead, which follow the tracks directly — the viewport-tall
    /// block left a screen of empty colour above them on short albums.
    /// </summary>
    private void UpdateAlbumBlockLayout()
    {
        if (DataContext is not AlbumDetailViewModel vm) return;
        var hasRelated = vm.HasOtherVersions || vm.HasMoreByArtist;
        var wholePage = vm.HasTint && vm.TintWholePage && hasRelated;
        var viewport = TrackScrollViewer.Viewport.Height;
        Grid.SetRowSpan(AlbumTintBg, wholePage ? 2 : 1);
        RelatedSections.Classes.Set("page-tint", wholePage);
        PageLayout.MinHeight = wholePage ? viewport : 0;
        AlbumBlock.MinHeight = vm.HasTint && !wholePage ? viewport : 0;
        AlbumBlockContent.Margin = new Thickness(0, 0, 0,
            (vm.HasTint && !wholePage) || !hasRelated ? PlayerBarClearance - FooterBottomMargin : 0);
        UpdateTintUnderPlayerBar();
    }

    /// <summary>The floating player island's mid line, up from the bottom of the page
    /// (MainWindow: 16 px margin + half its 50 px height).</summary>
    private const double PlayerBarMidFromBottom = 41;

    /// <summary>Whether the tint layer still reaches the island's mid line: always with Tint
    /// whole page (or a page with nothing below the album), else until the related sections
    /// scroll up under it.</summary>
    private void UpdateTintUnderPlayerBar()
    {
        if (DataContext is not AlbumDetailViewModel vm) return;
        var viewport = TrackScrollViewer.Viewport.Height;
        vm.TintUnderPlayerBar = viewport <= 0
            || AlbumTintBg.Bounds.Bottom - TrackScrollViewer.Offset.Y >= viewport - PlayerBarMidFromBottom;
    }

    /// <summary>A plain click selects a track row (Discord, Luwi 12-04), Ctrl+click toggles it,
    /// Shift+click extends; in checkbox mode a click checks or unchecks it. A plain click beside
    /// the rows clears the selection (GitHub #209).</summary>
    private void OnTrackRowPointerPressed(PointerPressedEventArgs e)
    {
        var src = e.Source as Control;
        while (src != null && src is not ListBoxItem)
            src = src.Parent as Control;
        if (src is not ListBoxItem item || item.DataContext is not Track track)
        {
            if (_selectedTracks.Count > 0 && !_checkMode.IsOn && MultiSelectHelper.IsPlainBackgroundPress(e))
                ClearTrackSelection();
            return;
        }

        // GitHub #226: Shift+click spans from the last clicked row, in album order (across discs).
        if (MultiSelectHelper.IsRangePress(e) && DataContext is AlbumDetailViewModel)
        {
            _rangeAnchor = MultiSelectHelper.HandleTrackRangeClickByData(AlbumOrder(),
                _rangeAnchor, track, e, _selectedTracks, MultiSelectHelper.RealizedRows(DiscGroupList));
            _checkMode.Clicked(track);
            _listKeys.Clicked(track);
            SyncSelection();
            Focus();
            return;
        }
        var left = e.GetCurrentPoint(null).Properties.IsLeftButtonPressed;
        // A plain press on the row's heart, "...", links or stars is theirs: the selection stays.
        // (The row heart favorites that song only.)
        if (left && !e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier)
            && (IsRowHeartPress(e.Source) || MultiSelectHelper.IsRowControlPress(e.Source)))
            return;
        if (left)
        {
            _rangeAnchor = track;
            _listKeys.Clicked(track);
        }

        // A plain press on a row of a multi-selection keeps it until release, so a drag carries it.
        if (!_checkMode.IsOn && MultiSelectHelper.DeferPlainPressOnSelection(this, track, _selectedTracks, e, () => SelectOnly(track)))
            return;
        MultiSelectHelper.HandleTrackRowClickByData(item, track, e, _selectedTracks, toggle: _checkMode.IsOn, realizedRows: AllRows());
        if (left) _checkMode.Clicked(track);
        SyncSelection();
        if (_selectedTracks.Count > 0)
            Focus();
    }

    private void SelectOnly(Track track)
    {
        MultiSelectHelper.SelectOnly(track, _selectedTracks, AllRows());
        SyncSelection();
    }

    /// <summary>The bar's count and mode follow the selection.</summary>
    private void SyncSelection()
    {
        if (DataContext is not AlbumDetailViewModel vm) return;
        vm.Selection.Count = _selectedTracks.Count;
        vm.Selection.IsCheckMode = _checkMode.IsOn;
        _listKeys.SyncRing();
    }

    /// <summary>The selection in album order (a bulk action keeps the running order).</summary>
    private List<Track> SelectionInOrder() => MultiSelectHelper.InListOrder(AlbumOrder(), _selectedTracks);

    /// <summary>Done, Esc, the bar's clear button, or an action of the bar: leave checkbox mode
    /// and clear the selection.</summary>
    private void EndSelection()
    {
        if (_checkMode.IsOn) _checkMode.End();
        else ClearTrackSelection();
    }

    /// <summary>A bar button: its action on the selection, then the selection ends.</summary>
    private async Task RunBarAction(Func<AlbumDetailViewModel, Func<IReadOnlyList<Track>, Task>> action)
    {
        // async void callers: an escaped exception would crash the app.
        try
        {
            if (DataContext is not AlbumDetailViewModel vm || _selectedTracks.Count == 0) return;
            var tracks = SelectionInOrder();
            EndSelection();
            await action(vm)(tracks);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AlbumDetailView] Selection bar action failed: {ex.Message}");
        }
    }

    /// <summary>The cursor of checkbox mode moved: the page scrolls its row into view (the
    /// disc lists are not virtualized, so the row exists).</summary>
    private void BringRowIntoView(Track track)
    {
        foreach (var row in AllRows())
            if (ReferenceEquals(row.DataContext, track)) { row.BringIntoView(); return; }
    }

    /// <summary>Whether a press landed on a song row's heart button (Heart on every song).</summary>
    internal static bool IsRowHeartPress(object? source)
    {
        for (var c = source as StyledElement; c != null; c = c.Parent)
        {
            if (c is Button b && b.Classes.Contains("row-heart")) return true;
            if (c is ListBoxItem) return false;
        }
        return false;
    }

    /// <summary>GitHub #114: a click on the header cover opens it full size; no cover, no viewer.</summary>
    private void OnHeaderCoverTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not AlbumDetailViewModel vm || !vm.ViewArtworkCommand.CanExecute(null)) return;
        e.Handled = true;
        vm.ViewArtworkCommand.Execute(null);
    }

    /// <summary>Ctrl+A selects all album tracks (toggles to deselect when all are selected).</summary>
    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        // Checkbox mode owns Up / Down / Space / Enter / Esc (Space would play / pause).
        if (_checkMode.HandleKey(e)) return;

        if (e.Key == Key.Escape && _selectedTracks.Count > 0)
        {
            ClearTrackSelection();
            e.Handled = true;
            return;
        }

        if (e.Key != Key.A || !e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier))
        {
            _listKeys.HandleKey(e, this);
            return;
        }
        if (DataContext is not AlbumDetailViewModel vm) return;
        e.Handled = true;

        var all = vm.Tracks.ToList();
        var allSelected = all.Count > 0 && all.All(t => _selectedTracks.Contains(t));
        _selectedTracks.Clear();
        if (!allSelected)
            foreach (var t in all) _selectedTracks.Add(t);

        foreach (var li in DiscGroupList.GetVisualDescendants().OfType<ListBoxItem>())
        {
            MultiSelectHelper.SetSelectedVisual(li, li.DataContext is Track t && _selectedTracks.Contains(t));
        }
        SyncSelection();
    }

    private void ClearTrackSelection()
    {
        _selectedTracks.Clear();
        foreach (var li in DiscGroupList.GetVisualDescendants().OfType<ListBoxItem>())
            MultiSelectHelper.SetSelectedVisual(li, false);
        if (DataContext is AlbumDetailViewModel vm)
            vm.CtrlSelectedTracks = new List<Track>();
        SyncSelection();
    }

    private static void UpdateHScrollArrows(ScrollViewer sv, Button left, Button right)
    {
        var maxOffset = Math.Max(0, sv.Extent.Width - sv.Viewport.Width);
        left.IsVisible = sv.Offset.X > 1;
        right.IsVisible = sv.Offset.X < maxOffset - 1;
    }

    private static void ScrollHorizontal(ScrollViewer sv, double delta)
    {
        var maxOffset = Math.Max(0, sv.Extent.Width - sv.Viewport.Width);
        var target = Math.Clamp(sv.Offset.X + delta, 0, maxOffset);
        sv.Offset = new Vector(target, sv.Offset.Y);
    }

    private void OnOtherVersionsLeftClick(object? sender, RoutedEventArgs e)
        => ScrollHorizontal(OtherVersionsScroll, -OtherVersionsScroll.Viewport.Width * 0.9);

    private void OnOtherVersionsRightClick(object? sender, RoutedEventArgs e)
        => ScrollHorizontal(OtherVersionsScroll, OtherVersionsScroll.Viewport.Width * 0.9);

    private void OnMoreByArtistLeftClick(object? sender, RoutedEventArgs e)
        => ScrollHorizontal(MoreByArtistScroll, -MoreByArtistScroll.Viewport.Width * 0.9);

    private void OnMoreByArtistRightClick(object? sender, RoutedEventArgs e)
        => ScrollHorizontal(MoreByArtistScroll, MoreByArtistScroll.Viewport.Width * 0.9);

    private void OnDiscGroupContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is not ContentPresenter cp) return;
        cp.Loaded += OnDiscGroupPresenterLoaded;
    }

    private void OnDiscGroupContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (e.Container is not ContentPresenter cp) return;
        cp.Loaded -= OnDiscGroupPresenterLoaded;
        UnwireListBox(cp);
    }

    private void OnDiscGroupPresenterLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not ContentPresenter cp) return;
        cp.Loaded -= OnDiscGroupPresenterLoaded;
        WireListBox(cp);
    }

    private void WireListBox(ContentPresenter cp)
    {
        var lb = cp.FindDescendantOfType<ListBox>();
        if (lb == null) return;
        lb.DoubleTapped += OnTrackDoubleTapped;
        lb.ContainerPrepared += OnTrackContainerPrepared;
        lb.ContainerClearing += OnTrackContainerClearing;
        _listKeys.SyncRing(lb);

        // Non-virtualizing StackPanel realizes all items before this Loaded handler
        // runs, so ContainerPrepared has already fired for existing rows. Wire the
        // ContextRequested handler on those existing containers so right-click works
        // anywhere on the row (including ListBoxItem padding outside the inner Grid).
        foreach (var container in lb.GetRealizedContainers())
        {
            if (container is ListBoxItem item)
            {
                item.ContextRequested -= OnTrackItemContextRequested;
                item.ContextRequested += OnTrackItemContextRequested;
            }
        }
    }

    private void UnwireListBox(ContentPresenter cp)
    {
        var lb = cp.FindDescendantOfType<ListBox>();
        if (lb == null) return;
        lb.DoubleTapped -= OnTrackDoubleTapped;
        lb.ContainerPrepared -= OnTrackContainerPrepared;
        lb.ContainerClearing -= OnTrackContainerClearing;

        foreach (var container in lb.GetRealizedContainers())
        {
            if (container is ListBoxItem item)
                item.ContextRequested -= OnTrackItemContextRequested;
        }
    }

    private void OnTrackContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is ListBoxItem item)
        {
            item.ContextRequested += OnTrackItemContextRequested;
            MultiSelectHelper.SyncContainerVisual(item, _selectedTracks);
            _checkMode.SyncCursor(item);
        }
    }

    private void OnTrackContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (e.Container is ListBoxItem item)
        {
            item.ContextRequested -= OnTrackItemContextRequested;
            MultiSelectHelper.SetSelectedVisual(item, false, animate: false);
        }
    }

    private ContextMenu GetOrCreateTrackMenu()
    {
        var culture = Noctis.Localization.Loc.Instance.Culture.Name;
        if (_menuBuilder != null && _menuCulture == culture) return _menuBuilder.Menu;
        // A live language switch while this page is open: rebuild so the menu follows it.
        if (_menuBuilder != null)
        {
            DetachMenuFromOwner();
            _menuBuilder = null;
        }

        if (DataContext is not AlbumDetailViewModel) return new ContextMenu();

        // v2 layout (10-09 redesign): header, quick tiles, grouped rows, Tools ▸.
        _menuBuilder = new TrackContextMenuBuilder();
        _menuCulture = culture;
        return _menuBuilder.Build(Noctis.Localization.Loc.T("LibraryAlbums.RemoveFromLibrary"), null, this, v2: true, removeIsDanger: true);
    }

    private void BindTrackMenuToTrack(Track track)
    {
        GetOrCreateTrackMenu();
        if (DataContext is not AlbumDetailViewModel vm || _menuBuilder == null) return;

        _menuBuilder.Bind(
            track,
            playCommand: vm.PlayFromCommand,
            shuffleCommand: vm.ShufflePlayCommand,
            playNextCommand: vm.PlayNextCommand,
            addToQueueCommand: vm.AddToQueueCommand,
            addToPlaylistCommand: vm.AddToNewPlaylistCommand,
            toggleFavoriteCommand: vm.ToggleFavoriteCommand,
            openMetadataCommand: vm.OpenMetadataCommand,
            searchLyricsCommand: vm.SearchLyricsCommand,
            showInExplorerCommand: vm.ShowInExplorerCommand,
            removeCommand: vm.RemoveFromLibraryCommand,
            convertCommand: vm.ConvertTrackCommand,
            scanReplayGainCommand: vm.ScanTrackReplayGainCommand,
            startRadioCommand: vm.StartRadioCommand,
            snoozeCommand: vm.SnoozeForMonthCommand,
            rateCommand: vm.RateTrackCommand,
            fetchLyricsCommand: vm.FetchLyricsCommand,
            lyricsStudioCommand: vm.OpenLyricsStudioCommand,
            removeLyricsCommand: vm.RemoveLyricsCommand,
            sendToFolderCommand: vm.SendToFolderCommand,
            // Featured artists: View Artist (a submenu when the song credits several).
            viewArtistCommand: vm.ViewArtistFromTrackCommand,
            moveToAlbumCommand: vm.MoveToAlbumCommand); // GitHub #239
        // Discord (Mapletic 12-05): Select starts checkbox mode with this row checked.
        _menuBuilder.Select.Command = _startCheckModeCommand;
        _menuBuilder.Select.CommandParameter = track;
        _menuBuilder.Select.IsVisible = !_checkMode.IsOn;
        // Discord 12-13: a row this album lists through a song link can be unlinked from it.
        _menuBuilder.UnlinkFromAlbum.Command = vm.UnlinkSongCommand;
        _menuBuilder.UnlinkFromAlbum.CommandParameter = track;
        _menuBuilder.UnlinkFromAlbum.IsVisible = vm.IsSongLinked(track);
    }

    /// <summary>Click on a row's stars rates that track (or the Ctrl-selection it is in). The
    /// live selection is handed over first: the view model's copy is the one taken when a
    /// menu last opened, and rating from it would hit rows no longer selected.</summary>
    private void OnRowRated(object? sender, int stars)
    {
        if (sender is Noctis.Controls.RatingStars control && control.DataContext is Track track && DataContext is AlbumDetailViewModel vm)
        {
            vm.CtrlSelectedTracks = _selectedTracks.ToList();
            _ = vm.RateAsync(track, stars);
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
        if (e.Handled) return;
        if (sender is not ListBoxItem item) return;
        if (item.DataContext is not Track track) return;

        if (DataContext is AlbumDetailViewModel vm)
            vm.CtrlSelectedTracks = SelectionInOrder();

        BindTrackMenuToTrack(track);
        var menu = GetOrCreateTrackMenu();
        MenuOpenAnimation.CloseNow(menu);

        DetachMenuFromOwner();
        _menuOwnerItem = item;
        item.ContextMenu = menu;
        menu.Placement = PlacementMode.Pointer;
        menu.Open(item);
        e.Handled = true;
    }

    private void OnTrackOptionsButtonClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button btn) return;
        if (btn.Tag is not Track track) return;
        if (DataContext is AlbumDetailViewModel vm)
            vm.CtrlSelectedTracks = SelectionInOrder();

        BindTrackMenuToTrack(track);
        var menu = GetOrCreateTrackMenu();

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

    // ── Disc header (GitHub #264): Play Disc N / Shuffle Disc N ──

    private ContextMenu? _discMenu;
    private MenuItem? _discPlay;
    private MenuItem? _discShuffle;
    private Control? _discMenuOwner;

    private void OnDiscHeaderContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is not Control header || header.DataContext is not DiscGroup disc) return;
        if (DataContext is not AlbumDetailViewModel vm || !vm.HasMultipleDiscs) return;

        if (_discMenu == null)
        {
            _discMenu = new ContextMenu();
            _discMenu.Classes.Add(MenuV2.MenuClass);
            _discMenu.Items.Add(_discPlay = MenuV2.Row(this, string.Empty, "MenuLinePlay"));
            _discMenu.Items.Add(_discShuffle = MenuV2.Row(this, string.Empty, "MenuLineShuffle"));
        }
        // Labels read on every open, so a live language switch is followed.
        _discPlay!.Header = disc.PlayLabel;
        _discShuffle!.Header = disc.ShuffleLabel;
        _discPlay.Command = vm.PlayDiscCommand;
        _discShuffle.Command = vm.ShuffleDiscCommand;
        _discPlay.CommandParameter = _discShuffle.CommandParameter = disc;

        ContextMenuCoordinator.NotifyOpening(_discMenu);
        MenuOpenAnimation.CloseNow(_discMenu);
        // Detach from the previous header so Open() doesn't throw
        // "Cannot show ContextMenu on a different control".
        if (_discMenuOwner != null && !ReferenceEquals(_discMenuOwner, header))
            _discMenuOwner.ContextMenu = null;
        _discMenuOwner = header;
        header.ContextMenu = _discMenu;
        _discMenu.Placement = PlacementMode.Pointer;
        _discMenu.Open(header);
        e.Handled = true;
    }

    // ── Related albums (Other Versions / More By): one shared v2 album menu ──
    // Replaces the per-tile XAML ContextMenu: same Related* commands and parameters.

    private AlbumContextMenuBuilder? _relatedMenuBuilder;
    /// <summary>Culture the related-album menu's strings were read in (read once, at Build).</summary>
    private string? _relatedMenuCulture;
    private Control? _relatedMenuOwner;

    private void OnRelatedAlbumContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Button tile && OpenRelatedAlbumMenu(tile))
            e.Handled = true;
    }

    private bool OpenRelatedAlbumMenu(Button tile)
    {
        if (tile.DataContext is not Album album) return false;
        if (DataContext is not AlbumDetailViewModel vm) return false;

        var culture = Noctis.Localization.Loc.Instance.Culture.Name;
        if (_relatedMenuBuilder == null || _relatedMenuCulture != culture)
        {
            _relatedMenuCulture = culture;
            _relatedMenuBuilder = new AlbumContextMenuBuilder();
            _relatedMenuBuilder.Build(Noctis.Localization.Loc.T("LibraryAlbums.RemoveFromLibrary"), this, v2: true, removeIsDanger: true);
        }

        _relatedMenuBuilder.Bind(
            album,
            playCommand: vm.PlayRelatedAlbumCommand,
            shuffleCommand: vm.ShuffleRelatedAlbumCommand,
            playNextCommand: vm.PlayNextRelatedAlbumCommand,
            addToQueueCommand: vm.AddRelatedAlbumToQueueCommand,
            addToPlaylistCommand: vm.AddRelatedAlbumToNewPlaylistCommand,
            toggleFavoritesCommand: vm.ToggleRelatedAlbumFavoritesCommand,
            openMetadataCommand: vm.OpenRelatedAlbumMetadataCommand,
            showInExplorerCommand: vm.ShowRelatedAlbumInExplorerCommand,
            removeCommand: vm.RemoveRelatedAlbumFromLibraryCommand,
            convertCommand: vm.ConvertRelatedAlbumCommand,
            scanReplayGainCommand: vm.ScanRelatedAlbumReplayGainCommand,
            snoozeCommand: vm.SnoozeRelatedAlbumForMonthCommand);

        // Close any menu still open from a previous rapid right-click so menus
        // don't stack on top of each other.
        var menu = _relatedMenuBuilder.Menu;
        ContextMenuCoordinator.NotifyOpening(menu);
        MenuOpenAnimation.CloseNow(menu);
        // Detach from the previous owner so Open() doesn't throw
        // "Cannot show ContextMenu on a different control".
        if (_relatedMenuOwner != null && !ReferenceEquals(_relatedMenuOwner, tile))
            _relatedMenuOwner.ContextMenu = null;
        if (menu.Parent is Control prev && !ReferenceEquals(prev, tile))
            prev.ContextMenu = null;
        _relatedMenuOwner = tile;
        tile.ContextMenu = menu;
        menu.Placement = PlacementMode.Pointer;
        menu.Open(tile);
        return true;
    }

    /// <summary>Tile hover dots: the same menu a right-click on the tile opens, bound afresh.</summary>
    private void OnTileMoreClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        for (var c = sender as Control; c != null; c = c.Parent as Control)
        {
            if (c is Button tile && tile.Classes.Contains("album-tile"))
            {
                OpenRelatedAlbumMenu(tile);
                break;
            }
        }
        e.Handled = true;
    }

    /// <summary>Fills Link / Unlink Tracks From with the albums they can act on (AlbumLinkMenu:
    /// cover, title, E, count); each submenu is hidden when it has none. The rows are built
    /// when a submenu opens (AlbumLinkMenu.FillOnOpen), not here.</summary>
    private void OnAlbumFlyoutOpened(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout flyout || DataContext is not AlbumDetailViewModel vm) return;
        vm.RefreshUndoGrouping();
        foreach (var item in flyout.Items.OfType<MenuItem>())
        {
            var (albums, command) = item.Tag switch
            {
                "LinkTracksFrom" => (vm.LinkCandidates, vm.LinkTracksFromCommand),
                "UnlinkTracksFrom" => (vm.LinkedSourceAlbums, vm.UnlinkTracksFromCommand),
                _ => (null, null),
            };
            if (albums == null || command == null) continue;
            AlbumLinkMenu.FillOnOpen(item, albums, command);
        }

        // Developer Mode: "Slow.AlbumMenuOpen" when the open took over 100 ms (every open with
        // NOCTIS_SLOW_OP_MS=0), from Opening to after the first frame's layout. The glass frost
        // itself is drawn on the render thread and is not in it.
        var start = _optionsMenuOpening;
        Dispatcher.UIThread.Post(() => UiStallWatchdog.ReportIfSlow("AlbumMenuOpen", start,
            $"glass={AppGlass.IsActive}"), DispatcherPriority.Background);
    }

    private long _optionsMenuOpening;

    private void OnOptionsFlyoutButtonPointerPressed(object? sender, PointerPressedEventArgs e)
        => OnTrackRowPointerPressed(e);

    private void OnTrackDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Control source && source.FindAncestorOfType<Button>() != null)
            return;
        // In checkbox mode a click checks a row: a quick second one must not play it.
        if (_checkMode.IsOn) return;
        if (DataContext is not AlbumDetailViewModel vm) return;
        if (sender is ListBox lb && lb.SelectedItem is Track track)
        {
            DebugLogger.Info(DebugLogger.Category.UI, "AlbumDetail.DoubleTapped", $"track={track.Title}");
            vm.PlayFromCommand.Execute(track);
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPendingScrollRestore();
        CancelPendingReveal();

        // Unhook from _trackedVm (the VM the handler is actually subscribed to):
        // after an in-place VM swap the subscription follows the DataContext via
        // OnAlbumDataContextChanged, and _trackedVm is kept in step with it.
        if (_bgHandler != null)
        {
            if (_trackedVm != null)
                _trackedVm.PropertyChanged -= _bgHandler;
            _bgHandler = null;
        }

        if (DataContext is AlbumDetailViewModel vm)
        {
            vm.SavedScrollOffset = TrackScrollViewer.Offset.Y;
        }

        // Reset multi-selection so it doesn't leak back when the view is revisited.
        _checkMode.End();
        ClearTrackSelection();
        _listKeys.Reset();

        base.OnDetachedFromVisualTree(e);
    }

    private void CancelPendingScrollRestore()
    {
        if (_pendingScrollRestore != null)
        {
            DiscGroupList.LayoutUpdated -= _pendingScrollRestore;
            _pendingScrollRestore = null;
            DiscGroupList.Opacity = 1;
        }
    }

    /// <summary>
    /// When Avalonia reuses this view across AlbumDetailViewModel swaps (e.g. clicking
    /// an album in the Other Versions / More By Artist sections), neither
    /// OnDetachedFromVisualTree nor OnAttachedToVisualTree fire — so the underlying
    /// ScrollViewer keeps the previous album's physical scroll offset. Mirror the
    /// save/restore logic here so a fresh navigation always starts at the top.
    /// </summary>
    private void OnAlbumDataContextChanged(object? sender, EventArgs e)
    {
        // Save the outgoing VM's scroll offset before the new VM takes over, so
        // back-navigation still restores the previous album's position.
        if (_trackedVm != null)
            _trackedVm.SavedScrollOffset = TrackScrollViewer.Offset.Y;

        // Drop any selection from the previous album so it doesn't carry over.
        _checkMode.End();
        _selectedTracks.Clear();
        _listKeys.Reset();
        _listKeys.SyncRing();

        // Reset the shared track menu so it rebinds to the new VM's commands.
        DetachMenuFromOwner();
        _menuBuilder = null;

        CancelPendingScrollRestore();

        // Re-wire the BackgroundBrush watcher too: on an in-place VM swap neither
        // attach nor detach fires, so without this the handler would stay subscribed
        // to the old VM (rooting this view for as long as that VM sits in history).
        if (_trackedVm != null && _bgHandler != null)
            _trackedVm.PropertyChanged -= _bgHandler;

        var newVm = DataContext as AlbumDetailViewModel;
        _trackedVm = newVm;
        if (newVm == null) return;

        if (_bgHandler != null)
        {
            newVm.PropertyChanged += _bgHandler;
            AlbumTintBg.Opacity = newVm.BackgroundBrush != null ? 1 : 0;
        }
        UpdateAlbumBlockLayout();

        if (newVm.SavedScrollOffset > 0)
        {
            DiscGroupList.Opacity = 0;
            var targetOffset = newVm.SavedScrollOffset;
            var attempts = 0;
            _pendingScrollRestore = (s, args) =>
            {
                attempts++;
                var sv = TrackScrollViewer;
                if (sv.Extent.Height < targetOffset && attempts < 10) return;
                var clampedOffset = Math.Min(targetOffset, Math.Max(0, sv.Extent.Height - sv.Viewport.Height));
                sv.Offset = new Vector(0, clampedOffset);
                DiscGroupList.Opacity = 1;
                CancelPendingScrollRestore();
            };
            DiscGroupList.LayoutUpdated += _pendingScrollRestore;
        }
        else
        {
            TrackScrollViewer.Offset = new Vector(0, 0);
            StartReveal(newVm);
        }
    }

    // ── Reveal the song the page was opened for (11-23 feedback: the island's title opened
    // the album at its top, the playing song out of sight on a long album). ──

    private EventHandler? _pendingReveal;
    private int _revealGeneration;

    private void CancelPendingReveal()
    {
        _revealGeneration++;
        if (_pendingReveal != null)
        {
            DiscGroupList.LayoutUpdated -= _pendingReveal;
            _pendingReveal = null;
        }
    }

    /// <summary>Once the rows are laid out, glides the page to <see cref="AlbumDetailViewModel.RevealTrackId"/>'s
    /// row and washes it once (<see cref="RowReveal"/>).</summary>
    private void StartReveal(AlbumDetailViewModel vm)
    {
        CancelPendingReveal();
        if (vm.TakeRevealTrackId() is not { } id) return;
        var generation = _revealGeneration;
        var attempts = 0;
        _pendingReveal = (_, _) =>
        {
            attempts++;
            var row = FindTrackRow(id);
            if ((row == null || row.Bounds.Height <= 0) && attempts < 20) return;
            CancelPendingReveal();
            if (row == null) return;
            generation = _revealGeneration;
            // After this layout pass, so the extent and the row's place are final.
            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _revealGeneration || !ReferenceEquals(DataContext, vm)) return;
                RevealRow(row);
            }, DispatcherPriority.Background);
        };
        DiscGroupList.LayoutUpdated += _pendingReveal;
    }

    private ListBoxItem? FindTrackRow(Guid id)
        => DiscGroupList.GetVisualDescendants().OfType<ListBoxItem>()
            .FirstOrDefault(i => i.DataContext is Track t && t.Id == id);

    private void RevealRow(ListBoxItem row)
    {
        var sv = TrackScrollViewer;
        if (sv.Content is not Visual content || row.TranslatePoint(default, content) is not { } top) return;
        var target = RowReveal.TargetOffset(top.Y, row.Bounds.Height, sv.Offset.Y, sv.Viewport.Height,
            sv.Extent.Height, PlayerBarMidFromBottom * 2);
        var body = row.GetVisualDescendants().OfType<Border>().FirstOrDefault(b => b.Classes.Contains("row-body"));
        var generation = _revealGeneration;
        RowReveal.GlideTo(sv, target, () =>
        {
            if (generation == _revealGeneration && body != null)
                RowReveal.Flash(body, body.CornerRadius);
        });
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (DataContext is AlbumDetailViewModel vm2)
        {
            if (vm2.BackgroundBrush != null)
                AlbumTintBg.Opacity = 1;

            _bgHandler = (_, args) =>
            {
                if (args.PropertyName == nameof(AlbumDetailViewModel.BackgroundBrush))
                    AlbumTintBg.Opacity = ((AlbumDetailViewModel)DataContext!).BackgroundBrush != null ? 1 : 0;
                if (args.PropertyName is nameof(AlbumDetailViewModel.HasTint)
                    or nameof(AlbumDetailViewModel.TintWholePage)
                    or nameof(AlbumDetailViewModel.HasOtherVersions)
                    or nameof(AlbumDetailViewModel.HasMoreByArtist))
                    UpdateAlbumBlockLayout();
            };
            vm2.PropertyChanged += _bgHandler;
            UpdateAlbumBlockLayout();
        }

        // Scroll restore/reset is now driven by OnAlbumDataContextChanged so it also
        // fires when the view is recycled across VM swaps. Only fall back here if that
        // handler hasn't already processed the current DataContext.
        if (!ReferenceEquals(_trackedVm, DataContext)
            && DataContext is AlbumDetailViewModel vm && vm.SavedScrollOffset > 0)
        {
            DiscGroupList.Opacity = 0;
            var targetOffset = vm.SavedScrollOffset;
            var attempts = 0;

            _pendingScrollRestore = (s, args) =>
            {
                attempts++;
                var sv = TrackScrollViewer;

                if (sv.Extent.Height < targetOffset && attempts < 10)
                    return;

                var clampedOffset = Math.Min(targetOffset, Math.Max(0, sv.Extent.Height - sv.Viewport.Height));
                sv.Offset = new Vector(0, clampedOffset);
                DiscGroupList.Opacity = 1;
                CancelPendingScrollRestore();
            };

            DiscGroupList.LayoutUpdated += _pendingScrollRestore;
            _trackedVm = vm;
        }
        else if (!ReferenceEquals(_trackedVm, DataContext))
        {
            // Fresh navigation: reset to top.
            TrackScrollViewer.Offset = new Vector(0, 0);
            _trackedVm = DataContext as AlbumDetailViewModel;
            if (_trackedVm != null) StartReveal(_trackedVm);
        }
    }
}
