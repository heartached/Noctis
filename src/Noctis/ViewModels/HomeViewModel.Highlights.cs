using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// The sizes of Home's shelves for a page <see cref="PageWidth"/> wide (Home design E's CSS):
/// the margin, the gap, how many covers a shelf shows before the one that runs off the edge,
/// the tall cards, and the Most Played columns (three to a view, fewer on a narrow page; four
/// songs each).
/// </summary>
public sealed record HomeShelfMetrics(double PageWidth)
{
    /// <summary>2100 px and up: the wide page (40 px margin, six covers, larger card type).</summary>
    public bool IsWide => PageWidth >= 2100;

    public double Pad => IsWide ? 40 : 32;

    public double Gap => PageWidth < 1500 ? 20 : 24;

    /// <summary>Whole covers in view; the next one runs off the right edge.</summary>
    public int Columns => PageWidth >= 2100 ? 6 : PageWidth >= 1500 ? 5 : 4;

    /// <summary>The page between its two margins.</summary>
    public double Content => Math.Max(0, PageWidth - 2 * Pad);

    /// <summary>Last Played's covers: <see cref="Columns"/> and a third of the next in view.</summary>
    public double SquareTile => Math.Max(120, Math.Floor((Content - Columns * Gap) / (Columns + 0.35)));

    /// <summary>Top Artists' portraits: one more to a view than the covers.</summary>
    public double ArtistTile => Math.Max(110, Math.Floor((Content - (Columns + 1) * Gap) / (Columns + 1.35)));

    /// <summary>A Highlights card: five across, never narrower than 300 (then they scroll).</summary>
    public double CardWidth => Math.Floor(Math.Max(300, (Content - 4 * Gap) / 5));

    /// <summary>The cards are 3 : 4.</summary>
    public double CardHeight => Math.Round(CardWidth * 4 / 3);

    public double CardTitleSize => IsWide ? 25 : 22;

    public double CardLineSize => IsWide ? 14 : 13.5;

    /// <summary>A Most Played row's fixed cells: 10 px padding a side, rank 24, cover 44 with
    /// 12 px either side.</summary>
    internal const double ChartFixedCells = 112;

    /// <summary>The plays cell: 70 wide after a 12 px gap.</summary>
    internal const double ChartPlaysCell = 82;

    /// <summary>The narrowest the title and artist get before a cell steps out.</summary>
    internal const double ChartTitleMin = 140;

    /// <summary>The narrowest column that still shows the plays beside a readable title.</summary>
    internal const double ChartMinColumn = ChartFixedCells + ChartPlaysCell + ChartTitleMin;

    /// <summary>Most Played columns in view: three, or fewer on a narrow page so a column never
    /// gets narrower than <see cref="ChartMinColumn"/> (one column takes the whole page).</summary>
    public int ChartColumnsInView
    {
        get
        {
            for (var n = 3; n > 1; n--)
                if ((Content - (n - 1) * Gap) / n >= ChartMinColumn) return n;
            return 1;
        }
    }

    /// <summary>A Most Played column: <see cref="ChartColumnsInView"/> fill the page between its margins.</summary>
    public double ChartColumn => Math.Max(1, Math.Floor((Content - (ChartColumnsInView - 1) * Gap) / ChartColumnsInView));

    /// <summary>The cells step out as the column narrows, album first, then the length, then the
    /// plays, so the title keeps its room. The album shows while the title's 1.3 parts of what
    /// is left are 150 or more (from 1700 px with three columns, as the mockup).</summary>
    public bool ChartShowsAlbum => ChartShowsLength && (ChartColumn - 262) * 1.3 / 2.3 >= 150;

    /// <summary>The length shows while the title keeps 200 beside it and the plays (from about
    /// 1500 px with three columns, as the mockup; also the one wide column of a narrow page).</summary>
    public bool ChartShowsLength => ChartShowsPlays && ChartColumn - ChartFixedCells - ChartPlaysCell - 56 >= 200;

    public bool ChartShowsPlays => ChartColumn >= ChartMinColumn;

    /// <summary>The widest the plays get (they grow past 70 for a long word, "41 Wiedergaben"):
    /// whatever else the row shows, the title and artist keep 110.</summary>
    public double ChartPlaysMaxWidth => Math.Max(58, ChartColumn - ChartFixedCells - 12 - 110
        - (ChartShowsLength ? 56 : 0) - (ChartShowsAlbum ? 12 + ChartAlbumWidth : 0));

