using System.IO;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.ViewModels;

namespace Noctis.Views;

public partial class LibraryArtistsView : UserControl, ITrackSelectionSource
{
    private LibraryArtistsViewModel? _vm;
    private EventHandler? _pendingScrollRestore;
    /// <summary>The VM FilterKey the grid last reset its scroll for (see OnArtistRowsChanged).</summary>
    private string? _scrollResetFilterKey;

    /// <summary>The list view's columns (GitHub #151), shared by its header and every row.</summary>
    internal ColumnLayout Columns { get; } = LibraryColumns.CreateArtists();
    private IDisposable? _columnsBinding;

    public LibraryArtistsView()
    {
        InitializeComponent();
        Noctis.Controls.ColumnsPanel.SetLayout(this, Columns);

        // List view (Discord, vari): double-click / Enter opens the artist, the arrow keys
        // move the selection, right-click anywhere on a row gives the tile's menu.
        ArtistTable.DoubleTapped += OnArtistTableDoubleTapped;
        ArtistTable.AddHandler(KeyDownEvent, OnArtistTableKeyDown, RoutingStrategies.Tunnel);
        ArtistTable.AddHandler(PointerPressedEvent, OnArtistTablePointerPressed, RoutingStrategies.Tunnel);
        ArtistTable.ContainerPrepared += OnArtistTableContainerPrepared;
        ArtistTable.ContainerClearing += OnArtistTableContainerClearing;
        ArtistTable.SelectionChanged += OnArtistTableSelectionChanged;

        // GitHub #318: multi-select in both layouts (Ctrl / Shift + click, Ctrl+A, Esc, a
        // rubber band over the grid), kept by artist in the view model.
        AddHandler(PointerPressedEvent, OnViewPointerPressed, RoutingStrategies.Tunnel);
        _ = new WindowKeyForwarder(this, OnViewKeyDown);
        MultiSelectHelper.KeepRowsUnselected(ArtistListBox);
        SelectionBar.AddToPlaylistRequested += async (_, _) => await RunBarAction(vm => vm.AddSelectionToPlaylistAsync);
        SelectionBar.PlayNextRequested += async (_, _) => await RunBarAction(vm => t => { vm.PlaySelectionNext(t); return Task.CompletedTask; });
        SelectionBar.DoneRequested += (_, _) => _vm?.ClearArtistSelection();

        DataContextChanged += OnDataContextChanged;
    }

    // ── Multi-select (GitHub #318) ──

    /// <summary>Drag over empty space in the grid selects the portraits it meets, as on Albums.
    /// Made with the first view model: it edits that view model's selection set.</summary>
    private TileRubberBand<Artist>? _band;

    /// <summary>The selected artists' songs, for window shortcuts (GitHub #131 ReplayGain).</summary>
    public IReadOnlyList<Track> GetSelectedTracks() => _vm?.SelectedTracks() ?? new List<Track>();

