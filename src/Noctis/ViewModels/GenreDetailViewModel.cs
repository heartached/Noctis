using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// A genre's own page (owner's design C, 12-16), built like the artist page: a header with the
/// genre's covers as a tilted wall fading into the page, the name, "346 albums · 1,607 songs ·
/// 90h 55m", Play, Shuffle and "…"; tabs Overview | Albums | Artists | Songs. Overview: Top Songs
/// (most played; never played ones by favourite, rating and newest when nothing was played),
/// Top Artists (round pictures), then the albums. It replaced the Albums grid narrowed to the
/// genre that a genre link opened (<see cref="LibraryAlbumsViewModel.SetGenreFilter"/>).
/// Everything is gathered off the UI thread; a library update re-gathers and hands each list
/// over only when its items changed, so the tab, the shown rows and the scroll stay.
/// </summary>
public sealed partial class GenreDetailViewModel : ViewModelBase, IDisposable
{
    private readonly ILibraryService _library;
    private readonly PlayerViewModel _player;
    private readonly SettingsViewModel? _settings;
    private EventHandler? _libraryUpdatedHandler;
    private int _buildGeneration;
    private bool _disposed;

    /// <summary>The genre as shown (the Genres page's key), or <see cref="GenreRow.UnknownKey"/>.
    /// Follows a rename or merge (<see cref="GenreRules"/>): the page opened as "Hip Hop" shows
    /// "Hip-Hop" once Hip Hop is renamed, and an old name (a play source, a smart playlist, a
    /// link) opens the genre it shows as now.</summary>
    public string Genre { get; private set; }

    /// <summary>The name the page was asked for (or moved to by its own Rename / Undo).</summary>
    private string _requested;

    public bool IsUnknown => GenreRow.IsUnknownKey(Genre);

    /// <summary>The page's big title: the genre, or "Unknown" in the UI language.</summary>
    public string DisplayName => IsUnknown ? Loc.T("Genres.Unknown") : Genre;

    /// <summary>Reused albums VM that owns the album and song menus' commands (Play Next, Add to
    /// Playlist, Metadata, ...), as on the artist page.</summary>
    public LibraryAlbumsViewModel? LibraryAlbumsVm { get; }

    public event EventHandler<Album>? AlbumOpened;
    public event EventHandler<string>? ArtistOpened;
    public event EventHandler<Track>? SearchLyricsRequested;
    public event EventHandler? BackRequested;

    /// <summary>A tab switch: the view scrolls the new tab to just under the header.</summary>
    public event EventHandler? TabChanged;

    /// <summary>Where the page was scrolled when it was left (Back lands there).</summary>
    public double SavedScrollOffset { get; set; }

    public GenreDetailViewModel(string genre, ILibraryService library, PlayerViewModel player,
        LibraryAlbumsViewModel? libraryAlbumsVm = null, SettingsViewModel? settings = null,
        Func<IReadOnlyList<Artist>, Action<Artist, string>?, CancellationToken, Task>? fetchPictures = null)
    {
        _fetchPictures = fetchPictures;
        _requested = genre.Trim();
        Genre = ShownName(_requested);
        _library = library;
        _player = player;
        _settings = settings;
        LibraryAlbumsVm = libraryAlbumsVm;
        _statsLine = string.Empty;
        // Plays, covers and scans raise LibraryUpdated often: re-gather, hand over what changed.
        _libraryUpdatedHandler = (_, _) => Dispatcher.UIThread.Post(Rebuild);
        _library.LibraryUpdated += _libraryUpdatedHandler;
        Rebuild();
    }

    // ── What the page shows ──

    /// <summary>"346 albums · 1,607 songs · 90h 55m".</summary>
    [ObservableProperty] private string _statsLine;

    /// <summary>The header wall's covers: the genre's most played albums' (up to <see cref="HeaderCoverCount"/>).</summary>
    [ObservableProperty] private IReadOnlyList<string> _headerCovers = Array.Empty<string>();

    public const int HeaderCoverCount = 24;

    public bool HasHeaderCovers => HeaderCovers.Count > 0;

    /// <summary>Lines of the header wall, from the band's size (the view).</summary>
    public int HeaderWallRows { get; private set; } = 3;

