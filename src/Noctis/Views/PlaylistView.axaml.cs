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
    private double _dragRowOffsetY;
    /// <summary>A plain press landed on a row of the multi-selection: selecting that row alone
    /// (what a plain click does) waits for the release, so a drag from that press carries the
    /// selection.</summary>
    private PlaylistRow? _selectOnRelease;

    public PlaylistView()
    {
        InitializeComponent();

        _checkMode = new TrackCheckMode<PlaylistRow>(() => new[] { TrackList }, _selectedRows,
            () => (DataContext as PlaylistViewModel)?.Rows() ?? new List<PlaylistRow>(),
            () => TrackList.GetVisualDescendants().OfType<ListBoxItem>(), RowOf, BringIntoView, SyncSelectionToViewModel);
        _listKeys = new TrackListKeys<PlaylistRow>
        {
            Selected = _selectedRows,
            Count = () => (DataContext as PlaylistViewModel)?.Tracks.Count ?? 0,
            KeyAt = i => (DataContext as PlaylistViewModel)?.RowAt(i),
            IndexOf = r => (DataContext as PlaylistViewModel)?.IndexOf(r) ?? -1,
            IsPlayingAt = i => (DataContext as PlaylistViewModel)?.IsPlayingRow(i) == true,
            GetAnchor = () => _rangeAnchor,
            SetAnchor = r => _rangeAnchor = r,
            Rows = () => TrackList.GetRealizedContainers().OfType<ListBoxItem>(),
            KeyOf = RowOf,
            Lists = () => new[] { TrackList },
            BringIntoView = KeepRowInView,
            ViewportHeight = () => TrackList.Scroll?.Viewport.Height ?? TrackList.Bounds.Height,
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
        SizeChanged += (_, e) =>
        {
            RailHost.IsVisible = e.NewSize.Width >= NarrowPageWidth;
            SizeHero(e.NewSize.Height);
        };
    }

    /// <summary>12-07 (owner: "make the playlist cover bigger just like apple music"): the cover
    /// is Apple Music's 270 px. The band does not scroll, so on a short page the cover gives the
    /// room back to the list, down to the 156 px it had before.</summary>
    internal const double HeroCoverMax = 270;
    internal const double HeroCoverMin = 156;
    /// <summary>The band's height over the cover: 44 above it, 18 below.</summary>
    internal const double HeroBandOverCover = 62;
    /// <summary>What a page of full-size cover height keeps for the band's gaps and the list.</summary>
    private const double PageBesideCover = 400;

    internal static double HeroCoverSizeFor(double pageHeight) =>
        Math.Clamp(Math.Floor(pageHeight) - PageBesideCover, HeroCoverMin, HeroCoverMax);

    private void SizeHero(double pageHeight)
    {
        var cover = HeroCoverSizeFor(pageHeight);
        if (HeroCover.Width == cover) return;
        HeroCover.Width = cover;
        HeroCover.Height = cover;
        HeroBand.Height = cover + HeroBandOverCover;
        // The art-less tile's glyph keeps its share of the tile (56 of 156).
        HeroCoverGlyph.Width = HeroCoverGlyph.Height = Math.Round(cover * 56 / 156);
    }

    /// <summary>Below this page width the right rail folds away and the list takes the room
    /// (12-01: at Interface Size 200 % the 292 px rail left the titles a few letters).</summary>
    internal const double NarrowPageWidth = 960;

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
        item.RemoveHandler(PointerCaptureLostEvent, OnTrackRowPointerCaptureLost);
        item.AddHandler(PointerCaptureLostEvent, OnTrackRowPointerCaptureLost, RoutingStrategies.Tunnel);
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
            _observedVm.PropertyChanged -= OnVmPropertyChanged;
            _observedVm.Tracks.CollectionChanged -= OnTracksCollectionChanged;
        }
        _observedVm = DataContext as PlaylistViewModel;
        if (_observedVm != null)
        {
            _observedVm.PropertyChanged += OnVmPropertyChanged;
            _observedVm.Tracks.CollectionChanged += OnTracksCollectionChanged;
        }
        StartRevealIfAsked(); // one playlist opened straight into another: no attach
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
            var listed = vm.PlacesOf(_selectedRows);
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
                ?.Classes.Set("now-playing", vm.IsPlayingRow(index));
        }
    }

    private void RefreshAllRowVisuals()
    {
        foreach (var container in TrackList.GetRealizedContainers())
            if (container is ListBoxItem item)
                UpdateRowIndexVisuals(item);
    }

    /// <param name="knownIndex">Index supplied by ContainerPrepared. Pass -1 to look it
    /// up: <see cref="ItemsControl.IndexFromContainer"/> is NOT yet valid while that
    /// event is being raised, but is fine once the container is registered.</param>
    /// <returns>true when the row's template was realized and the stamp applied.</returns>
    private bool UpdateRowIndexVisuals(ListBoxItem item, int knownIndex = -1)
    {
        if (DataContext is not PlaylistViewModel vm) return false;
        var index = knownIndex >= 0 ? knownIndex : TrackList.IndexFromContainer(item);
        if (index < 0 || index >= vm.Tracks.Count) return false;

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

        // Zebra stripe parity (the row Border paints it now, not the ListBoxItem)
        var rowBody = descendants.OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("row-body"));
        rowBody?.Classes.Set("even", index % 2 == 1);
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

    private PlaylistRow? RowOf(ListBoxItem item, int index) =>
        item.DataContext is Track && DataContext is PlaylistViewModel vm ? vm.RowAt(index) : null;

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
        ColumnHeaderRow.Margin = _checkMode.HeaderMargin(new Thickness(1, 0, 9, 6));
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
        var index = (DataContext as PlaylistViewModel)?.IndexOf(row) ?? -1;
        if (index >= 0) TrackList.ScrollIntoView(index);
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

    /// <summary>11-23: a click on the hero cover opens its menu (View Cover / Change Cover…),
    /// the one a right-click opens.</summary>
    private void OnHeroCoverTapped(object? sender, TappedEventArgs e)
    {
        if (HeroCover.ContextMenu is not { } menu) return;
        e.Handled = true;
        menu.Open(HeroCover);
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
        var index = TrackList.IndexFromContainer(item);
        if (vm.RowAt(index) is not { } row) return;
        _selectOnRelease = null;

        // GitHub #226: Shift+click spans from the last clicked row, in list order (by place).
        if (MultiSelectHelper.IsRangePress(e))
        {
            e.Handled = true;
            var anchorAt = _rangeAnchor == null ? -1 : vm.IndexOf(_rangeAnchor);
            if (anchorAt < 0) { anchorAt = index; _rangeAnchor = row; }
            if (!e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier)) _selectedRows.Clear();
            for (var i = Math.Min(anchorAt, index); i <= Math.Max(anchorAt, index); i++)
                if (vm.RowAt(i) is { } spanned) _selectedRows.Add(spanned);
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
                PaintRows();
            }
            else
            {
                e.Handled = true;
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
        // Ctrl+A: every row, or none when all are selected already.
        if (e.Key == Key.A && e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier))
        {
            e.Handled = true;
            var all = vm.Rows();
            var allSelected = all.Count > 0 && all.All(_selectedRows.Contains);
            _selectedRows.Clear();
            if (!allSelected) _selectedRows.UnionWith(all);
            PaintRows();
            SyncSelectionToViewModel();
            return;
        }

        _listKeys.HandleKey(e, this);
    }

    /// <summary>The keys moved to a row: the list brings it into view, clear of the playback island.</summary>
    private void KeepRowInView(int index)
    {
        TrackList.ScrollIntoView(index);
        if (TrackList.ContainerFromIndex(index) is { } row && TrackList.Scroll is ScrollViewer viewer)
            TrackListKeys<PlaylistRow>.KeepClearOfIsland(viewer, row);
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
            item.RemoveHandler(PointerCaptureLostEvent, OnTrackRowPointerCaptureLost);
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
        if (vm.RowAt(TrackList.SelectedIndex) is { } row)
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
            return _liquid = new LiquidReorder(this, TrackList, preview);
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

    private void OnTrackRowPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_dragTrack == null || Liquid is not { IsSettling: false } liquid) return;
        if (sender is not ListBoxItem item) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var pos = e.GetPosition(this);
        if (!_dragActive)
        {
            if (Math.Abs(pos.X - _dragStartPos.X) < PlaylistDragThreshold &&
                Math.Abs(pos.Y - _dragStartPos.Y) < PlaylistDragThreshold)
                return;

            StartPlaylistDrag(item, e, liquid);
        }

        var cardTop = e.GetPosition(TrackListWrapper).Y - _dragRowOffsetY;
        liquid.MoveCardTo(cardTop);
        var target = LiquidReorder.NearestSlot(TrackList, TrackListWrapper, cardTop + liquid.Pitch / 2, RowBodySlot);
        if (target >= 0) liquid.TargetIndex = target;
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
                PaintRows();
                SyncSelectionToViewModel();
            }
        }
    }

    private void OnTrackRowPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // Releasing the capture on drop raises this too; the glide owns cleanup then.
        if (Liquid is { IsSettling: true }) return;
        // Otherwise lost capture is a cancel: restore visuals without performing the move.
        ResetPlaylistDragState();
    }

    private void StartPlaylistDrag(ListBoxItem rowItem, PointerEventArgs e, LiquidReorder liquid)
    {
        _dragActive = true;
        e.Pointer.Capture(rowItem);

        var preview = this.FindControl<Border>("PlaylistDragPreview");
        if (preview == null || _dragTrack == null) return;
        preview.DataContext = _dragTrack;
        // Same rule BeginPlaylistSettle uses to move the block.
        var dragged = (DataContext as PlaylistViewModel)?.RowAt(_dragSourceIndex);
        var carried = dragged != null && _selectedRows.Count > 1 && _selectedRows.Contains(dragged) ? _selectedRows.Count : 1;
        PlaylistDragCount.IsVisible = carried > 1;
        PlaylistDragCountText.Text = carried > 1 ? Noctis.Localization.Loc.Plural("Playlist.DragCount", carried) : null;

        var body = RowBodySlot(rowItem);
        liquid.Pitch = body.Height;
        liquid.SourceIndex = liquid.TargetIndex = _dragSourceIndex;
        // Start exactly over the grabbed row's body so the lift reads as the row rising.
        var rowTop = rowItem.TranslatePoint(new Point(0, body.Y), TrackListWrapper)?.Y
                     ?? e.GetPosition(TrackListWrapper).Y - _dragRowOffsetY;
        liquid.Begin(rowTop);
    }

    /// <summary>Release: glide the card into the open gap; the move commits when it lands.</summary>
    private void BeginPlaylistSettle()
    {
        if (DataContext is not PlaylistViewModel vm || _dragTrack == null || Liquid is not { } liquid)
        {
            ResetPlaylistDragState();
            return;
        }

        var track = _dragTrack;
        var from = _dragSourceIndex;
        if (from < 0 || from >= vm.Tracks.Count || !ReferenceEquals(vm.Tracks[from], track) || liquid.TargetIndex < 0)
        {
            ResetPlaylistDragState();
            return;
        }
        var to = Math.Clamp(liquid.TargetIndex, 0, Math.Max(0, vm.Tracks.Count - 1));
        liquid.SourceIndex = from;
        liquid.TargetIndex = to;

        // GitHub #74: a row dragged out of a multi-selection carries the whole selection, by
        // place. MoveRows takes an INSERTION index: past the source, the slot the card took
        // is one further down once the block is lifted out.
        var dragged = vm.RowAt(from);
        List<int>? block = dragged != null && _selectedRows.Count > 1 && _selectedRows.Contains(dragged)
            ? vm.PlacesOf(_selectedRows).Select(p => p.Index).ToList()
            : null;
        var insertIndex = to > from ? to + 1 : to;

        var landing = LiquidReorder.SlotTop(TrackList, to, TrackListWrapper, RowBodySlot) ?? liquid.CardY;
        _dragActive = false;
        _dragTrack = null;
        _dragSourceIndex = -1;
        liquid.Settle(landing, () => _ = CommitPlaylistMoveAsync(vm, track, from, to, block, insertIndex));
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
            _observedVm.PropertyChanged -= OnVmPropertyChanged;
            _observedVm.Tracks.CollectionChanged -= OnTracksCollectionChanged;
            _observedVm = null;
        }

        if (DataContext is PlaylistViewModel vm)
        {
            var sv = TrackList.FindDescendantOfType<ScrollViewer>();
            if (sv != null)
                vm.SavedScrollOffset = sv.Offset.Y;
        }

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
            TrackList.LayoutUpdated -= _pendingScrollRestore;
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
        _cancelReveal = RowReveal.RevealInList(TrackList, id, RevealBottomInset);
    }

    private void OnCultureChanged(object? sender, EventArgs e)
    {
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
            _observedVm.PropertyChanged += OnVmPropertyChanged;
            _observedVm.Tracks.CollectionChanged += OnTracksCollectionChanged;
        }

        if (DataContext is PlaylistViewModel vm && vm.SavedScrollOffset > 0)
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