    private void OnViewPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_vm is not { } vm) return;
        // The selection bar's own presses are its buttons' business.
        if ((e.Source as Visual)?.FindAncestorOfType<TrackSelectionBar>(includeSelf: true) != null) return;
        if (vm.IsListView)
        {
            OnListPointerPressed(vm, e);
            return;
        }

        if ((e.Source as Visual)?.FindAncestorOfType<Button>(includeSelf: true) is not { } tile
            || !tile.Classes.Contains("artist-tile") || tile.DataContext is not Artist artist)
        {
            // A click beside the portraits clears the selection (GitHub #209, as on Albums), and a
            // drag from there draws a rubber band. The gaps are no part of a tile: the tile is
            // the clipped disc itself.
            if (vm.SelectedArtists.Count > 0 && MultiSelectHelper.IsPlainBackgroundPress(e, rowsAreLayout: true))
                vm.ClearArtistSelection();
            _band?.Arm(e, paddingTile: null);
            return;
        }
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return; // a right press opens the menu on the selection

        if (EditSelectionByPress(vm, artist, e)) return;
        // A plain click opens the artist (the tile's command) and drops the selection.
        vm.ClearArtistSelection();
    }

    /// <summary>Shift+click spans from the last clicked artist, Ctrl+click toggles one; both
    /// consume the press (no artist opens). False for a plain press.</summary>
    private bool EditSelectionByPress(LibraryArtistsViewModel vm, Artist artist, PointerPressedEventArgs e)
    {
        var ctrl = e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier);
        if (MultiSelectHelper.IsRangePress(e))
            vm.RangeAnchor = MultiSelectHelper.SelectRange(vm.ShownArtists, vm.RangeAnchor, artist, ctrl, vm.SelectedArtists);
        else if (ctrl)
        {
            if (!vm.SelectedArtists.Remove(artist)) vm.SelectedArtists.Add(artist);
            vm.RangeAnchor = artist;
        }
        else return false;

        e.Handled = true;
        vm.SelectionEdited();
        PaintSelection();
        if (vm.IsListView && !ArtistTable.IsKeyboardFocusWithin) ArtistTable.Focus();
        return true;
    }

    private void OnListPointerPressed(LibraryArtistsViewModel vm, PointerPressedEventArgs e)
    {
        var item = (e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true);
        if (item?.DataContext is not ArtistListRow row)
        {
            // Below the last row, the header, the page margins: clears, as in the Songs list.
            if (vm.SelectedArtists.Count > 0 && MultiSelectHelper.IsPlainBackgroundPress(e))
                ClearListSelection(vm);
            return;
        }
        if (!e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) return;
        if (EditSelectionByPress(vm, row.Artist, e)) return;
        // The 3-dots button: its menu acts on the selection the row is part of.
        if (MultiSelectHelper.IsRowControlPress(e.Source)) return;
        // A plain click selects the row alone (the Songs list's rule); the ListBox still takes
        // it as its keyboard place, and a double click opens the artist.
        SelectOnly(vm, row.Artist);
    }

    private void SelectOnly(LibraryArtistsViewModel vm, Artist artist)
    {
        vm.SelectedArtists.Clear();
        vm.SelectedArtists.Add(artist);
        vm.RangeAnchor = artist;
        vm.SelectionEdited();
        PaintSelection();
    }

    private void ClearListSelection(LibraryArtistsViewModel vm)
    {
        vm.ClearArtistSelection();
        ArtistTable.SelectedItem = null;
        _keyboardArtistId = null;
    }

    /// <summary>The artist the list's keyboard place (ArtistTable.SelectedItem) is on. A rebuild
    /// (a portrait sweep's tick, a counted play, a library update) hands the list new rows and the
    /// ListBox dropped its selected one, so the arrow keys started over at the first row and Enter
    /// did nothing; the place is put back on the same artist's new row.</summary>
    private Guid? _keyboardArtistId;

    private void OnArtistTableSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        // A null here is the rebuild's reset (ClearListSelection forgets the place itself).
        if (ArtistTable.SelectedItem is ArtistListRow row) _keyboardArtistId = row.Artist.Id;
    }

    private void OnListRowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_keyboardArtistId is not { } id) return;
        // After the ListBox has taken the reset (it clears its selection on it).
        Dispatcher.UIThread.Post(() =>
        {
            if (_vm is not { } vm || _keyboardArtistId != id || ArtistTable.SelectedItem != null) return;
            var rows = vm.ListRows;
            for (var i = 0; i < rows.Count; i++)
                if (rows[i].Artist.Id == id)
                {
                    ArtistTable.SelectedIndex = i;
                    return;
                }
        }, DispatcherPriority.Send);
    }

    private void OnViewKeyDown(object? sender, KeyEventArgs e)
    {
        if (_vm is not { } vm || !IsEffectivelyVisible) return;
        if (e.Key == Key.Escape && vm.SelectedArtists.Count > 0)
        {
            ClearListSelection(vm);
            e.Handled = true;
            return;
        }
        if (e.Key != Key.A || !e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier)) return;
        e.Handled = true;
        // Ctrl+A again (everything is selected already) clears, as on Albums.
        var shown = vm.ShownArtists;
        if (shown.Count > 0 && shown.All(vm.SelectedArtists.Contains))
            vm.SelectedArtists.Clear();
        else
            vm.SelectedArtists.UnionWith(shown);
        vm.SelectionEdited();
        PaintSelection();
    }

    /// <summary>Repaints the realized portraits and rows from the selection.</summary>
    private void PaintSelection(bool animate = true)
    {
        foreach (var tile in ArtistListBox.GetVisualDescendants().OfType<Button>())
            if (tile.Classes.Contains("artist-tile")) PaintTile(tile, animate);
        // One selected row is a quiet fill, two or more have the outline, as in the song lists.
        ArtistTable.Classes.Set(TrackListKeys<Track>.MultiClass, _vm?.SelectedArtists.Count > 1);
        foreach (var container in ArtistTable.GetRealizedContainers())
            if (container is ListBoxItem item) PaintRow(item, animate);
    }

    /// <summary>The plate is on the portrait's Panel (behind the disc), not on the clipped Button.</summary>
    private void PaintTile(Button tile, bool animate = false)
    {
        if (tile.Parent is Panel disc)
            MultiSelectHelper.SetSelectedVisual(disc,
                tile.DataContext is Artist a && _vm?.SelectedArtists.Contains(a) == true, animate);
    }

    private void PaintRow(ListBoxItem item, bool animate = false) =>
        MultiSelectHelper.SetSelectedVisual(item,
            item.DataContext is ArtistListRow r && _vm?.SelectedArtists.Contains(r.Artist) == true, animate);

    /// <summary>A portrait realized on scroll takes its state at once; a row re-used for other
    /// artists (TileRow) re-binds its tiles instead of loading them.</summary>
    private void OnArtistTileLoaded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button tile) return;
        PaintTile(tile);
        tile.DataContextChanged -= OnArtistTileRebound;
        tile.DataContextChanged += OnArtistTileRebound;
    }

    private void OnArtistTileRebound(object? sender, EventArgs e)
    {
        if (sender is Button tile) PaintTile(tile);
    }

    private void OnArtistSelectionChanged(object? sender, EventArgs e) => PaintSelection(animate: false);

    /// <summary>The bar's buttons: the selected artists' songs in the page's order, then the
    /// selection is done with (the Songs page's rule).</summary>
    private async Task RunBarAction(Func<LibraryArtistsViewModel, Func<IReadOnlyList<Track>, Task>> action)
    {
        // async void callers: an escaped exception would crash the app.
        try
        {
            if (_vm is not { } vm || vm.SelectedArtists.Count == 0) return;
            var tracks = vm.SelectedTracks();
            ClearListSelection(vm);
            await action(vm)(tracks);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ArtistsView] Selection bar action failed: {ex.Message}");
        }
    }

    /// <summary>The list the page shows now: the portrait grid, or the list view's rows.</summary>
    private ListBox ActiveList => _vm?.IsListView == true ? ArtistTable : ArtistListBox;

    /// <summary>Height of one list row: the 36px portrait, the row-body's 8px top and bottom, and the
    /// track-list ListBoxItem's 1px border (Styles.axaml) top and bottom, as on a Songs row.</summary>
    internal const double ListRowHeight = 54;

    private void OnArtistTablePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // The rows are not focusable (Songs' pattern), so a click hands the keyboard to the
        // list itself; OnArtistTableKeyDown then moves the selection.
        if (!ArtistTable.IsKeyboardFocusWithin)
            ArtistTable.Focus();
    }

    private void OnArtistTableKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None) return;
        var count = ArtistTable.ItemCount;
        if (count == 0) return;
        var index = ArtistTable.SelectedIndex;

        int target;
        switch (e.Key)
        {
            case Key.Enter:
                if (ArtistTable.SelectedItem is ArtistListRow row)
                {
                    OpenArtist(row.Artist);
                    e.Handled = true;
                }
                return;
            case Key.Down: target = index < 0 ? 0 : index + 1; break;
            case Key.Up: target = index < 0 ? 0 : index - 1; break;
            case Key.Home: target = 0; break;
            case Key.End: target = count - 1; break;
            case Key.PageDown: target = (index < 0 ? 0 : index) + PageRows(); break;
            case Key.PageUp: target = (index < 0 ? 0 : index) - PageRows(); break;
            default: return;
        }

        target = Math.Clamp(target, 0, count - 1);
        ArtistTable.SelectedIndex = target;
        ArtistTable.ScrollIntoView(target);
        // The row moved to is the selection, as a click on it makes it (GitHub #318).
        if (_vm != null && ArtistTable.SelectedItem is ArtistListRow moved) SelectOnly(_vm, moved.Artist);
        e.Handled = true;
    }

    /// <summary>Rows one viewport holds, for Page Up / Page Down (at least one).</summary>
    private int PageRows()
    {
        var sv = ArtistTable.FindDescendantOfType<ScrollViewer>();
        var viewport = sv?.Viewport.Height ?? 0;
        return Math.Max(1, (int)(viewport / ListRowHeight) - 1);
    }

    private void OnArtistTableDoubleTapped(object? sender, TappedEventArgs e)
    {
        // A double-click on the 3-dots button only opens its menu.
        if (e.Source is Control source && source.FindAncestorOfType<Button>(includeSelf: true) != null)
            return;
        if ((e.Source as Visual)?.FindAncestorOfType<ListBoxItem>(includeSelf: true)?.DataContext is ArtistListRow row)
            OpenArtist(row.Artist);
    }

    private void OpenArtist(Artist artist)
    {
        if (DataContext is LibraryArtistsViewModel vm)
            vm.OpenArtistCommand.Execute(artist);
    }

    private void OnArtistTableContainerPrepared(object? sender, ContainerPreparedEventArgs e)
    {
        if (e.Container is not ListBoxItem item) return;
        // A row parked by RetainingVirtualizingStackPanel is prepared again without being cleared.
        item.ContextRequested -= OnArtistRowContextRequested;
        item.ContextRequested += OnArtistRowContextRequested;
        PaintRow(item);
    }

    private void OnArtistTableContainerClearing(object? sender, ContainerClearingEventArgs e)
    {
        if (e.Container is not ListBoxItem item) return;
        item.ContextRequested -= OnArtistRowContextRequested;
        if (ReferenceEquals(_menuOwner, item))
        {
            item.ContextMenu = null;
            _menuOwner = null;
        }
    }

    private void OnArtistRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is ListBoxItem item && item.DataContext is ArtistListRow row
            && OpenArtistMenu(item, row.Artist, PlacementMode.Pointer))
            e.Handled = true;
    }

    private void OnArtistRowOptionsClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not ArtistListRow row) return;
        if (_artistMenu?.Menu is { IsOpen: true } open && ReferenceEquals(_menuOwner, button))
        {
            open.Close();
            return;
        }
        if (OpenArtistMenu(button, row.Artist, PlacementMode.BottomEdgeAlignedRight))
            e.Handled = true;
    }

    // ── Artist tiles: one shared v2 menu (10-09 redesign), bound to the tile on open ──
    // Replaces the per-tile XAML ContextMenu (built for every realized tile): same entries,
    // now with line icons and Remove Picture last in red.

    private ArtistTileMenu? _artistMenu;
    /// <summary>Culture the menu's strings were read in (they are read once, at build).</summary>
    private string? _artistMenuCulture;
    private Control? _menuOwner;

    private void OnArtistTileContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if (sender is Button tile && tile.DataContext is Artist artist && OpenArtistMenu(tile, artist, PlacementMode.Pointer))
            e.Handled = true;
    }

    /// <summary>Opens the shared artist menu for <paramref name="artist"/> on <paramref name="tile"/>
    /// (a grid tile, a list row, or a list row's 3-dots button).</summary>
    private bool OpenArtistMenu(Control tile, Artist artist, PlacementMode placement)
    {
        if (DataContext is not LibraryArtistsViewModel vm) return false;

        // Rebuilt after a live language switch so the menu follows it.
        if (_artistMenu == null || _artistMenuCulture != Loc.Instance.Culture.Name)
        {
            if (_artistMenu?.Menu.IsOpen == true) _artistMenu.Menu.Close();
            _artistMenuCulture = Loc.Instance.Culture.Name;
            _artistMenu = new ArtistTileMenu(this,
                toggleFavorite: new RelayCommand<Artist>(a => { if (a != null) ToggleFavoriteArtist(a); }),
                chooseImage: new RelayCommand<Artist>(a => { if (a != null) _ = ChangeArtistImageAsync(a); }),
                findImage: new RelayCommand<Artist>(a => { if (a != null) _ = SearchArtistImageAsync(a); }),
                useAlbumCover: new RelayCommand<Artist>(a => { if (a != null) _ = UseAlbumCoverAsync(a); }),
                removeImage: new RelayCommand<Artist>(a => { if (a != null) RemoveArtistImage(a); }),
                snoozeArtist: new RelayCommand<Artist>(a => { if (a != null) SnoozeArtistForMonth(a); }));
        }
        _artistMenu.Bind(artist);
        // GitHub #318: Add to Playlist (the whole selection when the artist is part of it) and Select.
        _artistMenu.BindSelection(artist, vm.AddArtistToPlaylistCommand, vm.SelectArtistCommand, vm.SelectedArtists.Contains(artist));
        // Refreshed in the layout by BindSendToFolder below.
        _artistMenu.UseAlbumCover.IsVisible = vm.CanUseAlbumCover(artist);
        _artistMenu.BindSendToFolder(artist, (DataContext as LibraryArtistsViewModel)?.SendArtistToFolderCommand); // GitHub #121

        var menu = _artistMenu.Menu;
        // Close any menu still open from a previous rapid right-click so menus
        // don't stack on top of each other.
        ContextMenuCoordinator.NotifyOpening(menu);
        MenuOpenAnimation.CloseNow(menu);
        // Detach from the previous owner so Open() doesn't throw
        // "Cannot show ContextMenu on a different control".
        if (_menuOwner != null && !ReferenceEquals(_menuOwner, tile))
            _menuOwner.ContextMenu = null;
        if (menu.Parent is Control prev && !ReferenceEquals(prev, tile))
            prev.ContextMenu = null;
        _menuOwner = tile;
        tile.ContextMenu = menu;
        menu.Placement = placement;
        menu.Open(tile);
        return true;
    }

    /// <summary>
    /// The artist tile's v2 menu: [Select, Add to Playlist, Set as Favorite / Remove from Favorites] ·
    /// [Snooze for a Month, Send to Folder] · [Choose from File, Find Picture Online, Use Album Cover,
    /// Remove Picture], the artist page's "…" groups in the same order. No quick tiles: the
    /// Artists page has no artist-wide play commands.
    /// </summary>
    internal sealed class ArtistTileMenu
    {
        public ContextMenu Menu { get; } = new();
        public MenuItem Favorite { get; }
        public MenuItem Unfavorite { get; }
        public MenuItem SnoozeForMonth { get; }
        public MenuItem ChooseImage { get; }
        public MenuItem FindImage { get; }
        public MenuItem UseAlbumCover { get; }
        public MenuItem RemoveImage { get; }
        public MenuItem SendToFolder { get; }
        public MenuItem Select { get; }
        public MenuItem AddToPlaylist { get; }

        public ArtistTileMenu(Control host, ICommand toggleFavorite, ICommand chooseImage, ICommand findImage, ICommand removeImage, ICommand snoozeArtist,
            ICommand? useAlbumCover = null)
        {
            Menu.Classes.Add(MenuV2.MenuClass);
            var items = Menu.Items;
            // GitHub #318: Select and Add to Playlist head the favorite group, as on a song's menu
            // (shown by BindSelection).
            items.Add(Select = MenuV2.Row(host, Loc.T("Menu.Select"), "MenuLineCheck", visible: false));
            items.Add(AddToPlaylist = MenuV2.Row(host, Loc.T("ArtistDetail.AddPlaylist"), "MenuLinePlaylistAdd", visible: false));
            items.Add(Favorite = MenuV2.Row(host, Loc.T("LibraryArtists.SetAsFavorite"), "MenuLineHeart"));
            items.Add(Unfavorite = MenuV2.Row(host, Loc.T("LibraryArtists.RemoveFromFavorites"), "MenuLineHeart"));
            MenuV2.IconPath(Unfavorite.Icon)?.Classes.Add("mv2-fav");
            // The artist page's "…" groups (owner 12-17): library, then picture with Remove Picture last.
            items.Add(new Separator());
            items.Add(SnoozeForMonth = MenuV2.Row(host, Loc.T("Menu.Snooze"), "MenuLineSnooze"));
            // GitHub #121: the artist's songs → Send to Folder (bound by BindSendToFolder).
            items.Add(SendToFolder = MenuV2.Row(host, Loc.T("SendTo.Title"), "MenuLineSendToFolder", visible: false));
            items.Add(new Separator());
            items.Add(ChooseImage = MenuV2.Row(host, Loc.T("LibraryArtists.ChooseFromFile"), "MenuLineImage"));
            items.Add(FindImage = MenuV2.Row(host, Loc.T("LibraryArtists.FindPictureOnline"), "MenuLineSearch"));
            // Discord 12-04: the newest album's cover as the artist's picture (shown when there is one).
            items.Add(UseAlbumCover = MenuV2.Row(host, Loc.T("LibraryArtists.UseAlbumCover"), "MenuLineAlbum", visible: useAlbumCover != null));
            RemoveImage = MenuV2.Row(host, Loc.T("LibraryArtists.RemovePicture"), "MenuLineTrash");
            RemoveImage.Classes.Add("danger");
            items.Add(RemoveImage);

            Favorite.Command = Unfavorite.Command = toggleFavorite;
            SnoozeForMonth.Command = snoozeArtist;
            ChooseImage.Command = chooseImage;
            FindImage.Command = findImage;
            UseAlbumCover.Command = useAlbumCover;
            RemoveImage.Command = removeImage;
        }

        public void Bind(Artist artist)
        {
            Menu.DataContext = artist;
            foreach (var item in new[] { Favorite, Unfavorite, SnoozeForMonth, ChooseImage, FindImage, UseAlbumCover, RemoveImage })
                item.CommandParameter = artist;
            Favorite.IsVisible = !artist.IsFavorite;
            Unfavorite.IsVisible = artist.IsFavorite;
            RemoveImage.IsVisible = !string.IsNullOrEmpty(artist.ImagePath);
            MenuV2.RefreshLayout(Menu.Items);
        }

        /// <summary>GitHub #318: Add to Playlist and Select for the artist (each hidden when null;
        /// Select also while the artist is selected already). Call after Bind.</summary>
        public void BindSelection(Artist artist, ICommand? addToPlaylist, ICommand? select, bool isSelected)
        {
            AddToPlaylist.Command = addToPlaylist;
            AddToPlaylist.CommandParameter = artist;
            AddToPlaylist.IsVisible = addToPlaylist != null;
            Select.Command = select;
            Select.CommandParameter = artist;
            Select.IsVisible = select != null && !isSelected;
            MenuV2.RefreshLayout(Menu.Items);
        }

        /// <summary>GitHub #121: Send to Folder for the artist (hidden when null). Call after Bind.</summary>
        public void BindSendToFolder(Artist artist, ICommand? command)
        {
            SendToFolder.Command = command;
            SendToFolder.CommandParameter = artist;
            SendToFolder.IsVisible = command != null;
            MenuV2.RefreshLayout(Menu.Items);
        }
    }

    private async Task ChangeArtistImageAsync(Artist artist)
    {
        // Fire-and-forget from the menu: an escaped exception would go unobserved.
        try
        {
            if (DataContext is not LibraryArtistsViewModel vm) return;

            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel == null) return;

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Noctis.Localization.Loc.T("Picker.SelectArtistPicture"),
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType(Noctis.Localization.Loc.T("Picker.Images"))
                    {
                        Patterns = new[] { "*.jpg", "*.jpeg", "*.png", "*.webp", "*.bmp", "*.gif" }
                    }
                }
            });

            if (files.Count == 0) return;

            byte[] data;
            try
            {
                await using var stream = await files[0].OpenReadAsync();
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms);
                data = ms.ToArray();
            }
            catch
            {
                return;
            }

            if (data.Length == 0) return;
            await vm.ChangeArtistImageAsync(artist, data);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ArtistsView] Change artist image failed: {ex.Message}");
        }
    }

    private async Task SearchArtistImageAsync(Artist artist)
    {
        try
        {
            if (DataContext is LibraryArtistsViewModel vm)
                await vm.SearchArtistImageAsync(artist);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ArtistsView] Artist image search failed: {ex.Message}");
        }
    }

    private async Task UseAlbumCoverAsync(Artist artist)
    {
        try
        {
            if (DataContext is LibraryArtistsViewModel vm)
                await vm.UseAlbumCoverAsync(artist);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[ArtistsView] Use album cover failed: {ex.Message}");
        }
    }

    private void RemoveArtistImage(Artist artist)
    {
        if (DataContext is LibraryArtistsViewModel vm)
            vm.RemoveArtistImage(artist);
    }

    private void ToggleFavoriteArtist(Artist artist)
    {
        if (DataContext is LibraryArtistsViewModel vm)
            vm.ToggleFavoriteArtist(artist);
    }

    private void SnoozeArtistForMonth(Artist artist)
    {
        if (DataContext is LibraryArtistsViewModel vm)
            vm.SnoozeArtistForMonthCommand.Execute(artist);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm != null)
        {
            _vm.ArtistRows.CollectionChanged -= OnArtistRowsChanged;
            _vm.ListRows.CollectionChanged -= OnListRowsChanged;
            _vm.ArtistSelectionChanged -= OnArtistSelectionChanged;
        }

        _vm = DataContext as LibraryArtistsViewModel;
        _keyboardArtistId = null;
        if (_vm != null)
        {
            _vm.ArtistRows.CollectionChanged += OnArtistRowsChanged;
            _vm.ListRows.CollectionChanged += OnListRowsChanged;
            _vm.ArtistSelectionChanged += OnArtistSelectionChanged;
            _scrollResetFilterKey = _vm.FilterKey;
            _band ??= new TileRubberBand<Artist>(this, ArtistListBox, BandLayer, BandRect, _vm.SelectedArtists,
                row => (row as ArtistRow)?.Artists, () => { _vm?.SelectionEdited(); PaintSelection(); })
            {
                TileClass = "artist-tile",
                CanStart = () => _vm is { IsListView: false },
            };
        }
    }

    private void OnArtistRowsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // Scroll to top when the active filter (search text) changes, not on every rebuild:
        // a library reload, portrait refresh or favorite toggle keeps the user's place.
        // BUT skip if a scroll restore is pending (returning from artist detail)
        if (_vm == null || _vm.FilterKey == _scrollResetFilterKey)
            return;
        _scrollResetFilterKey = _vm.FilterKey;

        if (!_vm.HasActiveFilter)
            return;
        if (_pendingScrollRestore != null)
            return;

        Dispatcher.UIThread.Post(() =>
        {
            // Both layouts carry the same results (ApplyFilter rebuilds them together).
            foreach (var list in new[] { ArtistListBox, ArtistTable })
                if (list.FindDescendantOfType<ScrollViewer>() is { } sv)
                    sv.Offset = new Vector(0, 0);
        }, DispatcherPriority.Background);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPendingScrollRestore();
        _columnsBinding?.Dispose();
        _columnsBinding = null;

        if (DataContext is LibraryArtistsViewModel vm)
        {
            var sv = ActiveList.FindDescendantOfType<ScrollViewer>();
            if (sv != null)
                vm.SavedScrollOffset = sv.Offset.Y;
        }
        if (_vm != null)
        {
            _vm.ArtistRows.CollectionChanged -= OnArtistRowsChanged;
            _vm.ListRows.CollectionChanged -= OnListRowsChanged;
            _vm.ArtistSelectionChanged -= OnArtistSelectionChanged;
            // The selection does not wait for the page to come back (as on Albums).
            _band?.Cancel();
            _vm.ClearArtistSelection();
        }
        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>The list a pending scroll restore is waiting on (hidden until it lands).</summary>
    private ListBox? _scrollRestoreList;

    private void CancelPendingScrollRestore()
    {
        if (_pendingScrollRestore != null && _scrollRestoreList != null)
        {
            _scrollRestoreList.LayoutUpdated -= _pendingScrollRestore;
            _scrollRestoreList.Opacity = 1;
        }
        _pendingScrollRestore = null;
        _scrollRestoreList = null;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateGridColumns(e.NewSize.Width);
    }

    /// <summary>DockPanel margin (16 + 2) plus the vertical scrollbar's gutter.</summary>
    private const double GridChromeWidth = 30;

    private void UpdateGridColumns(double viewWidth)
    {
        if (viewWidth > 0 && DataContext is LibraryArtistsViewModel vm)
            vm.UpdateGridColumns(viewWidth - GridChromeWidth);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        UpdateGridColumns(Bounds.Width);

        // List view column order, widths and hidden columns persist in Settings.
        _columnsBinding?.Dispose();
        _columnsBinding = TopLevel.GetTopLevel(this)?.DataContext is MainWindowViewModel { Settings: { } settings }
            ? LibraryColumns.BindArtists(Columns, settings)
            : null;

        // Re-subscribe to collection changes (unsubscribed in OnDetachedFromVisualTree)
        if (_vm != null)
        {
            _vm.ArtistRows.CollectionChanged -= OnArtistRowsChanged;
            _vm.ArtistRows.CollectionChanged += OnArtistRowsChanged;
            _vm.ListRows.CollectionChanged -= OnListRowsChanged;
            _vm.ListRows.CollectionChanged += OnListRowsChanged;
            _vm.ArtistSelectionChanged -= OnArtistSelectionChanged;
            _vm.ArtistSelectionChanged += OnArtistSelectionChanged;
            _scrollResetFilterKey = _vm.FilterKey;
        }

        if (DataContext is LibraryArtistsViewModel vm && vm.SavedScrollOffset > 0)
        {
            // Hide the list until scroll is restored to prevent flash-at-top flicker
            var list = ActiveList;
            list.Opacity = 0;
            var targetOffset = vm.SavedScrollOffset;
            var attempts = 0;

            _pendingScrollRestore = (s, args) =>
            {
                attempts++;
                var sv = list.FindDescendantOfType<ScrollViewer>();
                if (sv == null) return;

                // Wait until the ScrollViewer extent is tall enough, with safety limit
                if (sv.Extent.Height < targetOffset && attempts < 10)
                    return;

                // Clamp to actual extent if content shrank since last visit
                var clampedOffset = Math.Min(targetOffset, Math.Max(0, sv.Extent.Height - sv.Viewport.Height));
                sv.Offset = new Vector(0, clampedOffset);
                list.Opacity = 1;
                CancelPendingScrollRestore();
            };

            _scrollRestoreList = list;
            list.LayoutUpdated += _pendingScrollRestore;
        }
    }
}