    /// <summary>Covers a line of the header wall, from the band's size (the view).</summary>
    public int HeaderWallColumns { get; private set; } = 10;

    public void SetHeaderWallSize(int columns, int rows)
    {
        if (columns == HeaderWallColumns && rows == HeaderWallRows) return;
        HeaderWallColumns = columns;
        HeaderWallRows = rows;
        OnPropertyChanged(nameof(HeaderWallRows));
        OnPropertyChanged(nameof(HeaderWallColumns));
        OnPropertyChanged(nameof(HeaderWall));
    }

    /// <summary>The header wall's slots, every one filled: the covers in turn, each line starting
    /// a few covers on, so a genre of few albums does not show columns of one cover.</summary>
    public IReadOnlyList<string> HeaderWall => BuildWall(HeaderCovers, HeaderWallColumns, HeaderWallRows);

    internal static IReadOnlyList<string> BuildWall(IReadOnlyList<string> covers, int columns, int rows)
    {
        if (covers.Count == 0) return Array.Empty<string>();
        var wall = new string[columns * rows];
        for (var r = 0; r < rows; r++)
            for (var c = 0; c < columns; c++)
                wall[r * columns + c] = covers[(r * columns + c + r * 3) % covers.Count];
        return wall;
    }

    partial void OnHeaderCoversChanged(IReadOnlyList<string> value)
    {
        OnPropertyChanged(nameof(HasHeaderCovers));
        OnPropertyChanged(nameof(HeaderWall));
    }


    private Avalonia.Media.IBrush? _headerWashBrush;

    /// <summary>A genre without covers: its tile's colour (the Genres wall's) washed over the header.</summary>
    public Avalonia.Media.IBrush HeaderWashBrush => _headerWashBrush ??=
        new Avalonia.Media.SolidColorBrush(GenreTileColors.TileFill(GenreTileColors.NameColor(Genre, IsUnknown)));

    /// <summary>The Overview's Top Songs (the first <see cref="TopSongCount"/> of the ranking).</summary>
    [ObservableProperty] private IReadOnlyList<TopSongRow> _topSongs = Array.Empty<TopSongRow>();

    public const int TopSongRows = ArtistDetailViewModel.PopularRows;
    /// <summary>Columns of Top Songs the page has room for (set by the view).</summary>
    [ObservableProperty] private int _topSongColumns = ArtistDetailViewModel.MaxPopularColumns;
    partial void OnTopSongColumnsChanged(int value) { if (_ranked.Count > 0) TopSongs = _ranked.Take(TopSongRows * value).ToList(); }

    /// <summary>The Overview's Top Artists: as many as the row holds (<see cref="OverviewArtistSlots"/>).</summary>
    [ObservableProperty] private IReadOnlyList<Artist> _topArtists = Array.Empty<Artist>();

    /// <summary>The Overview's albums: the first two lines of the Albums tab.</summary>
    [ObservableProperty] private IReadOnlyList<Album> _overviewAlbums = Array.Empty<Album>();

