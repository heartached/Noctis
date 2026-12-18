using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// A place in a playlist: the song and which of its copies it is (0 the first, in the
/// playlist's order). A playlist can list a song twice; its page selects, removes and moves
/// places, not songs (12-06: a click on one copy lit both, Delete took out the first one).
/// Copies keep their order under every sort and search (both are stable and keep or drop all
/// copies of a song together), so a place reads the same in the shown list and in the saved one.
/// </summary>
public sealed record PlaylistRow(Track Track, int Copy);

/// <summary>
/// ViewModel for displaying and managing a single playlist.
/// </summary>
public partial class PlaylistViewModel : ViewModelBase, ISearchable, IDisposable, ITrackSelectionActions
{
    private readonly PlayerViewModel _player;
    private readonly ILibraryService _library;
    private readonly IPersistenceService _persistence;
    private readonly SidebarViewModel _sidebar;
    private readonly ArtistImageService? _artistImageService;
    private readonly System.ComponentModel.PropertyChangedEventHandler _playerPropertyChangedHandler;

    private Playlist _playlist;
    private PlaylistNavItem? _navItem;
    private string _currentFilter = string.Empty;

    /// <summary>Saved scroll offset for restoring position after navigation.</summary>
    public double SavedScrollOffset { get; set; }

    /// <summary>The song the page was opened for by the "Playing from …" link (Discord 11-24,
    /// sina): the view glides it into view, washes it once and clears this.</summary>
    [ObservableProperty] private Guid? _revealTrackId;

    /// <summary>Tracks currently Ctrl-selected in the view (each song once). Set by code-behind.</summary>
    public List<Track> CtrlSelectedTracks { get; set; } = new();

    /// <summary>The selected places, in list order (a song listed twice can be selected once).
    /// Set by code-behind with <see cref="CtrlSelectedTracks"/>.</summary>
    public List<PlaylistRow> CtrlSelectedRows { get; set; } = new();

    /// <summary>The place whose row menu is open (set by code-behind): the menu's Remove takes
    /// out that copy.</summary>
    public PlaylistRow? MenuRow { get; set; }

