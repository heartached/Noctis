using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// The Genres page (GitHub #220, MusicBee's genre browser as the example): every genre in the
/// library with its album and song counts. Multi-genre tags count under each of their genres
/// (<see cref="Track.SplitGenres"/>: ';' plus the Genre Separators setting, GitHub #260), spellings merge
/// case-insensitively, renames and merges apply (<see cref="GenreRules"/>, the right-click menu's
/// Rename… / Merge Into… / Undo, Discord 12-17), and untagged songs gather under "Unknown". Opening a genre opens its own
/// page (<see cref="GenreDetailViewModel"/>). Shown as the colour wall (owner's design A, 12-16:
/// a tile per genre in its cover's colour, <see cref="TileRows"/>) or as the list
/// (<see cref="Rows"/>), the choice and the sort saved like the Artists page's.
/// </summary>
public partial class GenresViewModel : ViewModelBase, ISearchable, IDisposable
{
    private readonly ILibraryService _library;
    private readonly PlayerViewModel _player;

    private List<GenreRow> _allRows = new();
    private string _currentFilter = string.Empty;
    private bool _isDirty = true;
    private bool _isActive;
    private int _buildGeneration;
    private DispatcherTimer? _searchDebounce;
    private EventHandler? _libraryUpdatedHandler;

    /// <summary>The rows shown, in the sort's order (Unknown last), narrowed by the search.</summary>
    public BulkObservableCollection<GenreRow> Rows { get; } = new();

    /// <summary>The colour wall: <see cref="Rows"/> cut into lines of <see cref="GridColumns"/>
    /// tiles, one list item a line, so the list virtualizes whole lines (as the Artists grid).
    /// A line whose genres did not change stays the same object through a rebuild.</summary>
    public BulkObservableCollection<GenreTileRow> TileRows { get; } = new();

    /// <summary>The app's language changed: the counts and "Unknown" on every row and tile.</summary>
    internal void RefreshLanguage()
    {
        foreach (var row in _allRows) row.RefreshLanguage();
    }

    /// <summary>Tiles a line, from the page's width (<see cref="UpdateGridColumns"/>).</summary>
    [ObservableProperty] private int _gridColumns = 4;

    /// <summary>The least width of a tile; the line takes as many as fit.</summary>
    public const double MinTileWidth = 260;

    /// <summary>The gap between two tiles (the tile's margin, both sides).</summary>
    public const double TileGap = 14;

    /// <summary>Tiles a line for <paramref name="usableWidth"/> (internal for tests).</summary>
    internal static int ColumnsFor(double usableWidth) =>
        Math.Clamp((int)Math.Floor(usableWidth / (MinTileWidth + TileGap)), 1, 16);

    /// <summary>The view's width changed: re-cut the lines when the tile count changes.</summary>
    public void UpdateGridColumns(double usableWidth)
    {
        if (usableWidth <= 0) return;
        var columns = ColumnsFor(usableWidth);
        if (columns == GridColumns) return;
        GridColumns = columns;
        SyncTileRows();
    }