    /// <summary>The album column: 1 part to the title's 1.3 of what the fixed columns leave
    /// (rank 24, cover 44, length 44, plays 70, five 12 px gaps, 10 px padding a side).</summary>
    public double ChartAlbumWidth => ChartShowsAlbum ? Math.Max(0, Math.Floor((ChartColumn - 262) / 2.3)) : 0;

    /// <summary>The shelves' inner padding: their first item starts at the page margin.</summary>
    public Thickness ShelfPadding => new(Pad, 0, Pad, 4);

    /// <summary>A section body that does not scroll sideways: between the page margins.</summary>
    public Thickness PageMargin => new(Pad, 0, Pad, 0);

    /// <summary>A section heading's margin: at the page margin.</summary>
    public Thickness HeadingMargin => new(Pad, 0, Pad, 16);
}

public partial class HomeViewModel
{
    /// <summary>A card's fill before (or without) its artwork's colour.</summary>
    internal static readonly Color CardFallbackColor = Color.FromRgb(0x2E, 0x2E, 0x2E);

    private static readonly IBrush CardFallbackBrush = new SolidColorBrush(CardFallbackColor);

    /// <summary>How many covers the Favorites card's mosaic shows (two across, three down).</summary>
    internal const int FavoriteMosaicSize = 6;

    // ── Shelf sizes ──

    [ObservableProperty] private HomeShelfMetrics _shelf = new(1400);

    /// <summary>The view's width changed: the shelves follow (only a real change re-lays them).</summary>
    public void UpdatePageWidth(double width)
    {
        if (!double.IsFinite(width) || width <= 0 || Math.Abs(width - Shelf.PageWidth) < 1) return;
        Shelf = new HomeShelfMetrics(width);
    }

    // ── Most Played's Show pill ──

    private int _mostPlayedCountLocal = 12;

    /// <summary>Songs Most Played lists (12 or 24; saved in Settings).</summary>
    public int MostPlayedCount => _settings?.HomeMostPlayedCount is int n
        ? AppSettings.SnapHomeMostPlayedCount(n)
        : _mostPlayedCountLocal;

    public IReadOnlyList<int> MostPlayedChoices => AppSettings.HomeMostPlayedChoices;

    [RelayCommand]
    private void SetMostPlayedCount(object? count)
    {
        var n = count switch
        {
            int i => i,
            string s when int.TryParse(s, out var p) => p,
            _ => 0,
        };
        if (n <= 0) return;
        n = AppSettings.SnapHomeMostPlayedCount(n);
        if (_settings != null) _settings.HomeMostPlayedCount = n;
        else
        {
            _mostPlayedCountLocal = n;
            OnPropertyChanged(nameof(MostPlayedCount));
            _ = RefreshTopSongsAsync();
        }
    }

    // ── Card 1: Continue listening ──

    /// <summary>The card's "1:52 of 3:40" and line: only for the loaded song, which Resume
    /// carries on from that place.</summary>
    [ObservableProperty] private bool _hasContinueProgress;
    [ObservableProperty] private double _continueProgress;
    [ObservableProperty] private string _continueTimeText = string.Empty;
    [ObservableProperty] private IBrush _continueBackground = CardFallbackBrush;
    [ObservableProperty] private IBrush _continueScrim = ScrimBrush(CardFallbackColor);

    private void UpdateContinueProgress()
    {
        var track = ContinueTrack;
        if (track != null && ReferenceEquals(_player.CurrentTrack, track)
            && _player.Duration > TimeSpan.Zero && _player.Position > TimeSpan.Zero)
        {
            ContinueProgress = Math.Clamp(_player.PositionFraction, 0, 1);
            ContinueTimeText = string.Format(Loc.Instance.Culture, Loc.T("Home.TimeOf"), _player.PositionText, _player.DurationText);
            HasContinueProgress = true;
        }
        else
        {
            HasContinueProgress = false;
            ContinueProgress = 0;
            ContinueTimeText = string.Empty;
        }
    }

    private int _continueColorGeneration;

    private async Task RefreshContinueColorAsync(string? artPath)
    {
        var generation = ++_continueColorGeneration;
        var color = await CardColorAsync(artPath);
        if (generation != _continueColorGeneration) return;
        ContinueBackground = new SolidColorBrush(color);
        ContinueScrim = ScrimBrush(color);
    }