    [ObservableProperty] private string _name;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(TrackCountText))]
    [NotifyPropertyChangedFor(nameof(PinnedFacts))]
    private int _trackCount;

    /// <summary>Header stats: "1 song", "12 songs" (the header read "1 tracks"; 12-13 "songs" as
    /// the sidebar and the Add to Playlist picker say).</summary>
    public string TrackCountText => Noctis.Localization.Loc.Plural("Count.Songs", TrackCount);
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PinnedFacts))]
    private string _totalDuration = "";
    [ObservableProperty] private string _totalSize = "";

    /// <summary>The pinned row's facts beside the playlist's name once the header has folded
    /// (design D, 12-17e): "31 songs · 1 hr 47 min", the whole playlist's.</summary>
    public string PinnedFacts => $"{TrackCountText} · {TotalDuration}";

    /// <summary>This load's copy of <see cref="Playlist.TrackAddedAt"/>: the rows' "Added" date and
    /// NEW badge read it (PlaylistAddedConverter), falling back to the track's library date.</summary>
    [ObservableProperty] private IReadOnlyDictionary<Guid, DateTime> _trackAddedAt = new Dictionary<Guid, DateTime>();
    [ObservableProperty] private bool _isSmartPlaylist;
    [ObservableProperty] private string? _playlistArtworkPath;
    [ObservableProperty] private Guid? _currentPlayingTrackId;

    /// <summary>Which copy of the playing song shows as playing (a playlist can list a song
    /// twice; both copies are one Track, so its IsNowPlaying lit both rows): the copy the player
    /// plays when this playlist started the queue (PlayerViewModel.CurrentCopyInSource), else the
    /// first. Raised again on every song start, so the rows are painted again.</summary>
    [ObservableProperty] private int _playingCopy;
    [ObservableProperty] private bool _isPlayerPlaying;
    [ObservableProperty] private string _playlistDescription = string.Empty;
    [ObservableProperty] private bool _isDescriptionOpen;
    [ObservableProperty] private bool _isDescriptionEditing;
    [ObservableProperty] private string _descriptionEditorText = string.Empty;
    [ObservableProperty] private string _searchText = string.Empty;

    /// <summary>View-only sort applied to the displayed track list (does not change saved order).</summary>
    [ObservableProperty] private PlaylistSortMode _sortMode = PlaylistSortMode.Manual;

    public bool IsManualSort => SortMode == PlaylistSortMode.Manual;

    /// <summary>True when drag-reorder is possible: manual playlist, manual sort, no active filter.
    /// Drives the row grip-handle affordance in the # column.</summary>
    public bool CanReorder => IsManualPlaylist && IsManualSort && string.IsNullOrWhiteSpace(SearchText);

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(CanReorder));
        OnPropertyChanged(nameof(FilterText));
    }

    /// <summary>
    /// The page's own Filter field (design D, 12-17e, beside Sort): the same filter as the search
    /// pill's "Find in Playlist" (<see cref="ApplyFilter"/>, the library search syntax), so the two
    /// always show one query. Narrows the rows only; the header keeps the whole playlist's facts.
    /// </summary>
    public string FilterText
    {
        get => SearchText;
        set => ApplyFilter(value ?? string.Empty);
    }
    public string SortLabel => SortMode switch
    {
        PlaylistSortMode.Title => Noctis.Localization.Loc.T("Playlist.Title"),
        PlaylistSortMode.Artist => Noctis.Localization.Loc.T("Playlist.Artist"),
        PlaylistSortMode.Album => Noctis.Localization.Loc.T("Playlist.Album"),
        PlaylistSortMode.Duration => Noctis.Localization.Loc.T("Playlist.Duration"),
        PlaylistSortMode.RecentlyAdded => Noctis.Localization.Loc.T("Playlist.RecentlyAdded"),
        PlaylistSortMode.ReleaseDateOldest => Noctis.Localization.Loc.T("Playlist.ReleaseDateOldest"),
        PlaylistSortMode.ReleaseDateNewest => Noctis.Localization.Loc.T("Playlist.ReleaseDateNewest"),
        PlaylistSortMode.Badge => Noctis.Localization.Loc.T("Playlist.SortBadge"),
        PlaylistSortMode.DateModifiedNewest => Noctis.Localization.Loc.T("Playlist.DateModifiedNewest"),
        PlaylistSortMode.DateModifiedOldest => Noctis.Localization.Loc.T("Playlist.DateModifiedOldest"),
        _ => Noctis.Localization.Loc.T("Playlist.SortManual")
    };

    partial void OnSortModeChanged(PlaylistSortMode value)
    {
        _page = 0; // a new order starts at its first page (the artist page's Songs tab rule)
        OnPropertyChanged(nameof(IsManualSort));
        OnPropertyChanged(nameof(SortLabel));
        OnPropertyChanged(nameof(CanReorder));
        LoadTracks();

        // This view-model is rebuilt on every navigation, so the pick has to live on
        // the persisted playlist or it snaps back to Manual. ModifiedAt is left
        // alone: a view preference is not a content edit.
        _playlist.SortMode = value.ToString();
        _ = _persistence.SavePlaylistsAsync(_sidebar.Playlists.ToList());
    }

    /// <summary>Empty-state flags: which overlay to show when the track list is empty.</summary>
    [ObservableProperty] private bool _showEmptyManual;
    [ObservableProperty] private bool _showEmptySmart;
    [ObservableProperty] private bool _showNoResults;

    /// <summary>The column headers (# Title Album ...) only over rows: an empty playlist, or a
    /// search that matched nothing, showed them over the empty-state message (12-01).</summary>
    public bool ShowColumnHeaders => !(ShowEmptyManual || ShowEmptySmart || ShowNoResults);

    /// <summary>The right rail's column: switched on (<see cref="ShowSideRail"/>) and with something
    /// in it. An empty playlist showed a bare 292 px column with its divider (12-01).</summary>
    public bool ShowSideRailColumn => ShowSideRail && (HasFeaturedArtists || HasSuggestions);

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        switch (e.PropertyName)
        {
            case nameof(ShowEmptyManual) or nameof(ShowEmptySmart) or nameof(ShowNoResults):
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(ShowColumnHeaders)));
                break;
            case nameof(ShowSideRail) or nameof(HasFeaturedArtists) or nameof(HasSuggestions):
                base.OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(ShowSideRailColumn)));
                break;
        }
    }

    public bool HasDescription => !string.IsNullOrWhiteSpace(PlaylistDescription);
    public bool HasDescriptionChanges =>
        !string.Equals(
            (DescriptionEditorText ?? string.Empty).Trim(),
            PlaylistDescription.Trim(),
            StringComparison.Ordinal);

    public bool IsManualPlaylist => !IsSmartPlaylist;

    /// <summary>Id of the playlist shown; used to sync the sidebar highlight on Back/Forward.</summary>
    public Guid PlaylistId => _playlist.Id;

    // The header's dates in the UI language (11-30: "Created July 2026" / "Updated Jul 18" were
    // English words with the OS's month names in every language).

    /// <summary>Formatted creation date, e.g. "Created July 2026".</summary>
    public string CreatedDateDisplay => Localization.Loc.T("Playlist.CreatedOn", CreatedDateValue);

    /// <summary>Formatted last-modified date, e.g. "Updated Jul 18".</summary>
    public string ModifiedDateDisplay => Localization.Loc.T("Playlist.UpdatedOn", ModifiedDateValue);

    /// <summary>Creation date without the "Created " prefix, for the labelled fact
    /// tiles in the description dialog (the label already says CREATED).</summary>
    public string CreatedDateValue =>
        LocalDateFormat.YearMonth(_playlist.CreatedAt.ToLocalTime(), Localization.Loc.Instance.Culture);

    /// <summary>Last-modified date without the "Updated " prefix; see
    /// <see cref="CreatedDateValue"/>. Day and short month this year, else short month and year.</summary>
    public string ModifiedDateValue
    {
        get
        {
            var modified = _playlist.ModifiedAt.ToLocalTime();
            var culture = Localization.Loc.Instance.Culture;
            var pattern = modified.Year == DateTime.Now.Year
                ? culture.DateTimeFormat.MonthDayPattern
                : culture.DateTimeFormat.YearMonthPattern;
            return modified.ToString(pattern.Replace("MMMM", "MMM"), culture);
        }
    }

    /// <summary>Playlist cover color (hex).</summary>
    /// <summary>Starred in the sidebar (hero star button, 09-14).</summary>
    public bool IsPinned => _playlist.IsPinned;

    [RelayCommand]
    private async Task TogglePin()
    {
        await _sidebar.TogglePinAsync(_playlist.Id);
        OnPropertyChanged(nameof(IsPinned));
        OnPropertyChanged(nameof(StarTip));
    }

    /// <summary>The hero star's tooltip: one button now (the artist page's zooming star), so its
    /// text follows the state instead of two buttons swapping.</summary>
    public string StarTip => Noctis.Localization.Loc.T(IsPinned ? "LibraryPlaylists.UnstarFromSidebar" : "LibraryPlaylists.StarSidebar");

    public string PlaylistColor => _playlist.Color;

    /// <summary>Custom cover art path (if set).</summary>
    public string? PlaylistCoverArtPath => _playlist.CoverArtPath;

    /// <summary>Up to 4 unique album art paths for collage (synced from sidebar nav item).</summary>
    public string? Art1 => _navItem?.Art1;
    public string? Art2 => _navItem?.Art2;
    public string? Art3 => _navItem?.Art3;
    public string? Art4 => _navItem?.Art4;
    public bool HasCustomArt => !string.IsNullOrEmpty(PlaylistCoverArtPath);
    public bool HasCollageArt => !HasCustomArt && Art1 != null && Art2 != null;
    public bool HasSingleArt => !HasCustomArt && Art1 != null && Art2 == null;
    public bool ShowFallbackIcon => !HasCustomArt && Art1 == null;

    /// <summary>Image used for the ambient blurred backdrop (custom cover, else first collage art).</summary>
    public string? BackdropArtPath => HasCustomArt ? PlaylistCoverArtPath : Art1;

    /// <summary>Resolved tracks in this playlist (order matches playlist).</summary>
    public BulkObservableCollection<Track> Tracks { get; } = new();

    // ── The header's artwork (design D, 12-17e) ──

    /// <summary>The covers the header's wall may show at most (the genre page's budget: each is one
    /// decode at 400 px, repeated across the wall).</summary>
    public const int HeaderCoverCount = GenreDetailViewModel.HeaderCoverCount;

    /// <summary>The playlist's album covers, each once, in playlist order (up to <see cref="HeaderCoverCount"/>).</summary>
    private IReadOnlyList<string> _albumCovers = Array.Empty<string>();

    /// <summary>What the header shows behind the name: one picture, the wall of covers, or nothing.</summary>
    public PlaylistHeaderArt HeaderArt => HeaderArtFor(PlaylistCoverArtPath, _albumCovers.Count);

    /// <summary>A cover picture the user set, or a playlist of one album (one cover): that picture;
    /// two or more covers: the wall; no cover at all: a plain header.</summary>
    public static PlaylistHeaderArt HeaderArtFor(string? customCover, int distinctCovers) =>
        !string.IsNullOrEmpty(customCover) ? PlaylistHeaderArt.One
        : distinctCovers switch { <= 0 => PlaylistHeaderArt.None, 1 => PlaylistHeaderArt.One, _ => PlaylistHeaderArt.Many };

    /// <summary>The wall's covers (empty unless the header shows the wall).</summary>
    public IReadOnlyList<string> HeaderCovers => HeaderArt == PlaylistHeaderArt.Many ? _albumCovers : Array.Empty<string>();

    /// <summary>The one picture (null unless the header shows one): the user's cover, else the album's.</summary>
    public string? HeaderPicturePath => HeaderArt != PlaylistHeaderArt.One ? null
        : HasCustomArt ? PlaylistCoverArtPath : _albumCovers[0];

    public bool IsHeaderMany => HeaderArt == PlaylistHeaderArt.Many;
    public bool IsHeaderOne => HeaderArt == PlaylistHeaderArt.One;
    public bool IsHeaderNone => HeaderArt == PlaylistHeaderArt.None;

    private static readonly string[] HeaderArtProperties =
    {
        nameof(HeaderArt), nameof(HeaderCovers), nameof(HeaderPicturePath), nameof(IsHeaderMany),
        nameof(IsHeaderOne), nameof(IsHeaderNone),
    };

    /// <summary>The album covers of <paramref name="tracks"/> (playlist order), each once, at most
    /// <paramref name="max"/>.</summary>
    internal static List<string> DistinctCovers(IEnumerable<Track> tracks, int max = HeaderCoverCount)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var covers = new List<string>();
        foreach (var t in tracks)
        {
            var path = t.AlbumArtworkPath;
            if (string.IsNullOrEmpty(path) || !seen.Add(path)) continue;
            covers.Add(path);
            if (covers.Count == max) break;
        }
        return covers;
    }

    /// <summary>Takes the playlist's covers. The same covers again (a play count, a library update,
    /// a reorder) change nothing: the wall is built again only when the set of covers changes.</summary>
    private void SetAlbumCovers(IReadOnlyList<string> covers)
    {
        if (covers.Count == _albumCovers.Count && covers.ToHashSet(StringComparer.Ordinal).SetEquals(_albumCovers)) return;
        _albumCovers = covers;
        foreach (var property in HeaderArtProperties)
            OnPropertyChanged(property);
    }

    // ── Pages of 50 (design D, 12-17e: the artist page's Songs tab pager) ──

    /// <summary>Songs on one page.</summary>
    public const int PageSize = ListPaging.PageSize;

    /// <summary>The page on show of <see cref="Tracks"/> (the sorted, filtered list): what the rows show.</summary>
    public BulkObservableCollection<Track> PageTracks { get; } = new();

    /// <summary>The page on show, from 0.</summary>
    private int _page;

    public int Page => _page;

    /// <summary>Where the page starts in <see cref="Tracks"/>: a row's place in the list is this plus
    /// its place on the page (its number, its place for a move).</summary>
    public int PageStart => _page * PageSize;
    public int PageCount => ListPaging.PageCount(Tracks.Count);
    /// <summary>The pager shows only past <see cref="PageSize"/> songs.</summary>
    public bool HasPages => ListPaging.HasPages(Tracks.Count);
    public bool CanShowPreviousPage => _page > 0;
    public bool CanShowNextPage => _page < PageCount - 1;
    /// <summary>"51–100 of 228".</summary>
    public string PageText => ListPaging.RangeText(_page, Tracks.Count);

    /// <summary>Another page came up (not a refill of the same one): the view brings the list's top
    /// into view and puts the selection down (it is per page).</summary>
    public event EventHandler? PageChanged;

    [RelayCommand(CanExecute = nameof(CanShowPreviousPage))]
    private void PreviousPage() => ShowPage(_page - 1);

    [RelayCommand(CanExecute = nameof(CanShowNextPage))]
    private void NextPage() => ShowPage(_page + 1);

    /// <summary>Shows page <paramref name="page"/> (kept in range).</summary>
    public void ShowPage(int page)
    {
        var before = _page;
        _page = ListPaging.Clamp(page, Tracks.Count);
        SyncPage();
        if (_page != before) PageChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Shows the page that holds row <paramref name="index"/> of <see cref="Tracks"/>.</summary>
    public void ShowPageOfIndex(int index)
    {
        if (index >= 0 && index < Tracks.Count) ShowPage(index / PageSize);
    }

    /// <summary>The place a row of the page shows (<paramref name="pageIndex"/> counts on the page).</summary>
    public PlaylistRow? PageRowAt(int pageIndex) =>
        pageIndex >= 0 && pageIndex < PageTracks.Count ? RowAt(PageStart + pageIndex) : null;

    /// <summary>Where a place shows on the page; -1 when it is not on this page.</summary>
    public int PageIndexOf(PlaylistRow row)
    {
        var index = IndexOf(row) - PageStart;
        return index >= 0 && index < PageTracks.Count ? index : -1;
    }

    /// <summary>The page's places, in list order (Ctrl+A, checkbox mode: the selection is per page).</summary>
    public List<PlaylistRow> PageRows()
    {
        var rows = new List<PlaylistRow>(PageTracks.Count);
        for (var i = 0; i < PageTracks.Count; i++)
            if (RowAt(PageStart + i) is { } row) rows.Add(row);
        return rows;
    }

    /// <summary>The rows follow <see cref="Tracks"/>: a move inside the page moves the row (the
    /// list keeps its rows, as a drag's landing needs); anything else fills the page again, kept in
    /// range, unless it holds the same songs already (a library update rebuilt nothing).</summary>
    private void OnTracksChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        _copies = null; // places are counted again on use
        var start = PageStart;
        var end = start + PageTracks.Count;
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Move
            && e.OldStartingIndex >= start && e.OldStartingIndex < end
            && e.NewStartingIndex >= start && e.NewStartingIndex < end)
        {
            PageTracks.Move(e.OldStartingIndex - start, e.NewStartingIndex - start);
            return;
        }
        _page = ListPaging.Clamp(_page, Tracks.Count);
        SyncPage();
    }

    /// <summary>Most edits change a page by a few rows (a remove, the next page's first song moving
    /// up, an undo): those rows are taken out or put in one by one, so the list keeps the rows it
    /// has (a Reset rebuilt every one, and a click right after a remove found no row). False when
    /// more than <see cref="PagePatchLimit"/> steps would be needed: then the page is filled anew.</summary>
    internal static bool PatchPage(IList<Track> page, IReadOnlyList<Track> slice)
    {
        var steps = 0;
        var i = 0;
        for (; i < slice.Count; i++)
        {
            if (i < page.Count && ReferenceEquals(page[i], slice[i])) continue;
            var later = -1;
            for (var j = i + 1; j < page.Count; j++)
                if (ReferenceEquals(page[j], slice[i])) { later = j; break; }
            if (later > 0 && later - i + steps <= PagePatchLimit)
            {
                for (var k = i; k < later; k++) page.RemoveAt(i);
                steps += later - i;
            }
            else if (++steps <= PagePatchLimit) page.Insert(i, slice[i]);
            else return false;
        }
        while (page.Count > slice.Count)
        {
            if (++steps > PagePatchLimit) return false;
            page.RemoveAt(page.Count - 1);
        }
        return true;
    }

    /// <summary>Row steps a page takes one by one before it is filled anew instead.</summary>
    internal const int PagePatchLimit = 8;

    private void SyncPage()
    {
        var slice = Tracks.Skip(PageStart).Take(PageSize).ToList();
        if (!PageTracks.SequenceEqual(slice, ReferenceEqualityComparer.Instance)
            && !PatchPage(PageTracks, slice))
            PageTracks.ReplaceAll(slice);
        OnPropertyChanged(nameof(Page));
        OnPropertyChanged(nameof(PageStart));
        OnPropertyChanged(nameof(PageCount));
        OnPropertyChanged(nameof(HasPages));
        OnPropertyChanged(nameof(PageText));
        OnPropertyChanged(nameof(CanShowPreviousPage));
        OnPropertyChanged(nameof(CanShowNextPage));
        PreviousPageCommand.NotifyCanExecuteChanged();
        NextPageCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Library-only suggestions (same artists as the playlist) shown in the left rail.</summary>
    public ObservableCollection<Track> SuggestedTracks { get; } = new();
    public bool HasSuggestions => IsManualPlaylist && SuggestedTracks.Count > 0;

    /// <summary>The floating selection bar's count and mode (TrackSelectionBar); the view writes it.</summary>
    public TrackSelectionState Selection { get; } = new();

    /// <summary>Number of selected rows (<see cref="Selection"/>).</summary>
    public int SelectedCount
    {
        get => Selection.Count;
        set => Selection.Count = value;
    }

    /// <summary>Inline title rename state (click the title to edit).</summary>
    [ObservableProperty] private bool _isRenamingName;
    [ObservableProperty] private string _nameEditorText = string.Empty;

    /// <summary>Unique artists represented by tracks in this playlist.</summary>
    public ObservableCollection<PlaylistFeaturedArtist> FeaturedArtists { get; } = new();
    public bool HasFeaturedArtists => FeaturedArtists.Count > 0;
    public string? FirstFeaturedArtistName => FeaturedArtists.FirstOrDefault()?.Name;

    /// <summary>Subset shown stacked in the left rail; the header chevron opens the full list.</summary>
    public IEnumerable<PlaylistFeaturedArtist> TopFeaturedArtists => FeaturedArtists.Take(5);

    /// <summary>Fires when the user wants to go back to the previous view.</summary>
    public event EventHandler? BackRequested;

    /// <summary>Fires when the user wants to view an album from a track.</summary>
    public event EventHandler<Track>? ViewAlbumRequested;

    public PlaylistViewModel(Playlist playlist, PlayerViewModel player,
        ILibraryService library, IPersistenceService persistence, SidebarViewModel sidebar,
        ArtistImageService? artistImageService = null, bool showSideRail = true)
    {
        _showSideRail = showSideRail; // before LoadTracks: a hidden rail fetches nothing
        Tracks.CollectionChanged += OnTracksChanged; // places are counted again; the page follows
        _player = player;
        _library = library;
        _persistence = persistence;
        _sidebar = sidebar;
        _artistImageService = artistImageService;
        _playlist = playlist;
        _navItem = _sidebar.PlaylistItems.FirstOrDefault(n => n.PlaylistId == playlist.Id);
        _name = playlist.Name;
        _isSmartPlaylist = playlist.IsSmartPlaylist;
        Selection.CanRemove = !playlist.IsSmartPlaylist;
        _playlistDescription = playlist.Description ?? string.Empty;

        // Restore the persisted sort before the first load; the backing field is set
        // directly so this doesn't trigger OnSortModeChanged's save round-trip.
        if (Enum.TryParse<PlaylistSortMode>(playlist.SortMode, ignoreCase: true, out var savedSort))
            _sortMode = savedSort;

        LoadTracks();

        // Track the currently playing song
        CurrentPlayingTrackId = _player.CurrentTrack?.Id;
        RefreshPlayingCopy();
        IsPlayerPlaying = _player.State == PlaybackState.Playing;
        _playerPropertyChangedHandler = (_, e) =>
        {
            if (e.PropertyName == nameof(PlayerViewModel.CurrentTrack))
            {
                CurrentPlayingTrackId = _player.CurrentTrack?.Id;
                RefreshPlayingCopy();
            }
            if (e.PropertyName == nameof(PlayerViewModel.State))
                IsPlayerPlaying = _player.State == PlaybackState.Playing;
        };
        _player.PropertyChanged += _playerPropertyChangedHandler;

        if (_isSmartPlaylist)
            _library.LibraryUpdated += OnLibraryUpdated;

        _sidebar.PlaylistTracksChanged += OnPlaylistTracksChanged;
        _sidebar.PlaylistEdited += OnPlaylistEdited;
        _sidebar.PlaylistsReloaded += OnPlaylistsReloaded;
    }

    /// <summary>
    /// The sidebar read the playlists again (a sync from a phone or another computer changed the
    /// file). This page held the object it was opened with, so it kept the old songs and name,
    /// and an edit made here changed that orphan while the save wrote the sidebar's list. Take
    /// the new object; a playlist that is gone (deleted on the other device) closes the page.
    /// </summary>
    private void OnPlaylistsReloaded(object? sender, EventArgs e)
    {
        var fresh = _sidebar.Playlists.FirstOrDefault(p => p.Id == _playlist.Id);
        if (ReferenceEquals(fresh, _playlist)) return;
        if (fresh is null)
        {
            BackRequested?.Invoke(this, EventArgs.Empty);
            return;
        }
        _playlist = fresh;
        // The undo history describes the object this page held; the new one may differ.
        ClearEditHistory();
        _navItem = _sidebar.PlaylistItems.FirstOrDefault(n => n.PlaylistId == fresh.Id);
        foreach (var property in ReloadedArtProperties)
            OnPropertyChanged(property);
        OnPlaylistEdited(this, fresh.Id);
        LoadTracks();
    }

    private static readonly string[] ReloadedArtProperties = { nameof(Art1), nameof(Art2), nameof(Art3), nameof(Art4), nameof(CanViewCover) };

    private void OnLibraryUpdated(object? sender, EventArgs e)
    {
        Dispatcher.UIThread.Post(() => UiStallWatchdog.Time("PlaylistPageRefresh", () => LoadTracks()));
    }

    private void OnPlaylistTracksChanged(object? sender, Guid playlistId)
    {
        if (playlistId == _playlist.Id)
            Dispatcher.UIThread.Post(() => LoadTracks());
    }

    /// <summary>Header values the Edit Playlist dialog can change, read from the playlist.</summary>
    private static readonly string[] EditedHeaderProperties =
    {
        nameof(PlaylistColor), nameof(PlaylistCoverArtPath), nameof(HasCustomArt), nameof(HasCollageArt),
        nameof(HasSingleArt), nameof(ShowFallbackIcon), nameof(BackdropArtPath), nameof(IsPinned),
        nameof(StarTip), nameof(ModifiedDateDisplay), nameof(ModifiedDateValue), nameof(CanViewCover),
        // A cover picture set or taken away turns the header to one picture or back.
        nameof(HeaderArt), nameof(HeaderCovers), nameof(HeaderPicturePath), nameof(IsHeaderMany),
        nameof(IsHeaderOne), nameof(IsHeaderNone),
    };

    /// <summary>
    /// The Edit Playlist dialog saved this playlist, from this page or from the sidebar's menu
    /// while the page is open. The page used to refresh only after its own Edit button, and
    /// then not the star, the cover's visibility flags or the Updated date: a removed cover
    /// left a blank square, a new one stayed hidden until the page was reopened.
    /// </summary>
    private void OnPlaylistEdited(object? sender, Guid playlistId)
    {
        if (playlistId != _playlist.Id) return;
        Name = _playlist.Name;
        PlaylistDescription = _playlist.Description ?? string.Empty;
        foreach (var property in EditedHeaderProperties)
            OnPropertyChanged(property);
    }

    /// <summary>
    /// True when the track matches the "Find in Playlist" query: the library search syntax
    /// (<see cref="Noctis.Helpers.SearchQuery"/>, GitHub #107). A blank query matches everything.
    /// Scans should parse once and call <see cref="Noctis.Helpers.SearchQuery.Matches"/> instead.
    /// </summary>
    public static bool MatchesSearch(Track track, string query)
        => Noctis.Helpers.SearchQuery.Parse(query).Matches(track);

    [RelayCommand]
    private void SetSort(string mode)
    {
        if (Enum.TryParse<PlaylistSortMode>(mode, ignoreCase: true, out var parsed))
            SortMode = parsed;
    }

    /// <summary>Pure view-only sort for the displayed list. Manual preserves the playlist order.</summary>
    public static IReadOnlyList<Track> SortTracks(IReadOnlyList<Track> tracks, PlaylistSortMode mode,
        IReadOnlyDictionary<Guid, DateTime>? addedAt = null)
    {
        if (tracks == null) return Array.Empty<Track>();
        return mode switch
        {
            PlaylistSortMode.Title => tracks.OrderBy(t => t.Title, StringComparer.OrdinalIgnoreCase).ToList(),
            PlaylistSortMode.Artist => tracks.OrderBy(t => t.PrimaryArtist, StringComparer.OrdinalIgnoreCase)
                                             .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase).ToList(),
            PlaylistSortMode.Album => tracks.OrderBy(t => t.Album, StringComparer.OrdinalIgnoreCase)
                                            .ThenBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber).ToList(),
            PlaylistSortMode.Duration => tracks.OrderBy(t => t.Duration).ToList(),
            // When it joined this playlist (Playlist.TrackAddedAt), else its library date.
            PlaylistSortMode.RecentlyAdded => tracks.OrderByDescending(t =>
                addedAt != null && addedAt.TryGetValue(t.Id, out var added) ? added : t.DateAdded).ToList(),
            PlaylistSortMode.Badge => tracks
                .OrderBy(t => !t.HasBadge)
                .ThenBy(t => t.Badge ?? string.Empty, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase).ToList(),
            // Disc/track stay ascending in both: flipping to newest-first reverses
            // the discography, not the running order inside each record. The album
            // tie-break DOES flip with the direction, so two albums sharing a
            // release date mirror instead of both ending alphabetical.
            PlaylistSortMode.ReleaseDateOldest => tracks
                .OrderBy(IsUndated).ThenBy(ReleaseKey)
                .ThenBy(t => t.Album, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber).ToList(),
            PlaylistSortMode.ReleaseDateNewest => tracks
                .OrderBy(IsUndated).ThenByDescending(ReleaseKey)
                .ThenByDescending(t => t.Album, StringComparer.OrdinalIgnoreCase)
                .ThenBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber).ToList(),
            // GitHub #89: file last-write time; Title keeps same-timestamp tracks
            // (a batch retag) in a stable order in both directions.
            PlaylistSortMode.DateModifiedNewest => tracks
                .OrderByDescending(t => t.LastModified)
                .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase).ToList(),
            PlaylistSortMode.DateModifiedOldest => tracks
                .OrderBy(t => t.LastModified)
                .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase).ToList(),
            _ => tracks
        };
    }

    /// <summary>Year 0 means "never tagged", not "year zero" — those sink to the end
    /// either way instead of opening the oldest-first list.</summary>
    private static bool IsUndated(Track track) => track.Year <= 0;

    /// <summary>
    /// Release instant for sorting: the tagged date when it parses, otherwise the start
    /// of the tagged year. Two albums from the same year order by the finer date, and a
    /// file with only a year still lands among its contemporaries.
    /// </summary>
    private static DateTime ReleaseKey(Track track) =>
        Track.TryParseReleaseDate(track.ReleaseDate, out var exact) ? exact
        : track.Year > 0 ? new DateTime(track.Year, 1, 1)
        : DateTime.MinValue;


    private TimeSpan? _totalLength; // null until the first load

    /// <summary>The header's length, count and dates again in the current language (a language
    /// switch while the playlist is open; the view calls it).</summary>
    public void RefreshLocalizedTexts()
    {
        if (_totalLength is { } length) TotalDuration = Localization.DurationText.PlaylistLength(length);
        OnPropertyChanged(nameof(TrackCountText));
        OnPropertyChanged(nameof(PinnedFacts));
        OnPropertyChanged(nameof(PageText));
        Selection.Relabel();
        OnPropertyChanged(nameof(CreatedDateDisplay));
        OnPropertyChanged(nameof(ModifiedDateDisplay));
        OnPropertyChanged(nameof(CreatedDateValue));
        OnPropertyChanged(nameof(ModifiedDateValue));
    }

    /// <summary>Header count, length and size of the whole playlist (<paramref name="all"/>),
    /// whatever the search box narrows the rows to.</summary>
    private void UpdateHeaderStats(IReadOnlyList<Track> all)
    {
        TrackCount = all.Count;
        _totalLength = TimeSpan.FromTicks(all.Sum(t => t.Duration.Ticks));
        // In the UI language ("1 hr 10 min", "1 Std. 10 Min."); it was English in every language.
        TotalDuration = Localization.DurationText.PlaylistLength(_totalLength.Value);

        // From the size the library already indexed: LoadTracks runs on every debounced search
        // keystroke, so no File.Exists / FileInfo per track here (NAS playlists blocked the UI).
        long totalBytes = 0;
        foreach (var t in all)
            totalBytes += t.FileSize;
        TotalSize = totalBytes switch
        {
            >= 1_073_741_824 => $"{totalBytes / 1_073_741_824.0:F1} GB",
            >= 1_048_576 => $"{totalBytes / 1_048_576.0:F1} MB",
            _ => $"{totalBytes / 1024.0:F0} KB"
        };
    }

    public void ApplyFilter(string query)
    {
        // A new filter starts at the first page (the artist page's Songs tab rule).
        if (!string.Equals(query, _currentFilter, StringComparison.Ordinal)) _page = 0;
        if (SearchText != query)
            SearchText = query;

        _currentFilter = query;
        LoadTracks();
    }

    /// <summary>Stale-result guard: LoadTracks runs can overlap (search keystrokes,
    /// LibraryUpdated every ~1.5 s during scans); only the newest result is applied.</summary>
    private int _loadGeneration;

    private async void LoadTracks()
    {
        try
        {
            var generation = Interlocked.Increment(ref _loadGeneration);

            // Snapshot mutable state on the UI thread; TrackIds is edited by
            // remove/reorder so the background pass must not enumerate it live.
            var playlist = _playlist;
            var isSmart = playlist.IsSmartPlaylist;
            var trackIds = isSmart ? null : playlist.TrackIds.ToList();
            var addedAt = new Dictionary<Guid, DateTime>(playlist.TrackAddedAt);
            var filter = _currentFilter;
            var sortMode = SortMode;
            var library = _library;
            // The Suggested rows come with the songs (12-13): their library scan used to start
            // only after this pass had landed, a second trip off the UI thread, so the three
            // rows (and with them, for a playlist with no Featured Artists, the whole rail)
            // popped in a moment after the page. Same picks, same pass as the songs now.
            var suggestionKey = !isSmart && ShowSideRail ? string.Join(",", trackIds!) : null;
            var pickSuggestions = suggestionKey != null && suggestionKey != _lastSuggestionKey;

            // Smart-playlist eval and filter/sort are full-list passes; run them off the
            // UI thread like LibrarySongsViewModel.ApplyFilterAndSort does.
            var (allResolvedTracks, sorted, unfiltered, picks, covers) = await Task.Run(() =>
            {
                var suggested = pickSuggestions ? PickSuggestions(library, trackIds!) : null;
                IEnumerable<Track> resolved = isSmart
                    ? SmartPlaylistEvaluator.Evaluate(playlist, library.Tracks)
                    // A song on a drive that is away keeps its place (never saved without it,
                    // see ApplyDisplayedOrder) but is not listed until the drive is back.
                    : trackIds!.Select(id => library.GetTrackById(id)).OfType<Track>().Where(t => !library.IsOffline(t.Id));

                var all = resolved.ToList();
                // The header's covers: the whole playlist's, in its own order (not the sort's or the filter's).
                var albumCovers = DistinctCovers(all);

                if (string.IsNullOrWhiteSpace(filter))
                    return (all, SortTracks(all, sortMode, addedAt), (IReadOnlyList<Track>?)null, suggested, albumCovers);

                var filtered = all.Where(Noctis.Helpers.SearchQuery.Parse(filter).Matches).ToList();
                return (all, SortTracks(filtered, sortMode, addedAt), SortTracks(all, sortMode, addedAt), suggested, albumCovers);
            });

            if (generation != _loadGeneration) return;

            if (picks != null && ShowSideRail && suggestionKey != _lastSuggestionKey)
            {
                _lastSuggestionKey = suggestionKey;
                Interlocked.Increment(ref _suggestionGeneration); // an older scan still running loses
                SuggestedTracks.Clear();
                foreach (var pick in picks)
                    SuggestedTracks.Add(pick);
                OnPropertyChanged(nameof(HasSuggestions));
            }

            TrackAddedAt = addedAt; // before the rows, so their Added / NEW read this load's dates
            _unfilteredTracks = unfiltered;
            Tracks.ReplaceAll(sorted);

            // The header describes the playlist, not the search: typing "Cole" in a 50-song
            // playlist used to show "9 tracks · 30 min" (Discord, DendyAly 11-04).
            UpdateHeaderStats(unfiltered ?? sorted);

            // Use first track's album artwork as playlist cover
            PlaylistArtworkPath = (unfiltered ?? sorted).FirstOrDefault()?.AlbumArtworkPath;
            SetAlbumCovers(covers);

            UpdateEmptyStateFlags(allResolvedTracks.Count);

            RebuildFeaturedArtists(allResolvedTracks);
            RebuildSuggestions();
            OnPropertyChanged(nameof(ModifiedDateDisplay));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PlaylistVM] LoadTracks failed: {ex.Message}");
        }
    }

    // ── Suggested songs (left rail) ──────────────────────────

    /// <summary>Membership snapshot so filter/sort reloads don't reshuffle the picks.</summary>
    private string? _lastSuggestionKey;

    /// <summary>Stale-result guard for the suggestion scan (mirrors _loadGeneration).</summary>
    private int _suggestionGeneration;

    private void RebuildSuggestions(bool force = false)
    {
        if (IsSmartPlaylist) return;
        // Rail hidden: no scan. Forget the key so showing it again builds fresh picks.
        if (!ShowSideRail) { _lastSuggestionKey = null; return; }

        var key = string.Join(",", _playlist.TrackIds);
        if (!force && key == _lastSuggestionKey) return;
        _lastSuggestionKey = key;

        _ = RebuildSuggestionsAsync(_playlist.TrackIds.ToList());
    }

    /// <summary>The candidate scan runs ParseArtistTokens (regex) over every library
    /// track, so it lives on a background thread; only the 3 picks touch the UI.</summary>
    private async Task RebuildSuggestionsAsync(List<Guid> trackIds)
    {
        try
        {
            var generation = Interlocked.Increment(ref _suggestionGeneration);
            var library = _library;

            var picks = await Task.Run(() => PickSuggestions(library, trackIds));

            if (generation != _suggestionGeneration) return;

            SuggestedTracks.Clear();
            foreach (var pick in picks)
                SuggestedTracks.Add(pick);

            OnPropertyChanged(nameof(HasSuggestions));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[PlaylistVM] Suggestion rebuild failed: {ex.Message}");
        }
    }

    /// <summary>Three random library songs by the playlist's artists, not in it and not snoozed.
    /// Runs ParseArtistTokens (regex) over every library track: off the UI thread only.</summary>
    private static List<Track> PickSuggestions(ILibraryService library, List<Guid> trackIds)
    {
        var inPlaylist = new HashSet<Guid>(trackIds);
        var playlistArtists = new HashSet<string>(
            trackIds
                .Select(id => library.GetTrackById(id))
                .OfType<Track>()
                .SelectMany(t => Track.ParseArtistTokens(t.Artist)),
            StringComparer.OrdinalIgnoreCase);

        if (playlistArtists.Count == 0) return new List<Track>();

        var candidates = library.Tracks
            .Where(t => !inPlaylist.Contains(t.Id)
                        && !t.IsSnoozed // snoozed = hidden from suggestions (owner 10-10)
                        && Track.ParseArtistTokens(t.Artist).Any(playlistArtists.Contains))
            .ToList();

        return candidates.OrderBy(_ => Random.Shared.Next()).Take(3).ToList();
    }

    [RelayCommand]
    private void RefreshSuggestions() => RebuildSuggestions(force: true);

    // ── Rail on/off (Discord, DendyAly 11-02) ──────────────────

    /// <summary>The Featured Artists / Suggested rail shows (Settings PlaylistShowSideRail).
    /// Hidden, the track list takes its width and neither list is built.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SideRailMenuLabel))]
    private bool _showSideRail = true;

    /// <summary>The tracks the rail was last built from, so showing it again needs no reload.</summary>
    private IReadOnlyList<Track> _railTracks = Array.Empty<Track>();

    private Action<bool>? _sideRailAction;

    /// <summary>The app's setter for the shared setting; the page follows it back through <see cref="ShowSideRail"/>.</summary>
    public void SetSideRailAction(Action<bool> action) => _sideRailAction = action;

    /// <summary>The playlist options menu entry: what a click does.</summary>
    public string SideRailMenuLabel => Noctis.Localization.Loc.T(ShowSideRail ? "Playlist.HideSideRail" : "Playlist.ShowSideRail");

    partial void OnShowSideRailChanged(bool value)
    {
        RebuildFeaturedArtists(_railTracks);
        if (value) RebuildSuggestions(force: true);
        else if (SuggestedTracks.Count > 0)
        {
            Interlocked.Increment(ref _suggestionGeneration); // drop a scan still running
            SuggestedTracks.Clear();
            OnPropertyChanged(nameof(HasSuggestions));
        }
    }

    [RelayCommand]
    private void ToggleSideRail()
    {
        if (_sideRailAction is { } action) action(!ShowSideRail);
        else ShowSideRail = !ShowSideRail;
    }

    [RelayCommand]
    private async Task AddSuggested(Track track)
    {
        if (track == null || IsSmartPlaylist) return;
        // Raises PlaylistTracksChanged, which reloads this view (and the suggestions).
        await _sidebar.AddTracksToPlaylist(_playlist.Id, new[] { track });
    }

    // ── Inline title rename ──────────────────────────────────

    [RelayCommand]
    private void StartRename()
    {
        NameEditorText = Name;
        IsRenamingName = true;
    }

    public async Task CommitRenameAsync()
    {
        var newName = (NameEditorText ?? string.Empty).Trim();
        IsRenamingName = false;
        if (string.IsNullOrEmpty(newName) || string.Equals(newName, Name, StringComparison.Ordinal))
            return;

        await _sidebar.RenamePlaylist(_playlist.Id, newName);
        Name = _playlist.Name;
        OnPropertyChanged(nameof(ModifiedDateDisplay));
    }

    public void CancelRename() => IsRenamingName = false;

    /// <param name="unfilteredCount">Track count before the search filter was applied.</param>
    private void UpdateEmptyStateFlags(int unfilteredCount)
    {
        var filterActive = !string.IsNullOrWhiteSpace(_currentFilter);
        ShowNoResults = Tracks.Count == 0 && filterActive && unfilteredCount > 0;
        ShowEmptyManual = Tracks.Count == 0 && !ShowNoResults && !IsSmartPlaylist;
        ShowEmptySmart = Tracks.Count == 0 && !ShowNoResults && IsSmartPlaylist;
    }

    private void RebuildFeaturedArtists(IReadOnlyList<Track> tracks)
    {
        _railTracks = tracks;
        // Rail hidden: no list and no artist-picture downloads until it is shown again.
        if (!ShowSideRail)
        {
            if (FeaturedArtists.Count == 0) return;
            FeaturedArtists.Clear();
            OnPropertyChanged(nameof(HasFeaturedArtists));
            OnPropertyChanged(nameof(FirstFeaturedArtistName));
            OnPropertyChanged(nameof(TopFeaturedArtists));
            return;
        }
        var artistCounts = tracks
            .SelectMany(t => Track.ParseArtistTokens(t.Artist))
            .Where(name => !string.Equals(name, "Unknown Artist", StringComparison.OrdinalIgnoreCase))
            .GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new { Name = group.First(), TrackCount = group.Count() })
            .OrderByDescending(item => item.TrackCount)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToList();

        FeaturedArtists.Clear();

        if (artistCounts.Count == 0)
        {
            OnPropertyChanged(nameof(HasFeaturedArtists));
            OnPropertyChanged(nameof(FirstFeaturedArtistName));
            OnPropertyChanged(nameof(TopFeaturedArtists));
            return;
        }

        var libraryArtists = _library.Artists
            .GroupBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        var artistsToFetch = new List<Artist>();

        foreach (var entry in artistCounts)
        {
            libraryArtists.TryGetValue(entry.Name, out var artist);
            var item = new PlaylistFeaturedArtist(
                entry.Name,
                entry.TrackCount,
                artist?.ImagePath);

            FeaturedArtists.Add(item);

            if (artist != null)
            {
                artistsToFetch.Add(artist);
                if (_artistImageService?.HasCachedImage(artist.Id) == true)
                    item.ImagePath = _artistImageService.GetCachedImagePath(artist.Id);
            }
        }

        OnPropertyChanged(nameof(HasFeaturedArtists));
        OnPropertyChanged(nameof(FirstFeaturedArtistName));
        OnPropertyChanged(nameof(TopFeaturedArtists));

        if (_artistImageService != null && artistsToFetch.Count > 0)
        {
            var itemsByName = FeaturedArtists.ToDictionary(a => a.Name, StringComparer.OrdinalIgnoreCase);
            _ = _artistImageService.FetchAndCacheAsync(artistsToFetch, (artist, path) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    // An empty path: the picture was taken away.
                    if (itemsByName.TryGetValue(artist.Name, out var item))
                        item.ImagePath = string.IsNullOrEmpty(path) ? null : path;
                });
            });
        }
    }

    [RelayCommand]
    private void PlayAll()
    {
        var tracks = Tracks.ToList();
        if (tracks.Count == 0) return;
        _player.WithSource(PlaySource.ForPlaylist(_playlist)).PlayAll(tracks);
    }

    /// <summary>The whole playlist in the current sort while a search narrows <see cref="Tracks"/>;
    /// null without a search. A song played from a search continues with the playlist after it
    /// (as LibrarySongsViewModel.PlayContext), not with the other search results only.</summary>
    private IReadOnlyList<Track>? _unfilteredTracks;

    [RelayCommand]
    private void PlayFrom(Track track)
    {
        // The row menu's Play: from the copy whose menu it is (it played from the first copy of
        // a song listed twice). The row's play button goes through PlayFromRow itself.
        if (MenuRow is { } menuRow && ReferenceEquals(menuRow.Track, track))
        {
            PlayFromRow(menuRow);
            return;
        }
        var tracks = _unfilteredTracks != null && _unfilteredTracks.Contains(track)
            ? _unfilteredTracks.ToList()
            : Tracks.ToList();
        var idx = tracks.IndexOf(track);
        if (idx < 0) idx = 0;
        _player.WithSource(PlaySource.ForPlaylist(_playlist)).ReplaceQueueAndPlay(tracks, idx);
    }

    /// <summary>Double click on a row: plays from that place (the second copy of a song listed
    /// twice played from the first).</summary>
    public void PlayFromRow(PlaylistRow row)
    {
        var tracks = (_unfilteredTracks ?? Tracks).ToList();
        var idx = NthIndexOf(tracks, row.Track, row.Copy);
        if (idx < 0) { PlayFrom(row.Track); return; }
        _player.WithSource(PlaySource.ForPlaylist(_playlist)).ReplaceQueueAndPlay(tracks, idx);
    }

    // ── The playing row ──

    private void RefreshPlayingCopy()
    {
        var copy = _player.PlaySource is { Kind: PlaySourceKind.Playlist } source && source.Id == _playlist.Id.ToString()
            && _player.IsCurrentFromPlaySource
            ? _player.CurrentCopyInSource
            : -1;
        PlayingCopy = Math.Max(0, copy);
        // The same copy number for another song (or the same song again) still moves the row.
        OnPropertyChanged(nameof(PlayingCopy));
    }

    /// <summary>The row at <paramref name="index"/> shows as playing: the playing song's copy
    /// <see cref="PlayingCopy"/>, or its first copy when that one is not shown.</summary>
    public bool IsPlayingRow(int index)
    {
        if (index < 0 || index >= Tracks.Count || !Tracks[index].IsNowPlaying) return false;
        var copy = Copies()[index];
        return copy == PlayingCopy || (copy == 0 && NthIndexOf(Tracks, Tracks[index], PlayingCopy) < 0);
    }

    // ── Places (PlaylistRow) ──

    /// <summary>Copy number of each shown row; rebuilt when the rows change.</summary>
    private int[]? _copies;

    private int[] Copies()
    {
        if (_copies != null) return _copies;
        var copies = new int[Tracks.Count];
        var seen = new Dictionary<Track, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < copies.Length; i++)
        {
            seen.TryGetValue(Tracks[i], out var n);
            copies[i] = n;
            seen[Tracks[i]] = n + 1;
        }
        return _copies = copies;
    }

    /// <summary>The place shown at row <paramref name="index"/>; null outside the list.</summary>
    public PlaylistRow? RowAt(int index) =>
        index >= 0 && index < Tracks.Count ? new PlaylistRow(Tracks[index], Copies()[index]) : null;

    /// <summary>The row a place is shown at; -1 when it is not shown.</summary>
    public int IndexOf(PlaylistRow row) => NthIndexOf(Tracks, row.Track, row.Copy);

    /// <summary>Every shown place, in list order.</summary>
    public List<PlaylistRow> Rows()
    {
        var copies = Copies();
        var rows = new List<PlaylistRow>(Tracks.Count);
        for (var i = 0; i < Tracks.Count; i++) rows.Add(new PlaylistRow(Tracks[i], copies[i]));
        return rows;
    }

    /// <summary>
    /// Where each of <paramref name="rows"/> is shown, in list order (a place that is not shown
    /// is left out). One pass over the list whatever the selection's size: asking
    /// <see cref="IndexOf"/> per place walked the whole list for each one, which a Select All in
    /// a long playlist paid on every selection change.
    /// </summary>
    public List<(PlaylistRow Row, int Index)> PlacesOf(IReadOnlyCollection<PlaylistRow> rows)
    {
        var places = new List<(PlaylistRow Row, int Index)>(rows.Count);
        if (rows.Count == 0) return places;
        var wanted = new Dictionary<Track, List<PlaylistRow>>(ReferenceEqualityComparer.Instance);
        foreach (var row in rows)
        {
            if (!wanted.TryGetValue(row.Track, out var copiesWanted)) wanted[row.Track] = copiesWanted = new List<PlaylistRow>(1);
            copiesWanted.Add(row);
        }
        var copies = Copies();
        for (var i = 0; i < Tracks.Count; i++)
        {
            if (!wanted.TryGetValue(Tracks[i], out var copiesWanted)) continue;
            foreach (var row in copiesWanted)
            {
                if (row.Copy != copies[i]) continue;
                places.Add((row, i));
                break;
            }
        }
        return places;
    }

    private static int NthIndexOf(IReadOnlyList<Track> list, Track track, int n)
    {
        for (var i = 0; i < list.Count; i++)
            if (ReferenceEquals(list[i], track) && n-- == 0) return i;
        return -1;
    }

    private static int NthIndexOf(IList<Guid> ids, Guid id, int n)
    {
        for (var i = 0; i < ids.Count; i++)
            if (ids[i] == id && n-- == 0) return i;
        return -1;
    }

    /// <summary>Songs as places: the first copy of each, the second for a song listed twice in
    /// <paramref name="tracks"/>, and so on (what a remove by song always did).</summary>
    private static List<PlaylistRow> RowsOf(IReadOnlyList<Track> tracks)
    {
        var seen = new Dictionary<Track, int>(ReferenceEqualityComparer.Instance);
        var rows = new List<PlaylistRow>(tracks.Count);
        foreach (var t in tracks)
        {
            seen.TryGetValue(t, out var n);
            seen[t] = n + 1;
            rows.Add(new PlaylistRow(t, n));
        }
        return rows;
    }

    /// <summary>The row menu acts on: the selection when the menu's place is in it, else that
    /// place (the first copy of the song when no place is known).</summary>
    private List<PlaylistRow> SelectedRowsOr(Track track)
    {
        if (MenuRow is { } menuRow && ReferenceEquals(menuRow.Track, track))
            return CtrlSelectedRows.Contains(menuRow) ? CtrlSelectedRows.ToList() : new List<PlaylistRow> { menuRow };
        if (CtrlSelectedRows.Any(r => ReferenceEquals(r.Track, track)))
            return CtrlSelectedRows.ToList();
        // Only songs known (no places): each selected song's first copy, as before.
        return RowsOf(SelectionOr(track));
    }

    /// <summary>The Ctrl-selection when the acted-on row is part of it, else just that row.</summary>
    private List<Track> SelectionOr(Track track) =>
        CtrlSelectedTracks.Count > 0 && CtrlSelectedTracks.Contains(track) ? CtrlSelectedTracks.ToList() : new List<Track> { track };

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task RateTrack(RateRequest request) => _library.SetTracksRatingAsync(SelectionOr(request.Track), request.Stars);

    /// <summary>GitHub #74: Badge ▸ menu. Null badge = "Remove badge"; a request whose name
    /// is <see cref="BadgeRequest.NewBadge"/> prompts for one. Bulk-aware like Rate.</summary>
    [RelayCommand]
    private async Task SetBadge(BadgeRequest request)
    {
        var name = request.Badge;
        if (name == BadgeRequest.NewBadge)
        {
            name = await Helpers.BadgeNamePrompt.ShowAsync();
            if (string.IsNullOrWhiteSpace(name)) return;
        }
        await _library.SetTracksBadgeAsync(SelectionOr(request.Track), name);
        OnPropertyChanged(nameof(BadgeNames));
        if (SortMode == PlaylistSortMode.Badge) LoadTracks();
    }

    /// <summary>Badge names in use across the library, for the Badge ▸ menu.</summary>
    public IReadOnlyList<string> BadgeNames => _library.GetBadgeNames();

    [RelayCommand]
    private async Task FetchLyrics(Track track)
    {
        var tracks = SelectionOr(track);
        CtrlSelectedTracks.Clear();
        await MetadataHelper.OpenBulkLyricsDialog(tracks, remove: false);
    }

    [RelayCommand]
    private async Task RemoveLyrics(Track track)
    {
        var tracks = SelectionOr(track);
        CtrlSelectedTracks.Clear();
        await MetadataHelper.OpenBulkLyricsDialog(tracks, remove: true);
    }

    [RelayCommand]
    private async Task OpenLyricsStudio(Track track)
    {
        var tracks = SelectionOr(track);
        CtrlSelectedTracks.Clear();
        await MetadataHelper.OpenLyricsStudio(tracks);
    }

    [RelayCommand]
    private async Task SendToFolder(Track track)
    {
        var tracks = SelectionOr(track);
        CtrlSelectedTracks.Clear();
        await MetadataHelper.OpenSendToFolderDialog(tracks);
    }

    /// <summary>GitHub #239: the song (or the Ctrl-selection it is in) → Move to Album.</summary>
    [RelayCommand]
    private async Task MoveToAlbum(Track track)
    {
        var tracks = SelectionOr(track);
        CtrlSelectedTracks.Clear();
        await MetadataHelper.OpenMoveToAlbumDialog(tracks);
    }

    /// <summary>Whole playlist → folder (header action).</summary>
    [RelayCommand]
    private async Task SendPlaylistToFolder()
    {
        var tracks = Tracks.ToList();
        if (tracks.Count == 0) return;
        await MetadataHelper.OpenSendToFolderDialog(tracks);
    }

    /// <summary>"…" › Export Playlist: the whole playlist in its saved order, whatever the
    /// search box or the view's sort shows.</summary>
    [RelayCommand]
    private Task ExportPlaylist()
        => PlaylistExporter.ExportAsync(_playlist.Name, PlaylistExporter.TracksOf(_playlist, _library));

    [RelayCommand]
    private Task RemoveTrack(Track track)
    {
        var rows = SelectedRowsOr(track);
        CtrlSelectedRows.Clear();
        MenuRow = null;
        return RemoveRowsAsync(rows);
    }

    /// <summary>
    /// Takes <paramref name="tracks"/> out of this playlist (the files and the library keep
    /// them), the first copy of each (see <see cref="RemoveRowsAsync"/> for places).
    /// </summary>
    public Task RemoveTracksAsync(IReadOnlyList<Track> tracks) => RemoveRowsAsync(RowsOf(tracks));

    /// <summary>
    /// Takes the places <paramref name="rows"/> out of this playlist (the files and the library
    /// keep the songs): the row menu's Remove, the selection bar and the Delete key. A song
    /// listed twice loses only the copy that was selected. Undoable (Ctrl+Z).
    /// </summary>
    public async Task RemoveRowsAsync(IReadOnlyList<PlaylistRow> rows)
    {
        // Smart playlist contents come from its rules, not TrackIds: the row would just
        // come back on the next reload.
        if (IsSmartPlaylist || rows.Count == 0) return;
        var before = _playlist.TrackIds.ToList();
        var removedAddedAt = new Dictionary<Guid, DateTime>();
        // Copy n of a song is its n-th place in the shown rows, the saved ids and the unsearched
        // list alike; each list loses those places from the end, so earlier ones stay put.
        RemovePlaces(Tracks, rows.Select(IndexOf));
        var savedIds = _playlist.TrackIds;
        var idPlaces = rows.Select(r => NthIndexOf(savedIds, r.Track.Id, r.Copy)).Where(i => i >= 0).Distinct()
            .OrderByDescending(i => i).ToList();
        foreach (var i in idPlaces) savedIds.RemoveAt(i);
        foreach (var t in rows.Select(r => r.Track).Distinct())
            if (!savedIds.Contains(t.Id) && _playlist.TrackAddedAt.Remove(t.Id, out var added))
                removedAddedAt[t.Id] = added;
        // The whole-playlist list a search-play continues with must lose them too.
        if (_unfilteredTracks != null)
        {
            var unfiltered = _unfilteredTracks.ToList();
            RemovePlaces(unfiltered, rows.Select(r => NthIndexOf(unfiltered, r.Track, r.Copy)));
            _unfilteredTracks = unfiltered;
        }
        var tracks = rows;
        _playlist.ModifiedAt = DateTime.UtcNow;
        UpdateHeaderStats(_unfilteredTracks ?? Tracks);
        UpdateEmptyStateFlags(_playlist.TrackIds.Count);
        // The rail describes the whole playlist too, not the search results.
        RebuildFeaturedArtists((_unfilteredTracks ?? Tracks).ToList());
        // An album's last song gone: the header loses its cover (playlist order, as LoadTracks).
        SetAlbumCovers(DistinctCovers(_playlist.TrackIds.Select(id => _library.GetTrackById(id)).OfType<Track>().Where(t => !_library.IsOffline(t.Id))));
        RefreshSidebarRow();
        if (RecordEdit(before, removedAddedAt))
            _player.ShowToast(Localization.Loc.T("Playlist.RemovedToast"), RemovedDetail(tracks.Count));

        await _persistence.SavePlaylistsAsync(_sidebar.Playlists.ToList());
        CtrlSelectedTracks.Clear();
        CtrlSelectedRows.Clear();
    }

    private static void RemovePlaces<T>(IList<T> list, IEnumerable<int> places)
    {
        foreach (var i in places.Where(i => i >= 0 && i < list.Count).Distinct().OrderByDescending(i => i))
            list.RemoveAt(i);
    }

    /// <summary>"3 songs · Ctrl+Z to undo" (⌘Z on macOS).</summary>
    private static string RemovedDetail(int count)
    {
        var songs = count == 1 ? Localization.Loc.T("QueueToast.OneSong") : Localization.Loc.T("QueueToast.SongCount", count);
        var keys = PlatformHelper.IsMacOS ? "⌘Z" : "Ctrl+Z";
        return songs + " · " + Localization.Loc.T("Playlist.UndoHint", keys);
    }

    // ── Undo / redo (Discord, Luwi 12-04: "undo/redo (Ctrl + Z & Ctrl + Y) Actions like
    // deleting a Song from the Playlist as well as moving a Song's position") ──
    //
    // Each remove or move keeps the playlist's song order before and after. Undo puts the
    // "before" order back (redo the "after"), so every song returns to its exact place, but
    // only while the playlist still reads the order the step left: a sync from the phone or
    // another computer, or songs added from elsewhere, changed it in between, and then the
    // history is dropped instead of restoring into a list it no longer describes (no song
    // comes back twice, none goes to the wrong playlist).

    private sealed record PlaylistEdit(Playlist Playlist, List<Guid> Before, List<Guid> After,
        Dictionary<Guid, DateTime> RemovedAddedAt);

    /// <summary>How many steps back Ctrl+Z can go.</summary>
    internal const int UndoDepth = 30;

    private readonly List<PlaylistEdit> _undo = new();
    private readonly List<PlaylistEdit> _redo = new();

    public bool CanUndo => _undo.Count > 0;
    public bool CanRedo => _redo.Count > 0;

    /// <summary>Keeps one step; false when the edit changed nothing.</summary>
    private bool RecordEdit(List<Guid> before, Dictionary<Guid, DateTime>? removedAddedAt = null)
    {
        var after = _playlist.TrackIds.ToList();
        if (before.SequenceEqual(after)) return false;
        _undo.Add(new PlaylistEdit(_playlist, before, after, removedAddedAt ?? new Dictionary<Guid, DateTime>()));
        if (_undo.Count > UndoDepth) _undo.RemoveAt(0);
        _redo.Clear();
        return true;
    }

    private void ClearEditHistory()
    {
        _undo.Clear();
        _redo.Clear();
    }

    /// <summary>Ctrl+Z: puts the last remove or move back. False when there was nothing to undo
    /// (or the playlist changed since, which drops the history).</summary>
    public Task<bool> UndoAsync() => StepAsync(_undo, _redo, undo: true);

    /// <summary>Ctrl+Y / Ctrl+Shift+Z: does the last undone step again.</summary>
    public Task<bool> RedoAsync() => StepAsync(_redo, _undo, undo: false);

    private async Task<bool> StepAsync(List<PlaylistEdit> from, List<PlaylistEdit> to, bool undo)
    {
        if (from.Count == 0 || IsSmartPlaylist) return false;
        var edit = from[^1];
        if (!ReferenceEquals(edit.Playlist, _playlist)
            || !_playlist.TrackIds.SequenceEqual(undo ? edit.After : edit.Before))
        {
            ClearEditHistory();
            return false;
        }
        from.RemoveAt(from.Count - 1);
        to.Add(edit);

        _playlist.TrackIds.Clear();
        _playlist.TrackIds.AddRange(undo ? edit.Before : edit.After);
        foreach (var (id, added) in edit.RemovedAddedAt)
        {
            if (undo) _playlist.TrackAddedAt[id] = added;
            else if (!_playlist.TrackIds.Contains(id)) _playlist.TrackAddedAt.Remove(id);
        }
        _playlist.ModifiedAt = DateTime.UtcNow;
        LoadTracks();
        RefreshSidebarRow();
        await _persistence.SavePlaylistsAsync(_sidebar.Playlists.ToList());
        return true;
    }

    // ── The selection bar (ITrackSelectionActions) ──

    public Task AddSelectionToPlaylistAsync(IReadOnlyList<Track> tracks) => TrackSelectionActions.AddToPlaylistAsync(_sidebar, tracks);

    public void PlaySelectionNext(IReadOnlyList<Track> tracks) => TrackSelectionActions.PlayNext(_player, tracks);

    public Task AddSelectionToFavoritesAsync(IReadOnlyList<Track> tracks) => TrackSelectionActions.AddToFavoritesAsync(_library, tracks);

    public Task RemoveSelectionAsync(IReadOnlyList<Track> tracks) => RemoveTracksAsync(tracks);

    /// <summary>The selection bar's Remove on this page: the selected places.</summary>
    public Task RemoveSelectionAsync(IReadOnlyList<PlaylistRow> rows) => RemoveRowsAsync(rows);

    /// <summary>Header cover values read through the sidebar row (<see cref="Art1"/>…).</summary>
    private static readonly string[] CollageProperties =
    {
        nameof(Art1), nameof(Art2), nameof(Art3), nameof(Art4), nameof(HasCollageArt), nameof(HasSingleArt),
        nameof(ShowFallbackIcon), nameof(BackdropArtPath), nameof(CanViewCover),
        // ModifiedAt moved to now: the header's "Updated …" (it kept the old date until reopened).
        nameof(ModifiedDateDisplay), nameof(ModifiedDateValue),
    };

    /// <summary>A remove or reorder here: the sidebar row (count, length, collage of the first
    /// albums) and this header's collage follow it (12-01: they kept the old ones).</summary>
    private void RefreshSidebarRow()
    {
        _sidebar.RefreshPlaylistRow(_playlist.Id);
        foreach (var property in CollageProperties)
            OnPropertyChanged(property);
    }

    public async Task MoveTrack(int fromIndex, int toIndex)
    {
        if (IsSmartPlaylist) return;
        // Tracks is the filtered view while a search is active; rebuilding
        // TrackIds from it would silently delete every non-matching track.
        if (!string.IsNullOrWhiteSpace(_currentFilter)) return;
        // Reordering only makes sense in Manual sort — otherwise the displayed
        // order isn't the saved order and persisting it would scramble the playlist.
        if (SortMode != PlaylistSortMode.Manual) return;
        if (fromIndex < 0 || fromIndex >= Tracks.Count) return;
        if (toIndex < 0 || toIndex >= Tracks.Count) return;
        if (fromIndex == toIndex) return;

        var before = _playlist.TrackIds.ToList();
        Tracks.Move(fromIndex, toIndex);

        // Rebuild TrackIds to match new order
        ApplyDisplayedOrder(_playlist.TrackIds, Tracks);
        RecordEdit(before);
        _playlist.ModifiedAt = DateTime.UtcNow;
        RefreshSidebarRow();

        await _persistence.SavePlaylistsAsync(_sidebar.Playlists.ToList());
    }

    /// <summary>
    /// GitHub #74: dragging one row of a multi-selection moves the whole selection as a
    /// block to <paramref name="insertIndex"/> (an insertion index in the CURRENT list,
    /// the same one the drop indicator draws at). The block keeps its list order.
    /// </summary>
    public Task MoveTracks(IReadOnlyList<Track> moved, int insertIndex)
    {
        var set = new HashSet<Track>(moved, ReferenceEqualityComparer.Instance);
        return MoveRows(Enumerable.Range(0, Tracks.Count).Where(i => set.Contains(Tracks[i])).ToList(), insertIndex);
    }

    /// <summary>
    /// The rows at <paramref name="indices"/> (shown positions) as one block to
    /// <paramref name="insertIndex"/>, as <see cref="MoveTracks"/>, by place: of a song listed
    /// twice only the selected copy moves. Returns each old row's new position (null: nothing
    /// moved), so the page can keep its selection on the same places.
    /// </summary>
    public async Task<int[]?> MoveRows(IReadOnlyList<int> indices, int insertIndex)
    {
        if (IsSmartPlaylist) return null;
        if (!string.IsNullOrWhiteSpace(_currentFilter)) return null;
        if (SortMode != PlaylistSortMode.Manual) return null;
        var count = Tracks.Count;
        var moved = indices.Where(i => i >= 0 && i < count).ToHashSet();
        if (moved.Count == 0) return null;

        // The target order as old positions: the block keeps its order, lifted out and put
        // back where insertIndex pointed before the lift (ReorderBlock, by position).
        var block = Enumerable.Range(0, count).Where(moved.Contains).ToList();
        var rest = new List<int>(count);
        var insertAt = 0;
        for (var i = 0; i < count; i++)
        {
            if (i == insertIndex) insertAt = rest.Count;
            if (!moved.Contains(i)) rest.Add(i);
        }
        if (insertIndex >= count) insertAt = rest.Count;
        rest.InsertRange(insertAt, block);
        if (rest.SequenceEqual(Enumerable.Range(0, count))) return null;
        var before = _playlist.TrackIds.ToList();

        // Walk the target order and pull each row up into place: at most one Move per
        // selected row, so the virtualized list keeps its realized rows (a ReplaceAll
        // would rebuild every one).
        var current = Enumerable.Range(0, count).ToList();
        for (var i = 0; i < count; i++)
        {
            if (current[i] == rest[i]) continue;
            var from = current.IndexOf(rest[i]);
            Tracks.Move(from, i);
            current.RemoveAt(from);
            current.Insert(i, rest[i]);
        }

        ApplyDisplayedOrder(_playlist.TrackIds, Tracks);
        RecordEdit(before);
        _playlist.ModifiedAt = DateTime.UtcNow;
        RefreshSidebarRow();

        await _persistence.SavePlaylistsAsync(_sidebar.Playlists.ToList());
        var newIndex = new int[count];
        for (var i = 0; i < count; i++) newIndex[rest[i]] = i;
        return newIndex;
    }

    /// <summary>Where row <paramref name="index"/> is after one row moved from
    /// <paramref name="from"/> to <paramref name="to"/> (<see cref="MoveTrack"/>).</summary>
    public static int MovedIndex(int index, int from, int to) =>
        index == from ? to
        : from < to && index > from && index <= to ? index - 1
        : to < from && index >= to && index < from ? index + 1
        : index;

    /// <summary>Pure block move: <paramref name="moved"/> (in any order) is lifted out of
    /// <paramref name="list"/> and re-inserted, in its original relative order, where
    /// <paramref name="insertIndex"/> pointed before the lift.</summary>
    /// <summary>
    /// Writes the displayed order back into <paramref name="trackIds"/>, slot by slot: an id
    /// that is not displayed (a track under a hidden library folder) keeps its place instead
    /// of being dropped from the playlist by a reorder. Falls back to the displayed list when
    /// the displayed rows don't map one-to-one onto the saved ids.
    /// </summary>
    internal static void ApplyDisplayedOrder(IList<Guid> trackIds, IReadOnlyList<Track> displayed)
    {
        var shown = new HashSet<Guid>(displayed.Select(t => t.Id));
        var slots = trackIds.Count(shown.Contains);
        if (slots != displayed.Count)
        {
            trackIds.Clear();
            foreach (var t in displayed)
                trackIds.Add(t.Id);
            return;
        }

        var next = 0;
        for (var i = 0; i < trackIds.Count; i++)
            if (shown.Contains(trackIds[i]))
                trackIds[i] = displayed[next++].Id;
    }

    internal static List<Track> ReorderBlock(IReadOnlyList<Track> list, IReadOnlyList<Track> moved, int insertIndex)
    {
        var movedSet = new HashSet<Track>(moved);
        var block = list.Where(movedSet.Contains).ToList();
        var rest = new List<Track>(list.Count);
        var insertAt = 0;
        for (var i = 0; i < list.Count; i++)
        {
            if (i == insertIndex) insertAt = rest.Count;
            if (!movedSet.Contains(list[i])) rest.Add(list[i]);
        }
        if (insertIndex >= list.Count) insertAt = rest.Count;
        rest.InsertRange(insertAt, block);
        return rest;
    }

    /// <summary>Play Next on a row of the selection queues the whole selection, in list order,
    /// as the menu's other bulk entries do (12-05: a click selects a row now, so a row's menu
    /// is opened on a selection far more often); any other row queues just that row.</summary>
    [RelayCommand]
    private void PlayNext(Track track)
    {
        var tracks = SelectionOr(track);
        if (tracks.Count > 1) _player.AddNextRange(tracks);
        else _player.AddNext(track);
    }

    /// <summary>Add to Queue: the selection the row is part of, else the row (as Play Next).</summary>
    [RelayCommand]
    private void AddToQueue(Track track)
    {
        var tracks = SelectionOr(track);
        if (tracks.Count > 1) _player.AddRangeToQueue(tracks);
        else _player.AddToQueue(track);
    }

    [RelayCommand]
    private void StartRadio(Track track) => _player.StartRadioCommand.Execute(track);

    /// <summary>The row, or the Ctrl-selection it is in (owner 10-10), in one snooze write.</summary>
    [RelayCommand]
    private Task SnoozeForMonth(Track track)
    {
        var tracks = SelectionOr(track);
        CtrlSelectedTracks.Clear();
        return _player.SnoozeTracksForMonthAsync(tracks);
    }

    [RelayCommand]
    private void ShuffleAll()
    {
        var tracks = Tracks.ToList();
        if (tracks.Count == 0) return;
        _player.WithSource(PlaySource.ForPlaylist(_playlist)).PlayShuffled(tracks);
    }

    [RelayCommand]
    private async Task AddToNewPlaylist(Track track)
    {
        var tracks = SelectionOr(track);
        await _sidebar.CreatePlaylistWithTracksAsync(tracks);
        CtrlSelectedTracks.Clear();
    }

    [RelayCommand]
    private async Task OpenMetadata(Track track)
    {
        var sel = SelectionOr(track);
        if (sel.Count > 1)
        {
            CtrlSelectedTracks.Clear();
            await MetadataHelper.OpenBatchMetadataWindow(sel);
        }
        else
        {
            await MetadataHelper.OpenMetadataWindow(track);
        }
    }

    [RelayCommand]
    private async Task ConvertTracks(Track track)
    {
        var tracks = SelectionOr(track);
        CtrlSelectedTracks.Clear();
        await MetadataHelper.OpenAudioConverterDialog(tracks);
    }

    [RelayCommand]
    private async Task ScanReplayGain(Track track)
    {
        var tracks = SelectionOr(track);
        CtrlSelectedTracks.Clear();
        await MetadataHelper.OpenReplayGainScannerDialog(tracks);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task ToggleFavorite(Track track)
    {
        // All set the way the clicked row's entry reads: flipping each song took the ones already
        // in Favorites out of a mixed selection. The selection stays: the menu is still open on it.
        var tracks = SelectionOr(track);
        var newState = !track.IsFavorite;
        foreach (var t in tracks)
            t.IsFavorite = newState;
        await _library.SaveTrackUserStateAsync(tracks);
        _library.NotifyFavoritesChanged(tracks);
    }

    /// <summary>Toggles favorite for a single track only (used by the inline row heart),
    /// independent of any multi-selection so a heart click never affects other rows.
    /// Kept synchronous: an async command would disable every heart button (they share this
    /// one command instance) while the save awaits, flickering all hearts. The bool flip
    /// updates the bound heart instantly; persistence runs in the background.</summary>
    [RelayCommand]
    private void ToggleFavoriteSingle(Track track)
    {
        if (track == null) return;
        track.IsFavorite = !track.IsFavorite;
        _ = PersistFavoriteChangeAsync(track);
    }

    private async Task PersistFavoriteChangeAsync(Track track)
    {
        await _library.SaveTrackUserStateAsync(new[] { track });
        _library.NotifyFavoritesChanged(new[] { track });
    }

    [RelayCommand]
    private void ViewAlbum(Track track)
    {
        ViewAlbumRequested?.Invoke(this, track);
    }

    [RelayCommand]
    private void ShowInExplorer(Track track)
    {
        if (track == null || !File.Exists(track.FilePath)) return;
        Helpers.PlatformHelper.ShowInFileManager(track.FilePath);
    }

    private Action<Track>? _searchLyricsAction;
    public void SetSearchLyricsAction(Action<Track> action) => _searchLyricsAction = action;

    [RelayCommand]
    private void SearchLyrics(Track track) => _searchLyricsAction?.Invoke(track);

    private Action<string>? _viewArtistAction;
    public void SetViewArtistAction(Action<string> action) => _viewArtistAction = action;

    [RelayCommand]
    private void ViewArtist(string artistName)
    {
        if (!string.IsNullOrWhiteSpace(artistName))
            _viewArtistAction?.Invoke(artistName);
    }

    private Action<IReadOnlyList<PlaylistFeaturedArtist>>? _openFeaturedArtistsAction;
    public void SetOpenFeaturedArtistsAction(Action<IReadOnlyList<PlaylistFeaturedArtist>> action) => _openFeaturedArtistsAction = action;

    [RelayCommand]
    private void OpenFeaturedArtists()
    {
        if (FeaturedArtists.Count > 0)
            _openFeaturedArtistsAction?.Invoke(FeaturedArtists.ToList());
    }

    // ── Description ──────────────────────────────────────────

    partial void OnPlaylistDescriptionChanged(string value)
    {
        OnPropertyChanged(nameof(HasDescription));
        OnPropertyChanged(nameof(HasDescriptionChanges));
        SaveDescriptionEditCommand.NotifyCanExecuteChanged();
    }

    partial void OnDescriptionEditorTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasDescriptionChanges));
        SaveDescriptionEditCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Raised once a description edit has been saved; the pop-up closes on it.</summary>
    public event EventHandler? DescriptionSaved;

    [RelayCommand]
    private async Task OpenDescription()
    {
        DescriptionEditorText = PlaylistDescription;
        IsDescriptionEditing = false;
        await Views.PlaylistDescriptionDialog.ShowAsync(this);
        IsDescriptionEditing = false;
    }

    /// <summary>Opens the description dialog straight into edit mode (ghost
    /// "Add a description…" affordance shown when the playlist has none).</summary>
    [RelayCommand]
    private async Task AddDescription()
    {
        DescriptionEditorText = string.Empty;
        IsDescriptionEditing = true;
        await Views.PlaylistDescriptionDialog.ShowAsync(this);
        IsDescriptionEditing = false;
    }

    [RelayCommand]
    private void CloseDescription()
    {
        IsDescriptionEditing = false;
        IsDescriptionOpen = false;
    }

    [RelayCommand]
    private void StartDescriptionEdit()
    {
        DescriptionEditorText = PlaylistDescription;
        IsDescriptionEditing = true;
    }

    /// <summary>Saves the edited description, only when the text really changed (the pop-up's
    /// Ctrl+Enter reaches this without the Save button's disabled state; an unchanged save
    /// would still bump the playlist's Updated date).</summary>
    [RelayCommand(CanExecute = nameof(HasDescriptionChanges))]
    private async Task SaveDescriptionEdit()
    {
        if (!HasDescriptionChanges) return;
        var edited = (DescriptionEditorText ?? string.Empty).Trim();
        _playlist.Description = edited;
        _playlist.ModifiedAt = DateTime.UtcNow;
        // The header's "Updated …" line reads ModifiedAt; say it moved (as a rename does).
        OnPropertyChanged(nameof(ModifiedDateDisplay));
        OnPropertyChanged(nameof(ModifiedDateValue));
        PlaylistDescription = edited;
        DescriptionEditorText = edited;
        IsDescriptionEditing = false;
        IsDescriptionOpen = false;
        await _persistence.SavePlaylistsAsync(_sidebar.Playlists.ToList());
        DescriptionSaved?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void CancelDescriptionEdit()
    {
        DescriptionEditorText = PlaylistDescription;
        IsDescriptionEditing = false;
    }

    // ── Playlist-level actions (3-dot menu) ──────────────────

    [RelayCommand]
    private void PlayNextAll()
    {
        _player.AddNextRange(Tracks.ToList(), _playlist.Name);
    }

    [RelayCommand]
    private void AddAllToQueue()
    {
        _player.AddRangeToQueue(Tracks.ToList(), _playlist.Name);
    }

    /// <summary>Opens the search-driven library picker to add songs to this (manual) playlist.</summary>
    [RelayCommand]
    private async Task AddSongs()
    {
        if (IsSmartPlaylist) return;
        await _sidebar.OpenAddSongsAsync(_playlist);
    }

    [RelayCommand]
    private async Task EditPlaylist()
    {
        // The header refreshes from the sidebar's PlaylistEdited (OnPlaylistEdited).
        await _sidebar.EditPlaylistAsync(_playlist);
    }

    // ── Hero cover menu (11-23): a click on the cover, View Cover / Change Cover… ──

    /// <summary>The full-size viewer (the album page's); tests swap it.</summary>
    internal Func<Views.ArtworkViewerRequest, Task> ShowArtworkViewer { get; set; } = Views.ArtworkViewerDialog.ShowAsync;

    /// <summary>The cover picker (the Edit Playlist dialog's); null = cancelled. Tests swap it.</summary>
    internal Func<Avalonia.Visual?, Task<string?>> PickCoverFile { get; set; } = EditPlaylistDialogViewModel.PickCoverFileAsync;

    /// <summary>The one picture the cover shows: the custom cover, else a single album's art.
    /// A collage or the plain colour tile has none to open full size.</summary>
    private string? ViewableCoverPath => HasCustomArt ? PlaylistCoverArtPath : HasSingleArt ? Art1 : null;

    public bool CanViewCover => ViewableCoverPath != null;

    /// <summary>The async command stays disabled while the viewer is up, so a double click
    /// on the menu row opens one viewer, not two.</summary>
    [RelayCommand]
    private Task ViewCover()
        => ViewableCoverPath is { } path ? ShowArtworkViewer(new Views.ArtworkViewerRequest(path)) : Task.CompletedTask;

    /// <summary>Picks a picture and makes it the cover now (as the Edit Playlist dialog's
    /// Change cover + Save would); the header refreshes from PlaylistEdited.</summary>
    [RelayCommand]
    private async Task ChangeCover(Avalonia.Visual? anchor)
    {
        if (await PickCoverFile(anchor) is not { } file) return;
        await _sidebar.SetPlaylistCoverAsync(_playlist, file);
    }

    [RelayCommand]
    private async Task DeletePlaylist()
    {
        var confirmed = await Views.ConfirmationDialog.ShowAsync(Localization.Loc.T("Playlist.DeleteConfirm", _playlist.Name));
        if (!confirmed) return;
        await _sidebar.DeletePlaylistAsync(_playlist.Id);
        BackRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void GoBack()
    {
        BackRequested?.Invoke(this, EventArgs.Empty);
    }

    public void Dispose()
    {
        _player.PropertyChanged -= _playerPropertyChangedHandler;
        _sidebar.PlaylistTracksChanged -= OnPlaylistTracksChanged;
        _sidebar.PlaylistEdited -= OnPlaylistEdited;
        _sidebar.PlaylistsReloaded -= OnPlaylistsReloaded;
        if (_playlist.IsSmartPlaylist)
            _library.LibraryUpdated -= OnLibraryUpdated;
    }
}

/// <summary>What the playlist page's header shows behind the name (design D, 12-17e).</summary>
public enum PlaylistHeaderArt
{
    /// <summary>No cover at all: the page colour.</summary>
    None,
    /// <summary>The user's cover picture, or the one album's cover, large and faded.</summary>
    One,
    /// <summary>The album covers as the genre page's tilted wall.</summary>
    Many,
}

/// <summary>View-only display order for a playlist's track list.</summary>
public enum PlaylistSortMode
{
    Manual,
    Title,
    Artist,
    Album,
    Duration,
    RecentlyAdded,

    // Two modes rather than one plus a direction toggle: playlist sort has no
    // direction control (each mode carries its own, like RecentlyAdded), and
    // "old to new" / "new to old" is the whole point of the request.
    ReleaseDateOldest,
    ReleaseDateNewest,

    /// <summary>GitHub #74: grouped by the user badge (A→Z), unbadged tracks last.</summary>
    Badge,

    /// <summary>GitHub #89: by the file's last-modified time, one mode per direction
    /// like ReleaseDate*. Appended so saved sort names stay valid.</summary>
    DateModifiedNewest,
    DateModifiedOldest
}

public partial class PlaylistFeaturedArtist : ObservableObject
{
    public PlaylistFeaturedArtist(string name, int trackCount, string? imagePath)
    {
        Name = name;
        TrackCount = trackCount;
        ImagePath = imagePath;
    }

    public string Name { get; }
    public int TrackCount { get; }
    [ObservableProperty] private string? _imagePath;
}
