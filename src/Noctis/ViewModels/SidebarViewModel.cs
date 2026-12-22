using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Helpers;
using Noctis.Services;
using Noctis.Views;

namespace Noctis.ViewModels;

/// <summary>
/// Manages sidebar navigation state and playlist list.
/// </summary>
public partial class SidebarViewModel : ViewModelBase
{
    private readonly IPersistenceService _persistence;
    private readonly ILibraryService _library;

    [ObservableProperty] private NavItem? _selectedNavItem;
    [ObservableProperty] private bool _isExpanded;

    /// <summary>The Settings sheet is open (MainWindowViewModel): the Settings row holds its
    /// hover look meanwhile (the row never takes the selection, see <see cref="OpensSheet"/>).</summary>
    [ObservableProperty] private bool _isSettingsSheetOpen;
    [ObservableProperty] private int _favoritesCount;

    /// <summary>Top-bar state mirrored by the rail's Back/Search actions.
    /// Set by MainWindowViewModel right after both ViewModels are constructed.</summary>
    [ObservableProperty] private TopBarViewModel? _topBar;

    /// <summary>Folders the user has collapsed this session (default expanded).</summary>
    private readonly HashSet<string> _collapsedFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _foldingFolders = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Folders made with New Folder… (playlist_folders.json). A folder is otherwise
    /// only the Folder name on its playlists; these show even with no playlist in them, until
    /// Remove Folder. Local only: the playlist sync carries no folders at all.</summary>
    private readonly List<string> _savedFolders = new();
    /// <summary>Sidebar place of each saved folder while it is empty (playlist_folder_order.json):
    /// a folder's place is otherwise carried by its playlists' SidebarOrder.</summary>
    private readonly Dictionary<string, int> _savedFolderOrder = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The saved folders or their places changed: the next playlist save writes them too.</summary>
    private bool _foldersDirty;

    /// <summary>Settings › Sidebar › New Playlist and Folder Position (Discord 11-24, sina): new
    /// playlists and folders go first in the list instead of last. Mirrored by MainWindowViewModel.</summary>
    public bool NewPlaylistsAtTop { get; set; }

    /// <summary>Settings › Sidebar › Remove Empty Folders (Discord 11-24, sina): a folder whose last
    /// playlist is moved out or deleted goes too, a New Folder… one included. A new folder that
    /// has not held a playlist yet stays, so it can still be filled. Mirrored by MainWindowViewModel.</summary>
    public bool RemoveEmptyFolders { get; set; }

    /// <summary>GitHub #285: the playlists' order (PlaylistOrder: "default" = the user's own
    /// order). The sidebar sorts inside its groups (pinned, the folders and loose playlists, each
    /// folder's playlists); the Playlists page and the Add to Playlist dialog follow it, and the
    /// dialog's Sort menu and the PLAYLISTS header's Sort Playlists set it. Mirrored to
    /// Settings by MainWindowViewModel.</summary>
    [ObservableProperty] private string _playlistsSortMode = PlaylistOrder.Default;

    partial void OnPlaylistsSortModeChanged(string value)
    {
        var mode = PlaylistOrder.Normalize(value);
        if (mode != value) { PlaylistsSortMode = mode; return; }
        RebuildSidebarRows();
    }

    [RelayCommand]
    private void SetPlaylistsSort(string? mode) => PlaylistsSortMode = PlaylistOrder.Normalize(mode);

    /// <summary>A sorted sidebar takes a new place for a playlist whose name, songs or dates
    /// just changed; the user's own order never moves by itself.</summary>
    private void ResortIfSorted()
    {
        if (PlaylistsSortMode != PlaylistOrder.Default) RebuildSidebarRows();
        else PlaylistRowsChanged?.Invoke(this, EventArgs.Empty); // a renamed tile may leave a search
    }

    /// <summary>Asks for a line of text (title, initial text, hint, confirm label); null = cancelled.
    /// The text prompt pop-up; tests answer it.</summary>
    internal Func<string, string?, string?, string?, Task<string?>> PromptText { get; set; } = Views.TextPromptDialog.ShowAsync;

    /// <summary>Yes/no confirmation pop-up; tests answer it.</summary>
    internal Func<string, Task<bool>> ConfirmAction { get; set; } = Views.ConfirmationDialog.ShowAsync;

    /// <summary>Set by the view: eases a folder's rows shut; the collapse removes them once
    /// the task ends. Null (tests) collapses at once.</summary>
    public Func<string, Task>? FoldFolderRows { get; set; }

    /// <summary>Raised after an expand inserted a folder's rows, so the view can ease them open.</summary>
    public event Action<string>? FolderRowsInserted;

    /// <summary>
    /// Flattened sidebar playlist rows: pinned playlists first, then folder
    /// headers with their (indented) playlists, then loose playlists.
    /// </summary>
    public ObservableCollection<PlaylistNavItem> SidebarRows { get; } = new();

    /// <summary>Main navigation items (Home, Songs, Albums, Artists, Genres, Folders, Playlists, Visualizer, Settings).</summary>
    public ObservableCollection<NavItem> NavItems { get; } = new()
    {
        new NavItem { Key = "home", Label = Loc.T("Nav.Home"), IconGlyph = "HomeIcon" },
        new NavItem { Key = "songs", Label = Loc.T("Nav.Songs"), IconGlyph = "SongsIcon" },
        new NavItem { Key = "albums", Label = Loc.T("Nav.Albums"), IconGlyph = "AlbumsIcon" },
        new NavItem { Key = "artists", Label = Loc.T("Nav.Artists"), IconGlyph = "ArtistsIcon" },
        new NavItem { Key = "genres", Label = Loc.T("Nav.Genres"), IconGlyph = "TagIcon" },
        new NavItem { Key = "folders", Label = Loc.T("Nav.Folders"), IconGlyph = "FoldersIcon" },
        new NavItem { Key = "playlists", Label = Loc.T("Nav.Playlists"), IconGlyph = "PlaylistsIcon" },
        new NavItem { Key = "visualizer", Label = Loc.T("Nav.Visualizer"), IconGlyph = "SidebarVisualizerIcon" },
        new NavItem { Key = "lyricsstudio", Label = Loc.T("Nav.LyricsStudio"), IconGlyph = "SidebarLyricsStudioIcon" },
        new NavItem { Key = "settings", Label = Loc.T("Nav.Settings"), IconGlyph = "SettingsIcon" },
    };

    /// <summary>Favorites navigation item (below divider).</summary>
    public ObservableCollection<NavItem> FavoritesItems { get; } = new()
    {
        new NavItem { Key = "favorites", Label = Loc.T("Nav.Favorites"), IconGlyph = "FavoritesIcon" },
    };

    /// <summary>Resource key for a section's label, by nav key.</summary>
    public static string LabelKey(string navKey) => navKey switch
    {
        "home" => "Nav.Home", "songs" => "Nav.Songs", "albums" => "Nav.Albums", "artists" => "Nav.Artists",
        "genres" => "Nav.Genres", "folders" => "Nav.Folders", "playlists" => "Nav.Playlists", "visualizer" => "Nav.Visualizer", "lyricsstudio" => "Nav.LyricsStudio",
        "settings" => "Nav.Settings", "favorites" => "Nav.Favorites", "server" => "Nav.Server", "cd" => "Nav.AudioCd",
        "inbox" => "Nav.Inbox", "wishlist" => "Nav.Wishlist",
        _ => navKey,
    };

    /// <summary>Re-labels the section items after a language switch (labels are plain strings, not bindings).</summary>
    private void RelabelSections()
    {
        foreach (var item in NavItems.Concat(FavoritesItems).Concat(_pageItems.Values).Distinct())
            item.Label = Loc.T(LabelKey(item.Key));
    }

    /// <summary>User-created playlists shown in sidebar with artwork thumbnails.</summary>
    public ObservableCollection<PlaylistNavItem> PlaylistItems { get; } = new();

    /// <summary>The underlying playlist models as observable collection.</summary>
    public ObservableCollection<Playlist> Playlists { get; } = new();

    /// <summary>Fires when the user selects a different navigation item.</summary>
    public event EventHandler<string>? NavigationRequested;
    public event EventHandler<Guid>? PlaylistTracksChanged;

    /// <summary>The Edit Playlist dialog saved this playlist (name, description, cover, star,
    /// folder). An open playlist page refreshes its header from it, whichever menu opened the
    /// dialog.</summary>
    public event EventHandler<Guid>? PlaylistEdited;

    public SidebarViewModel(IPersistenceService persistence, ILibraryService library)
    {
        _persistence = persistence;
        _library = library;
        _library.LibraryUpdated += (_, _) => RefreshFavoritesCount();
        _library.LibraryUpdated += (_, _) => Dispatcher.UIThread.Post(() => UiStallWatchdog.Time("SidebarPlaylistCounts", RefreshPlaylistCounts));
        _library.FavoritesChanged += (_, _) => RefreshFavoritesCount();
        _library.LibraryUpdated += (_, _) => Dispatcher.UIThread.Post(() => UiStallWatchdog.Time("SidebarInbox", RefreshInbox));
        // The playlist rows' "31 songs · 1 hr 47 min" (MetaText) is built text too.
        Loc.Instance.CultureChanged += (_, _) => { RelabelSections(); RefreshPlaylistCounts(); };
    }

    /// <summary>Settings › Library › Inbox for New Music, mirrored by MainWindowViewModel.</summary>
    private bool _inboxEnabled;

    /// <summary>Follows the Inbox setting: the entry shows while it is on (UI thread).</summary>
    public void SetInboxEnabled(bool enabled)
    {
        _inboxEnabled = enabled;
        RefreshInbox();
    }