    /// <summary>The Continue card's scrim: the cover's own deep colour rising from the bottom.</summary>
    internal static IBrush ScrimBrush(Color c) => new LinearGradientBrush
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 0),
            new GradientStop(Color.FromArgb(0xBD, c.R, c.G, c.B), 0.48),
            new GradientStop(Color.FromArgb(0xF2, c.R, c.G, c.B), 1),
        },
    };

    // ── Card 2: Most played this week ──

    /// <summary>The album played most in the last seven days (or of all time in a week with no plays).</summary>
    [ObservableProperty] private Album? _weekAlbum;
    [ObservableProperty] private string _weekCaption = string.Empty;
    [ObservableProperty] private string _weekLine = string.Empty;
    [ObservableProperty] private IBrush _weekBackground = CardFallbackBrush;
    private long _weekPlays;
    private bool _weekIsThisWeek;

    partial void OnWeekAlbumChanged(Album? value)
    {
        UpdateEmptyLibraryState();
        UpdateHighlightsVisibility();
    }

    // ── Card 3: Recently added ──

    [ObservableProperty] private Album? _newestAlbum;
    [ObservableProperty] private string _newestLine = string.Empty;
    private DateTime _newestAdded;

    // ── Card 4: Your top artist ──

    [ObservableProperty] private Artist? _topArtist;
    [ObservableProperty] private Artist? _topArtistSecond;
    [ObservableProperty] private Artist? _topArtistThird;
    [ObservableProperty] private string _topArtistLine = string.Empty;
    [ObservableProperty] private IBrush _topArtistBackground = CardFallbackBrush;

    /// <summary>Plays and songs of the shelf's artists by name, for the cards and tiles.</summary>
    [ObservableProperty] private IReadOnlyDictionary<string, HomeRowsBuilder.ArtistPlays> _topArtistStats =
        new Dictionary<string, HomeRowsBuilder.ArtistPlays>();

    // ── Card 5: Favorites ──

    [ObservableProperty] private bool _hasFavorites;
    /// <summary>The mosaic's covers (always <see cref="FavoriteMosaicSize"/>; null paints the placeholder).</summary>
    [ObservableProperty] private IReadOnlyList<string?> _favoriteCovers = Array.Empty<string?>();
    [ObservableProperty] private string _favoritesLine = string.Empty;
    private List<Track> _favoriteTracks = new();
    private string? _newestFavoriteTitle;

    /// <summary>Fires when the Favorites card opens the Favorites page.</summary>
    public event EventHandler? FavoritesOpened;

    /// <summary>At least one card has something to show.</summary>
    public bool HasHighlights => ContinueTrack != null || WeekAlbum != null || NewestAlbum != null || TopArtist != null || HasFavorites;

    partial void OnNewestAlbumChanged(Album? value) => UpdateHighlightsVisibility();
    partial void OnTopArtistChanged(Artist? value) => UpdateHighlightsVisibility();
    partial void OnHasFavoritesChanged(bool value) => UpdateHighlightsVisibility();

    private void UpdateHighlightsVisibility()
    {
        OnPropertyChanged(nameof(HasHighlights));
        UpdateSectionVisibility();
    }

    private int _highlightsGeneration;

    /// <summary>
    /// Rebuilds the Most played, Recently added and Favorites cards. The play log and the
    /// library are read off the UI thread; the artwork colours follow when they are decoded.
    /// </summary>
    internal async Task RefreshHighlightsAsync()
    {
        var generation = ++_highlightsGeneration;
        var events = _playHistory?.Events ?? (IReadOnlyList<PlayHistoryEvent>)Array.Empty<PlayHistoryEvent>();
        var tracks = _library.Tracks;
        var albums = _library.Albums;
        var now = DateTime.UtcNow;
        var built = await Task.Run(() =>
        {
            var albumOf = new Dictionary<Guid, Guid>(tracks.Count);
            foreach (var t in tracks) albumOf[t.Id] = t.AlbumId;
            var week = HomeRowsBuilder.TopAlbumThisWeek(events, id => albumOf.TryGetValue(id, out var a) ? a : null, now);
            var allTime = HomeRowsBuilder.TopAlbumAllTime(tracks);
            var newest = HomeRowsBuilder.NewestAlbum(albums);
            // Newest favourite first, as the Favorites page; favourites from before the date was
            // kept sink to the end.
            var favorites = tracks.Where(t => t.IsFavorite)
                .OrderByDescending(t => t.FavoritedAt ?? DateTime.MinValue)
                .ToList();
            return (week, allTime, newest, favorites);
        });
        if (generation != _highlightsGeneration) return;

        // Most played: this week's album, else (no plays this week) the all-time one.
        Album? weekAlbum = null;
        if (built.week is { } w && _library.GetAlbumById(w.AlbumId) is { } thisWeek)
        {
            weekAlbum = thisWeek;
            _weekPlays = w.Plays;
            _weekIsThisWeek = true;
        }
        else if (built.allTime is { } a && _library.GetAlbumById(a.AlbumId) is { } ever)
        {
            weekAlbum = ever;
            _weekPlays = a.Plays;
            _weekIsThisWeek = false;
        }
        var weekChanged = !ReferenceEquals(WeekAlbum, weekAlbum);
        WeekAlbum = weekAlbum;
        if (weekChanged) _ = RefreshCardColorAsync(weekAlbum?.ArtworkPath, b => WeekBackground = b, () => ReferenceEquals(WeekAlbum, weekAlbum));

        NewestAlbum = built.newest?.Album;
        _newestAdded = built.newest?.Added ?? default;

        _favoriteTracks = built.favorites;
        _newestFavoriteTitle = built.favorites.FirstOrDefault(t => t.FavoritedAt != null)?.Title;
        FavoriteCovers = MosaicCovers(built.favorites);
        HasFavorites = built.favorites.Count > 0;

        UpdateHighlightTexts();
    }

    /// <summary>The mosaic's six covers: the newest favourites' distinct covers, repeated in turn
    /// when there are fewer than six (no cover at all leaves the placeholders).</summary>
    internal static IReadOnlyList<string?> MosaicCovers(IEnumerable<Track> favoritesNewestFirst)
    {
        var covers = new List<string>(FavoriteMosaicSize);
        foreach (var t in favoritesNewestFirst)
        {
            if (string.IsNullOrEmpty(t.AlbumArtworkPath) || covers.Contains(t.AlbumArtworkPath)) continue;
            covers.Add(t.AlbumArtworkPath);
            if (covers.Count == FavoriteMosaicSize) break;
        }
        var result = new string?[FavoriteMosaicSize];
        for (var i = 0; i < FavoriteMosaicSize; i++)
            result[i] = covers.Count == 0 ? null : covers[i % covers.Count];
        return result;
    }

    /// <summary>The top artist card: the shelf's first artist, the next two beside them.</summary>
    private void UpdateTopArtistCard()
    {
        var first = TopArtists.Count > 0 ? TopArtists[0] : null;
        var changed = !ReferenceEquals(TopArtist, first) || first?.ImagePath != _topArtistColorPath;
        TopArtist = first;
        TopArtistSecond = TopArtists.Count > 1 ? TopArtists[1] : null;
        TopArtistThird = TopArtists.Count > 2 ? TopArtists[2] : null;
        if (changed)
        {
            _topArtistColorPath = first?.ImagePath;
            _ = RefreshCardColorAsync(first?.ImagePath, b => TopArtistBackground = b,
                () => ReferenceEquals(TopArtist, first) && first?.ImagePath == _topArtistColorPath);
        }
        UpdateHighlightTexts();
    }

    private string? _topArtistColorPath;

    /// <summary>The cards' lines in the app language, from what the last build found.</summary>
    private void UpdateHighlightTexts()
    {
        if (WeekAlbum is { } week)
        {
            WeekCaption = Loc.T(_weekIsThisWeek ? "Home.MostPlayedThisWeek" : "Home.MostPlayedAllTime");
            WeekLine = JoinLine(week.ArtistDisplay, Loc.Plural(_weekIsThisWeek ? "Home.PlaysThisWeek" : "Home.PlaysCount", _weekPlays));
        }
        else
        {
            WeekCaption = string.Empty;
            WeekLine = string.Empty;
        }

        NewestLine = NewestAlbum is { } newest
            ? JoinLine(newest.ArtistDisplay, newest.Year > 0 ? newest.Year.ToString(Loc.Instance.Culture) : null, AddedText(_newestAdded, DateTime.Now))
            : string.Empty;

        TopArtistLine = TopArtist is { } artist && TopArtistStats.TryGetValue(artist.Name, out var stats)
            ? JoinLine(Loc.Plural("Home.PlaysCount", stats.Plays), Loc.Plural("Count.Songs", stats.Songs))
            : string.Empty;

        FavoritesLine = HasFavorites
            ? JoinLine(Loc.Plural("Count.Songs", _favoriteTracks.Count),
                _newestFavoriteTitle is { } title ? string.Format(Loc.Instance.Culture, Loc.T("Home.NewestFavorite"), title) : null)
            : string.Empty;

        if (ContinueTrack != null) UpdateContinueProgress();
    }

    private static string JoinLine(params string?[] parts) =>
        string.Join(" · ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));

    /// <summary>"added today", "added yesterday", "added 3 days ago" (within a week), else "added
    /// Dec 2" (with the year when it is not this year). Internal for tests.</summary>
    internal static string AddedText(DateTime addedUtc, DateTime nowLocal)
    {
        if (addedUtc == default) return string.Empty;
        var added = (addedUtc.Kind == DateTimeKind.Local ? addedUtc : DateTime.SpecifyKind(addedUtc, DateTimeKind.Utc).ToLocalTime());
        var days = (nowLocal.Date - added.Date).Days;
        if (days <= 0) return Loc.T("Home.AddedToday");
        if (days == 1) return Loc.T("Home.AddedYesterday");
        if (days < 7) return Loc.Plural("Home.AddedDaysAgo", days);
        var ui = Loc.Instance.Culture;
        var pattern = added.Year == nowLocal.Year ? ui.DateTimeFormat.MonthDayPattern : ui.DateTimeFormat.YearMonthPattern;
        return string.Format(ui, Loc.T("Home.AddedOn"), added.ToString(pattern.Replace("MMMM", "MMM"), ui));
    }

    /// <summary>A card's fill from its artwork: the cover's edge colour (the album page's tint),
    /// deepened so the white text reads on it. Decoded off the UI thread.</summary>
    private static async Task<Color> CardColorAsync(string? artPath)
    {
        if (string.IsNullOrEmpty(artPath)) return CardFallbackColor;
        var edge = await Task.Run(() => DominantColorExtractor.ExtractEdgeBackgroundColorFromFile(artPath));
        return edge is { } c ? DominantColorExtractor.DeepPageColor(c) : CardFallbackColor;
    }

    private static async Task RefreshCardColorAsync(string? artPath, Action<IBrush> apply, Func<bool> stillCurrent)
    {
        var color = await CardColorAsync(artPath);
        if (stillCurrent()) apply(new SolidColorBrush(color));
    }

    // ── Card commands ──

    [RelayCommand]
    private void OpenWeekAlbum()
    {
        if (WeekAlbum is { } album) AlbumOpened?.Invoke(this, album);
    }

    [RelayCommand]
    private void PlayWeekAlbum()
    {
        if (WeekAlbum is { } album) TogglePlayAlbum(album);
    }

    [RelayCommand]
    private void OpenNewestAlbum()
    {
        if (NewestAlbum is { } album) AlbumOpened?.Invoke(this, album);
    }

    [RelayCommand]
    private void PlayNewestAlbum()
    {
        if (NewestAlbum is { } album) TogglePlayAlbum(album);
    }

    [RelayCommand]
    private void OpenTopArtistCard() => OpenTopArtist(TopArtist);

    /// <summary>An artist's Play (the top artist card, the Top Artists portraits): every song by
    /// them in the library, album by album in disc and track order.</summary>
    [RelayCommand]
    private async Task PlayArtist(Artist? artist)
    {
        artist ??= TopArtist;
        if (artist == null || string.IsNullOrWhiteSpace(artist.Name)) return;
        var name = artist.Name;
        var tracks = _library.Tracks;
        var songs = await Task.Run(() => tracks
            .Where(t => string.Equals(t.GroupingArtist, name, StringComparison.OrdinalIgnoreCase))
            .OrderBy(t => t.Album, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(t => t.AlbumId)
            .ThenBy(t => t.DiscNumber)
            .ThenBy(t => t.TrackNumber)
            .ToList());
        if (songs.Count == 0) return;
        _player.WithSource(PlaySource.ForArtist(name)).PlayAll(songs);
    }

    [RelayCommand]
    private void OpenFavorites() => FavoritesOpened?.Invoke(this, EventArgs.Empty);

    /// <summary>The Favorites card's Play: every favourite song, newest favourite first.</summary>
    [RelayCommand]
    private void PlayFavorites()
    {
        if (_favoriteTracks.Count == 0) return;
        _player.WithSource(PlaySource.Section(PlaySourceKind.Favorites)).PlayAll(_favoriteTracks.ToList());
    }
}