    [ObservableProperty] private bool _isLoaded;
    public bool HasSongs => SongCount > 0;
    public bool HasArtists => _artists.Count > 0;
    public bool HasMoreAlbums => _albums.Count > OverviewAlbums.Count;
    public bool HasMoreArtists => _artists.Count > TopArtists.Count;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSongs))]
    private int _songCount;

    [ObservableProperty] private int _albumCount;
    [ObservableProperty] private int _artistCount;

    /// <summary>Albums tab: the genre's albums, <see cref="GridColumns"/> a line (virtualized lines).</summary>
    public BulkObservableCollection<AlbumRow> AlbumLines { get; } = new();

    /// <summary>Artists tab: round pictures, <see cref="ArtistColumns"/> a line.</summary>
    public BulkObservableCollection<ArtistRow> ArtistLines { get; } = new();

    /// <summary>Songs tab: every song of the genre in the Top Songs ranking. Filled when the tab opens.</summary>
    public BulkObservableCollection<TopSongRow> AllSongs { get; } = new();

    private List<Album> _albums = new();
    private List<Artist> _artists = new();
    private List<TopSongRow> _ranked = new();

    // ── Tabs ──

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTabOverview), nameof(IsTabAlbums), nameof(IsTabArtists), nameof(IsTabSongs))]
    private string _selectedTab = "overview";

    public bool IsTabOverview => SelectedTab == "overview";
    public bool IsTabAlbums => SelectedTab == "albums";
    public bool IsTabArtists => SelectedTab == "artists";
    public bool IsTabSongs => SelectedTab == "songs";

    [RelayCommand]
    private void SelectTab(string? tab)
        => SelectedTab = tab is "albums" or "artists" or "songs" ? tab : "overview";

    partial void OnSelectedTabChanged(string value)
    {
        if (IsTabSongs) FillAllSongs();
        if (IsTabArtists) RequestPictures();
        TabChanged?.Invoke(this, EventArgs.Empty);
    }

    // ── Layout (from the view's width) ──

    [ObservableProperty] private int _gridColumns = 5;
    [ObservableProperty] private double _tileArtworkSize = 184;
    [ObservableProperty] private int _artistColumns = 6;
    [ObservableProperty] private int _overviewArtistSlots = 4;

    private const double TileLabelHeight = 64;
    public double TileHeight => TileArtworkSize + TileLabelHeight;
    partial void OnTileArtworkSizeChanged(double value) => OnPropertyChanged(nameof(TileHeight));

    public bool AlbumTileSizeAuto => _settings?.AlbumTileSizeAuto ?? true;
    public double AlbumTileTargetSize => _settings?.AlbumTileTargetSize ?? 220;
    public bool IsWideAlbumSpacing => _settings?.AlbumGridWideSpacing ?? false;

    /// <summary>An artist tile's width: the round picture (as the Artists grid's, a little smaller) and its margin.</summary>
    public const double ArtistTileWidth = 172;

    /// <summary>The page's width changed: album tiles, artist tiles a line and the Overview's artist slots.</summary>
    public void UpdateLayout(int albumColumns, double tileSize, double sectionWidth, double overviewArtistsWidth)
    {
        var artistColumns = Math.Clamp((int)(sectionWidth / ArtistTileWidth), 1, 16);
        var slots = Math.Clamp((int)(overviewArtistsWidth / ArtistTileWidth), 1, 12);
        var relayAlbums = albumColumns != GridColumns;
        var relayArtists = artistColumns != ArtistColumns;
        var relaySlots = slots != OverviewArtistSlots;
        GridColumns = albumColumns;
        TileArtworkSize = tileSize;
        ArtistColumns = artistColumns;
        OverviewArtistSlots = slots;
        if (relayAlbums || relayArtists || relaySlots) ApplyLists(force: true);
    }

    // ── Gathering (off the UI thread) ──

    internal sealed record Snapshot(List<Album> Albums, List<Artist> Artists, List<TopSongRow> Ranked,
        List<string> Covers, int SongCount, TimeSpan Duration);

    private static string ShownName(string name) => GenreRow.IsUnknownKey(name) ? name : GenreRules.Shown(name);

    /// <summary>The rules changed (or the page moved): the title and what it gathers follow.</summary>
    private void FollowShownName()
    {
        var shown = ShownName(_requested);
        if (!string.Equals(shown, Genre, StringComparison.Ordinal))
        {
            Genre = shown;
            _headerWashBrush = null;
            OnPropertyChanged(nameof(Genre));
            OnPropertyChanged(nameof(IsUnknown));
            OnPropertyChanged(nameof(DisplayName));
            OnPropertyChanged(nameof(HeaderWashBrush));
        }
        OnPropertyChanged(nameof(CanEditGenre));
        OnPropertyChanged(nameof(CanUndoGenreRule));
        OnPropertyChanged(nameof(UndoGenreRuleText));
    }

    // ── Rename… / Merge Into… / Undo in the header's "…" (Discord, Halil 12-17) ──

    /// <summary>Set by MainWindowViewModel; null leaves the three rows out.</summary>
    public GenreRuleActions? RuleActions
    {
        get => _ruleActions;
        set
        {
            _ruleActions = value;
            OnPropertyChanged(nameof(CanEditGenre));
            OnPropertyChanged(nameof(CanUndoGenreRule));
        }
    }
    private GenreRuleActions? _ruleActions;

    public bool CanEditGenre => _ruleActions != null && GenreRuleActions.CanEdit(Genre);
    public bool CanUndoGenreRule => _ruleActions != null && GenreRuleActions.CanUndo(Genre);
    public string UndoGenreRuleText => GenreRuleActions.UndoText(Genre);

    [RelayCommand]
    private async Task RenameGenre()
    {
        if (_ruleActions == null) return;
        if (await _ruleActions.RenameAsync(Genre) is { } shown) MoveTo(shown);
    }

    [RelayCommand]
    private async Task MergeGenre()
    {
        if (_ruleActions == null) return;
        if (await _ruleActions.MergeAsync(Genre) is { } shown) MoveTo(shown);
    }

    [RelayCommand]
    private void UndoGenreRule()
    {
        if (_ruleActions?.Undo(Genre) is not { } removed) return;
        // A merge taken back leaves this genre (it still has its own songs); a rename taken
        // back leaves nothing here, so the page goes back to the old name.
        var genre = Genre;
        if (!_library.Tracks.Any(t => GenresViewModel.TrackHasGenre(t, genre))) MoveTo(removed.From);
        else FollowShownName();
    }

    private void MoveTo(string name)
    {
        _requested = name.Trim();
        Rebuild();
    }

    private void Rebuild()
    {
        if (_disposed) return;
        FollowShownName();
        var generation = Interlocked.Increment(ref _buildGeneration);
        var genre = Genre;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Snapshot snapshot;
            try
            {
                snapshot = Gather(_library.Albums.ToList(), _library.Artists.ToList(), genre);
            }
            catch (InvalidOperationException)
            {
                // The album list changed under the snapshot (a scan publishing): its next
                // LibraryUpdated gathers again.
                return;
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || Volatile.Read(ref _buildGeneration) != generation) return;
                Apply(snapshot);
            });
        });
    }

    /// <summary>The genre's albums (most played first, then newest), artists (by plays, then
    /// songs in the genre) and songs ranked for Top Songs. Pure (internal for tests).</summary>
    internal static Snapshot Gather(IReadOnlyList<Album> albums, IReadOnlyList<Artist> libraryArtists, string genre)
    {
        var mine = new List<(Album Album, long Plays, int Songs)>();
        var songs = new List<Track>();
        var duration = TimeSpan.Zero;
        var byArtist = new Dictionary<string, (long Plays, int Songs)>(StringComparer.OrdinalIgnoreCase);
        foreach (var album in albums)
        {
            if (album.Tracks == null) continue;
            long plays = 0;
            var count = 0;
            foreach (var track in album.Tracks)
            {
                if (!GenresViewModel.TrackHasGenre(track, genre)) continue;
                songs.Add(track);
                duration += track.Duration;
                plays += Math.Max(0, track.PlayCount);
                count++;
            }
            if (count == 0) continue;
            mine.Add((album, plays, count));
            var artist = string.IsNullOrWhiteSpace(album.Artist) ? null : album.Artist;
            if (artist != null)
            {
                byArtist.TryGetValue(artist, out var a);
                byArtist[artist] = (a.Plays + plays, a.Songs + count);
            }
        }

        var orderedAlbums = mine
            .OrderByDescending(m => m.Plays)
            .ThenByDescending(m => m.Album.Year)
            .ThenBy(m => m.Album.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(m => m.Album)
            .ToList();

        // The library's artist objects (their pictures), in the order of plays then songs here.
        var known = new Dictionary<string, Artist>(StringComparer.OrdinalIgnoreCase);
        foreach (var artist in libraryArtists) known.TryAdd(artist.Name, artist);
        var artists = byArtist
            .Where(kv => known.ContainsKey(kv.Key))
            .OrderByDescending(kv => kv.Value.Plays)
            .ThenByDescending(kv => kv.Value.Songs)
            .ThenBy(kv => kv.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(kv => known[kv.Key])
            .ToList();

        var ranked = RankSongs(songs).Select((t, i) => new TopSongRow { Track = t, Rank = i + 1 }).ToList();

        var covers = new List<string>(HeaderCoverCount);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var album in orderedAlbums)
        {
            if (string.IsNullOrEmpty(album.ArtworkPath) || !seen.Add(album.ArtworkPath)) continue;
            covers.Add(album.ArtworkPath);
            if (covers.Count == HeaderCoverCount) break;
        }

        return new Snapshot(orderedAlbums, artists, ranked, covers, songs.Count, duration);
    }

    /// <summary>
    /// Top Songs' order: most played first; songs never played by favourite, then rating, then
    /// the newest added, so a genre nobody has played yet still shows its likely best songs
    /// rather than an alphabetical list. Ties by title (internal for tests).
    /// </summary>
    internal static IEnumerable<Track> RankSongs(IEnumerable<Track> songs) =>
        songs.OrderByDescending(t => t.PlayCount)
            .ThenByDescending(t => t.IsFavorite)
            .ThenByDescending(t => t.Rating)
            .ThenByDescending(t => t.LastPlayed ?? DateTime.MinValue)
            .ThenByDescending(t => t.DateAdded)
            .ThenBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase);

    private void Apply(Snapshot s)
    {
        SongCount = s.SongCount;
        AlbumCount = s.Albums.Count;
        ArtistCount = s.Artists.Count;
        StatsLine = $"{Loc.Plural("Count.Albums", s.Albums.Count)} · {Loc.Plural("Count.Songs", s.SongCount)} · {Album.FormatHeaderDuration(s.Duration)}";
        if (!HeaderCovers.SequenceEqual(s.Covers, StringComparer.Ordinal)) HeaderCovers = s.Covers;

        var albumsChanged = !SameItems(_albums, s.Albums);
        var artistsChanged = !SameItems(_artists, s.Artists);
        _albums = s.Albums;
        _artists = s.Artists;
        var rankedChanged = !_ranked.Select(r => r.Track).SequenceEqual(s.Ranked.Select(r => r.Track));
        if (rankedChanged)
        {
            // A play moves one song a few places: the rows whose song kept its rank stay the same
            // objects, so the Songs tab is handed only the rows that moved (not a Replace of every
            // row of a 20,000-song genre).
            _ranked = KeepUnmovedRows(_ranked, s.Ranked);
            TopSongs = _ranked.Take(TopSongRows * TopSongColumns).ToList();
            if (AllSongs.Count > 0 || IsTabSongs) ReplaceChanged(AllSongs, _ranked);
        }
        if (albumsChanged || artistsChanged) ApplyLists(force: false, albumsChanged, artistsChanged);
        IsLoaded = true;
    }

    /// <summary><paramref name="ranked"/> with each row whose song holds the same rank as in
    /// <paramref name="held"/> swapped for the held row (internal for tests).</summary>
    internal static List<TopSongRow> KeepUnmovedRows(List<TopSongRow> held, List<TopSongRow> ranked)
    {
        for (var i = 0; i < ranked.Count && i < held.Count; i++)
            if (ReferenceEquals(held[i].Track, ranked[i].Track)) ranked[i] = held[i];
        return ranked;
    }

    /// <summary>Makes <paramref name="list"/> hold <paramref name="wanted"/> slot by slot: a slot
    /// that holds the wanted object raises nothing, another is one Replace, the tail is added or
    /// removed. A rank swap is two Replaces; half the list or more changed is one Reset.</summary>
    internal static void ReplaceChanged<T>(BulkObservableCollection<T> list, List<T> wanted) where T : class
    {
        var changed = 0;
        for (var i = 0; i < Math.Min(list.Count, wanted.Count); i++)
            if (!ReferenceEquals(list[i], wanted[i])) changed++;
        if (list.Count == 0 || changed > wanted.Count / 2)
        {
            list.ReplaceAll(wanted);
            return;
        }
        for (var i = 0; i < Math.Min(list.Count, wanted.Count); i++)
            if (!ReferenceEquals(list[i], wanted[i])) list[i] = wanted[i];
        if (list.Count > wanted.Count) list.RemoveRange(wanted.Count, list.Count - wanted.Count);
        else if (wanted.Count > list.Count) list.AppendRange(wanted.Skip(list.Count));
    }

    /// <summary>The Overview's slices and the tabs' lines from the gathered lists; a line that
    /// holds the same items as before stays the same object.</summary>
    private void ApplyLists(bool force, bool albumsChanged = true, bool artistsChanged = true)
    {
        if (force || albumsChanged)
        {
            var overview = _albums.Take(Math.Max(1, GridColumns) * 2).ToList();
            if (!SameItems(OverviewAlbums, overview)) OverviewAlbums = overview;
            SyncLines(AlbumLines, _albums, Math.Max(1, GridColumns), l => l.Albums, items => new AlbumRow { Albums = items });
        }
        if (force || artistsChanged)
        {
            var top = _artists.Take(OverviewArtistSlots).ToList();
            if (!SameItems(TopArtists, top)) TopArtists = top;
            SyncLines(ArtistLines, _artists, Math.Max(1, ArtistColumns), l => l.Artists, items => new ArtistRow { Artists = items });
        }
        OnPropertyChanged(nameof(HasMoreAlbums));
        OnPropertyChanged(nameof(HasMoreArtists));
        OnPropertyChanged(nameof(HasArtists));
        if (force || artistsChanged) RequestPictures();
    }

    // ── Artist pictures ──
    // Every page asks for the pictures of the artists it shows (Home, a playlist's artists). This
    // one did not, so they stayed blank until the Artists page had been open (live 12-16).

    private readonly Func<IReadOnlyList<Artist>, Action<Artist, string>?, CancellationToken, Task>? _fetchPictures;
    private readonly CancellationTokenSource _pictures = new();
    private readonly HashSet<Artist> _asked = new(ReferenceEqualityComparer.Instance);
    /// <summary>The picture each shown artist had when its tile was made (<see cref="Artist"/> does not notify).</summary>
    private readonly Dictionary<Artist, string?> _painted = new(ReferenceEqualityComparer.Instance);
    private DispatcherTimer? _pictureRefresh;

    /// <summary>Asks for the pictures of the artists on screen: the Overview's, or the whole tab's.</summary>
    private void RequestPictures()
    {
        IReadOnlyList<Artist> shown = IsTabArtists ? _artists : TopArtists;
        foreach (var artist in shown) _painted.TryAdd(artist, artist.ImagePath);
        if (_fetchPictures == null || _disposed) return;
        var wanted = shown.Where(_asked.Add).ToList();
        if (wanted.Count > 0) _ = FetchAsync(wanted);
    }

    private async Task FetchAsync(List<Artist> artists)
    {
        try
        {
            await _fetchPictures!(artists, (_, _) => Dispatcher.UIThread.Post(SchedulePictureRefresh), _pictures.Token);
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "GenrePage.Pictures", ex.Message);
        }
        // Another page's sweep may have set a picture first; the fetch then reports nothing.
        Dispatcher.UIThread.Post(RefreshPictures);
    }

    /// <summary>Pictures land one by one: shown together, at most twice a second.</summary>
    private void SchedulePictureRefresh()
    {
        if (_disposed) return;
        if (_pictureRefresh == null)
        {
            _pictureRefresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _pictureRefresh.Tick += (_, _) => { _pictureRefresh.Stop(); RefreshPictures(); };
        }
        if (!_pictureRefresh.IsEnabled) _pictureRefresh.Start();
    }

    /// <summary>Makes the tiles of artists whose picture arrived again; every other tile stays.</summary>
    private void RefreshPictures()
    {
        if (_disposed) return;
        var changed = new HashSet<Artist>(ReferenceEqualityComparer.Instance);
        foreach (var (artist, path) in _painted)
            if (!string.Equals(artist.ImagePath, path, StringComparison.Ordinal)) changed.Add(artist);
        if (changed.Count == 0) return;
        foreach (var artist in changed) _painted[artist] = artist.ImagePath;
        if (TopArtists.Any(changed.Contains)) TopArtists = TopArtists.ToList();
        for (var i = 0; i < ArtistLines.Count; i++)
            if (ArtistLines[i].Artists.Any(changed.Contains))
                ArtistLines[i] = new ArtistRow { Artists = ArtistLines[i].Artists };
    }

    /// <summary>The app's language changed: the texts made here.</summary>
    internal void RefreshLanguage()
    {
        OnPropertyChanged(nameof(DisplayName));
        Rebuild();
    }

    /// <summary>Cuts <paramref name="items"/> into lines of <paramref name="columns"/>; a line
    /// whose items are the held line's stays that object (a Replace only where a line changed).</summary>
    internal static void SyncLines<TLine, TItem>(BulkObservableCollection<TLine> lines, List<TItem> items, int columns,
        Func<TLine, List<TItem>> itemsOf, Func<List<TItem>, TLine> make) where TLine : class
    {
        var wanted = new List<TLine>((items.Count + columns - 1) / columns);
        for (var start = 0; start < items.Count; start += columns)
        {
            var index = start / columns;
            var slice = items.GetRange(start, Math.Min(columns, items.Count - start));
            wanted.Add(index < lines.Count && SameItems(itemsOf(lines[index]), slice) ? lines[index] : make(slice));
        }
        if (lines.Count == wanted.Count && lines.Zip(wanted).All(p => ReferenceEquals(p.First, p.Second))) return;
        var keys = new Dictionary<TLine, int>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < wanted.Count; i++) keys[wanted[i]] = i;
        for (var i = 0; i < lines.Count; i++) keys.TryAdd(lines[i], -1 - i);
        lines.SyncTo(wanted, l => keys[l]);
    }

    private static bool SameItems<T>(IReadOnlyList<T> a, IReadOnlyList<T> b)
    {
        if (a.Count != b.Count) return false;
        for (var i = 0; i < a.Count; i++)
            if (!ReferenceEquals(a[i], b[i])) return false;
        return true;
    }

    private void FillAllSongs()
    {
        if (AllSongs.Count == _ranked.Count && AllSongs.Count > 0) return;
        AllSongs.ReplaceAll(_ranked);
    }

    // ── Playing ──

    private PlayerViewModel Source => _player.WithSource(PlaySource.ForGenre(Genre));

    /// <summary>The genre's songs in album order (album artist, year, album, track), as the Genres page plays them.</summary>
    private List<Track> AlbumOrderTracks() => GenresViewModel.TracksInGenre(_albums, Genre);

    [RelayCommand]
    private void PlayAll()
    {
        var tracks = AlbumOrderTracks();
        if (tracks.Count > 0) Source.PlayAll(tracks);
    }

    [RelayCommand]
    private void ShuffleAll()
    {
        var tracks = AlbumOrderTracks();
        if (tracks.Count > 0) Source.PlayShuffled(tracks);
    }

    [RelayCommand]
    private void PlayNextAll()
    {
        var tracks = AlbumOrderTracks();
        if (tracks.Count > 0) _player.AddNextRange(tracks, DisplayName);
    }

    [RelayCommand]
    private void AddAllToQueue()
    {
        var tracks = AlbumOrderTracks();
        if (tracks.Count > 0) _player.AddRangeToQueue(tracks, DisplayName);
    }

    /// <summary>A song row's double click: the whole ranking from that song on, as the artist page's Top Songs.</summary>
    [RelayCommand]
    private void PlaySong(Track? track)
    {
        if (track == null) return;
        var songs = _ranked.Select(r => r.Track).ToList();
        var index = songs.IndexOf(track);
        if (index < 0) { songs.Insert(0, track); index = 0; }
        Source.ReplaceQueueAndPlay(songs, index);
    }

    /// <summary>The Play button over a row's artwork: pauses the playing song, else plays it.</summary>
    [RelayCommand]
    private void TogglePlaySong(Track? track)
    {
        if (track == null) return;
        if (track.IsNowPlaying) { _player.PlayPauseCommand.Execute(null); return; }
        PlaySong(track);
    }

    [RelayCommand]
    private void ShuffleSongs()
    {
        var songs = _ranked.Select(r => r.Track).ToList();
        if (songs.Count > 0) Source.PlayShuffled(songs);
    }

    [RelayCommand]
    private void SearchLyrics(Track? track)
    {
        if (track != null) SearchLyricsRequested?.Invoke(this, track);
    }

    [RelayCommand]
    private void OpenAlbum(Album? album)
    {
        if (album != null) AlbumOpened?.Invoke(this, album);
    }

    [RelayCommand]
    private void OpenArtist(Artist? artist)
    {
        if (artist != null && !string.IsNullOrWhiteSpace(artist.Name)) ArtistOpened?.Invoke(this, artist.Name);
    }

    [RelayCommand]
    private void GoBack() => BackRequested?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        _disposed = true;
        _pictures.Cancel();
        _pictureRefresh?.Stop();
        if (_libraryUpdatedHandler != null)
        {
            _library.LibraryUpdated -= _libraryUpdatedHandler;
            _libraryUpdatedHandler = null;
        }
    }
}