    /// <summary>
    /// Shows the "Inbox" entry (below Folders) while the setting is on or songs still wait
    /// in it, with their count and the accent dot while any do. UI thread.
    /// </summary>
    public void RefreshInbox()
    {
        var count = _library.InboxTracks.Count;
        SetOptionalSectionVisible(_inboxEnabled || count > 0, "inbox");
        // The row is kept while hidden (GitHub #199), so its count stays current for when it returns.
        var item = GetPageItem("inbox");
        item.Count = count;
        item.ShowBadge = count > 0;
    }

    /// <summary>True while the Inbox page exists (setting on or songs waiting), even when the
    /// user hid its entry: a hidden page is still reachable.</summary>
    public bool IsInboxSectionVisible => IsPagePresent("inbox");

    /// <summary>
    /// GitHub #279: the "Wishlist" entry (after Playlists) shows while the Wishlist holds a
    /// release, so nobody who never adds one sees an empty page; it follows each add and remove
    /// (an artist page's Not in Library tab, the Wishlist page itself, Reset Everything).
    /// The service raises Changed on the caller's thread: the rail moves on the UI thread.
    /// </summary>
    public void AttachWishlist(WishlistService wishlist)
    {
        wishlist.Changed += (_, _) =>
        {
            if (Dispatcher.UIThread.CheckAccess()) RefreshWishlist(wishlist);
            else Dispatcher.UIThread.Post(() => RefreshWishlist(wishlist));
        };
        RefreshWishlist(wishlist);
    }

    private void RefreshWishlist(WishlistService wishlist) => SetOptionalSectionVisible(wishlist.Count > 0, "wishlist");

    /// <summary>True while the Wishlist holds a release (whether or not the user hid its entry).</summary>
    public bool IsWishlistSectionVisible => IsPagePresent("wishlist");

    /// <summary>
    /// Shows or hides the "Server" entry (between Playlists and Settings). The item
    /// is inserted/removed rather than IsVisible-toggled so the collapsed ListBoxItem
    /// container doesn't leave a dead gap in the rail.
    /// </summary>
    public void SetServerSectionVisible(bool visible)
        => SetOptionalSectionVisible(visible, "server");

    /// <summary>
    /// Shows or hides the "Visualizer" entry (Settings › Plugins › Built-in Features › Audio
    /// Visualizer). It goes back to its place after Playlists.
    /// </summary>
    public void SetVisualizerSectionVisible(bool visible)
        => SetOptionalSectionVisible(visible, "visualizer");

    /// <summary>True while the Visualizer page exists (Built-in Features), even when hidden.</summary>
    public bool IsVisualizerSectionVisible => IsPagePresent("visualizer");

    /// <summary>
    /// Shows or hides the "Audio CD" entry. It sits after Server (when present),
    /// otherwise directly above Settings, and only exists while an optical drive does.
    /// </summary>
    public void SetAudioCdSectionVisible(bool visible)
        => SetOptionalSectionVisible(visible, "cd");

    /// <summary>The page comes or goes with its feature; where it sits and whether it shows
    /// follow the user's layout (see SidebarViewModel.Layout.cs). The item is inserted/removed
    /// rather than IsVisible-toggled so a collapsed ListBoxItem never leaves a dead gap.</summary>
    private void SetOptionalSectionVisible(bool visible, string key) => SetPagePresent(key, visible);

    private bool _suppressNavigationRequest;

    partial void OnSelectedNavItemChanged(NavItem? oldValue, NavItem? newValue)
    {
        if (_suppressNavigationRequest) return;

        // Folder headers toggle expansion instead of navigating; restore the
        // previously selected item so the highlight doesn't move.
        // The toggle is deferred: this setter runs inside the ListBox's selection
        // commit, and rebuilding SidebarRows there makes Avalonia's SelectionModel
        // enumerate stale indices against the shrunken collection —
        // ArgumentOutOfRangeException, app crash (reported on Linux/X11).
        if (newValue is PlaylistNavItem { IsFolder: true } folder)
        {
            Dispatcher.UIThread.Post(async () =>
            {
                SetSelectedNavItemSilently(oldValue);
                await ToggleFolderAnimatedAsync(folder);
            });
            return;
        }

        if (newValue != null)
            NavigationRequested?.Invoke(this, newValue.Key);
    }

    /// <summary>Fires NavigationRequested for the already-selected item. The nav ListBoxes
    /// only raise SelectionChanged when the selection actually changes, so a click on the
    /// item that is already highlighted (e.g. Home while inside an album opened from Home)
    /// never reaches OnSelectedNavItemChanged — the view routes those clicks here.</summary>
    public void RequestNavigation(NavItem item) => NavigationRequested?.Invoke(this, item.Key);

    /// <summary>True for an entry that opens a sheet over the current page instead of going
    /// to a page (Settings): its row never takes the selection, so the highlight stays on the
    /// section the user is in.</summary>
    public static bool OpensSheet(NavItem item) => item.Key == "settings" || item is PluginNavItem;

    /// <summary>
    /// Toggles a folder header the user clicked, easing its rows (see <see cref="FoldFolderRows"/>
    /// and <see cref="FolderRowsInserted"/>). A collapse removes the rows only once they have
    /// folded; a click while they are still folding is ignored, or it would toggle the folder
    /// back open against rows about to be removed.
    /// </summary>
    public async Task ToggleFolderAnimatedAsync(PlaylistNavItem folder)
    {
        if (!_foldingFolders.Add(folder.Label)) return;
        try
        {
            if (folder.IsExpanded && FoldFolderRows is { } fold)
            {
                folder.IsExpanded = false; // the chevron turns with the fold
                await fold(folder.Label);
                ToggleFolderExpansion(folder.Label);
                return;
            }

            var opening = !folder.IsExpanded;
            ToggleFolderExpansion(folder.Label);
            if (opening) FolderRowsInserted?.Invoke(folder.Label);
        }
        finally { _foldingFolders.Remove(folder.Label); }
    }

    /// <summary>Collapses or expands a sidebar playlist folder and rebuilds the rows.
    /// Must never be called from inside a ListBox selection change (see above).</summary>
    public void ToggleFolderExpansion(string folderName)
    {
        if (!_collapsedFolders.Remove(folderName))
            _collapsedFolders.Add(folderName);
        RebuildSidebarRows();
    }

    /// <summary>Sets SelectedNavItem without firing NavigationRequested. Used to restore the
    /// highlighted item when a sidebar click triggers a modal (e.g. Settings) instead of a page nav.</summary>
    public void SetSelectedNavItemSilently(NavItem? value)
    {
        _suppressNavigationRequest = true;
        try { SelectedNavItem = value; }
        finally { _suppressNavigationRequest = false; }
    }