    // ── Sort (Name / Songs / Albums / Time + direction) and layout (wall / list) ──
    // Mirrored into the top bar and saved through SettingsViewModel by MainWindowViewModel,
    // the same route the Artists page's take.

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SortLabel))]
    private string _sortMode = "name";

    [ObservableProperty] private bool _sortAscending = true;

    public string SortLabel => SortMode switch
    {
        "songs" => Noctis.Localization.Loc.T("Main.SongCount"),
        "albums" => Noctis.Localization.Loc.T("Main.AlbumCount"),
        "time" => Noctis.Localization.Loc.T("Main.Time"),
        _ => Noctis.Localization.Loc.T("Main.Name"),
    };

    /// <summary>Top-bar sort menu: "name" / "songs" / "albums" / "time", or "Ascending" / "Descending".</summary>
    [RelayCommand]
    private void SetSort(string? parameter)
    {
        switch (parameter)
        {
            case "Ascending": SortAscending = true; break;
            case "Descending": SortAscending = false; break;
            case "name" or "songs" or "albums" or "time":
                if (SortMode == parameter) return;
                SortMode = parameter;
                // Counts and lengths read biggest first, names A→Z (as the Artists sort).
                SortAscending = parameter == "name";
                break;
        }
    }

    /// <summary>List view column header click: a new column sorts by it, the current one flips.</summary>
    [RelayCommand]
    private void SortByColumn(string? column)
    {
        if (column == null) return;
        if (column == SortMode) SortAscending = !SortAscending;
        else SetSort(column);
    }

    partial void OnSortModeChanged(string value)
    {
        if (value is not ("name" or "songs" or "albums" or "time")) { SortMode = "name"; return; }
        Resort();
    }

    partial void OnSortAscendingChanged(bool value) => Resort();

    private void Resort()
    {
        if (!IsLoaded) return;
        SyncRows(FilterRows(_allRows, _currentFilter, SortMode, SortAscending));
    }

    private bool _syncingRows;

    /// <summary>Moves <see cref="Rows"/> to <paramref name="wanted"/> in place (one event a moved
    /// row, for the list), then re-cuts the wall once: re-cut on every one of those events, a sort
    /// click on hundreds of genres handed each line over again hundreds of times.</summary>
    private void SyncRows(List<GenreRow> wanted)
    {
        _syncingRows = true;
        try { Rows.SyncTo(wanted, r => r.Name, StringComparer.OrdinalIgnoreCase); }
        finally { _syncingRows = false; }
        SyncTileRows();
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsListView))]
    private string _viewMode = "grid";

    public bool IsListView => ViewMode == "list";

    /// <summary>Top-bar View menu: wall ↔ list.</summary>
    [RelayCommand]
    private void ToggleViewMode() => ViewMode = IsListView ? "grid" : "list";

    partial void OnViewModeChanged(string value)
    {
        // Only "grid" and "list" exist; anything else (a hand-edited settings file) is the wall.
        if (value is not ("grid" or "list")) ViewMode = "grid";
    }

    [ObservableProperty] private string _searchText = string.Empty;

    /// <summary>False until the first build lands, so the empty state doesn't flash on open.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private bool _isLoaded;

    public bool HasActiveFilter => !string.IsNullOrWhiteSpace(_currentFilter);
    public bool IsSearchCleared => string.IsNullOrEmpty(_currentFilter) && string.IsNullOrEmpty(SearchText);
    public bool IsEmpty => IsLoaded && Rows.Count == 0;

    /// <summary>A genre row was clicked: MainWindowViewModel opens the genre.</summary>
    public event EventHandler<string>? GenreOpened;

    public GenresViewModel(ILibraryService library, PlayerViewModel player)
    {
        _library = library;
        _player = player;
        Rows.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(IsEmpty));
            if (!_syncingRows) SyncTileRows();
        };

        // Like the other library pages: rebuild at once only while shown; a scan raises
        // LibraryUpdated every ~1.5 s and a hidden page catches up when it is opened.
        _libraryUpdatedHandler = (_, _) =>
        {
            _isDirty = true;
            if (_isActive) Dispatcher.UIThread.Post(() => UiStallWatchdog.Time("GenresRefresh", Refresh));
        };
        _library.LibraryUpdated += _libraryUpdatedHandler;
    }

    /// <summary>Set by MainWindowViewModel while this page is the current view.</summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            if (value) Refresh();
        }
    }

    /// <summary>Rebuilds the rows off the UI thread when the library changed since the last build.</summary>
    public void Refresh()
    {
        if (!_isDirty && IsLoaded) return;
        _isDirty = false;
        var generation = Interlocked.Increment(ref _buildGeneration);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            List<GenreRow> rows;
            try
            {
                rows = BuildRows(_library.Albums.ToList());
            }
            catch (InvalidOperationException)
            {
                // The album list changed under the snapshot (a scan publishing): the next
                // LibraryUpdated rebuilds.
                Dispatcher.UIThread.Post(() => _isDirty = true);
                return;
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (Volatile.Read(ref _buildGeneration) != generation) return;
                // 12-16: a scan, a play count or cover work raises LibraryUpdated, mostly with no
                // genre changed. The rows that did not change stay (same objects) and only the
                // changed, new or gone genres touch the list, so the shown rows, hover,
                // selection and scroll stay; a Reset rebuilt every row.
                _allRows = KeepUnchangedRows(_allRows, rows);
                IsLoaded = true;
                SyncRows(FilterRows(_allRows, _currentFilter, SortMode, SortAscending));
                FillTileColors();
            });
        });
    }

    public void ApplyFilter(string query)
    {
        if (SearchText != query) SearchText = query;
        _currentFilter = query ?? string.Empty;
        _searchDebounce?.Stop();
        OnPropertyChanged(nameof(HasActiveFilter));
        Rows.ReplaceAll(FilterRows(_allRows, _currentFilter, SortMode, SortAscending));
    }

    partial void OnSearchTextChanged(string value)
    {
        if (value == _currentFilter) return;
        _searchDebounce ??= CreateDebounce();
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private DispatcherTimer CreateDebounce()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            ApplyFilter(SearchText);
        };
        return timer;
    }

    [RelayCommand]
    private void OpenGenre(GenreRow? row)
    {
        if (row != null) GenreOpened?.Invoke(this, row.Name);
    }

    [RelayCommand]
    private void PlayGenre(GenreRow? row)
    {
        if (row == null) return;
        var tracks = TracksInGenre(_library.Albums, row.Name);
        if (tracks.Count > 0) _player.WithSource(PlaySource.ForGenre(row.Name)).PlayAll(tracks);
    }

    [RelayCommand]
    private void ShuffleGenre(GenreRow? row)
    {
        if (row == null) return;
        var tracks = TracksInGenre(_library.Albums, row.Name);
        if (tracks.Count > 0) _player.WithSource(PlaySource.ForGenre(row.Name)).PlayShuffled(tracks);
    }

    // ── Rename / Merge Into / Undo (Discord, Halil 12-17: the right-click menu) ──
    // Rules inside Noctis (GenreRules), never a tag write. Saving one regroups the library; its
    // LibraryUpdated rebuilds the rows in place (KeepUnchangedRows + SyncTo), so the list and the
    // wall keep their scroll.

    /// <summary>Set by MainWindowViewModel (the pop-up and Settings); null in tests that don't need it.</summary>
    public GenreRuleActions? RuleActions { get; set; }

    [RelayCommand]
    private async Task RenameGenre(GenreRow? row)
    {
        if (row != null && RuleActions != null) await RuleActions.RenameAsync(row.Name);
    }

    [RelayCommand]
    private async Task MergeGenre(GenreRow? row)
    {
        if (row != null && RuleActions != null) await RuleActions.MergeAsync(row.Name);
    }

    [RelayCommand]
    private void UndoGenreRule(GenreRow? row)
    {
        if (row != null) RuleActions?.Undo(row.Name);
    }

    // ── The wall's lines ──

    /// <summary>Re-cuts <see cref="Rows"/> into lines of <see cref="GridColumns"/>: a line that
    /// holds the same genres in the same order stays the same object, only changed lines are
    /// handed over (a Replace of that slot), so the shown tiles, focus and scroll stay.</summary>
    private void SyncTileRows()
    {
        var columns = Math.Max(1, GridColumns);
        var lines = new List<GenreTileRow>((Rows.Count + columns - 1) / columns);
        for (var start = 0; start < Rows.Count; start += columns)
        {
            var index = start / columns;
            var count = Math.Min(columns, Rows.Count - start);
            if (index < TileRows.Count && TileRows[index].Holds(Rows, start, count))
            {
                lines.Add(TileRows[index]);
                continue;
            }
            var genres = new GenreRow[count];
            for (var k = 0; k < count; k++) genres[k] = Rows[start + k];
            lines.Add(new GenreTileRow(index, genres));
        }
        TileRows.SyncTo(lines, l => l.Index);
    }

    // ── The tiles' colours (off the UI thread, cached per cover) ──

    private int _colourGeneration;

    /// <summary>Reads the cover colour of every genre still without one, in the order shown (the
    /// first screen first), on a worker thread; hands them to the tiles in small batches.</summary>
    private void FillTileColors()
    {
        var pending = Rows.Concat(_allRows).Distinct().Where(r => r.CoverColor == null && r.HasArtwork).ToList();
        if (pending.Count == 0) return;
        var generation = Interlocked.Increment(ref _colourGeneration);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var batch = new List<(GenreRow Row, Color Color)>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            foreach (var row in pending)
            {
                if (Volatile.Read(ref _colourGeneration) != generation) return;
                // An unreadable cover: the name's colour, so the tile is not left grey.
                var color = GenreTileColors.CoverColor(row.ArtworkPath!) ?? GenreTileColors.NameColor(row.Name, row.IsUnknown);
                batch.Add((row, color));
                if (batch.Count >= 24 || sw.ElapsedMilliseconds > 60)
                {
                    Post(batch);
                    batch = new List<(GenreRow, Color)>();
                    sw.Restart();
                }
            }
            if (batch.Count > 0) Post(batch);
        });

        static void Post(List<(GenreRow Row, Color Color)> batch) =>
            Dispatcher.UIThread.Post(() => { foreach (var (row, color) in batch) row.CoverColor = color; }, DispatcherPriority.Background);
    }

    // ── Grouping (internal for tests) ──

    /// <summary>The genre keys a song counts under: each of its tags, or Unknown when it has none.</summary>
    internal static string[] GenreKeys(Track track)
    {
        var genres = Track.SplitGenres(track.Genre);
        return genres.Length == 0 ? new[] { GenreRow.UnknownKey } : genres;
    }

    /// <summary>True when <paramref name="track"/> belongs to <paramref name="genre"/> (case-insensitive;
    /// "Unknown" also takes the untagged songs). Allocation-free like <see cref="Track.SharesGenre"/>:
    /// a genre page filters every library song with it.</summary>
    public static bool TrackHasGenre(Track track, string genre)
    {
        var target = genre.AsSpan().Trim();
        if (GenreSeparators.Contains(track.Genre ?? string.Empty, default, target, out var tagged)) return true;
        return !tagged && GenreRow.IsUnknownKey(genre);
    }

    /// <summary>One row per genre: songs carrying it, albums with at least one such song. Without
    /// <paramref name="coverStamps"/> no cover file is looked at (the Merge list, on the UI thread).</summary>
    internal static List<GenreRow> BuildRows(IEnumerable<Album> albums, bool coverStamps = true)
    {
        // Grouped as the genre rules compare (case, and hyphens and spaces with one spelling on).
        var comparer = GenreRules.NameComparer;
        var acc = new Dictionary<string, (string Name, int Albums, int Songs, long Ticks, string? Art, long ArtPlays, int ArtSongs)>(comparer);
        // This album's songs and plays under each of its genres.
        var inAlbum = new Dictionary<string, (long Plays, int Songs)>(comparer);
        foreach (var album in albums)
        {
            inAlbum.Clear();
            foreach (var track in album.Tracks ?? new List<Track>())
            {
                foreach (var genre in GenreKeys(track))
                {
                    var a = acc.TryGetValue(genre, out var found) ? found : (genre, 0, 0, 0L, null, -1L, 0);
                    a.Songs++;
                    a.Ticks += track.Duration.Ticks;
                    if (!inAlbum.TryGetValue(genre, out var mine)) a.Albums++;
                    inAlbum[genre] = (mine.Plays + Math.Max(0, track.PlayCount), mine.Songs + 1);
                    acc[genre] = a;
                }
            }
            // The tile's cover: the genre's most played album, then the one with most of its songs.
            if (string.IsNullOrEmpty(album.ArtworkPath)) continue;
            foreach (var (genre, mine) in inAlbum)
            {
                var a = acc[genre];
                if (mine.Plays > a.ArtPlays || (mine.Plays == a.ArtPlays && mine.Songs > a.ArtSongs))
                {
                    a.Art = album.ArtworkPath;
                    a.ArtPlays = mine.Plays;
                    a.ArtSongs = mine.Songs;
                    acc[genre] = a;
                }
            }
        }

        return acc.Values
            .OrderBy(a => GenreRow.IsUnknownKey(a.Name) ? 1 : 0)
            .ThenBy(a => a.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(a =>
            {
                // A new cover overwrites the album's file: its time tells the tile to read it again.
                var stamp = a.Art != null && coverStamps ? GenreTileColors.Stamp(a.Art) : default;
                return new GenreRow
                {
                    Name = GenreRow.IsUnknownKey(a.Name) ? GenreRow.UnknownKey : a.Name,
                    AlbumCount = a.Albums,
                    SongCount = a.Songs,
                    TotalDuration = TimeSpan.FromTicks(a.Ticks),
                    ArtworkPath = a.Art,
                    ArtworkStamp = stamp,
                    // A cover read before (another visit, another genre with the same cover): its colour at once.
                    CoverColor = a.Art != null && GenreTileColors.TryGetCached(a.Art, stamp, out var cached) ? cached : null,
                };
            })
            .ToList();
    }

    /// <summary><paramref name="rebuilt"/>, with each row whose content is unchanged swapped for
    /// the row already held (internal for tests).</summary>
    internal static List<GenreRow> KeepUnchangedRows(List<GenreRow> held, List<GenreRow> rebuilt)
    {
        if (held.Count == 0) return rebuilt;
        var byName = new Dictionary<string, GenreRow>(held.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var row in held) byName.TryAdd(row.Name, row);
        for (var i = 0; i < rebuilt.Count; i++)
            if (byName.TryGetValue(rebuilt[i].Name, out var old) && old.HasSameContent(rebuilt[i]))
                rebuilt[i] = old;
        return rebuilt;
    }

    internal static List<GenreRow> FilterRows(List<GenreRow> rows, string? query, string sortMode = "name", bool ascending = true)
    {
        IEnumerable<GenreRow> shown = rows;
        if (!string.IsNullOrWhiteSpace(query))
        {
            var q = query.Trim();
            shown = rows.Where(r => Helpers.SearchText.Matches(r.DisplayName, q) || Helpers.SearchText.Matches(r.Name, q));
        }
        return SortRows(shown, sortMode, ascending);
    }

    /// <summary>The rows in the sort's order; Unknown (untagged songs, not a genre) always last,
    /// ties by name.</summary>
    internal static List<GenreRow> SortRows(IEnumerable<GenreRow> rows, string sortMode, bool ascending)
    {
        var unknownLast = rows.OrderBy(r => r.IsUnknown ? 1 : 0);
        IOrderedEnumerable<GenreRow> ordered = sortMode switch
        {
            "songs" => ascending ? unknownLast.ThenBy(r => r.SongCount) : unknownLast.ThenByDescending(r => r.SongCount),
            "albums" => ascending ? unknownLast.ThenBy(r => r.AlbumCount) : unknownLast.ThenByDescending(r => r.AlbumCount),
            "time" => ascending ? unknownLast.ThenBy(r => r.TotalDuration) : unknownLast.ThenByDescending(r => r.TotalDuration),
            _ => ascending
                ? unknownLast.ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                : unknownLast.ThenByDescending(r => r.Name, StringComparer.CurrentCultureIgnoreCase),
        };
        return (sortMode == "name" ? ordered : ordered.ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)).ToList();
    }

    /// <summary>A genre's songs for Play/Shuffle: albums by album artist and year, each in
    /// disc/track order, keeping only the songs that carry the genre.</summary>
    public static List<Track> TracksInGenre(IEnumerable<Album> albums, string genre)
        => albums
            .Where(a => a.Tracks != null && a.Tracks.Any(t => TrackHasGenre(t, genre)))
            .OrderBy(a => a.Artist, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Year)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .SelectMany(AlbumTile.OrderedTracks)
            .Where(t => TrackHasGenre(t, genre))
            .ToList();

    public void Dispose()
    {
        if (_libraryUpdatedHandler != null)
        {
            _library.LibraryUpdated -= _libraryUpdatedHandler;
            _libraryUpdatedHandler = null;
        }
        _searchDebounce?.Stop();
    }
}