    /// <summary>Recalculates the number of favorited tracks off the UI thread.</summary>
    public void RefreshFavoritesCount()
    {
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var count = _library.Tracks.Count(t => t.IsFavorite);
            Dispatcher.UIThread.Post(() => FavoritesCount = count);
        });
    }

    /// <summary>Loads playlists from persistence.</summary>
    public async Task LoadPlaylistsAsync()
    {
        var loadedPlaylists = await _persistence.LoadPlaylistsAsync();
        SetSavedFolders(await _persistence.LoadPlaylistFoldersAsync());
        SetSavedFolderOrder(await _persistence.LoadPlaylistFolderOrderAsync());
        // The highlighted playlist keeps its highlight: its row is rebuilt below.
        var selectedPlaylist = SelectedNavItem?.PlaylistId;
        Playlists.Clear();
        PlaylistItems.Clear();

        foreach (var pl in loadedPlaylists)
        {
            Playlists.Add(pl);
            PlaylistItems.Add(BuildPlaylistNavItem(pl));
        }

        RebuildSidebarRows();
        if (selectedPlaylist is { } selected && PlaylistItems.FirstOrDefault(n => n.PlaylistId == selected) is { } again)
            SetSelectedNavItemSilently(again);
        PlaylistsReloaded?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// <see cref="LoadPlaylistsAsync"/> read the playlists again (a sync from a phone or another
    /// computer, an import, a reset): every <see cref="Playlist"/> in <see cref="Playlists"/> is a
    /// new object, so a page holding one must take the new one (same id) or it shows and edits
    /// a copy nothing saves.
    /// </summary>
    public event EventHandler? PlaylistsReloaded;

    /// <summary>
    /// Rebuilds the flattened sidebar rows: pinned playlists, then the folders (with
    /// their playlists when expanded) and loose playlists in the order they were dragged
    /// to; never-dragged ones after them as before (folders alphabetical, then loose).
    /// Syncs the collection in place instead of Clear+refill: tearing down the
    /// row under the pointer mid-click dropped the sidebar wrapper's
    /// IsPointerOver for a frame, which the hover-expand handler in MainWindow
    /// read as the cursor leaving — the rail snapped shut and reopened on
    /// every folder toggle.
    /// </summary>
    public void RebuildSidebarRows()
    {
        var customKeys = new List<string>();
        var desired = BuildRows(PlaylistItems, _collapsedFolders, FolderOrders(), SidebarOrders(), _savedFolders,
            PlaylistsSortMode, PlaylistOrder.Lookup(Playlists), customKeys);
        _customTopLevelKeys = customKeys;

        // Folder headers are synthesized fresh by BuildRows; swap in the live
        // instances (matched by key) so their ListBox containers survive.
        for (int i = 0; i < desired.Count; i++)
        {
            if (!desired[i].IsFolder) continue;
            var existing = SidebarRows.FirstOrDefault(r =>
                r.IsFolder && string.Equals(r.Key, desired[i].Key, StringComparison.OrdinalIgnoreCase));
            if (existing == null) continue;
            existing.Label = desired[i].Label;
            existing.IsExpanded = desired[i].IsExpanded;
            existing.TrackCount = desired[i].TrackCount;
            existing.GroupPosition = desired[i].GroupPosition;
            desired[i] = existing;
        }

        // Rows leaving (a closed folder's playlists) go first. Left in place, the loop below
        // Moved every row under them up past them instead, and the ListBox treats a Move as
        // remove + insert: those rows got new containers and their cover collages reloaded,
        // a visible flash under a folder that had just closed.
        var keep = new HashSet<PlaylistNavItem>(desired);
        for (int i = SidebarRows.Count - 1; i >= 0; i--)
            if (!keep.Contains(SidebarRows[i])) SidebarRows.RemoveAt(i);

        // Minimal moves/inserts; desired rows are distinct, so a row not yet
        // placed sits at an index >= i (or is absent). Excess rows fall off the end.
        for (int i = 0; i < desired.Count; i++)
        {
            var at = SidebarRows.IndexOf(desired[i]);
            if (at == i) continue;
            if (at > i) SidebarRows.Move(at, i);
            else SidebarRows.Insert(i, desired[i]);
        }
        while (SidebarRows.Count > desired.Count)
            SidebarRows.RemoveAt(SidebarRows.Count - 1);
        PlaylistRowsChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The rows were rebuilt, or a playlist's name, songs or dates changed in place:
    /// the Playlists page sorts and filters its tiles again (it only saw adds and removes).</summary>
    public event EventHandler? PlaylistRowsChanged;

    /// <summary>
    /// Pure row-ordering logic, kept static for unit tests. Mutates IsInFolder and
    /// GroupPosition on playlist items and synthesizes folder header rows. <paramref name="folderOrder"/>
    /// maps folders the user dragged into place to their position (see FolderOrders).
    /// <paramref name="sidebarOrder"/> maps top-level entries (row keys: "folder:Name",
    /// "playlist:id") the user placed among each other to their position (see
    /// SidebarOrders); the rest follow them in the old layout, folders then loose playlists.
    /// <paramref name="emptyFolders"/> are folders shown even with no playlist in them (New
    /// Folder…); one that has playlists is just that folder.
    /// <paramref name="sortMode"/> (GitHub #285, PlaylistOrder) sorts inside each group: the
    /// pinned playlists, the folders and loose playlists (a folder by its name, its newest
    /// playlist's dates or all its songs), and each folder's playlists; "default" or null keeps
    /// the order above. <paramref name="playlistOf"/> gives a row's playlist for the dates.
    /// <paramref name="customTopLevelKeys"/>, when given, receives the folders and loose
    /// playlists in the user's own order (the drags place entries in that order, not the sorted one).
    /// </summary>
    public static List<PlaylistNavItem> BuildRows(
        IEnumerable<PlaylistNavItem> items, ISet<string> collapsedFolders,
        IReadOnlyDictionary<string, int>? folderOrder = null,
        IReadOnlyDictionary<string, int>? sidebarOrder = null,
        IEnumerable<string>? emptyFolders = null,
        string? sortMode = null,
        Func<PlaylistNavItem, Playlist?>? playlistOf = null,
        List<string>? customTopLevelKeys = null)
    {
        var rows = new List<PlaylistNavItem>();
        var all = items.ToList();
        var sorted = PlaylistOrder.Normalize(sortMode) != PlaylistOrder.Default;
        playlistOf ??= _ => null;
        List<PlaylistNavItem> Sorted(IEnumerable<PlaylistNavItem> group)
            => sorted ? PlaylistOrder.Sort(group, sortMode, playlistOf) : group.ToList();

        foreach (var item in Sorted(all.Where(i => i.IsPinned)))
        {
            item.IsInFolder = false;
            item.GroupPosition = SidebarGroupPosition.None;
            rows.Add(item);
        }

        var unpinned = all.Where(i => !i.IsPinned).ToList();

        // The old layout (folders, then loose playlists), then the placed entries moved to
        // the front in their order. OrderBy is stable, so unplaced ones keep the old layout.
        var folders = unpinned
            .Where(i => !string.IsNullOrWhiteSpace(i.Folder))
            .GroupBy(i => i.Folder.Trim(), StringComparer.OrdinalIgnoreCase)
            .Select(g => (Name: g.Key, Items: g.ToList()))
            .ToList();
        if (emptyFolders != null)
        {
            // A pinned playlist leaves its folder's rows, not the folder: it still holds it.
            var held = new HashSet<string>(all.Select(i => i.Folder.Trim()).Where(f => f.Length > 0), StringComparer.OrdinalIgnoreCase);
            foreach (var name in emptyFolders)
            {
                var folder = name.Trim();
                if (folder.Length > 0 && held.Add(folder)) folders.Add((folder, new List<PlaylistNavItem>()));
            }
        }

        var entries = folders
            .OrderBy(g => FolderRank(folderOrder, g.Name))
            .ThenBy(g => g.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => (Key: $"folder:{g.Name}", Folder: (string?)g.Name, g.Items))
            .Concat(unpinned
                .Where(i => string.IsNullOrWhiteSpace(i.Folder))
                .Select(i => (i.Key, Folder: (string?)null, Items: new List<PlaylistNavItem> { i })))
            .OrderBy(e => FolderRank(sidebarOrder, e.Key))
            .ToList();
        customTopLevelKeys?.AddRange(entries.Select(e => e.Key));

        if (sorted)
        {
            DateTime Newest(List<PlaylistNavItem> members, Func<Playlist, DateTime> date)
                => members.Select(playlistOf).OfType<Playlist>().Select(date).DefaultIfEmpty(DateTime.MinValue).Max();
            entries = PlaylistOrder.Sort(entries, sortMode,
                e => e.Folder ?? e.Items[0].Label,
                e => Newest(e.Items, p => p.CreatedAt),
                e => Newest(e.Items, p => p.ModifiedAt),
                e => e.Items.Sum(i => i.TrackCount));
            entries = entries.Select(e => e.Folder == null ? e : (e.Key, e.Folder, Sorted(e.Items))).ToList();
        }

        foreach (var (key, folder, members) in entries)
        {
            if (folder == null)
            {
                members[0].IsInFolder = false;
                members[0].GroupPosition = SidebarGroupPosition.None;
                rows.Add(members[0]);
                continue;
            }

            var expanded = !collapsedFolders.Contains(folder);
            rows.Add(new PlaylistNavItem
            {
                Key = key,
                Label = folder,
                IsFolder = true,
                IsExpanded = expanded,
                TrackCount = members.Count,
                // An empty folder draws no open tray (nothing under it to hold).
                GroupPosition = expanded && members.Count > 0 ? SidebarGroupPosition.Header : SidebarGroupPosition.None,
            });

            if (!expanded)
            {
                foreach (var item in members) item.GroupPosition = SidebarGroupPosition.None;
                continue;
            }
            for (var m = 0; m < members.Count; m++)
            {
                members[m].IsInFolder = true;
                members[m].GroupPosition = m == members.Count - 1 ? SidebarGroupPosition.Last : SidebarGroupPosition.Member;
                rows.Add(members[m]);
            }
        }

        return rows;
    }

    /// <summary>Entries that were never dragged sort after the ones that were.</summary>
    private static int FolderRank(IReadOnlyDictionary<string, int>? order, string key)
        => order != null && order.TryGetValue(key, out var rank) ? rank : int.MaxValue;

    /// <summary>Sidebar position of each folder the user dragged into place, read from its
    /// playlists (Playlist.FolderOrder), so it persists with them.</summary>
    private Dictionary<string, int> FolderOrders()
    {
        var orders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var pl in Playlists)
        {
            var folder = pl.Folder.Trim();
            if (folder.Length == 0 || pl.FolderOrder <= 0) continue;
            orders[folder] = Math.Max(pl.FolderOrder, orders.GetValueOrDefault(folder));
        }
        return orders;
    }

    /// <summary>Position of an existing folder (0 = never dragged, or no such folder). A
    /// playlist filed into a folder takes it, so the folder stays where it was put.</summary>
    private int FolderOrderOf(string folder) => FolderOrders().GetValueOrDefault(folder.Trim());

    /// <summary>Sidebar position of each top-level entry the user dragged into place, by row
    /// key ("folder:Name" / "playlist:id"), read from Playlist.SidebarOrder so it persists
    /// with the playlists.</summary>
    private Dictionary<string, int> SidebarOrders()
    {
        var orders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var pl in Playlists)
        {
            if (pl.SidebarOrder <= 0) continue;
            var key = EntryKey(pl);
            orders[key] = Math.Max(pl.SidebarOrder, orders.GetValueOrDefault(key));
        }
        // An empty saved folder has no playlist to carry its place: it keeps its own.
        foreach (var (folder, place) in _savedFolderOrder)
            if (place > 0 && !HasPlaylistsIn(folder)) orders[$"folder:{folder}"] = place;
        return orders;
    }

    private bool HasPlaylistsIn(string folder)
        => Playlists.Any(p => string.Equals(p.Folder.Trim(), folder.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Row key of the top-level entry a playlist sits in: its folder, or itself.</summary>
    private static string EntryKey(Playlist pl)
        => pl.Folder.Trim() is { Length: > 0 } folder ? $"folder:{folder}" : $"playlist:{pl.Id}";

    /// <summary>
    /// Files <paramref name="playlist"/> into <paramref name="folder"/> (empty = no folder).
    /// Joining an existing folder takes that folder's places, so the folder stays where it
    /// was put; otherwise the playlist keeps its own sidebar place, so a new folder shows up
    /// where the playlist was and one taken out of a folder lands right after it.
    /// </summary>
    private void FileIntoFolder(Playlist playlist, string folder)
    {
        folder = folder.Trim();
        var left = playlist.Folder.Trim();
        var leftPlace = playlist.SidebarOrder;
        var members = folder.Length == 0 ? new List<Playlist>() : Playlists
            .Where(p => p != playlist && string.Equals(p.Folder.Trim(), folder, StringComparison.OrdinalIgnoreCase))
            .ToList();
        playlist.FolderOrder = FolderOrderOf(folder);
        if (members.Count > 0) playlist.SidebarOrder = members.Max(p => p.SidebarOrder);
        // An empty saved folder that has a place (put at the top, or dragged) keeps it.
        else if (folder.Length > 0 && _savedFolderOrder.TryGetValue(folder, out var place) && place > 0)
            playlist.SidebarOrder = place;
        playlist.Folder = folder;
        if (left.Length > 0 && !string.Equals(left, folder, StringComparison.OrdinalIgnoreCase))
            LeftFolder(left, leftPlace);
    }

    /// <summary>
    /// A playlist left <paramref name="folder"/> (moved out or deleted). When it was the last one:
    /// with Remove Empty Folders on, the folder goes (Discord 11-24, sina); otherwise a saved
    /// (New Folder…) folder stays, empty, at the place it had (<paramref name="place"/>). A folder
    /// that only existed through its playlists disappears either way, as before.
    /// </summary>
    private void LeftFolder(string folder, int place)
    {
        if (HasPlaylistsIn(folder)) return;
        if (RemoveEmptyFolders)
        {
            if (ForgetSavedFolder(folder)) _foldersDirty = true;
            _collapsedFolders.Remove(folder);
        }
        else if (place > 0 && _savedFolders.Contains(folder, StringComparer.OrdinalIgnoreCase))
        {
            _savedFolderOrder[folder] = place;
            _foldersDirty = true;
        }
    }

    /// <summary>Saves the playlists, and the saved folders when they changed with them.</summary>
    private async Task SavePlaylistsAndFoldersAsync()
    {
        await _persistence.SavePlaylistsAsync(Playlists.ToList());
        if (!_foldersDirty) return;
        _foldersDirty = false;
        await SaveFoldersAsync();
    }

    /// <summary>
    /// A new playlist goes into the list: last, or with New Playlist and Folder Position = Top
    /// (Discord 11-24, sina) first: first in its folder, or first among the folders and loose
    /// playlists (below the pinned ones), saved as SidebarOrder like a drag.
    /// </summary>
    private void AddNewPlaylist(Playlist playlist)
    {
        if (!NewPlaylistsAtTop)
        {
            Playlists.Add(playlist);
            PlaylistItems.Add(BuildPlaylistNavItem(playlist));
        }
        else
        {
            Playlists.Insert(0, playlist);
            PlaylistItems.Insert(0, BuildPlaylistNavItem(playlist));
            if (!playlist.IsPinned && playlist.Folder.Trim().Length == 0) PlaceFirst($"playlist:{playlist.Id}");
        }
        RebuildSidebarRows();
    }

    /// <summary>
    /// A playlist the importer wrote straight to playlists.json (Import Playlist, a link) came
    /// back from the reload last: with New Playlist and Folder Position = Top it moves first,
    /// like one made here.
    /// </summary>
    public async Task PlaceImportedPlaylistAsync(Guid id)
    {
        if (!NewPlaylistsAtTop) return;
        var playlist = Playlists.FirstOrDefault(p => p.Id == id);
        if (playlist == null) return;
        Playlists.Remove(playlist);
        var item = PlaylistItems.FirstOrDefault(i => i.PlaylistId == id);
        if (item != null) PlaylistItems.Remove(item);
        AddNewPlaylist(playlist);
        await SavePlaylistsAndFoldersAsync();
    }

    /// <summary>Puts the top-level entry <paramref name="key"/> first and saves the order.</summary>
    private void PlaceFirst(string key)
    {
        var keys = TopLevelKeys();
        keys.RemoveAll(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
        keys.Insert(0, key);
        ApplyTopLevelOrder(keys);
    }

    /// <summary>Keys of the top-level sidebar entries (folders and loose playlists, not the
    /// pinned ones) in the user's own order, as the last rebuild laid them out: the order shown
    /// unless a sort (GitHub #285) is on, which must not be saved over the user's order.</summary>
    private List<string> TopLevelKeys() => _customTopLevelKeys.ToList();

    private List<string> _customTopLevelKeys = new();

    /// <summary>
    /// Saves <paramref name="keys"/> as the top-level order: every entry's position goes to
    /// Playlist.SidebarOrder (all of a folder's playlists), and each folder's rank among the
    /// folders to FolderOrder, kept in step so an older build still shows the folders in
    /// this order.
    /// </summary>
    private void ApplyTopLevelOrder(IReadOnlyList<string> keys)
    {
        var folderRank = 0;
        for (var i = 0; i < keys.Count; i++)
        {
            if (keys[i].StartsWith("folder:", StringComparison.Ordinal))
            {
                var folder = keys[i]["folder:".Length..];
                folderRank++;
                foreach (var pl in Playlists.Where(p => string.Equals(p.Folder.Trim(), folder, StringComparison.OrdinalIgnoreCase)))
                {
                    pl.SidebarOrder = i + 1;
                    pl.FolderOrder = folderRank;
                }
                // An empty saved folder keeps its place itself (no playlist to carry it).
                if (!HasPlaylistsIn(folder) && _savedFolders.Contains(folder, StringComparer.OrdinalIgnoreCase)
                    && _savedFolderOrder.GetValueOrDefault(folder) != i + 1)
                {
                    _savedFolderOrder[folder] = i + 1;
                    _foldersDirty = true;
                }
            }
            else if (keys[i].StartsWith("playlist:", StringComparison.Ordinal)
                     && Guid.TryParse(keys[i]["playlist:".Length..], out var id)
                     && Playlists.FirstOrDefault(p => p.Id == id) is { } loose
                     && loose.Folder.Trim().Length == 0)
            {
                loose.SidebarOrder = i + 1;
            }
        }
    }

    /// <summary>Moves the top-level entry <paramref name="movedKey"/> right before/after the entry
    /// <paramref name="targetKey"/> and saves the order. False when the target is not top-level.</summary>
    private bool PlaceTopLevel(string movedKey, string targetKey, bool placeAfter)
    {
        var keys = TopLevelKeys();
        keys.RemoveAll(k => string.Equals(k, movedKey, StringComparison.OrdinalIgnoreCase));
        var at = keys.FindIndex(k => string.Equals(k, targetKey, StringComparison.OrdinalIgnoreCase));
        if (at < 0) return false;
        keys.Insert(at + (placeAfter ? 1 : 0), movedKey);
        ApplyTopLevelOrder(keys);
        return true;
    }

    /// <summary>Existing folder names, for suggestions in the edit dialog.</summary>
    public IReadOnlyList<string> GetFolderNames() =>
        Playlists
            .Select(p => p.Folder.Trim())
            .Concat(_savedFolders)
            .Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();

    /// <summary>Pins/unpins a playlist in the sidebar and persists.</summary>
    public async Task TogglePinAsync(Guid playlistId)
    {
        var playlist = Playlists.FirstOrDefault(p => p.Id == playlistId);
        if (playlist == null) return;

        playlist.IsPinned = !playlist.IsPinned;
        var navItem = PlaylistItems.FirstOrDefault(n => n.PlaylistId == playlistId);
        if (navItem != null) navItem.IsPinned = playlist.IsPinned;

        RebuildSidebarRows();
        await _persistence.SavePlaylistsAsync(Playlists.ToList());
    }

    /// <summary>
    /// Songs the playlist page will actually list: entries the library resolves. Songs under
    /// a hidden library folder (or files gone from disk) don't resolve, and the sidebar said
    /// "4 songs" over a page of 2. Before the library has loaded nothing resolves yet, so the
    /// stored count stands in until <see cref="RefreshPlaylistCounts"/> runs.
    /// </summary>
    private int CountShownTracks(Playlist pl)
    {
        if (_library.Tracks.Count == 0) return pl.TrackIds.Count;
        // A smart playlist keeps rules, not ids: its tile said "0 tracks" over a full page.
        if (pl.IsSmartPlaylist) return SmartPlaylistEvaluator.Evaluate(pl, _library.Tracks).Count;
        var shown = 0;
        foreach (var id in pl.TrackIds)
            if (_library.GetTrackById(id) != null && !_library.IsOffline(id)) shown++;
        return shown;
    }

    /// <summary>Re-resolves every playlist row's count, meta line and collage after the
    /// library changed (load, scan, a folder hidden or shown).</summary>
    private void RefreshPlaylistCounts()
    {
        foreach (var navItem in PlaylistItems)
        {
            if (navItem.PlaylistId is not { } id) continue;
            var playlist = Playlists.FirstOrDefault(p => p.Id == id);
            if (playlist != null) ApplyRebuilt(navItem, BuildPlaylistNavItem(playlist));
        }
        ResortIfSorted();
    }

    /// <summary>The playlist page removed or reordered songs: the playlist's row (the sidebar's and
    /// the Playlists tile's) takes its new count, length and cover collage, as an add does.</summary>
    public void RefreshPlaylistRow(Guid playlistId)
    {
        var playlist = Playlists.FirstOrDefault(p => p.Id == playlistId);
        var navItem = PlaylistItems.FirstOrDefault(n => n.PlaylistId == playlistId);
        if (playlist != null && navItem != null) ApplyRebuilt(navItem, BuildPlaylistNavItem(playlist));
        ResortIfSorted();
    }

    private static void ApplyRebuilt(PlaylistNavItem navItem, PlaylistNavItem rebuilt)
    {
        navItem.TrackCount = rebuilt.TrackCount;
        navItem.MetaText = rebuilt.MetaText;
        navItem.Art1 = rebuilt.Art1;
        navItem.Art2 = rebuilt.Art2;
        navItem.Art3 = rebuilt.Art3;
        navItem.Art4 = rebuilt.Art4;
    }

    /// <summary>Builds a PlaylistNavItem with resolved artwork for sidebar display.</summary>
    private PlaylistNavItem BuildPlaylistNavItem(Playlist pl)
    {
        var item = new PlaylistNavItem
        {
            Key = $"playlist:{pl.Id}",
            Label = pl.Name,
            IconGlyph = pl.IsSmartPlaylist ? "SmartPlaylistIcon" : "PlaylistsIcon",
            IsSmartPlaylist = pl.IsSmartPlaylist,
            PlaylistId = pl.Id,
            TrackCount = CountShownTracks(pl),
            CoverArtPath = pl.CoverArtPath,
            Color = pl.Color,
            IsPinned = pl.IsPinned,
            Folder = pl.Folder,
        };

        // "16 songs · 54 min" meta line for the Playlists grid tiles
        var totalDuration = TimeSpan.Zero;
        var smartTracks = pl.IsSmartPlaylist ? SmartPlaylistEvaluator.Evaluate(pl, _library.Tracks) : null;
        if (smartTracks != null)
        {
            foreach (var t in smartTracks)
                totalDuration += t.Duration;
        }
        else
        {
            foreach (var trackId in pl.TrackIds)
            {
                var t = _library.GetTrackById(trackId);
                if (t != null && !_library.IsOffline(trackId)) totalDuration += t.Duration;
            }
        }
        item.MetaText = $"{Loc.Plural("Count.Songs", item.TrackCount)} · {DurationText.PlaylistLength(totalDuration)}";

        // Resolve up to 4 unique album arts for collage thumbnail
        if (string.IsNullOrEmpty(pl.CoverArtPath))
        {
            var uniqueArts = new List<string>();
            var seenAlbums = new HashSet<Guid>();
            // A smart playlist keeps rules, not ids: its covers are the songs the rules pick
            // (as its page's header shows), not the empty id list's plain icon.
            IEnumerable<Track?> tracks = smartTracks != null ? smartTracks : pl.TrackIds.Select(_library.GetTrackById);
            foreach (var track in tracks)
            {
                if (uniqueArts.Count >= 4) break;
                if (track?.AlbumArtworkPath != null && seenAlbums.Add(track.AlbumId))
                    uniqueArts.Add(track.AlbumArtworkPath);
            }
            if (uniqueArts.Count > 0) item.Art1 = uniqueArts[0];
            if (uniqueArts.Count > 1) item.Art2 = uniqueArts[1];
            if (uniqueArts.Count > 2) item.Art3 = uniqueArts[2];
            if (uniqueArts.Count > 3) item.Art4 = uniqueArts[3];
            // Fill empty collage cells so the 2x2 grid has no gaps
            if (uniqueArts.Count == 3) item.Art4 = uniqueArts[0];
            if (uniqueArts.Count == 2) { item.Art3 = uniqueArts[1]; item.Art4 = uniqueArts[0]; }
        }

        return item;
    }

    [RelayCommand]
    private Task CreatePlaylist() => CreatePlaylistCoreAsync(folder: null);

    /// <summary>Folder header context menu: "New Playlist in folder" lands inside that folder.</summary>
    [RelayCommand]
    private Task NewPlaylistInFolder(PlaylistNavItem? item)
        => CreatePlaylistCoreAsync(item is { IsFolder: true } ? item.Label : null);

    /// <summary>Sidebar header context menu: same dialog the Playlists page "New" menu opens.</summary>
    [RelayCommand]
    private Task CreateSmartPlaylistFromSidebar() => CreateSmartPlaylistAsync();

    private async Task CreatePlaylistCoreAsync(string? folder)
    {
        var dialogVm = new CreatePlaylistDialogViewModel();
        var dialog = new CreatePlaylistDialog
        {
            DataContext = dialogVm
        };

        bool playlistCreated = false;
        string playlistName = string.Empty;
        string playlistDescription = string.Empty;

        dialogVm.PlaylistCreated += (_, args) =>
        {
            playlistCreated = true;
            playlistName = args.Name;
            playlistDescription = args.Description;
        };

        dialogVm.CloseRequested += (_, _) => _ = dialog.CloseAnimatedAsync();

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow is Window owner)
        {
            DialogHelper.SizeToOwner(dialog, owner);
            await dialog.ShowDialog(owner);
        }
        else
        {
            dialog.Show();
            return;
        }

        if (!playlistCreated)
            return;

        var playlist = new Playlist
        {
            Name = playlistName,
            Description = playlistDescription,
            Color = Playlist.GetRandomColor(),
        };
        FileIntoFolder(playlist, folder ?? string.Empty);
        AddNewPlaylist(playlist);

        await SavePlaylistsAndFoldersAsync();
    }

    // ── Sidebar context menu + drag-and-drop ──
    // Right-click on a playlist row / folder header, and drops onto the list, come
    // through here. Folders are just the Folder string on each playlist, so a folder with no
    // playlists left in it disappears, except one made with New Folder…, which is saved
    // beside the playlists (_savedFolders) and stays until Remove Folder.

    [RelayCommand]
    private async Task EditPlaylistItem(PlaylistNavItem? item)
    {
        var playlist = ResolveNavPlaylist(item);
        if (playlist == null) return;
        await EditPlaylistAsync(playlist);
    }

    [RelayCommand]
    private async Task TogglePinItem(PlaylistNavItem? item)
    {
        if (item?.PlaylistId is { } id) await TogglePinAsync(id);
    }

    [RelayCommand]
    private async Task DeletePlaylistItem(PlaylistNavItem? item)
    {
        if (item?.PlaylistId is { } id) await DeletePlaylist(id);
    }

    /// <summary>The "Move to Folder" submenu of a playlist row: every folder (the empty ones
    /// made with New Folder… too), alphabetical, the one it is in marked; then No Folder, then
    /// New Folder… (the only one that asks for a name).</summary>
    internal IReadOnlyList<FolderMenuChoice> FolderChoicesFor(PlaylistNavItem item)
    {
        var current = (ResolveNavPlaylist(item)?.Folder ?? item.Folder).Trim();
        var choices = GetFolderNames()
            .Select(f => new FolderMenuChoice(item, f, f, IsNew: false,
                IsCurrent: string.Equals(f, current, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        choices.Add(new FolderMenuChoice(item, null, Loc.T("Sidebar.NoFolder"), IsNew: false, IsCurrent: current.Length == 0));
        choices.Add(new FolderMenuChoice(item, null, Loc.T("Sidebar.NewFolder"), IsNew: true, IsCurrent: false));
        return choices;
    }

    /// <summary>A pick in the "Move to Folder" submenu: into that folder, out of any, or into a
    /// new one named in the prompt.</summary>
    [RelayCommand]
    private async Task MoveToFolderChoice(FolderMenuChoice? choice)
    {
        var playlist = ResolveNavPlaylist(choice?.Item);
        if (choice == null || playlist == null) return;
        var folder = choice.Folder ?? string.Empty;
        if (choice.IsNew)
        {
            var name = await PromptText(Loc.T("Sidebar.NewFolderTitle"), null, null, Loc.T("Sidebar.CreateFolder"));
            if (string.IsNullOrWhiteSpace(name)) return;
            folder = name.Trim();
        }
        if (string.Equals(playlist.Folder.Trim(), folder, StringComparison.Ordinal)) return;
        await SetPlaylistFolderAsync(playlist, folder);
    }

    /// <summary>"New Folder…" (the PLAYLISTS header and the empty part of the list): a folder
    /// that shows while it is still empty, saved beside the playlists until it is removed.</summary>
    [RelayCommand]
    private async Task NewFolder()
    {
        var name = (await PromptText(Loc.T("Sidebar.NewFolderTitle"), null, null, Loc.T("Sidebar.CreateFolder")))?.Trim();
        if (string.IsNullOrEmpty(name)) return;
        if (GetFolderNames().Contains(name, StringComparer.OrdinalIgnoreCase)) return;
        _savedFolders.Add(name);
        _collapsedFolders.Remove(name);
        // Top (Discord 11-24, sina): first among the folders and loose playlists, kept there.
        if (NewPlaylistsAtTop) PlaceFirst($"folder:{name}");
        RebuildSidebarRows();
        if (NewPlaylistsAtTop) await _persistence.SavePlaylistsAsync(Playlists.ToList());
        _foldersDirty = false;
        await SaveFoldersAsync();
    }

    /// <summary>Takes <paramref name="folders"/> as the saved empty folders (trimmed, once each).</summary>
    private void SetSavedFolders(IEnumerable<string> folders)
    {
        _savedFolders.Clear();
        foreach (var f in folders)
        {
            var name = f?.Trim() ?? string.Empty;
            if (name.Length > 0 && !_savedFolders.Contains(name, StringComparer.OrdinalIgnoreCase))
                _savedFolders.Add(name);
        }
    }

    /// <summary>Uses <paramref name="folders"/> as the saved folders and shows them (tests).</summary>
    internal void UseSavedFolders(IEnumerable<string> folders)
    {
        SetSavedFolders(folders);
        RebuildSidebarRows();
    }

    /// <summary>Takes <paramref name="order"/> as the empty saved folders' places (saved folders only).</summary>
    private void SetSavedFolderOrder(IReadOnlyDictionary<string, int> order)
    {
        _savedFolderOrder.Clear();
        foreach (var (folder, place) in order)
            if (place > 0 && _savedFolders.Contains(folder.Trim(), StringComparer.OrdinalIgnoreCase))
                _savedFolderOrder[folder.Trim()] = place;
    }

    private async Task SaveFoldersAsync()
    {
        await _persistence.SavePlaylistFoldersAsync(_savedFolders.ToList());
        await _persistence.SavePlaylistFolderOrderAsync(new Dictionary<string, int>(_savedFolderOrder));
    }

    /// <summary>Drops <paramref name="folder"/> from the saved folders; true when it was there.</summary>
    private bool ForgetSavedFolder(string folder)
    {
        _savedFolderOrder.Remove(folder.Trim());
        return _savedFolders.RemoveAll(f => string.Equals(f, folder.Trim(), StringComparison.OrdinalIgnoreCase)) > 0;
    }

    [RelayCommand]
    private async Task RemoveFromFolder(PlaylistNavItem? item)
    {
        var playlist = ResolveNavPlaylist(item);
        if (playlist == null || string.IsNullOrWhiteSpace(playlist.Folder)) return;
        await SetPlaylistFolderAsync(playlist, string.Empty);
    }

    /// <summary>Folder header: rename every playlist's Folder that matches.</summary>
    [RelayCommand]
    private async Task RenameFolder(PlaylistNavItem? item)
    {
        if (item is not { IsFolder: true }) return;
        var newName = await PromptText(Loc.T("Sidebar.RenameFolderTitle"), item.Label, null, Loc.T("Mobile.Rename"));
        if (string.IsNullOrWhiteSpace(newName) || string.Equals(newName, item.Label, StringComparison.Ordinal)) return;

        var wasCollapsed = _collapsedFolders.Remove(item.Label);
        if (wasCollapsed) _collapsedFolders.Add(newName);

        // Renamed onto another existing folder = merged into it, at that folder's place.
        var merged = !string.Equals(newName.Trim(), item.Label, StringComparison.OrdinalIgnoreCase)
            && Playlists.Any(p => string.Equals(p.Folder.Trim(), newName.Trim(), StringComparison.OrdinalIgnoreCase));
        var mergedOrder = FolderOrderOf(newName);
        var mergedPlace = SidebarOrders().GetValueOrDefault($"folder:{newName.Trim()}");

        foreach (var pl in Playlists.Where(p => string.Equals(p.Folder.Trim(), item.Label, StringComparison.OrdinalIgnoreCase)))
        {
            pl.Folder = newName;
            if (merged) { pl.FolderOrder = mergedOrder; pl.SidebarOrder = mergedPlace; }
            pl.ModifiedAt = DateTime.UtcNow;
            var nav = PlaylistItems.FirstOrDefault(n => n.PlaylistId == pl.Id);
            if (nav != null) nav.Folder = newName;
        }
        // A saved (New Folder…) folder keeps showing under its new name; renamed onto another
        // folder, it is that folder now.
        var emptyPlace = _savedFolderOrder.GetValueOrDefault(item.Label.Trim());
        var savedRenamed = ForgetSavedFolder(item.Label);
        // (GetFolderNames would always hold the new name once the folder's own playlists moved.)
        if (savedRenamed && !merged && !_savedFolders.Contains(newName.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            _savedFolders.Add(newName.Trim());
            if (emptyPlace > 0) _savedFolderOrder[newName.Trim()] = emptyPlace;
        }
        RebuildSidebarRows();
        await _persistence.SavePlaylistsAsync(Playlists.ToList());
        if (savedRenamed) await SaveFoldersAsync();
    }

    /// <summary>Folder header: the playlists stay, the folder goes.</summary>
    [RelayCommand]
    private async Task DissolveFolder(PlaylistNavItem? item)
    {
        if (item is not { IsFolder: true }) return;
        var members = Playlists.Where(p => string.Equals(p.Folder.Trim(), item.Label, StringComparison.OrdinalIgnoreCase)).ToList();
        // An empty folder has nothing to keep: it just goes.
        if (members.Count > 0 && !await ConfirmAction(Loc.T("Sidebar.RemoveFolderConfirm", item.Label))) return;

        _collapsedFolders.Remove(item.Label);
        foreach (var pl in members)
        {
            pl.Folder = string.Empty;
            pl.ModifiedAt = DateTime.UtcNow;
            var nav = PlaylistItems.FirstOrDefault(n => n.PlaylistId == pl.Id);
            if (nav != null) nav.Folder = string.Empty;
        }
        var wasSaved = ForgetSavedFolder(item.Label);
        RebuildSidebarRows();
        if (members.Count > 0) await _persistence.SavePlaylistsAsync(Playlists.ToList());
        if (wasSaved) await SaveFoldersAsync();
    }

    /// <summary>
    /// Drop of a dragged playlist onto <paramref name="target"/>: onto a folder header
    /// files it into that folder (end of the folder); onto another playlist places it
    /// right before/after that row and adopts the row's group (pinned state + folder),
    /// so "put it where I dropped it" is exactly what happens. Sidebar order within a
    /// group is the saved playlist order; next to a loose playlist it also takes its
    /// place among the folders and loose playlists (SidebarOrder).
    /// </summary>
    public async Task MovePlaylistAsync(Guid draggedId, PlaylistNavItem target, bool placeAfter)
    {
        var dragged = Playlists.FirstOrDefault(p => p.Id == draggedId);
        if (dragged == null) return;

        if (target.IsFolder)
        {
            dragged.IsPinned = false;
            FileIntoFolder(dragged, target.Label);
            Playlists.Remove(dragged);
            var lastInFolder = Playlists.LastOrDefault(p =>
                !p.IsPinned && string.Equals(p.Folder.Trim(), target.Label, StringComparison.OrdinalIgnoreCase));
            var insertAt = lastInFolder == null ? Playlists.Count : Playlists.IndexOf(lastInFolder) + 1;
            Playlists.Insert(insertAt, dragged);
        }
        else
        {
            if (target.PlaylistId == null || target.PlaylistId == draggedId) return;
            var targetPl = Playlists.FirstOrDefault(p => p.Id == target.PlaylistId);
            if (targetPl == null) return;

            dragged.IsPinned = targetPl.IsPinned;
            FileIntoFolder(dragged, targetPl.Folder);
            if (!targetPl.IsPinned && targetPl.Folder.Trim().Length == 0)
                PlaceTopLevel($"playlist:{dragged.Id}", target.Key, placeAfter);
            Playlists.Remove(dragged);
            var idx = Playlists.IndexOf(targetPl) + (placeAfter ? 1 : 0);
            Playlists.Insert(Math.Clamp(idx, 0, Playlists.Count), dragged);
        }

        dragged.ModifiedAt = DateTime.UtcNow;
        SyncPlaylistItemsWithPlaylists();
        RebuildSidebarRows();
        await SavePlaylistsAndFoldersAsync();
    }

    /// <summary>
    /// Drop of a dragged playlist (from a folder, the pinned ones or the loose ones) right
    /// before/after the folder header <paramref name="target"/>: it lands above / below the
    /// whole folder as a loose playlist instead of inside it.
    /// </summary>
    public async Task MovePlaylistNextToFolderAsync(Guid draggedId, PlaylistNavItem target, bool placeAfter)
    {
        var dragged = Playlists.FirstOrDefault(p => p.Id == draggedId);
        if (dragged == null || !target.IsFolder) return;
        var members = Playlists.Where(p => p != dragged && !p.IsPinned
            && string.Equals(p.Folder.Trim(), target.Label, StringComparison.OrdinalIgnoreCase)).ToList();
        if (members.Count == 0 || !TopLevelKeys().Contains(target.Key, StringComparer.OrdinalIgnoreCase)) return;

        dragged.IsPinned = false;
        FileIntoFolder(dragged, string.Empty);
        PlaceTopLevel($"playlist:{dragged.Id}", target.Key, placeAfter);
        // Saved order next to the folder's playlists, as a drop next to a row does.
        Playlists.Remove(dragged);
        var at = placeAfter ? Playlists.IndexOf(members[^1]) + 1 : Playlists.IndexOf(members[0]);
        Playlists.Insert(Math.Clamp(at, 0, Playlists.Count), dragged);

        dragged.ModifiedAt = DateTime.UtcNow;
        SyncPlaylistItemsWithPlaylists();
        RebuildSidebarRows();
        await SavePlaylistsAndFoldersAsync();
    }

    /// <summary>
    /// Drop of a dragged folder (its header and playlists as one block) right before/after
    /// the top-level entry <paramref name="target"/>: another folder header or a loose
    /// playlist. Every entry's new position goes to its playlists' SidebarOrder (and each
    /// folder's rank to FolderOrder), so the order is saved with the playlists.
    /// </summary>
    public async Task MoveFolderAsync(string folder, PlaylistNavItem target, bool placeAfter)
    {
        var key = $"folder:{folder.Trim()}";
        if (string.Equals(key, target.Key, StringComparison.OrdinalIgnoreCase)) return;
        if (!TopLevelKeys().Contains(key, StringComparer.OrdinalIgnoreCase)) return;
        if (!PlaceTopLevel(key, target.Key, placeAfter)) return;

        RebuildSidebarRows();
        await SavePlaylistsAndFoldersAsync();
    }

    private Playlist? ResolveNavPlaylist(PlaylistNavItem? item)
        => item?.PlaylistId is { } id ? Playlists.FirstOrDefault(p => p.Id == id) : null;

    private async Task SetPlaylistFolderAsync(Playlist playlist, string folder)
    {
        FileIntoFolder(playlist, folder);
        playlist.ModifiedAt = DateTime.UtcNow;
        var nav = PlaylistItems.FirstOrDefault(n => n.PlaylistId == playlist.Id);
        if (nav != null) nav.Folder = playlist.Folder;
        RebuildSidebarRows();
        await SavePlaylistsAndFoldersAsync();
    }

    /// <summary>Re-orders PlaylistItems to match Playlists and copies pin/folder state across.</summary>
    private void SyncPlaylistItemsWithPlaylists()
    {
        for (int i = 0; i < Playlists.Count; i++)
        {
            var pl = Playlists[i];
            var nav = PlaylistItems.FirstOrDefault(n => n.PlaylistId == pl.Id);
            if (nav == null) continue;
            nav.IsPinned = pl.IsPinned;
            nav.Folder = pl.Folder;
            var at = PlaylistItems.IndexOf(nav);
            if (at != i && i < PlaylistItems.Count) PlaylistItems.Move(at, i);
        }
    }

    [RelayCommand]
    private async Task DeletePlaylist(Guid playlistId)
    {
        var playlist = Playlists.FirstOrDefault(p => p.Id == playlistId);
        var name = playlist?.Name ?? "this playlist";
        var confirmed = await Views.ConfirmationDialog.ShowAsync(Loc.T("Playlist.DeleteConfirm", name));
        if (!confirmed) return;
        await DeletePlaylistAsync(playlistId);
    }

    /// <summary>Deletes a playlist by ID (public method for external calls).</summary>
    public async Task DeletePlaylistAsync(Guid playlistId)
    {
        var playlist = Playlists.FirstOrDefault(p => p.Id == playlistId);
        if (playlist == null) return;

        Playlists.Remove(playlist);
        if (playlist.Folder.Trim().Length > 0) LeftFolder(playlist.Folder.Trim(), playlist.SidebarOrder);

        var navItem = PlaylistItems.FirstOrDefault(n => n.PlaylistId == playlistId);
        if (navItem != null) PlaylistItems.Remove(navItem);
        RebuildSidebarRows();

        await SavePlaylistsAndFoldersAsync();
    }

    /// <summary>Renames a playlist and persists the change.</summary>
    public async Task RenamePlaylist(Guid playlistId, string newName)
    {
        var playlist = Playlists.FirstOrDefault(p => p.Id == playlistId);
        if (playlist == null) return;

        playlist.Name = newName;
        playlist.ModifiedAt = DateTime.UtcNow;

        var navItem = PlaylistItems.FirstOrDefault(n => n.PlaylistId == playlistId);
        if (navItem != null) navItem.Label = newName;
        ResortIfSorted();

        await _persistence.SavePlaylistsAsync(Playlists.ToList());
    }

    /// <summary>Adds tracks to a manual playlist and persists. Smart playlists are
    /// filled by their rules, so added ids would never show and are ignored.</summary>
    public async Task AddTracksToPlaylist(Guid playlistId, IEnumerable<Track> tracks)
        => await AddTracksToPlaylistsAsync(new[] { playlistId }, tracks);

    /// <summary>
    /// Adds tracks to each of the manual playlists (Add to Playlist with several ticked) and
    /// saves once. Each playlist takes only the songs it lacks, as a single add does; smart
    /// playlists and unknown ids are skipped. Returns the playlists that were written to.
    /// </summary>
    public async Task<IReadOnlyList<Playlist>> AddTracksToPlaylistsAsync(IEnumerable<Guid> playlistIds, IEnumerable<Track> tracks)
    {
        var songs = tracks as IList<Track> ?? tracks.ToList();
        var touched = new List<Playlist>();
        var now = DateTime.UtcNow;
        foreach (var playlistId in playlistIds.Distinct())
        {
            var playlist = Playlists.FirstOrDefault(p => p.Id == playlistId);
            if (playlist == null || playlist.IsSmartPlaylist) continue;

            // Only add tracks that aren't already in the playlist to prevent duplicates
            var existingIds = new HashSet<Guid>(playlist.TrackIds);
            foreach (var track in songs)
            {
                if (existingIds.Add(track.Id))
                {
                    playlist.TrackIds.Add(track.Id);
                    playlist.TrackAddedAt[track.Id] = now; // drives the row's NEW badge and "Added" date
                }
            }
            playlist.ModifiedAt = now;

            // Update the sidebar item's track count and artwork
            var navItem = PlaylistItems.FirstOrDefault(n => n.PlaylistId == playlistId);
            if (navItem != null)
            {
                var rebuilt = BuildPlaylistNavItem(playlist);
                navItem.TrackCount = rebuilt.TrackCount;
                navItem.MetaText = rebuilt.MetaText;
                navItem.Art1 = rebuilt.Art1;
                navItem.Art2 = rebuilt.Art2;
                navItem.Art3 = rebuilt.Art3;
                navItem.Art4 = rebuilt.Art4;
            }
            touched.Add(playlist);
        }

        if (touched.Count == 0) return touched;
        ResortIfSorted();
        await _persistence.SavePlaylistsAsync(Playlists.ToList());
        foreach (var playlist in touched)
            PlaylistTracksChanged?.Invoke(this, playlist.Id);
        return touched;
    }

    /// <summary>
    /// Points playlist entries at the new ids of moved tracks (a track's id is derived
    /// from its path, so Organize Files changes it). Rewrites the live playlists in place
    /// and persists them: remapping a separate copy of playlists.json left these stale,
    /// and the next playlist save wrote the old ids back over the remap. An entry whose new
    /// id the playlist already listed is dropped instead (a deleted duplicate whose kept copy
    /// is in the same playlist): rewritten, the song showed twice; left, a dead id stayed.
    /// Two removed copies of one song (Link &amp; Save Space: a song on three releases) both
    /// listed become the kept copy once, at the first one's place; an id listed twice on purpose
    /// stays twice. Each entry's "date added" follows it (the earliest when two meet; the kept
    /// copy's own when the playlist listed it already).
    /// </summary>
    public async Task ApplyTrackIdRemapAsync(IReadOnlyDictionary<Guid, Guid> remap)
    {
        if (remap.Count == 0) return;

        var changedIds = new List<Guid>();
        foreach (var pl in Playlists)
        {
            var changed = false;
            var held = new HashSet<Guid>(pl.TrackIds.Where(id => !remap.ContainsKey(id)));
            var takenBy = new Dictionary<Guid, Guid>();
            var next = new List<Guid>(pl.TrackIds.Count);
            foreach (var id in pl.TrackIds)
            {
                if (!remap.TryGetValue(id, out var newId)) { next.Add(id); continue; }
                changed = true;
                if (held.Contains(newId)) continue;
                if (takenBy.TryGetValue(newId, out var first) && first != id) continue;
                takenBy[newId] = id;
                next.Add(newId);
            }
            if (changed)
            {
                pl.TrackIds.Clear();
                pl.TrackIds.AddRange(next);
            }
            foreach (var old in pl.TrackAddedAt.Keys.Where(remap.ContainsKey).ToList())
            {
                var at = pl.TrackAddedAt[old];
                pl.TrackAddedAt.Remove(old);
                changed = true;
                var newId = remap[old];
                if (held.Contains(newId) || !takenBy.ContainsKey(newId)) continue;
                if (pl.TrackAddedAt.TryGetValue(newId, out var had) && had <= at) continue;
                pl.TrackAddedAt[newId] = at;
            }
            if (changed) { pl.ModifiedAt = DateTime.UtcNow; changedIds.Add(pl.Id); }
        }

        if (changedIds.Count == 0) return;
        await _persistence.SavePlaylistsAsync(Playlists.ToList());
        foreach (var id in changedIds)
            PlaylistTracksChanged?.Invoke(this, id);
    }

    /// <summary>Opens the search-driven "Add Songs" picker for a manual playlist and
    /// appends the chosen tracks via <see cref="AddTracksToPlaylist"/>.</summary>
    public async Task OpenAddSongsAsync(Playlist playlist)
    {
        if (playlist == null || playlist.IsSmartPlaylist) return;

        var dialogVm = new AddSongsDialogViewModel(_library.Tracks.ToList(), playlist.TrackIds, playlist.Name);
        var dialog = new AddSongsDialog { DataContext = dialogVm };

        IReadOnlyList<Track>? chosen = null;
        dialogVm.SongsChosen += (_, tracks) => chosen = tracks;
        dialogVm.CloseRequested += (_, _) => _ = dialog.CloseAnimatedAsync();

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow is Window owner)
        {
            DialogHelper.SizeToOwner(dialog, owner);
            await dialog.ShowDialog(owner);
        }
        else
        {
            dialog.Show();
            return;
        }

        if (chosen != null && chosen.Count > 0)
            await AddTracksToPlaylist(playlist.Id, chosen);
    }

    /// <summary>
    /// Creates a manual playlist with the given name and tracks directly (no dialog),
    /// persists it, and returns it. Used by folder-import to keep a dropped collection
    /// (e.g. a downloaded playlist folder) together as a single playlist.
    /// </summary>
    public async Task<Playlist> CreatePlaylistFromTracksAsync(string name, IEnumerable<Track> tracks)
    {
        var playlist = new Playlist
        {
            Name = string.IsNullOrWhiteSpace(name) ? "New Playlist" : name.Trim(),
            Color = Playlist.GetRandomColor()
        };
        foreach (var t in tracks)
            playlist.TrackIds.Add(t.Id);

        AddNewPlaylist(playlist);

        await SavePlaylistsAndFoldersAsync();
        return playlist;
    }

    /// <summary>True if a manual (non-smart) playlist with this name already exists.</summary>
    public bool ManualPlaylistExists(string name) =>
        Playlists.Any(p => !p.IsSmartPlaylist &&
                           string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>Opens the unified "Add to Playlist" dialog for a single track.</summary>
    public Task CreatePlaylistWithTrackAsync(Track track)
        => OpenAddToPlaylistAsync(new List<Track> { track });

    /// <summary>Opens the unified "Add to Playlist" dialog for multiple tracks.</summary>
    public Task CreatePlaylistWithTracksAsync(IList<Track> tracks)
        => OpenAddToPlaylistAsync(tracks);

    /// <summary>The Add to Playlist dialog's view model for these tracks; each row says when the
    /// playlist has them already (Discord, Mistery 10-10). Internal for tests
    /// (InternalsVisibleTo Noctis.Tests).</summary>
    internal AddToPlaylistDialogViewModel CreateAddToPlaylistViewModel(IList<Track> tracks)
    {
        var trackIdsOf = new Dictionary<Guid, List<Guid>>();
        foreach (var p in Playlists) trackIdsOf.TryAdd(p.Id, p.TrackIds);
        // GitHub #285: in the playlists' order, and its Sort menu sets that order everywhere.
        var vm = new AddToPlaylistDialogViewModel(PlaylistItems, tracks.Count,
            tracks.Select(t => t.Id), id => trackIdsOf.GetValueOrDefault(id),
            PlaylistsSortMode, PlaylistOrder.Lookup(Playlists));
        vm.SortModeChanged += (_, mode) => PlaylistsSortMode = mode;
        return vm;
    }

    /// <summary>
    /// Shows the combined "Add to Playlist" dialog: the user can pick an existing
    /// playlist (tracks added immediately) or inline-create a new one (tracks added
    /// to the new playlist on creation).
    /// </summary>
    public async Task OpenAddToPlaylistAsync(IList<Track> tracks)
    {
        if (tracks == null || tracks.Count == 0) return;

        var dialogVm = CreateAddToPlaylistViewModel(tracks);
        var dialog = new AddToPlaylistDialog { DataContext = dialogVm };

        IReadOnlyList<Guid> selectedIds = Array.Empty<Guid>();
        bool createRequested = false;
        string newName = string.Empty;
        string newDescription = string.Empty;

        dialogVm.PlaylistsSelected += (_, picked) =>
            selectedIds = picked.Select(p => p.PlaylistId).OfType<Guid>().ToList();
        dialogVm.NewPlaylistRequested += (_, args) =>
        {
            createRequested = true;
            newName = args.Name;
            newDescription = args.Description;
        };
        dialogVm.CloseRequested += (_, _) => _ = dialog.CloseAnimatedAsync();

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow is Window owner)
        {
            DialogHelper.SizeToOwner(dialog, owner);
            await dialog.ShowDialog(owner);
        }
        else
        {
            dialog.Show();
            return;
        }

        if (selectedIds.Count > 0)
        {
            await AddPickedPlaylistsAsync(selectedIds, tracks);
            return;
        }

        if (!createRequested) return;

        var playlist = new Playlist
        {
            Name = newName,
            Description = newDescription,
            Color = Playlist.GetRandomColor()
        };
        foreach (var t in tracks)
            playlist.TrackIds.Add(t.Id);

        AddNewPlaylist(playlist);

        await SavePlaylistsAndFoldersAsync();
    }

    /// <summary>The Add to Playlist dialog's picks: the songs go in each playlist, then the pill
    /// above the island says where ("Added to Gym" / "Added to 3 playlists"). Internal for tests.</summary>
    internal async Task AddPickedPlaylistsAsync(IReadOnlyList<Guid> playlistIds, IList<Track> tracks)
    {
        var added = await AddTracksToPlaylistsAsync(playlistIds, tracks);
        if (added.Count == 0) return;
        var headline = added.Count == 1
            ? Loc.T("PlaybackBar.AddedToPlaylist", added[0].Name)
            : Loc.T("AddToPlaylist.AddedToPlaylists", added.Count);
        var detail = tracks.Count == 1
            ? (string.IsNullOrWhiteSpace(tracks[0].Title) ? Loc.T("QueueToast.OneSong") : tracks[0].Title)
            : Loc.T("QueueToast.SongCount", tracks.Count);
        ToastRequested?.Invoke(this, (headline, detail));
    }

    /// <summary>A one-line confirmation for the pill above the playback island (headline, detail).</summary>
    public event EventHandler<(string Headline, string Detail)>? ToastRequested;

    /// <summary>Opens the edit playlist dialog pre-filled with existing data and saves changes.</summary>
    public async Task EditPlaylistAsync(Playlist playlist)
    {
        var currentNavItem = PlaylistItems.FirstOrDefault(n => n.PlaylistId == playlist.Id);
        var dialogVm = EditPlaylistDialogViewModel.ForPlaylist(playlist, currentNavItem, GetFolderNames());
        var dialog = new EditPlaylistDialog { DataContext = dialogVm };

        bool saved = false;
        string newName = string.Empty;
        string newDescription = string.Empty;

        dialogVm.PlaylistSaved += (_, args) =>
        {
            saved = true;
            newName = args.Name;
            newDescription = args.Description;
        };

        dialogVm.CloseRequested += (_, _) => _ = dialog.CloseAnimatedAsync();

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow is Window owner)
        {
            DialogHelper.SizeToOwner(dialog, owner);
            await dialog.ShowDialog(owner);
        }
        else
        {
            dialog.Show();
            return;
        }

        if (!saved) return;

        await ApplyPlaylistEditAsync(playlist, dialogVm, newName, newDescription);
    }

    /// <summary>Writes a saved Edit Playlist dialog back to the playlist, its sidebar row and
    /// disk. Split from <see cref="EditPlaylistAsync"/> so it runs without a dialog (tests).</summary>
    internal async Task ApplyPlaylistEditAsync(Playlist playlist, EditPlaylistDialogViewModel dialogVm, string newName, string newDescription)
    {
        playlist.Name = newName;
        playlist.Description = newDescription;
        playlist.IsPinned = dialogVm.IsPinned;
        FileIntoFolder(playlist, dialogVm.ResolvedFolder);
        playlist.ModifiedAt = DateTime.UtcNow;

        // Handle cover art changes
        if (dialogVm.CoverArtRemoved)
        {
            if (!string.IsNullOrEmpty(playlist.CoverArtPath) && File.Exists(playlist.CoverArtPath))
            {
                try { File.Delete(playlist.CoverArtPath); } catch { /* non-fatal */ }
            }
            playlist.CoverArtPath = null;
        }
        else if (!string.IsNullOrEmpty(dialogVm.PendingCoverArtFile))
        {
            CopyCoverIn(playlist, dialogVm.PendingCoverArtFile);
        }

        RefreshNavItem(playlist);
        RebuildSidebarRows();
        await _persistence.SavePlaylistsAsync(Playlists.ToList());
        PlaylistEdited?.Invoke(this, playlist.Id);
    }

    /// <summary>
    /// The playlist page's Change Cover…: <paramref name="file"/> becomes the playlist's custom
    /// cover (copied into playlist_covers as the Edit Playlist dialog's Save does), and the
    /// sidebar row, the page and disk follow.
    /// </summary>
    public async Task SetPlaylistCoverAsync(Playlist playlist, string file)
    {
        CopyCoverIn(playlist, file);
        playlist.ModifiedAt = DateTime.UtcNow;
        RefreshNavItem(playlist);
        ResortIfSorted();
        await _persistence.SavePlaylistsAsync(Playlists.ToList());
        PlaylistEdited?.Invoke(this, playlist.Id);
    }

    /// <summary>Copies <paramref name="file"/> in as the playlist's cover (playlist_covers/&lt;id&gt;.ext).</summary>
    private static void CopyCoverIn(Playlist playlist, string file)
    {
        var coversDir = Path.Combine(Helpers.AppPaths.DataRoot, "playlist_covers");
        Directory.CreateDirectory(coversDir);

        var ext = Path.GetExtension(file);
        var destPath = Path.Combine(coversDir, $"{playlist.Id}{ext}");

        // Drop a previous cover with a different extension: replacing a .png with a
        // .jpg left the .png behind forever, since RemoveCoverArt only deletes the
        // path currently recorded.
        foreach (var stale in Directory.EnumerateFiles(coversDir, $"{playlist.Id}*"))
        {
            if (!string.Equals(stale, destPath, StringComparison.OrdinalIgnoreCase))
                try { File.Delete(stale); } catch { }
        }

        // The picked file can be the cover already in place (the picker opened in
        // playlist_covers): copying a file onto itself threw, and the rest of the edit
        // (name, star, folder) was never saved.
        if (!string.Equals(Path.GetFullPath(file), Path.GetFullPath(destPath), StringComparison.OrdinalIgnoreCase))
            File.Copy(file, destPath, overwrite: true);
        playlist.CoverArtPath = destPath;
        // A new picture of the same type lands on the same path (<id>.jpg): drop the
        // decode of the old one, or every CachedImage on that path keeps drawing it.
        ArtworkCache.Invalidate(destPath);
    }

    /// <summary>Rebuilds the playlist's sidebar row from the playlist (name, size, art, star, folder).</summary>
    private void RefreshNavItem(Playlist playlist)
    {
        var navItem = PlaylistItems.FirstOrDefault(n => n.PlaylistId == playlist.Id);
        if (navItem != null)
        {
            var rebuilt = BuildPlaylistNavItem(playlist);
            navItem.Label = playlist.Name;
            navItem.TrackCount = rebuilt.TrackCount;
            navItem.MetaText = rebuilt.MetaText;
            navItem.CoverArtPath = rebuilt.CoverArtPath;
            navItem.Art1 = rebuilt.Art1;
            navItem.Art2 = rebuilt.Art2;
            navItem.Art3 = rebuilt.Art3;
            navItem.Art4 = rebuilt.Art4;
            navItem.IsPinned = rebuilt.IsPinned;
            navItem.Folder = rebuilt.Folder;
        }
    }

    /// <summary>Gets a playlist by its ID.</summary>
    public Playlist? GetPlaylist(Guid id) => Playlists.FirstOrDefault(p => p.Id == id);

    /// <summary>Opens the smart playlist creation dialog.</summary>
    public async Task CreateSmartPlaylistAsync()
    {
        var dialogVm = new CreateSmartPlaylistDialogViewModel(_library);
        var dialog = new CreateSmartPlaylistDialog { DataContext = dialogVm };

        Playlist? createdPlaylist = null;

        dialogVm.SmartPlaylistCreated += (_, playlist) =>
        {
            createdPlaylist = playlist;
        };

        dialogVm.CloseRequested += (_, _) => _ = dialog.CloseAnimatedAsync();

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && desktop.MainWindow is Window owner)
        {
            DialogHelper.SizeToOwner(dialog, owner);
            await dialog.ShowDialog(owner);
        }
        else
        {
            dialog.Show();
            return;
        }

        if (createdPlaylist == null) return;

        AddNewPlaylist(createdPlaylist);

        await SavePlaylistsAndFoldersAsync();
    }
}

/// <summary>One entry of a playlist row's "Move to Folder" submenu: a folder (<see cref="Folder"/>),
/// No Folder (null), or New Folder… (<see cref="IsNew"/>).</summary>
public sealed record FolderMenuChoice(PlaylistNavItem Item, string? Folder, string Label, bool IsNew, bool IsCurrent);
