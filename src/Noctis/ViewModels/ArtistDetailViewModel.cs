using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// The artist page (redesign 2026-09-13, reference mockup "design 4"): a hero header
/// (portrait, genre kicker, name, facts, Play / Shuffle / favourite / options) over a
/// tab strip — <b>Overview</b>, <b>Albums</b>, <b>Singles &amp; EPs</b>, <b>Live Albums</b> and
/// <b>Compilations</b> (only when the artist has any, GitHub #122), <b>Songs</b>,
/// <b>Similar Artists</b>.
/// <list type="bullet">
/// <item>Overview: <b>Popular</b> (top five by play count) | <b>Latest Release</b> |
/// <b>About</b> card (MusicBrainz + Wikipedia via <see cref="ArtistInfoService"/>, link
/// row, library stat tiles), then <b>Albums</b> | <b>Singles &amp; EPs</b> side by side
/// (four newest each, "See all" jumps to the tab) and <b>Appears On</b> for features.</item>
/// <item>Albums / Singles &amp; EPs: the full grids.</item>
/// <item>Songs: <b>Top Favorites</b> (the user's hearts by this artist) then every song
/// ranked by play count.</item>
/// <item>Similar Artists: Deezer's related artists via <see cref="SimilarArtistsService"/>,
/// fetched the first time the tab opens; the ones in the library open their own page.</item>
/// </list>
/// Matching mirrors the old grid: releases are albums whose album-artist credit contains
/// the artist token (<see cref="LibraryAlbumsViewModel.ContainsArtistToken"/>); songs are
/// every track whose track credit contains it, so features count as "associated with".
/// </summary>
public partial class ArtistDetailViewModel : ViewModelBase, ISearchable, IDisposable
{
    /// <summary>Ranked songs shown in the Overview's Popular section (uncapped while searching).</summary>
    /// <summary>Top Songs stand in columns of this many rows (the Latest Release cover beside
    /// them is as tall), up to <see cref="MaxPopularColumns"/> where the page has room.</summary>
    public const int PopularRows = 3, MaxPopularColumns = 4;
    public const int MaxPopular = PopularRows * MaxPopularColumns;
    /// <summary>How many columns of Top Songs the page has room for (set by the view).</summary>
    [ObservableProperty] private int _popularColumns = MaxPopularColumns;
    partial void OnPopularColumnsChanged(int value) { if (_allSongs.Count > 0) ApplyLists(); }
    /// <summary>Columns of the Songs tab's Top Favorites (set by the view).</summary>
    [ObservableProperty] private int _favoriteColumns = MaxPopularColumns;
    /// <summary>Favourited songs shown in the Songs tab's Top Favorites section.</summary>
    public const int MaxFavorites = 6;
    /// <summary>Tiles per Overview release row: four beside the other row, eight alone.</summary>
    /// <summary>Tiles per row: the same maths as Home and the Albums grid (AlbumGridMetrics —
    /// five across in Auto, else the cover-size setting). The view feeds its usable width.</summary>
    [ObservableProperty] private int _gridColumns = AlbumGridMetrics.ClassicColumns;

    /// <summary>Cover-size setting shared with Home/Albums (defaults when no settings are wired).</summary>
    public bool AlbumTileSizeAuto => _settings?.AlbumTileSizeAuto ?? true;
    public double AlbumTileTargetSize => _settings?.AlbumTileTargetSize ?? 220;
    /// <summary>Settings › Appearance "Wider spacing between albums" (shared with the Albums grid).</summary>
    public bool IsWideAlbumSpacing => _settings?.AlbumGridWideSpacing ?? false;

    partial void OnGridColumnsChanged(int value)
    {
        OnPropertyChanged(nameof(OverviewAlbumColumns));
        OnPropertyChanged(nameof(OverviewSingleColumns));
        if (_allReleases.Count > 0 || _allSongs.Count > 0) ApplyLists(); // overview caps follow the column count
    }

    private readonly ILibraryService _library;
    private readonly PlayerViewModel _player;
    private readonly SettingsViewModel? _settings;
    private readonly LibraryArtistsViewModel? _artistsVm;
    private readonly ArtistImageService? _images;
    private readonly ArtistInfoService? _info;
    private readonly SimilarArtistsService? _similar;
    private readonly SidebarViewModel? _sidebar;
    private readonly EventHandler _libraryUpdatedHandler;
    private readonly EventHandler _favoritesChangedHandler;
    private readonly CancellationTokenSource _cts = new();
    private string _query = string.Empty;
    private int _heroGeneration;
    private int _songsGeneration;
    private int _albumsGeneration;
    private int _singlesGeneration;
    private int _liveGeneration;
    private int _compilationsGeneration;
    private bool _similarRequested;
    private int _similarGeneration;

    // Unfiltered results; the observable collections below hold the searched/filtered view.
    private List<Album> _allReleases = new();
    private List<Album> _allAppearsOn = new();
    private List<Track> _allSongs = new();

    public string ArtistName { get; }

    /// <summary>Scroll offset saved by the view when the page leaves the screen, so a
    /// Back from an album/track lands where the user was (same as AlbumDetailViewModel).</summary>
    public double SavedScrollOffset { get; set; }

    /// <summary>The library's Artist row when the name is a known primary artist, else a
    /// synthesized stand-in (a feature-only credit still gets a page).</summary>
    public Artist Artist { get; }

    /// <summary>Reused Albums VM that owns the album/track context-menu commands.</summary>
    public LibraryAlbumsViewModel? LibraryAlbumsVm { get; }

    /// <summary>Playlists for the Add-to-Playlist submenu of the shared track menu.</summary>
    public ObservableCollection<Playlist>? Playlists => _sidebar?.Playlists;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasImage))]
    private string? _imagePath;
    public bool HasImage => !string.IsNullOrEmpty(ImagePath);

    /// <summary>Backdrop art for the hero: the portrait when there is one, else the newest
    /// release's cover so the header is never a flat slab.</summary>
    [ObservableProperty] private string? _heroArtPath;

    /// <summary>Colour wash behind the hero, derived from the backdrop art's edge colour
    /// (a photo's edge is its background, a cover's edge its canvas) — so the header reads
    /// as the artist's colour rather than a smeared face. Computed off-thread.</summary>
    [ObservableProperty] private IBrush? _heroBackgroundBrush;

    [ObservableProperty] private bool _isFavorite;

    /// <summary>GitHub #141: the user picked this artist's Deezer account by hand (Search Artist
    /// Info); the Options menu then offers "Use Automatic Artist Info".</summary>
    [ObservableProperty] private bool _hasArtistInfoPick;

    /// <summary>Deezer fan count for the hero ("7,994,069 fans", 09-15); -1 until known.
    /// The cached number paints at once, the weekly re-check swaps in behind it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFans))]
    [NotifyPropertyChangedFor(nameof(FansDisplay))]
    [NotifyPropertyChangedFor(nameof(FansNumber))]
    [NotifyPropertyChangedFor(nameof(HasFactsList))]
    private long _fanCount = -1;
    public bool HasFans => FanCount > 0;
    /// <summary>The number alone, for the Facts list.</summary>
    public string FansNumber => HasFans ? FanCount.ToString("N0", Loc.Instance.Culture) : string.Empty;
    public string FansDisplay => HasFans
        ? Loc.T("ArtistDetail.FansCount", FanCount.ToString("N0", System.Globalization.CultureInfo.CurrentCulture))
        : string.Empty;

    /// <summary>Hero kicker above the name ("HIP HOP"): the artist's most common library
    /// genre tag, else the first MusicBrainz genre once About loads, else hidden.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasGenreKicker))]
    [NotifyPropertyChangedFor(nameof(GenreFact))]
    [NotifyPropertyChangedFor(nameof(HasGenreFact))]
    [NotifyPropertyChangedFor(nameof(HasAboutFacts))]
    [NotifyPropertyChangedFor(nameof(GenreFactLinks))]
    [NotifyPropertyChangedFor(nameof(CanOpenAbout))]
    [NotifyCanExecuteChangedFor(nameof(OpenAboutCommand))]
    private string _genreKicker = string.Empty;
    public bool HasGenreKicker => GenreKicker.Length > 0;

    /// <summary>The kicker's genre as the library tags it ("Hip-Hop"); empty when the kicker
    /// came from MusicBrainz. Only a library genre opens a genre page (GitHub #220).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanOpenKickerGenre))]
    [NotifyPropertyChangedFor(nameof(MainGenre))]
    [NotifyPropertyChangedFor(nameof(HasMainGenre))]
    [NotifyPropertyChangedFor(nameof(HasFactsList))]
    private string _kickerGenre = string.Empty;
    public bool CanOpenKickerGenre => KickerGenre.Length > 0;
    /// <summary>The genre in the Facts list: the library's most common one, else MusicBrainz's first.</summary>
    public string MainGenre => KickerGenre.Length > 0 ? KickerGenre : About?.Genres.FirstOrDefault() ?? string.Empty;
    public bool HasMainGenre => MainGenre.Length > 0;
    /// <summary>Overview › Facts has a line to show (From, Born or Formed, Genre, Fans).</summary>
    public bool HasFactsList => HasCardFacts || HasMainGenre || HasFans;

    /// <summary>Every genre tag on the artist's songs (case-insensitive, as tagged), so a
    /// MusicBrainz genre in the GENRE fact links to the library genre of the same name.</summary>
    private HashSet<string> _libraryGenres = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The GENRE fact as links: each name opens its genre when the library has it.</summary>
    public IReadOnlyList<GenreLink> GenreFactLinks => BuildGenreFactLinks(About, KickerGenre, _libraryGenres);

    internal static IReadOnlyList<GenreLink> BuildGenreFactLinks(ArtistInfo? about, string kickerGenre, HashSet<string> libraryGenres)
    {
        if (about is { HasGenres: true })
        {
            var genres = about.Genres;
            return genres
                .Select((g, i) => new GenreLink(ArtistInfo.Capitalize(g),
                    libraryGenres.TryGetValue(g.Trim(), out var tagged) ? tagged : null,
                    i == genres.Count - 1))
                .ToList();
        }
        if (kickerGenre.Length == 0) return Array.Empty<GenreLink>();
        var title = System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(kickerGenre.ToLowerInvariant());
        return new[] { new GenreLink(title, kickerGenre, true) };
    }

    /// <summary>The About card's GENRE fact: MusicBrainz's genres ("Pop rap · Alternative
    /// pop"), else the library's dominant tag in title case, else nothing.</summary>
    public string GenreFact => About is { HasGenres: true } a
        ? a.GenresDotted
        : System.Globalization.CultureInfo.InvariantCulture.TextInfo.ToTitleCase(GenreKicker.ToLowerInvariant());
    public bool HasGenreFact => GenreFact.Length > 0;

    // ── Tabs: "overview" / "albums" / "singles" / "live" / "compilations" / "songs" / "similar" ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsTabOverview))]
    [NotifyPropertyChangedFor(nameof(IsTabAlbums))]
    [NotifyPropertyChangedFor(nameof(IsTabSingles))]
    [NotifyPropertyChangedFor(nameof(IsTabLive))]
    [NotifyPropertyChangedFor(nameof(IsTabCompilations))]
    [NotifyPropertyChangedFor(nameof(IsTabSongs))]
    [NotifyPropertyChangedFor(nameof(IsTabSimilar))]
    [NotifyPropertyChangedFor(nameof(IsTabMissing))]
    private string _selectedTab = "overview";
    public bool IsTabOverview => SelectedTab == "overview";
    public bool IsTabAlbums => SelectedTab == "albums";
    public bool IsTabSingles => SelectedTab == "singles";
    public bool IsTabLive => SelectedTab == "live";
    public bool IsTabCompilations => SelectedTab == "compilations";
    public bool IsTabSongs => SelectedTab == "songs";
    public bool IsTabSimilar => SelectedTab == "similar";
    /// <summary>Raised after a tab switch so the view can scroll the new tab to its top.</summary>
    public event EventHandler? TabChanged;

    public ObservableCollection<TopSongRow> PopularSongs { get; } = new();
    public ObservableCollection<TopSongRow> FavoriteSongs { get; } = new();
    /// <summary>Every song ranked by play count (Songs tab); filled in slices when the
    /// tab opens so a 500-song catalogue doesn't inflate 500 rows in one layout pass.</summary>
    public BulkObservableCollection<TopSongRow> AllSongs { get; } = new();
    /// <summary>Every release (albums and singles), newest first, narrowed by search.</summary>
    public ObservableCollection<Album> Releases { get; } = new();
    /// <summary>Albums / Singles &amp; EPs tab grids. Filled in slices when their tab opens
    /// (like <see cref="AllSongs"/>, 09-15): the tab panels are hidden until picked, so the
    /// first visit inflated every tile in one layout pass and the tab's fade-in was over
    /// before the frame with the tiles could paint. One row lands with the switch, the
    /// rest arrive a couple of rows per idle turn under the fade. Counts and the
    /// "has any" flags read the full lists, so the header never shows a partial number.</summary>
    public BulkObservableCollection<Album> AlbumReleases { get; } = new();
    public BulkObservableCollection<Album> SingleReleases { get; } = new();
    /// <summary>Live Albums / Compilations tabs (GitHub #122, 2026-10-10): split out of
    /// the Albums tab, filled the same way.</summary>
    public BulkObservableCollection<Album> LiveReleases { get; } = new();
    public BulkObservableCollection<Album> CompilationReleases { get; } = new();
    private List<Album> _tabAlbums = new();
    private List<Album> _tabSingles = new();
    private List<Album> _tabLive = new();
    private List<Album> _tabCompilations = new();
    /// <summary>The lists the tab grids were last filled from (null once cleared).</summary>
    private List<Album>? _albumsFilled;
    private List<Album>? _singlesFilled;
    private List<Album>? _liveFilled;
    private List<Album>? _compilationsFilled;
    /// <summary>Overview rows, one line of tiles each: the Essential Albums (EssentialRow) and the
    /// newest of the others, or every match while searching.</summary>
    public ObservableCollection<Album> OverviewAlbums { get; } = new();
    public ObservableCollection<Album> OverviewSingles { get; } = new();
    public ObservableCollection<Album> OverviewLive { get; } = new();
    public ObservableCollection<Album> OverviewCompilations { get; } = new();
    public ObservableCollection<Album> AppearsOn { get; } = new();
    public ObservableCollection<SimilarArtistRow> SimilarArtists { get; } = new();
    /// <summary>The Overview's Similar Artists row: the first <see cref="MaxOverviewSimilar"/>.</summary>
    public ObservableCollection<SimilarArtistRow> OverviewSimilar { get; } = new();
    public const int MaxOverviewSimilar = 8;
    public bool HasOverviewSimilar => OverviewSimilar.Count > 0;

    public bool HasPopular => PopularSongs.Count > 0;
    public bool HasFavorites => FavoriteSongs.Count > 0;
    public bool HasReleases => Releases.Count > 0;
    public bool HasAlbums => _tabAlbums.Count > 0;
    public bool HasSingles => _tabSingles.Count > 0;
    public bool HasOverviewAlbums => OverviewAlbums.Count > 0;
    public bool HasOverviewSingles => OverviewSingles.Count > 0;
    /// <summary>The Overview's albums row is the most played ones, not every match or every album.</summary>
    public bool IsOverviewEssential => _query.Trim().Length == 0 && !IsOverviewShowingAllReleases;
    public bool HasLive => _tabLive.Count > 0;
    public bool HasCompilations => _tabCompilations.Count > 0;
    public bool HasOverviewLive => OverviewLive.Count > 0;
    public bool HasOverviewCompilations => OverviewCompilations.Count > 0;
    /// <summary>The Live Albums / Compilations tabs only appear for an artist who has any,
    /// searched or not (a search that hides them all leaves the tab with "No releases match").</summary>
    public bool ShowLiveTab => _allReleases.Any(a => a.ReleaseType == ReleaseType.Live);
    public bool ShowCompilationsTab => _allReleases.Any(a => a.ReleaseType == ReleaseType.Compilation);
    public bool HasAppearsOn => AppearsOn.Count > 0;
    public bool HasAllSongs => AllSongs.Count > 0;
    /// <summary>Overview layout: a row alone spans both columns and shows eight tiles.</summary>
    /// <summary>Overview rows are stacked full-width (09-14, tiles at Home size): one row of each.</summary>
    public int OverviewAlbumColumns => GridColumns;
    public int OverviewSingleColumns => GridColumns;
    public int AlbumCount => _tabAlbums.Count;
    public int SingleCount => _tabSingles.Count;
    public int LiveCount => _tabLive.Count;
    public int CompilationCount => _tabCompilations.Count;

    // ── Albums / Singles & EPs tab sort (GitHub #100) ──
    /// <summary>"newest" (the page's order since the redesign), "oldest" or "name". One
    /// setting for both tabs and every artist (<see cref="SettingsViewModel.ArtistReleaseSortMode"/>);
    /// the Overview rows (Essential Albums apart), Latest Release and Appears On stay newest-first.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReleaseSortLabel))]
    private string _releaseSortMode = "newest";
    public string ReleaseSortLabel => ReleaseSortMode switch
    {
        "oldest" => Loc.T("ArtistDetail.SortOldest"),
        "name" => Loc.T("ArtistDetail.SortName"),
        _ => Loc.T("ArtistDetail.SortNewest"),
    };

    partial void OnReleaseSortModeChanged(string value)
    {
        if (_settings != null) _settings.ArtistReleaseSortMode = value;
        if (_allReleases.Count > 0) ApplyLists(); // re-sorts the tab lists; an open grid refills
    }

    [RelayCommand]
    private void SetReleaseSort(string? mode) => ReleaseSortMode = mode is "oldest" or "name" ? mode : "newest";

    // ── Albums tab layout: grid or album carousel (GitHub #149) ──
    /// <summary>True when the Albums tab shows the carousel. One setting for every artist
    /// (<see cref="SettingsViewModel.ArtistAlbumsViewMode"/>), like the sort.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAlbumsGrid))]
    [NotifyPropertyChangedFor(nameof(ShowAlbumsCarousel))]
    [NotifyPropertyChangedFor(nameof(AlbumsViewToggleLabel))]
    private bool _isAlbumsCarousel;

    /// <summary>Tooltip / accessible name of the grid-carousel toggle: what a click switches to.</summary>
    public string AlbumsViewToggleLabel => Loc.T(IsAlbumsCarousel ? "ArtistDetail.ShowGrid" : "ArtistDetail.ShowCarousel");

    public bool ShowAlbumsGrid => HasAlbums && !ShowsCarouselLayout;
    public bool ShowAlbumsCarousel => HasAlbums && ShowsCarouselLayout;

    /// <summary>The Album Carousel built-in feature is on; off hides the toggle and shows the grid.</summary>
    public bool IsCarouselAvailable => _settings?.AlbumCarouselEnabled ?? true;

    private bool ShowsCarouselLayout => IsAlbumsCarousel && IsCarouselAvailable;

    /// <summary>GitHub #259: the release grids (Albums, Singles &amp; EPs, Live Albums, Compilations,
    /// Appears On) stack as Masonry when the Albums page's Masonry setting is on.</summary>
    public bool UseMasonry => _settings?.AlbumGridMasonry ?? false;

    /// <summary>Case style, shared with the Albums page carousel (<see cref="SettingsViewModel.AlbumCarouselStyle"/>).</summary>
    [ObservableProperty] private AlbumCarouselStyle _carouselStyle = AlbumCarouselStyle.Cover;

    /// <summary>The album the carousel last centred (kept while this page lives in history).</summary>
    [ObservableProperty] private Album? _carouselCenterAlbum;

    partial void OnIsAlbumsCarouselChanged(bool value)
    {
        if (_settings != null) _settings.ArtistAlbumsViewMode = value ? "carousel" : "grid";
    }

    [RelayCommand]
    private void ToggleAlbumsView() => IsAlbumsCarousel = !IsAlbumsCarousel;

    // ── Singles & EPs / Live Albums tab layouts: the same grid-or-carousel choice as the
    // Albums tab (Discord 11-24), each tab remembering its own for every artist. ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowSinglesGrid))]
    [NotifyPropertyChangedFor(nameof(ShowSinglesCarousel))]
    [NotifyPropertyChangedFor(nameof(SinglesViewToggleLabel))]
    private bool _isSinglesCarousel;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowLiveGrid))]
    [NotifyPropertyChangedFor(nameof(ShowLiveCarousel))]
    [NotifyPropertyChangedFor(nameof(LiveViewToggleLabel))]
    private bool _isLiveCarousel;

    public string SinglesViewToggleLabel => Loc.T(IsSinglesCarousel ? "ArtistDetail.ShowGrid" : "ArtistDetail.ShowCarousel");
    public string LiveViewToggleLabel => Loc.T(IsLiveCarousel ? "ArtistDetail.ShowGrid" : "ArtistDetail.ShowCarousel");

    public bool ShowSinglesGrid => HasSingles && !(IsSinglesCarousel && IsCarouselAvailable);
    public bool ShowSinglesCarousel => HasSingles && IsSinglesCarousel && IsCarouselAvailable;
    public bool ShowLiveGrid => HasLive && !(IsLiveCarousel && IsCarouselAvailable);
    public bool ShowLiveCarousel => HasLive && IsLiveCarousel && IsCarouselAvailable;

    /// <summary>The single / live album each tab's carousel last centred.</summary>
    [ObservableProperty] private Album? _singlesCarouselCenterAlbum;
    [ObservableProperty] private Album? _liveCarouselCenterAlbum;

    partial void OnIsSinglesCarouselChanged(bool value)
    {
        if (_settings != null) _settings.ArtistSinglesViewMode = value ? "carousel" : "grid";
    }

    partial void OnIsLiveCarouselChanged(bool value)
    {
        if (_settings != null) _settings.ArtistLiveViewMode = value ? "carousel" : "grid";
    }

    [RelayCommand]
    private void ToggleSinglesView() => IsSinglesCarousel = !IsSinglesCarousel;

    [RelayCommand]
    private void ToggleLiveView() => IsLiveCarousel = !IsLiveCarousel;

    /// <summary>Re-reads the shared layout and style (a change made on another page while this
    /// one sat in history applies on the way back).</summary>
    private void AdoptAlbumsView()
    {
        if (_settings == null) return;
        IsAlbumsCarousel = _settings.ArtistAlbumsViewMode == "carousel";
        IsSinglesCarousel = _settings.ArtistSinglesViewMode == "carousel";
        IsLiveCarousel = _settings.ArtistLiveViewMode == "carousel";
        OnPropertyChanged(nameof(IsCarouselAvailable));
        OnPropertyChanged(nameof(ShowAlbumsGrid));
        OnPropertyChanged(nameof(ShowAlbumsCarousel));
        OnPropertyChanged(nameof(ShowSinglesGrid));
        OnPropertyChanged(nameof(ShowSinglesCarousel));
        OnPropertyChanged(nameof(ShowLiveGrid));
        OnPropertyChanged(nameof(ShowLiveCarousel));
        OnPropertyChanged(nameof(UseMasonry));
        OnPropertyChanged(nameof(TileFixedHeight));
        OnPropertyChanged(nameof(TileMinHeight));
        CarouselStyle = AlbumCarouselStyles.Parse(_settings.AlbumCarouselStyle);
    }

    // ── Latest release (by release date, falling back to year) ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasLatestRelease))]
    [NotifyPropertyChangedFor(nameof(LatestReleaseDate))]
    [NotifyPropertyChangedFor(nameof(LatestReleaseKindLine))]
    [NotifyPropertyChangedFor(nameof(LatestReleaseSongsLine))]
    private Album? _latestRelease;
    public bool HasLatestRelease => LatestRelease != null;
    /// <summary>"Feb 8, 2026" when the tag carries a date, else the year.</summary>
    public string LatestReleaseDate => LatestRelease switch
    {
        null => "",
        { HasReleaseDate: true } a => a.FormatReleaseDate(Loc.Instance.Culture, shortMonth: true),
        { Year: > 0 } a => a.Year.ToString(),
        _ => "",
    };
    /// <summary>"Single · 2025"</summary>
    public string LatestReleaseKindLine => LatestRelease == null ? "" : LatestReleaseKindLineFor(LatestRelease);
    /// <summary>"1 song · 2:52"</summary>
    public string LatestReleaseSongsLine => LatestRelease == null ? "" : LatestReleaseSongsLineFor(LatestRelease);

    internal static string LatestReleaseKindLineFor(Album a) => a.ReleaseKindYearLine;

    internal static string LatestReleaseSongsLineFor(Album a)
    {
        var count = Noctis.Localization.Loc.Plural("Count.Songs", a.TrackCount);
        var total = a.TotalDuration > TimeSpan.Zero
            ? a.TotalDuration
            : TimeSpan.FromTicks(a.Tracks?.Sum(t => t.Duration.Ticks) ?? 0);
        if (total <= TimeSpan.Zero) return count;
        var length = total.TotalHours >= 1
            ? $"{(int)total.TotalHours}:{total.Minutes:00}:{total.Seconds:00}"
            : $"{(int)total.TotalMinutes}:{total.Seconds:00}";
        return $"{count} · {length}";
    }

    // ── About ──
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasAbout))]
    [NotifyPropertyChangedFor(nameof(MainGenre))]
    [NotifyPropertyChangedFor(nameof(HasMainGenre))]
    [NotifyPropertyChangedFor(nameof(HasFactsList))]
    [NotifyPropertyChangedFor(nameof(HasAboutFacts))]
    [NotifyPropertyChangedFor(nameof(HasCardFacts))]
    [NotifyPropertyChangedFor(nameof(GenreFact))]
    [NotifyPropertyChangedFor(nameof(HasGenreFact))]
    [NotifyPropertyChangedFor(nameof(GenreFactLinks))]
    [NotifyPropertyChangedFor(nameof(CanOpenAbout))]
    [NotifyCanExecuteChangedFor(nameof(OpenAboutCommand))]
    private ArtistInfo? _about;
    public bool HasAbout => About != null;
    /// <summary>True from page open until the web lookup settles; the card says so instead
    /// of "no biography" (which is only true once the lookup has answered).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoBiography))]
    private bool _isAboutLoading;
    public bool ShowNoBiography => !IsAboutLoading && About is not { HasBio: true };
    partial void OnAboutChanged(ArtistInfo? value) => OnPropertyChanged(nameof(ShowNoBiography));
    /// <summary>FROM / BORN (FORMED) / GENRE, Apple Music style; GENRE alone can come from
    /// the library, so the block shows even before (or without) the web lookup.</summary>
    public bool HasAboutFacts => (About is { } a && (a.HasFrom || a.HasBegin)) || HasGenreFact;
    /// <summary>FROM / BORN (FORMED): the facts the page's About card previews. The genres
    /// and the links are in the About pop-up only (owner 12-06).</summary>
    public bool HasCardFacts => About is { } a && (a.HasFrom || a.HasBegin);
    /// <summary>Set by the view from the text layout: true when the seven-line bio in the card
    /// was actually cut off. "Read more" only shows when there is more to read.</summary>
    [ObservableProperty] private bool _bioOverflows;

    /// <summary>
    /// Owner 11-30: the About card's title (and "Read more") opens the About pop-up over the
    /// blurred page. Only once the lookup has something to show in it: a text, a fact, a link.
    /// While nothing has loaded yet, or the lookup found nothing, the title is a plain title.
    /// </summary>
    public bool CanOpenAbout => About is { } a && (a.HasBio || a.HasLinks || HasAboutFacts);
    /// <summary>The page asks the window to show its About pop-up (MainWindowViewModel).</summary>
    public event EventHandler? AboutRequested;
    [RelayCommand(CanExecute = nameof(CanOpenAbout))]
    private void OpenAbout() => AboutRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Library-side facts for the About card — what no web service knows.</summary>
    [ObservableProperty] private string _mostPlayedTitle = string.Empty;
    [ObservableProperty] private string _inLibrarySince = string.Empty;
    /// <summary>When the artist's first song was added (local time); the tile writes it in the UI
    /// language (LocalDateConverter "yearmonth"), following a language switch.</summary>
    public DateTime? InLibrarySinceDate { get; private set; }
    [ObservableProperty] private int _favoriteCount;
    [ObservableProperty] private int _releaseCount;
    [ObservableProperty] private int _songCount;
    /// <summary>Summed length of every song by the artist in the library ("44h 21m").</summary>
    [ObservableProperty] private string _totalLengthDisplay = string.Empty;
    private TimeSpan? _totalLength; // null until the first load

    /// <summary>The Total length tile again in the current language (a language switch while the
    /// page is up; the view calls it).</summary>
    public void RefreshLocalizedTexts()
    {
        if (_totalLength is { } length) TotalLengthDisplay = Localization.DurationText.HoursMinutes(length);
        OnPropertyChanged(nameof(SongsPageText));
    }
    public bool HasMostPlayed => MostPlayedTitle.Length > 0;
    public bool HasInLibrarySince => InLibrarySince.Length > 0;
    /// <summary>The Overview's "in library since" tile takes the most-played tile's place when
    /// there is none (the tiles are five equal columns).</summary>
    public int InLibrarySinceColumn => HasMostPlayed ? 4 : 3;

    // ── Similar artists ──
    [ObservableProperty] private bool _isSimilarLoading;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowNoSimilar))]
    [NotifyPropertyChangedFor(nameof(ShowOverviewSimilar))]
    private bool _similarLoaded;
    public bool HasSimilar => SimilarArtists.Count > 0;
    public bool ShowNoSimilar => SimilarLoaded && !HasSimilar;

    /// <summary>
    /// The Overview's Similar Artists section folded to its header (Luwi, Discord 10-04:
    /// "visually distracting when one isn't looking for similar artists"). One setting for
    /// every artist page (<see cref="SettingsViewModel.ArtistSimilarExpanded"/>). A folded
    /// section skips the Deezer fetch until it is opened (or the Similar tab is).
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOverviewSimilar))]
    private bool _isOverviewSimilarExpanded = true;

    /// <summary>Shows the section once it has tiles — and, while folded before any fetch,
    /// shows the bare header too: nothing is known yet, and it is the only way to unfold.</summary>
    public bool ShowOverviewSimilar =>
        !IsSimilarHidden && (HasOverviewSimilar || (!IsOverviewSimilarExpanded && !SimilarLoaded && _similar != null));

    /// <summary>
    /// The user turned this artist's similar artists off from the page's menu (12-13): Deezer
    /// keeps some same-name bands on one account ("Amen Corner"), whose list then belongs to the
    /// other band. No section, no tab and no fetch until shown again from the same menu.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowOverviewSimilar))]
    [NotifyPropertyChangedFor(nameof(ShowSimilarTab))]
    [NotifyPropertyChangedFor(nameof(CanHideSimilar))]
    [NotifyPropertyChangedFor(nameof(CanShowSimilar))]
    private bool _isSimilarHidden;

    public bool ShowSimilarTab => !IsSimilarHidden;
    public bool CanHideSimilar => _similar != null && !IsSimilarHidden;
    public bool CanShowSimilar => _similar != null && IsSimilarHidden;

    [RelayCommand]
    private void HideSimilarArtists()
    {
        if (_similar == null || IsSimilarHidden) return;
        _similar.SetHidden(Artist.Id, true);
        _similarGeneration++; // a fetch in flight lands nowhere
        _similarRequested = false;
        SimilarArtists.Clear();
        OverviewSimilar.Clear();
        OnPropertyChanged(nameof(HasSimilar));
        OnPropertyChanged(nameof(HasOverviewSimilar));
        IsSimilarLoading = false;
        SimilarLoaded = false;
        IsSimilarHidden = true;
        if (IsTabSimilar) SelectedTab = "overview";
    }

    [RelayCommand]
    private void ShowSimilarArtists()
    {
        if (_similar == null || !IsSimilarHidden) return;
        _similar.SetHidden(Artist.Id, false);
        IsSimilarHidden = false;
        if (IsOverviewSimilarExpanded) _ = LoadSimilarAsync();
    }

    partial void OnIsOverviewSimilarExpandedChanged(bool value)
    {
        if (_settings != null) _settings.ArtistSimilarExpanded = value;
        if (value) _ = LoadSimilarAsync();
    }

    [RelayCommand]
    private void ToggleSimilarSection() => IsOverviewSimilarExpanded = !IsOverviewSimilarExpanded;

    /// <summary>
    /// The Overview lists every album, EP, single, live album and compilation instead of one
    /// row of each (Discord 12-08, jfoifs: a large collection gets "lost" behind See All).
    /// One setting for every artist page (<see cref="SettingsViewModel.ArtistOverviewShowAllReleases"/>);
    /// the ⋯ menu flips it.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAllReleasesHeader))]
    private bool _isOverviewShowingAllReleases;

    public string ShowAllReleasesHeader => IsOverviewShowingAllReleases
        ? Loc.T("ArtistDetail.ShowFewerReleases")
        : Loc.T("ArtistDetail.ShowAllReleases");

    partial void OnIsOverviewShowingAllReleasesChanged(bool value)
    {
        if (_settings != null) _settings.ArtistOverviewShowAllReleases = value;
        if (_allReleases.Count > 0) ApplyLists();
    }

    [RelayCommand]
    private void ToggleShowAllReleases() => IsOverviewShowingAllReleases = !IsOverviewShowingAllReleases;

    // ── Tile sizing ──
    private const double TileLabelHeight = 64;
    [ObservableProperty] private double _tileArtworkSize = 184;
    public double TileHeight => TileArtworkSize + TileLabelHeight;
    /// <summary>The tiles' fixed height in the row grids; Masonry cards size to their caption
    /// (NaN / 0, GitHub #259). The Overview rows share the template.</summary>
    public double TileFixedHeight => UseMasonry ? double.NaN : TileHeight;
    public double TileMinHeight => UseMasonry ? 0 : TileHeight;
    /// <summary>A Not in Library tile: one more line under the caption ("Not in your library").</summary>
    public double MissingTileHeight => TileHeight + MissingNoteHeight;
    private const double MissingNoteHeight = 16;
    partial void OnTileArtworkSizeChanged(double value)
    {
        OnPropertyChanged(nameof(TileHeight));
        OnPropertyChanged(nameof(MissingTileHeight));
        OnPropertyChanged(nameof(TileFixedHeight));
        OnPropertyChanged(nameof(TileMinHeight));
    }

    public event EventHandler? BackRequested;
    public event EventHandler<Album>? AlbumOpened;
    /// <summary>A Similar Artists tile for an artist in the library: open their page.</summary>
    public event EventHandler<string>? ArtistOpened;
    public event EventHandler<Track>? SearchLyricsRequested;
    /// <summary>A genre link (hero kicker or GENRE fact) was clicked: open that genre (GitHub #220).</summary>
    public event EventHandler<string>? GenreOpened;

    public ArtistDetailViewModel(
        string artistName,
        ILibraryService library,
        PlayerViewModel player,
        LibraryAlbumsViewModel? libraryAlbumsVm = null,
        LibraryArtistsViewModel? artistsVm = null,
        ArtistImageService? images = null,
        SidebarViewModel? sidebar = null,
        ArtistInfoService? info = null,
        SimilarArtistsService? similar = null,
        SettingsViewModel? settings = null,
        ArtistDiscographyService? discography = null,
        WishlistService? wishlist = null)
    {
        ArtistName = (artistName ?? string.Empty).Trim();
        _settings = settings;
        ReleaseSortMode = settings?.ArtistReleaseSortMode ?? "newest";
        SongSortMode = NormalizeSongSort(settings?.ArtistSongSortMode);
        _library = library;
        _player = player;
        LibraryAlbumsVm = libraryAlbumsVm;
        _artistsVm = artistsVm;
        _images = images;
        _sidebar = sidebar;
        _info = info;
        _similar = similar;
        InitDiscography(discography, wishlist); // Not in Library tab (GitHub #277)
        IsOverviewSimilarExpanded = settings?.ArtistSimilarExpanded ?? true;
        IsOverviewShowingAllReleases = settings?.ArtistOverviewShowAllReleases ?? false;
        AdoptAlbumsView();

        Artist = library.Artists.FirstOrDefault(a => string.Equals(a.Name, ArtistName, StringComparison.OrdinalIgnoreCase))
                 ?? new Artist { Id = LibraryService.ComputeArtistId(ArtistName), Name = ArtistName };
        IsFavorite = _artistsVm?.IsFavoriteArtist(ArtistName) ?? false;
        HasArtistInfoPick = _images?.GetPinnedDeezerId(Artist.Id) != null;
        IsSimilarHidden = _similar?.IsHidden(Artist.Id) ?? false;

        Rebuild();
        ResolveImage();
        _ = LoadFansAsync();
        _ = LoadAboutAsync();
        // The Overview carries a Similar Artists row, so load on open — unless it is folded.
        if (IsOverviewSimilarExpanded) _ = LoadSimilarAsync();
        // Settings › Artwork › Artist videos: the page is on screen from construction.
        WatchArtistVideoSettings();
        StartArtistVideo();
        // Apple Music's picture and wide header image (owner 12-05), after the video lookup,
        // whose page read it then reuses.
        AppleHeaderTask = LoadAppleHeaderAsync();
        // Settings › Artwork › Artist Logos / Picture / Page Colour (Discord 12-15): the other
        // services' wide image where Apple has none, after Apple's header.
        WatchArtistArtSettings();
        StartExternalWide();

        // A scan's progressive fill publishes only the tracks found SO FAR every 1.5 s, so
        // rebuilding on it shrank the lists mid-scan and re-ran Classify each time; the
        // authoritative publish follows with IsPublishingPartial false (checked at raise
        // time, as on the album page). A page kept in history stays subscribed, so it
        // only marks itself stale and catches up once it is current again (IsActive).
        _libraryUpdatedHandler = (_, _) =>
        {
            if (_library.IsPublishingPartial) return;
            Dispatcher.UIThread.Post(() => UiStallWatchdog.Time("ArtistPageRefresh", OnLibraryUpdated));
        };
        _library.LibraryUpdated += _libraryUpdatedHandler;
        // Hearts on the rows bind Track.IsFavorite; the Top Favorites section itself
        // must follow the set, so re-derive the lists when favourites change anywhere.
        _favoritesChangedHandler = (_, _) => Dispatcher.UIThread.Post(ApplyLists);
        _library.FavoritesChanged += _favoritesChangedHandler;
        if (_images != null) _images.CacheCleared += OnArtworkCacheCleared;
        // Top Songs and Most Played rank by plays, and a counted play raises no LibraryUpdated:
        // re-rank once the song is over (FinishedPlays), like Songs sorted by Plays.
        _finishedPlays = new FinishedPlays(player, finished =>
        {
            if (finished.Any(t => _allSongs.Any(s => s.Id == t.Id))) OnLibraryUpdated();
            return true;
        });
    }

    private readonly FinishedPlays _finishedPlays;

    // ── Data ──

    /// <summary>Pure classification shared with the tests: releases / appears-on / songs.
    /// Releases are newest-first by release date (tag date, else year).</summary>
    internal static (List<Album> Releases, List<Album> AppearsOn, List<Track> Songs) Classify(
        IReadOnlyList<Album> allAlbums, string artistName)
    {
        // Parsed once: this walks every track of the library (twice).
        var nameTokens = Track.ParseArtistTokens(artistName);
        bool Credits(string? field) => LibraryAlbumsViewModel.ContainsArtistToken(field, artistName, nameTokens);

        var releases = allAlbums
            .Where(a => Credits(a.Artist))
            .OrderByDescending(ReleaseSortDate)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var releaseIds = releases.Select(a => a.Id).ToHashSet();

        var appearsOn = allAlbums
            .Where(a => !releaseIds.Contains(a.Id)
                        && a.Tracks.Any(t => Credits(t.Artist)))
            .OrderByDescending(ReleaseSortDate)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var songs = allAlbums
            .SelectMany(a => a.Tracks)
            .Where(t => Credits(t.Artist))
            .GroupBy(t => t.Id).Select(g => g.First())
            .ToList();

        return (releases, appearsOn, songs);
    }

    /// <summary>The date a release sorts by: the first track's parseable release-date tag,
    /// else January 1 of the year, else the epoch (untagged sinks to the bottom).</summary>
    internal static DateTime ReleaseSortDate(Album album)
    {
        var tagged = album.Tracks?.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.ReleaseDate))?.ReleaseDate
            ?? (album.IsLinkedOnly ? album.LinkedRelease!.ReleaseDate : null);
        if (Track.TryParseReleaseDate(tagged, out var date)) return date;
        if (album.Year is > 0 and < 10000) return new DateTime(album.Year, 1, 1);
        return DateTime.MinValue;
    }

    /// <summary>Popular = play count desc, then title. Capped at <paramref name="cap"/>;
    /// pass 0 for no cap (a search must surface a song ranked 40th).</summary>
    internal static List<TopSongRow> RankPopular(IEnumerable<Track> songs, string query, int cap)
    {
        // Title phrase as before; the library search syntax (GitHub #107) answers tags
        // ("album:x") and phrases no title holds ("remix 2019"). This list is ordered by
        // plays, not relevance, so a phrase hit must not be buried under looser word
        // matches ("song 2" would pull in "Song 02", "Song 12", ...).
        var parsed = SearchQuery.Parse(query);
        var list = songs as IReadOnlyCollection<Track> ?? songs.ToList();
        var matched = parsed.HasFieldTerms
            ? list.Where(parsed.Matches).ToList()
            : list.Where(t => SearchText.Matches(t.Title, query)).ToList();
        if (matched.Count == 0 && !parsed.HasFieldTerms)
            matched = list.Where(parsed.Matches).ToList();
        var ranked = matched
            .OrderByDescending(t => t.PlayCount)
            .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase);
        var capped = cap > 0 ? ranked.Take(cap) : ranked;
        return capped.Select((t, i) => new TopSongRow { Track = t, Rank = i + 1 }).ToList();
    }

    /// <summary>The most common non-empty genre tag across the artist's songs, upper-cased
    /// for the hero kicker; ties break alphabetically. Null when nothing is tagged.</summary>
    internal static string? DominantGenre(IEnumerable<Track> songs) => DominantGenreName(songs)?.ToUpperInvariant();

    /// <summary><see cref="DominantGenre"/> as tagged (the first spelling met), for opening the genre.</summary>
    internal static string? DominantGenreName(IEnumerable<Track> songs)
    {
        // Each genre of a multi-genre song counts (GitHub #123 follow-up).
        var top = songs
            .SelectMany(t => Track.SplitGenres(t.Genre))
            .GroupBy(g => g, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        return top?.Key;
    }

    /// <summary>Splits releases into the Albums tab (anything that is not a single, EP, live
    /// album or compilation), the Singles &amp; EPs tab, and the Live Albums / Compilations
    /// tabs (GitHub #122, 2026-10-10; they sat in the Albums tab before).</summary>
    internal static IEnumerable<Album> FilterReleases(IEnumerable<Album> releases, string filter) => filter switch
    {
        "albums" => releases.Where(a => a.ReleaseType is not (ReleaseType.Single or ReleaseType.EP or ReleaseType.Live or ReleaseType.Compilation)),
        "singles" => releases.Where(a => a.ReleaseType is ReleaseType.Single or ReleaseType.EP),
        "live" => releases.Where(a => a.ReleaseType == ReleaseType.Live),
        "compilations" => releases.Where(a => a.ReleaseType == ReleaseType.Compilation),
        _ => releases,
    };

    /// <summary>Tab grid order (GitHub #100) over releases already newest-first from
    /// <see cref="Classify"/>: "oldest" = release date ascending with undated releases last
    /// (not first), ties by name; "name" = A–Z, ties newest first; anything else keeps
    /// newest-first.</summary>
    internal static List<Album> SortReleases(IEnumerable<Album> releases, string? mode)
    {
        static DateTime OldestKey(Album a)
        {
            var date = ReleaseSortDate(a);
            return date == DateTime.MinValue ? DateTime.MaxValue : date;
        }
        return mode switch
        {
            "oldest" => releases.OrderBy(OldestKey).ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            "name" => releases.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ThenByDescending(ReleaseSortDate).ToList(),
            _ => releases.ToList(),
        };
    }

    /// <summary>An album answers a search when its name or any of its track titles matches,
    /// accent- and punctuation-insensitively ("ultimo" finds "EL ÚLTIMO TOUR DEL MUNDO"),
    /// or when one of its tracks satisfies the library search syntax (GitHub #107).</summary>
    internal static bool AlbumMatches(Album album, string query)
    {
        if (string.IsNullOrWhiteSpace(query)) return true;
        var parsed = SearchQuery.Parse(query);
        if (!parsed.HasFieldTerms &&
            (SearchText.Matches(album.Name, query) || album.Tracks.Any(t => SearchText.Matches(t.Title, query))))
            return true;
        return album.Tracks.Any(parsed.Matches);
    }

    /// <summary>Overview row contents: the newest <paramref name="cap"/> (0 = all).</summary>
    /// <summary>
    /// Overview › Essential Albums (owner 12-17, design A): the most played albums, the newest
    /// first among equals (<paramref name="albums"/> is newest first). One edition of an album
    /// each; the other editions only fill places that would stay empty.
    /// </summary>
    internal static List<Album> EssentialRow(IReadOnlyList<Album> albums, int cap)
    {
        var ranked = albums.OrderByDescending(a => a.Tracks?.Sum(t => t.PlayCount) ?? 0).ToList();
        var titles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var first = ranked.Where(a => titles.Add(AlbumTitle.NormalizeForEdition(a.Name))).ToList();
        return first.Concat(ranked.Except(first)).Take(cap).ToList();
    }

    internal static List<Album> OverviewRow(IReadOnlyList<Album> releases, int cap)
        => cap > 0 ? releases.Take(cap).ToList() : releases.ToList();

    /// <summary>
    /// Set by MainWindowViewModel as the page becomes (or stops being) the current view.
    /// True from construction: the page is shown as soon as it is built.
    /// </summary>
    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value) return;
            _isActive = value;
            if (value && _rebuildPending)
            {
                _rebuildPending = false;
                Rebuild();
            }
            if (value && _portraitsPending)
            {
                _portraitsPending = false;
                ReloadPortraits();
            }
            // The tab sort is shared by every artist page: a pick made on another page
            // while this one sat in history applies on the way back.
            if (value && _settings != null)
            {
                ReleaseSortMode = _settings.ArtistReleaseSortMode;
                SongSortMode = NormalizeSongSort(_settings.ArtistSongSortMode);
            }
            if (value && _settings != null) IsOverviewSimilarExpanded = _settings.ArtistSimilarExpanded;
            if (value && _settings != null) IsOverviewShowingAllReleases = _settings.ArtistOverviewShowAllReleases;
            if (value) AdoptAlbumsView();
            // The hero's video plays only on the page on screen.
            if (value) StartArtistVideo();
            else StopArtistVideo();
        }
    }

    private bool _isActive = true;
    private bool _rebuildPending;

    private void OnLibraryUpdated()
    {
        if (!_isActive)
        {
            _rebuildPending = true;
            return;
        }
        Rebuild();
    }

    private void Rebuild()
    {
        var (releases, appearsOn, songs) = Classify(_library.Albums, ArtistName);
        _allReleases = releases;
        _allAppearsOn = appearsOn;
        _allSongs = songs;

        LatestRelease = releases.FirstOrDefault();
        var total = TimeSpan.FromTicks(songs.Sum(t => t.Duration.Ticks));
        ReleaseCount = releases.Count;
        SongCount = songs.Count;
        _totalLength = total;
        // In the UI language ("52h 10m", "52 Std. 10 Min."); English in every language before 11-30,
        // and "42m" below an hour where the album and playlist headers say "42 min".
        TotalLengthDisplay = Localization.DurationText.HoursMinutes(total);
        _libraryGenres = new HashSet<string>(songs.SelectMany(t => Track.SplitGenres(t.Genre)), StringComparer.OrdinalIgnoreCase);
        KickerGenre = DominantGenreName(songs) ?? string.Empty;
        GenreKicker = KickerGenre.ToUpperInvariant() is { Length: > 0 } kicker
            ? kicker
            : (About?.Genres.FirstOrDefault() ?? string.Empty).ToUpperInvariant();
        OnPropertyChanged(nameof(GenreFactLinks));

        // Library-side About facts.
        var mostPlayed = songs.OrderByDescending(t => t.PlayCount).FirstOrDefault();
        MostPlayedTitle = mostPlayed is { PlayCount: > 0 } ? mostPlayed.Title : string.Empty;
        InLibrarySinceDate = songs.Count > 0 ? songs.Min(t => t.DateAdded).ToLocalTime() : null;
        InLibrarySince = InLibrarySinceDate is { } since ? LocalDateFormat.YearMonth(since, Loc.Instance.Culture) : string.Empty;
        OnPropertyChanged(nameof(InLibrarySinceDate));
        OnPropertyChanged(nameof(HasMostPlayed));
        OnPropertyChanged(nameof(HasInLibrarySince));
        OnPropertyChanged(nameof(InLibrarySinceColumn));

        ApplyLists();
        OnPropertyChanged(nameof(CanUseAlbumCover));
        if (string.IsNullOrEmpty(ImagePath))
            HeroArtPath = LatestRelease?.ArtworkPath;
        // A library rescan can add or drop artists the Similar tab marks "in your library".
        if (SimilarLoaded) RefreshSimilarLibraryFlags();
        // An album that arrives leaves the Not in Library tab, from the list already loaded.
        if (_deezerReleases != null) RefilterMissing();
    }

    /// <summary>Same albums in the same order (reference equality: Album objects are stable).</summary>
    internal static bool SameAlbums(IList<Album> current, IList<Album> next)
        => current.Count == next.Count && current.Zip(next).All(p => ReferenceEquals(p.First, p.Second));

    /// <summary>A row's place in a list: a re-read file is a new Track object with the same id.</summary>
    private static (Guid, int) RowKey(TopSongRow r) => (r.Track.Id, r.Rank);

    /// <summary>Same tracks at the same ranks: TopSongRow is rebuilt per pass, so compare what it shows.</summary>
    internal static bool SameRows(IList<TopSongRow> current, IList<TopSongRow> next)
        => current.Count == next.Count &&
           current.Zip(next).All(p => ReferenceEquals(p.First.Track, p.Second.Track) && p.First.Rank == p.Second.Rank
               && ReferenceEquals(p.First.GroupAlbum, p.Second.GroupAlbum));

    private static void ReplaceAlbums(ObservableCollection<Album> target, IList<Album> next)
    {
        if (SameAlbums(target, next)) return;
        // A rebuild hands out new Album objects for the same releases (GitHub #223): swap them
        // in place, or the section empties for a moment and the page scrolls to the top.
        if (InPlaceUpdate.TryReplace(target, next, a => a.Id)) return;
        target.Clear();
        foreach (var a in next) target.Add(a);
    }

    private static void ReplaceRows(ObservableCollection<TopSongRow> target, IList<TopSongRow> next)
    {
        if (SameRows(target, next)) return;
        if (InPlaceUpdate.TryReplace(target, next, RowKey)) return;
        target.Clear();
        foreach (var r in next) target.Add(r);
    }

    private void ApplyLists()
    {
        var q = _query.Trim();
        var searching = q.Length > 0;
        var favorites = _allSongs.Where(t => t.IsFavorite).ToList();
        FavoriteCount = favorites.Count;

        // Every list is replaced only when its content changed (09-14). LibraryUpdated
        // fires on each play-count save and FavoritesChanged on every heart, and the
        // unconditional Clear+Add tore down every row and tile each time: the row under
        // the pointer flickered, and a track menu whose owner row left the tree was
        // closed by Avalonia and could not re-open (same root cause as Home, 09-13).
        ReplaceRows(FavoriteSongs, RankPopular(favorites, q, searching ? 0 : MaxFavorites));
        ReplaceRows(PopularSongs, RankPopular(_allSongs, q, searching ? 0 : PopularRows * PopularColumns));

        var matching = _allReleases.Where(a => AlbumMatches(a, q)).ToList();
        var albums = FilterReleases(matching, "albums").ToList();
        var singles = FilterReleases(matching, "singles").ToList();
        var live = FilterReleases(matching, "live").ToList();
        var compilations = FilterReleases(matching, "compilations").ToList();

        ReplaceAlbums(Releases, matching);
        _tabAlbums = SortReleases(albums, ReleaseSortMode);
        _tabSingles = SortReleases(singles, ReleaseSortMode);
        _tabLive = SortReleases(live, ReleaseSortMode);
        _tabCompilations = SortReleases(compilations, ReleaseSortMode);
        if (IsTabAlbums) FillTabAlbums();
        else { _albumsFilled = null; ++_albumsGeneration; if (AlbumReleases.Count > 0) AlbumReleases.ReplaceAll(Array.Empty<Album>()); }
        if (IsTabSingles) FillTabSingles();
        else { _singlesFilled = null; ++_singlesGeneration; if (SingleReleases.Count > 0) SingleReleases.ReplaceAll(Array.Empty<Album>()); }
        if (IsTabLive) FillTabLive();
        else { _liveFilled = null; ++_liveGeneration; if (LiveReleases.Count > 0) LiveReleases.ReplaceAll(Array.Empty<Album>()); }
        if (IsTabCompilations) FillTabCompilations();
        else { _compilationsFilled = null; ++_compilationsGeneration; if (CompilationReleases.Count > 0) CompilationReleases.ReplaceAll(Array.Empty<Album>()); }

        // One full-width row of each on the Overview: the newest GridColumns releases (all of
        // them while searching, or with Show All Releases on).
        var albumCap = searching || IsOverviewShowingAllReleases ? 0 : GridColumns;
        var singleCap = albumCap;
        ReplaceAlbums(OverviewAlbums, albumCap > 0 ? EssentialRow(albums, albumCap) : OverviewRow(albums, 0));
        OnPropertyChanged(nameof(IsOverviewEssential));
        ReplaceAlbums(OverviewSingles, OverviewRow(singles, singleCap).ToList());
        ReplaceAlbums(OverviewLive, OverviewRow(live, singleCap).ToList());
        ReplaceAlbums(OverviewCompilations, OverviewRow(compilations, singleCap).ToList());

        ReplaceAlbums(AppearsOn, _allAppearsOn.Where(a => AlbumMatches(a, q)).ToList());

        if (IsTabSongs) FillAllSongs();
        else { _allSongsRanking = null; ++_songsGeneration; if (AllSongs.Count > 0) AllSongs.ReplaceAll(Array.Empty<TopSongRow>()); OnPropertyChanged(nameof(HasAllSongs)); }

        OnPropertyChanged(nameof(HasPopular));
        OnPropertyChanged(nameof(HasFavorites));
        OnPropertyChanged(nameof(HasReleases));
        OnPropertyChanged(nameof(HasAlbums));
        OnPropertyChanged(nameof(ShowAlbumsGrid));
        OnPropertyChanged(nameof(ShowAlbumsCarousel));
        OnPropertyChanged(nameof(HasSingles));
        OnPropertyChanged(nameof(ShowSinglesGrid));
        OnPropertyChanged(nameof(ShowSinglesCarousel));
        OnPropertyChanged(nameof(HasOverviewAlbums));
        OnPropertyChanged(nameof(HasOverviewSingles));
        OnPropertyChanged(nameof(HasLive));
        OnPropertyChanged(nameof(ShowLiveGrid));
        OnPropertyChanged(nameof(ShowLiveCarousel));
        OnPropertyChanged(nameof(HasCompilations));
        OnPropertyChanged(nameof(HasOverviewLive));
        OnPropertyChanged(nameof(HasOverviewCompilations));
        OnPropertyChanged(nameof(ShowLiveTab));
        OnPropertyChanged(nameof(ShowCompilationsTab));
        OnPropertyChanged(nameof(HasAppearsOn));
        OnPropertyChanged(nameof(OverviewAlbumColumns));
        OnPropertyChanged(nameof(OverviewSingleColumns));
        OnPropertyChanged(nameof(AlbumCount));
        OnPropertyChanged(nameof(SingleCount));
        OnPropertyChanged(nameof(LiveCount));
        OnPropertyChanged(nameof(CompilationCount));

        // A rescan that drops the artist's last live album / compilation hides its tab;
        // don't leave the page on a tab with no button.
        if ((IsTabLive && !ShowLiveTab) || (IsTabCompilations && !ShowCompilationsTab))
            SelectedTab = "overview";
    }

    // ── Songs tab: order and filter (owner 12-17, design B) ──

    /// <summary>"plays" (the page's order until then), "newest", "added", "title" or "album". One
    /// setting for every artist (<see cref="SettingsViewModel.ArtistSongSortMode"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SongSortLabel))]
    private string _songSortMode = "plays";

    public string SongSortLabel => Loc.T(SongSortMode switch
    {
        "newest" => "ArtistDetail.SortNewest",
        "added" => "Main.RecentlyAdded",
        "title" => "Main.TitleZ",
        "album" => "Main.Album",
        _ => "Main.MostPlayed",
    });

    partial void OnSongSortModeChanged(string value)
    {
        if (_settings != null) _settings.ArtistSongSortMode = value;
        _songsPage = 0;
        if (IsTabSongs) FillAllSongs();
        else NotifySongsPage();
    }

    [RelayCommand]
    private void SetSongSort(string? mode) => SongSortMode = NormalizeSongSort(mode);

    private static string NormalizeSongSort(string? mode) => mode is "newest" or "added" or "title" or "album" ? mode : "plays";

    /// <summary>The Songs tab's own filter box; narrows the list on top of the page's search.</summary>
    [ObservableProperty] private string _songFilter = string.Empty;
    partial void OnSongFilterChanged(string value)
    {
        _songsPage = 0;
        if (IsTabSongs) FillAllSongs();
        else NotifySongsPage();
    }

    private List<TopSongRow> SongRows()
    {
        var rows = RankPopular(_allSongs, _query.Trim(), 0);
        if (SongFilter.Trim() is { Length: > 0 } filter)
            rows = RankPopular(rows.Select(r => r.Track).ToList(), filter, 0);
        return SortSongRows(rows, SongSortMode, _allReleases.Concat(_allAppearsOn));
    }

    /// <summary>Orders the ranked <paramref name="rows"/>; the number shown is the place in the
    /// list. By album: the releases' own order, songs by disc and track with their track numbers,
    /// the first of each carrying its album; songs of no listed album last.</summary>
    internal static List<TopSongRow> SortSongRows(List<TopSongRow> rows, string mode, IEnumerable<Album> albums)
    {
        if (mode == "plays") return rows;
        var songs = rows.Select(r => r.Track);
        if (mode != "album")
        {
            songs = mode switch
            {
                "newest" => songs.OrderByDescending(t => t.DisplayYear)
                    .ThenByDescending(t => t.ReleaseDate ?? string.Empty, StringComparer.Ordinal)
                    .ThenBy(t => t.Album, StringComparer.CurrentCultureIgnoreCase)
                    .ThenBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber),
                "added" => songs.OrderByDescending(t => t.DateAdded),
                _ => songs.OrderBy(t => t.Title, StringComparer.CurrentCultureIgnoreCase),
            };
            return songs.Select((t, i) => new TopSongRow { Track = t, Rank = i + 1 }).ToList();
        }

        var place = new Dictionary<Guid, (int Index, Album Album)>();
        foreach (var album in albums) place.TryAdd(album.Id, (place.Count, album));
        var result = new List<TopSongRow>(rows.Count);
        foreach (var group in songs.GroupBy(t => t.AlbumId)
                     .OrderBy(g => place.TryGetValue(g.Key, out var p) ? p.Index : int.MaxValue))
        {
            var first = true;
            var number = 0;
            foreach (var t in group.OrderBy(t => t.DiscNumber <= 0 ? 1 : t.DiscNumber).ThenBy(t => t.TrackNumber))
            {
                number++;
                result.Add(new TopSongRow
                {
                    Track = t,
                    Rank = t.TrackNumber > 0 ? t.TrackNumber : number,
                    GroupAlbum = first && place.TryGetValue(group.Key, out var p) ? p.Album : null,
                });
                first = false;
            }
        }
        return result;
    }

    /// <summary>The ranking the Songs list was last filled from (null once cleared).</summary>
    private List<TopSongRow>? _allSongsRanking;

    /// <summary>Songs tab: the full ranking (sorted and filtered), of which <see cref="AllSongs"/>
    /// holds the page on show. Skipped when the ranking is the one already filled or in flight: a
    /// heart (FavoritesChanged) or a play-count save (LibraryUpdated) used to reset every row of
    /// the list each time, which stalled the page and tore down the row under the pointer or under
    /// an open menu. A sort, a filter or a search starts at the first page (their handlers reset
    /// it); a library change keeps the page, as far as there still is one.</summary>
    private void FillAllSongs()
    {
        var rows = SongRows();
        if (_allSongsRanking == null || !SameRows(_allSongsRanking, rows)) _allSongsRanking = rows;
        ShowSongsPage();
    }

    // ── Songs tab: pages of SongsPageSize (owner 12-17: "like 50 per tab") ──

    /// <summary>Songs on one page of the Songs tab.</summary>
    public const int SongsPageSize = 50;

    /// <summary>The page on show, from 0.</summary>
    private int _songsPage;

    public int SongsPage => _songsPage;
    /// <summary>Songs in the sorted, filtered list (every page).</summary>
    public int SongsTotal => _allSongsRanking?.Count ?? 0;
    public int SongsPageCount => Math.Max(1, (SongsTotal + SongsPageSize - 1) / SongsPageSize);
    /// <summary>The pager shows only when there is more than one page.</summary>
    public bool HasSongsPages => SongsTotal > SongsPageSize;
    public bool CanShowPreviousSongsPage => _songsPage > 0;
    public bool CanShowNextSongsPage => _songsPage < SongsPageCount - 1;
    /// <summary>"51–100 of 228".</summary>
    public string SongsPageText => SongsTotal == 0
        ? string.Empty
        : Loc.T("ArtistDetail.SongsPageRange",
            (_songsPage * SongsPageSize + 1).ToString("N0", Loc.Instance.Culture),
            Math.Min(SongsTotal, (_songsPage + 1) * SongsPageSize).ToString("N0", Loc.Instance.Culture),
            SongsTotal.ToString("N0", Loc.Instance.Culture));

    /// <summary>Another page came up (not a refill of the same one): the view brings the list's top
    /// into view.</summary>
    public event EventHandler? SongsPageChanged;

    [RelayCommand(CanExecute = nameof(CanShowPreviousSongsPage))]
    private void PreviousSongsPage() => ShowSongsPage(_songsPage - 1);

    [RelayCommand(CanExecute = nameof(CanShowNextSongsPage))]
    private void NextSongsPage() => ShowSongsPage(_songsPage + 1);

    /// <summary>Puts page <paramref name="page"/> (default: the current one, kept in range) of the
    /// ranking into <see cref="AllSongs"/>. Rows keep their place in the whole list as their number.</summary>
    internal void ShowSongsPage(int? page = null)
    {
        var rows = _allSongsRanking ?? new List<TopSongRow>();
        var before = _songsPage;
        _songsPage = Math.Clamp(page ?? _songsPage, 0, Math.Max(0, (rows.Count + SongsPageSize - 1) / SongsPageSize - 1));
        var slice = rows.Skip(_songsPage * SongsPageSize).Take(SongsPageSize).ToList();
        if (!SameRows(AllSongs, slice) && !InPlaceUpdate.TryReplace(AllSongs, slice, RowKey))
        {
            var generation = ++_songsGeneration;
            StreamingFill.Into(AllSongs, slice, generation, () => _songsGeneration, first: 30, chunk: 40);
        }
        OnPropertyChanged(nameof(HasAllSongs));
        NotifySongsPage();
        if (page != null && _songsPage != before) SongsPageChanged?.Invoke(this, EventArgs.Empty);
    }

    private void NotifySongsPage()
    {
        OnPropertyChanged(nameof(SongsPage));
        OnPropertyChanged(nameof(SongsTotal));
        OnPropertyChanged(nameof(SongsPageCount));
        OnPropertyChanged(nameof(HasSongsPages));
        OnPropertyChanged(nameof(SongsPageText));
        OnPropertyChanged(nameof(CanShowPreviousSongsPage));
        OnPropertyChanged(nameof(CanShowNextSongsPage));
        PreviousSongsPageCommand.NotifyCanExecuteChanged();
        NextSongsPageCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Tiles per slice for the tab grids: one row with the switch, two rows per idle turn.</summary>
    private int TabGridFirstSlice => Math.Max(1, GridColumns);
    private int TabGridSlice => Math.Max(1, GridColumns * 2);

    private void FillTabAlbums()
    {
        if (_albumsFilled != null && SameAlbums(_albumsFilled, _tabAlbums)) return;
        if (_albumsFilled != null && InPlaceUpdate.TryReplace(AlbumReleases, _tabAlbums, x => x.Id))
        {
            _albumsFilled = _tabAlbums;
            return;
        }
        _albumsFilled = _tabAlbums;
        var generation = ++_albumsGeneration;
        StreamingFill.Into(AlbumReleases, _tabAlbums, generation, () => _albumsGeneration, first: TabGridFirstSlice, chunk: TabGridSlice);
    }

    private void FillTabSingles()
    {
        if (_singlesFilled != null && SameAlbums(_singlesFilled, _tabSingles)) return;
        if (_singlesFilled != null && InPlaceUpdate.TryReplace(SingleReleases, _tabSingles, x => x.Id))
        {
            _singlesFilled = _tabSingles;
            return;
        }
        _singlesFilled = _tabSingles;
        var generation = ++_singlesGeneration;
        StreamingFill.Into(SingleReleases, _tabSingles, generation, () => _singlesGeneration, first: TabGridFirstSlice, chunk: TabGridSlice);
    }

    private void FillTabLive()
    {
        if (_liveFilled != null && SameAlbums(_liveFilled, _tabLive)) return;
        if (_liveFilled != null && InPlaceUpdate.TryReplace(LiveReleases, _tabLive, x => x.Id))
        {
            _liveFilled = _tabLive;
            return;
        }
        _liveFilled = _tabLive;
        var generation = ++_liveGeneration;
        StreamingFill.Into(LiveReleases, _tabLive, generation, () => _liveGeneration, first: TabGridFirstSlice, chunk: TabGridSlice);
    }

    private void FillTabCompilations()
    {
        if (_compilationsFilled != null && SameAlbums(_compilationsFilled, _tabCompilations)) return;
        if (_compilationsFilled != null && InPlaceUpdate.TryReplace(CompilationReleases, _tabCompilations, x => x.Id))
        {
            _compilationsFilled = _tabCompilations;
            return;
        }
        _compilationsFilled = _tabCompilations;
        var generation = ++_compilationsGeneration;
        StreamingFill.Into(CompilationReleases, _tabCompilations, generation, () => _compilationsGeneration, first: TabGridFirstSlice, chunk: TabGridSlice);
    }

    partial void OnSelectedTabChanged(string value)
    {
        if (IsTabAlbums) FillTabAlbums();
        if (IsTabSingles) FillTabSingles();
        if (IsTabLive) FillTabLive();
        if (IsTabCompilations) FillTabCompilations();
        if (IsTabSongs && AllSongs.Count == 0) FillAllSongs();
        if (IsTabSimilar) _ = LoadSimilarAsync();
        if (IsTabMissing) _ = LoadMissingAsync();
        TabChanged?.Invoke(this, EventArgs.Empty);
    }

    // ── Deezer fan count ──

    private async Task LoadFansAsync()
    {
        if (_images == null) return;
        if (_images.TryGetCachedFanCount(Artist.Id) is { } cached) FanCount = cached;
        try
        {
            var fans = await _images.GetFanCountAsync(Artist.Id, ArtistName, _cts.Token).ConfigureAwait(false);
            if (fans is not { } f || _cts.IsCancellationRequested) return;
            await Dispatcher.UIThread.InvokeAsync(() => FanCount = f);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "Artist.Fans", ex.Message);
        }
    }

    private void ResolveImage()
    {
        if (_images == null)
        {
            ImagePath = Artist.ImagePath;
            return;
        }

        if (_images.HasCachedImage(Artist.Id))
        {
            ImagePath = _images.GetCachedImagePath(Artist.Id);
            return;
        }

        ImagePath = Artist.ImagePath;
        if (!string.IsNullOrEmpty(ImagePath) || _images.IsImageRemoved(Artist.Id)) return;

        // Background fetch (Apple Music); the service paces itself and never throws.
        // Cancelled with the page (Dispose): an Apple check waits its turn behind other lookups,
        // and the callback would keep the left page alive until then (DetailPageRetentionTests).
        // An empty path: the picture was taken away (Apple has none of the artist).
        _ = _images.FetchAndCacheAsync(new[] { Artist }, (artist, path) =>
            Dispatcher.UIThread.Post(() =>
            {
                if (artist.Id == Artist.Id) ImagePath = string.IsNullOrEmpty(path) ? null : path;
            }), _cts.Token);
    }

    private bool _portraitsPending;

    // ── Apple Music header (owner 12-05: the artist's picture in the middle, like Apple Music) ──

    /// <summary>Apple's wide header image (wideArtwork), filling the header like the video; null
    /// shows the picture in the middle.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasHeroWide))]
    private string? _heroWidePath;

    /// <summary>The wide image's width over height (Apple's are 2:1).</summary>
    [ObservableProperty]
    private double _heroWideAspect = 2;

    public bool HasHeroWide => !string.IsNullOrEmpty(HeroWidePath);

    /// <summary>The Apple header fetch started with the page, for tests.</summary>
    internal Task AppleHeaderTask { get; private set; } = Task.CompletedTask;

    private async Task LoadAppleHeaderAsync()
    {
        if (_images == null) return;
        if (_images.CachedAppleHeader(Artist) is { } cached)
        {
            HeroWideAspect = cached.WideAspect;
            HeroWidePath = cached.WidePath;
        }
        try
        {
            try { await ArtistVideoTask; } catch { /* the video's own handling */ }
            var ct = _cts.Token;
            var images = _images;
            var artist = Artist;
            var header = await Task.Run(() => images.FetchAppleHeaderAsync(artist, ct), ct);
            if (ct.IsCancellationRequested || header == null) return;
            if (header.NewPortraitPath is { } portrait) ShowPortrait(ImagePath, portrait);
            // Apple has no picture of the artist: a picture Deezer supplied before is gone.
            else if (header.PortraitRemoved) ShowPortrait(ImagePath, null);
            HeroWideAspect = header.WideAspect;
            HeroWidePath = header.WidePath;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "Artist.AppleHeader", ex.Message);
        }
    }

    /// <summary>
    /// Settings › Clear Artwork Cache deleted the portraits. The page kept pointing at the
    /// deleted file and showed the placeholder until it was opened again: the photo is now
    /// looked up again, and so are the similar artists' photos. A page kept in history does
    /// it once it is current again.
    /// </summary>
    private void OnArtworkCacheCleared(object? sender, EventArgs e)
        => Dispatcher.UIThread.Post(() =>
        {
            if (_cts.IsCancellationRequested) return;
            if (_isActive) ReloadPortraits();
            else _portraitsPending = true;
        });

    private void ReloadPortraits()
    {
        // The Artist object outlives the library update, and its path is the deleted file.
        if (!string.IsNullOrEmpty(Artist.ImagePath) && !File.Exists(Artist.ImagePath))
            Artist.ImagePath = null;
        ImagePath = null;
        ResolveImage();
        ReloadSimilar();
    }

    partial void OnImagePathChanged(string? value)
        => HeroArtPath = !string.IsNullOrEmpty(value) ? value : LatestRelease?.ArtworkPath;

    partial void OnHeroArtPathChanged(string? value)
    {
        var generation = ++_heroGeneration;
        if (string.IsNullOrEmpty(value)) { HeroBackgroundBrush = null; HeroEdgeColor = null; return; }
        var path = value;
        _ = Task.Run(() =>
        {
            var color = DominantColorExtractor.ExtractEdgeBackgroundColorFromFile(path);
            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _heroGeneration) return;
                HeroBackgroundBrush = color is { } c ? BuildHeroBrush(c) : null;
                HeroEdgeColor = color;
            });
        });
    }

    /// <summary>Hero wash: the colour, lifted toward a legible mid-tone, fading out toward
    /// the bottom where the page background takes over.</summary>
    public static LinearGradientBrush BuildHeroBrush(Color c)
    {
        // Pull very dark or very light edges toward the middle so the wash always shows.
        static byte Mix(byte v, byte target, double t) => (byte)(v + (target - v) * t);
        var lum = DominantColorExtractor.GetRelativeLuminance(c);
        var tone = lum < 0.08 ? Color.FromRgb(Mix(c.R, 96, 0.5), Mix(c.G, 96, 0.5), Mix(c.B, 96, 0.5))
                 : lum > 0.85 ? Color.FromRgb(Mix(c.R, 128, 0.35), Mix(c.G, 128, 0.35), Mix(c.B, 128, 0.35))
                 : c;
        return new LinearGradientBrush
        {
            StartPoint = new Avalonia.RelativePoint(0, 0, Avalonia.RelativeUnit.Relative),
            EndPoint = new Avalonia.RelativePoint(0, 1, Avalonia.RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(Color.FromArgb(0xFF, tone.R, tone.G, tone.B), 0),
                new GradientStop(Color.FromArgb(0xB0, tone.R, tone.G, tone.B), 0.55),
                new GradientStop(Color.FromArgb(0x00, tone.R, tone.G, tone.B), 1),
            }
        };
    }

    private async Task LoadAboutAsync()
    {
        if (_info == null) return;
        // Whatever the cache holds paints immediately; the refresh (if the entry is
        // stale or partial) swaps in behind it, so a revisited artist never shows a spinner.
        About = _info.TryGetCached(Artist.Id);
        IsAboutLoading = true;
        try
        {
            var info = await _info.GetAsync(Artist.Id, ArtistName, _cts.Token).ConfigureAwait(false);
            if (_cts.IsCancellationRequested) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                About = info ?? About;
                // Untagged library: the hero kicker falls back to MusicBrainz's top genre.
                if (GenreKicker.Length == 0 && About?.Genres.FirstOrDefault() is { Length: > 0 } genre)
                    GenreKicker = genre.ToUpperInvariant();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "Artist.About", ex.Message);
        }
        finally
        {
            if (!_cts.IsCancellationRequested)
                await Dispatcher.UIThread.InvokeAsync(() => IsAboutLoading = false);
        }
    }

    // ── Similar artists (fetched once: on open, or when the folded section or the tab opens) ──

    private async Task LoadSimilarAsync()
    {
        if (_similarRequested || IsSimilarHidden) return;
        _similarRequested = true;
        if (_similar == null) { SimilarLoaded = true; return; }
        var generation = ++_similarGeneration;
        IsSimilarLoading = true;
        try
        {
            var related = await _similar.GetAsync(Artist.Id, ArtistName, _images?.GetPinnedDeezerId(Artist.Id), _cts.Token).ConfigureAwait(false);
            if (_cts.IsCancellationRequested) return;
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                // A newer pick started its own fetch: this list is for the old account.
                if (generation != _similarGeneration) return;
                SimilarArtists.Clear();
                OverviewSimilar.Clear();
                foreach (var row in BuildSimilarRows(related, _library.Artists, _images))
                {
                    SimilarArtists.Add(row);
                    if (OverviewSimilar.Count < MaxOverviewSimilar) OverviewSimilar.Add(row);
                }
                OnPropertyChanged(nameof(HasSimilar));
                OnPropertyChanged(nameof(HasOverviewSimilar));
                SimilarLoaded = true;
                OnPropertyChanged(nameof(ShowNoSimilar));
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "Artist.Similar", ex.Message);
            SimilarLoaded = true;
        }
        finally
        {
            if (generation == _similarGeneration) IsSimilarLoading = false;
        }
    }

    /// <summary>The artist's Deezer account changed (a pick or a reset, GitHub #170): fetch the
    /// list again if it was already shown. The old tiles stay until the new list replaces them;
    /// a section nobody opened yet fetches for the new account when it opens.</summary>
    private void ReloadSimilar()
    {
        // The Not in Library tab follows the same account and its covers the same cache.
        ReloadMissing();
        if (!_similarRequested) return;
        _similarRequested = false;
        _ = LoadSimilarAsync();
    }

    /// <summary>Pure: Deezer's related artists joined to the library by name. An artist in
    /// the library uses their library portrait (the user may have picked one) and opens
    /// their page; the rest show Deezer's photo and are inert.</summary>
    internal static List<SimilarArtistRow> BuildSimilarRows(
        IReadOnlyList<SimilarArtist> related, IReadOnlyList<Artist> libraryArtists, ArtistImageService? images)
    {
        var byName = new Dictionary<string, Artist>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in libraryArtists) byName.TryAdd(a.Name.Trim(), a);
        var rows = new List<SimilarArtistRow>(related.Count);
        foreach (var r in related)
        {
            byName.TryGetValue(r.Name.Trim(), out var libraryArtist);
            var image = r.ImagePath;
            if (libraryArtist != null)
            {
                var own = images != null && images.HasCachedImage(libraryArtist.Id)
                    ? images.GetCachedImagePath(libraryArtist.Id)
                    : libraryArtist.ImagePath;
                if (!string.IsNullOrEmpty(own)) image = own;
            }
            rows.Add(new SimilarArtistRow
            {
                Name = libraryArtist?.Name ?? r.Name,
                ImagePath = image ?? string.Empty,
                IsInLibrary = libraryArtist != null,
            });
        }
        return rows;
    }

    private void RefreshSimilarLibraryFlags()
    {
        var names = _library.Artists.Select(a => a.Name.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var row in SimilarArtists) row.IsInLibrary = names.Contains(row.Name.Trim());
    }

    // ── ISearchable ──

    public void ApplyFilter(string query)
    {
        var next = query ?? string.Empty;
        if (next != _query) _songsPage = 0; // a new search starts the Songs list at its first page
        _query = next;
        ApplyLists();
    }

    // ── Commands ──

    /// <summary>Every track the artist is on: releases newest-first in album order, then
    /// feature appearances; de-duplicated.</summary>
    internal List<Track> GetAllTracks() => PlayableTracks(_allReleases, _allSongs);

    /// <summary><see cref="GetAllTracks"/> for an artist with no page open (the Artists grid's
    /// Send to Folder, GitHub #121).</summary>
    internal static List<Track> AllTracksOf(IReadOnlyList<Album> allAlbums, string artistName)
    {
        var (releases, _, songs) = Classify(allAlbums, artistName);
        return PlayableTracks(releases, songs);
    }

    /// <summary>The tracks an artist page plays: each release's tracks in disc/track order, then the
    /// songs credited to the artist, de-duplicated. Shared with the Artists page's snooze and
    /// Send to Folder.</summary>
    internal static List<Track> PlayableTracks(IEnumerable<Album> releases, IEnumerable<Track> songs)
    {
        var tracks = new List<Track>();
        var seen = new HashSet<Guid>();
        foreach (var album in releases)
            foreach (var t in album.Tracks.OrderBy(t => t.DiscNumber).ThenBy(t => t.TrackNumber))
                if (seen.Add(t.Id)) tracks.Add(t);
        foreach (var t in songs)
            if (seen.Add(t.Id)) tracks.Add(t);
        return tracks;
    }

    /// <summary>Artist header menu: snoozes every track the page plays for a month.</summary>
    [RelayCommand]
    private Task SnoozeArtistForMonth() =>
        _library.SetTracksSnoozedAsync(GetAllTracks(), DateTime.UtcNow.AddDays(PlayerViewModel.SnoozeDurationDays));

    /// <summary>GitHub #121: every song of the artist → Send to Folder (copy or move).</summary>
    [RelayCommand]
    private Task SendArtistToFolder() => MetadataHelper.OpenSendToFolderDialog(GetAllTracks());

    [RelayCommand]
    private void PlayAll()
    {
        var tracks = GetAllTracks();
        if (tracks.Count == 0) return;
        _player.WithSource(PlaySource.ForArtist(ArtistName)).PlayAll(tracks);
    }

    [RelayCommand]
    private void ShuffleAll()
    {
        var tracks = GetAllTracks();
        if (tracks.Count == 0) return;
        _player.WithSource(PlaySource.ForArtist(ArtistName)).PlayShuffled(tracks);
    }

    [RelayCommand]
    private void PlayNextAll()
    {
        // One batch (keeps order, one queue confirmation) rather than one AddNext per track.
        _player.AddNextRange(GetAllTracks(), ArtistName);
    }

    [RelayCommand]
    private void AddAllToQueue()
    {
        _player.AddRangeToQueue(GetAllTracks(), ArtistName);
    }

    /// <summary>GitHub #318: the header menu's Add to Playlist, with the songs Play All plays.</summary>
    [RelayCommand]
    private Task AddAllToPlaylist()
    {
        var tracks = GetAllTracks();
        return tracks.Count == 0 || _sidebar == null ? Task.CompletedTask : _sidebar.OpenAddToPlaylistAsync(tracks);
    }

    [RelayCommand]
    private void PlayLatestRelease()
    {
        var album = LatestRelease;
        if (album == null || album.EditionTracks.Count == 0) return;
        // The album page's order (a linked song at the place its link names, Discord 12-13).
        var tracks = AlbumTile.EditionOrder(album);
        _player.WithSource(PlaySource.ForAlbum(album)).PlayAll(tracks);
    }

    /// <summary>Plays a row: the queue is the list the row came from — favourites when the
    /// track is one, else the full play-count ranking (Popular is its head) — starting at
    /// the pick.</summary>
    /// <summary>Row artwork hover button (09-14): Play, or Pause/Resume when this is the loaded track.</summary>
    [RelayCommand]
    private void TogglePlaySong(Track track)
    {
        if (track == null) return;
        if (track.IsNowPlaying) { _player.PlayPauseCommand.Execute(null); return; }
        PlaySong(track);
    }

    /// <summary>The Play button over a row's artwork.</summary>
    [RelayCommand]
    private void TogglePlayRow(TopSongRow? row)
    {
        if (row == null) return;
        if (row.Track.IsNowPlaying) { _player.PlayPauseCommand.Execute(null); return; }
        PlayRow(row);
    }

    /// <summary>Plays a row and goes on down the list it stands in: Top Favorites, the Songs list
    /// in the order it shows, else (Top Songs) every song by plays.</summary>
    [RelayCommand]
    private void PlayRow(TopSongRow? row)
    {
        if (row == null) return;
        var rows = FavoriteSongs.Contains(row) ? FavoriteSongs.ToList()
            : _allSongsRanking is { } list && list.Contains(row) ? list
            : RankPopular(_allSongs, string.Empty, 0);
        var songs = rows.Select(r => r.Track).ToList();
        var index = songs.IndexOf(row.Track);
        if (index < 0) { songs.Insert(0, row.Track); index = 0; }
        _player.WithSource(PlaySource.ForArtist(ArtistName)).ReplaceQueueAndPlay(songs, index);
    }

    [RelayCommand]
    private void PlaySong(Track? track)
    {
        if (track == null) return;
        var songs = FavoriteSongs.Any(r => ReferenceEquals(r.Track, track))
            ? FavoriteSongs.Select(r => r.Track).ToList()
            : RankPopular(_allSongs, string.Empty, 0).Select(r => r.Track).ToList();
        var index = songs.IndexOf(track);
        if (index < 0) { songs.Insert(0, track); index = 0; }
        _player.WithSource(PlaySource.ForArtist(ArtistName)).ReplaceQueueAndPlay(songs, index);
    }

    [RelayCommand]
    private void ShufflePopular()
    {
        var songs = PopularSongs.Select(r => r.Track).ToList();
        if (songs.Count == 0) return;
        _player.WithSource(PlaySource.ForArtist(ArtistName)).PlayShuffled(songs);
    }

    [RelayCommand]
    private void ShuffleFavorites()
    {
        var songs = _allSongs.Where(t => t.IsFavorite).ToList();
        if (songs.Count == 0) return;
        _player.WithSource(PlaySource.ForArtist(ArtistName)).PlayShuffled(songs);
    }

    [RelayCommand]
    private void SearchLyrics(Track? track)
    {
        if (track != null) SearchLyricsRequested?.Invoke(this, track);
    }

    [RelayCommand]
    private void OpenGenre(string? genre)
    {
        if (!string.IsNullOrWhiteSpace(genre)) GenreOpened?.Invoke(this, genre);
    }

    [RelayCommand]
    private void OpenAlbum(Album? album)
    {
        if (album != null) AlbumOpened?.Invoke(this, album);
    }

    [RelayCommand]
    private void OpenSimilarArtist(SimilarArtistRow? row)
    {
        if (row is { IsInLibrary: true }) ArtistOpened?.Invoke(this, row.Name);
    }

    [RelayCommand]
    private void SelectTab(string? tab)
        => SelectedTab = tab is "albums" or "singles" or "live" or "compilations" or "songs" or "similar" or "missing" ? tab : "overview";

    [RelayCommand]
    private void ToggleFavorite()
    {
        if (_artistsVm == null) return;
        _artistsVm.ToggleFavoriteArtist(Artist);
        IsFavorite = _artistsVm.IsFavoriteArtist(ArtistName);
    }

    [RelayCommand]
    private void OpenLink(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return;
        PlatformHelper.OpenUrl(url);
    }

    [RelayCommand]
    private void GoBack() => BackRequested?.Invoke(this, EventArgs.Empty);

    // ── Portrait ──

    public async Task ChangePictureAsync(byte[] imageData)
    {
        if (_images == null || imageData.Length == 0) return;
        var path = await _images.SetCustomImageAsync(Artist, imageData);
        if (string.IsNullOrEmpty(path)) return;
        ShowPortrait(null, path);
    }

    public async Task SearchPictureAsync()
    {
        if (_images == null) return;
        var old = ImagePath;
        var path = await _images.RefetchImageAsync(Artist);
        if (string.IsNullOrEmpty(path))
        {
            // Nothing found. A custom picture stays; an automatic one Apple has no picture
            // for was taken away with the answer.
            if (!_images.HasCachedImage(Artist.Id) && !string.IsNullOrEmpty(old)) ShowPortrait(old, null);
            return;
        }
        ShowPortrait(null, path);
        // Apple's picture again: its wide header image comes back with it.
        if (_images.IsAppleSourced(Artist.Id)) AppleHeaderTask = LoadAppleHeaderAsync();
    }

    // ── Search Artist Info (GitHub #141) ──

    /// <summary>The picker for this artist, or null without the artist services.</summary>
    public ArtistInfoSearchViewModel? CreateArtistInfoSearch(Func<string, CancellationToken, Task<Avalonia.Media.Imaging.Bitmap?>>? thumbnail)
    {
        if (_images == null) return null;
        var images = _images;
        return new ArtistInfoSearchViewModel(ArtistName, images.GetPinnedDeezerId(Artist.Id),
            (query, ct) => images.SearchArtistsAsync(query, ct), thumbnail, ApplyArtistPickAsync);
    }

    /// <summary>
    /// Keeps the picked Deezer account for this artist: its photo and fan count now, and the
    /// About card from the MusicBrainz artist linked to that account (MusicBrainz or Wikidata
    /// know the link for most artists; without one the About card stays automatic).
    /// </summary>
    public async Task ApplyArtistPickAsync(DeezerArtistPhotos.SearchHit pick)
    {
        if (_images == null) return;
        var old = ImagePath;
        var path = await _images.PinDeezerArtistAsync(Artist, pick, _cts.Token);
        HasArtistInfoPick = true;
        FanCount = pick.Fans;
        ShowPortrait(old, path);
        ReloadSimilar();

        if (_info == null) return;
        string? mbid = null;
        try { mbid = await _info.FindMusicBrainzIdForDeezerAsync(pick.Id, _cts.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.UI, "Artist.Pick", ex.Message);
            return; // offline: keep whatever About shows rather than guess
        }
        if (mbid == null)
        {
            // No MusicBrainz link for this account: an earlier pick's facts must not stay
            // pinned under the new account, so About goes back to the name lookup.
            if (_info.GetPinnedMusicBrainzId(Artist.Id) == null) return;
            _info.SetPinnedMusicBrainzId(Artist.Id, null);
            About = null;
            _ = LoadAboutAsync();
            return;
        }
        _info.SetPinnedMusicBrainzId(Artist.Id, mbid);
        About = null;
        _ = LoadAboutAsync();
    }

    /// <summary>"Use Automatic Artist Info": forgets the pick and looks the artist up by name again.</summary>
    public async Task ResetArtistPickAsync()
    {
        if (_images == null) return;
        var old = ImagePath;
        var pinnedFacts = _info?.GetPinnedMusicBrainzId(Artist.Id) != null;
        _info?.SetPinnedMusicBrainzId(Artist.Id, null);
        var path = await _images.ClearDeezerPinAsync(Artist);
        HasArtistInfoPick = false;
        // Apple's picture, or none: the picked account's photo goes either way.
        ShowPortrait(old, path);
        _ = LoadFansAsync();
        ReloadSimilar();
        if (pinnedFacts)
        {
            About = null;
            _ = LoadAboutAsync();
        }
    }

    /// <summary>Swaps the hero portrait for a re-written (or removed) file.</summary>
    private void ShowPortrait(string? old, string? path)
    {
        if (!string.IsNullOrEmpty(old)) ArtworkCache.Invalidate(old);
        if (!string.IsNullOrEmpty(path))
        {
            ArtworkCache.Invalidate(path);
            DominantColorExtractor.InvalidateEdgeColor(path);
        }
        ImagePath = null; // bounce so CachedImage reloads the same path
        ImagePath = path;
        // The wide header image belongs with Apple's picture only (not a picked one).
        if (_images?.IsAppleSourced(Artist.Id) != true) HeroWidePath = null;
        _artistsVm?.MarkDirty();
    }

    // ── Use Album Cover (Discord 12-04: a wrong downloaded picture had no fix but removing it) ──

    /// <summary>
    /// The album whose cover becomes the artist's picture: the newest of the artist's own albums
    /// (the Albums tab's kind: no single, EP, live album or compilation) whose cover is on disk,
    /// else the newest release with one. Null when none has a cover.
    /// </summary>
    internal static Album? AlbumForPicture(IEnumerable<Album> releasesNewestFirst)
    {
        var withCover = releasesNewestFirst
            .Where(a => !string.IsNullOrEmpty(a.ArtworkPath) && File.Exists(a.ArtworkPath))
            .ToList();
        return FilterReleases(withCover, "albums").FirstOrDefault() ?? withCover.FirstOrDefault();
    }

    /// <summary><see cref="AlbumForPicture(IEnumerable{Album})"/> for an artist by name, from the
    /// whole library: their releases (credited album artist) newest first, as the artist page has them.</summary>
    internal static Album? AlbumForPicture(IEnumerable<Album> allAlbums, string artistName)
    {
        var tokens = Track.ParseArtistTokens(artistName);
        return AlbumForPicture(allAlbums
            .Where(a => LibraryAlbumsViewModel.ContainsArtistToken(a.Artist, artistName, tokens))
            .OrderByDescending(ReleaseSortDate)
            .ThenBy(a => a.Name, StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>The "…" menu's Use Album Cover: the artist has an album with a cover.</summary>
    public bool CanUseAlbumCover => _images != null && AlbumForPicture(_allReleases) != null;

    /// <summary>Makes the newest album's cover the artist's picture (<see cref="AlbumForPicture(IEnumerable{Album})"/>).</summary>
    [RelayCommand]
    private async Task UseAlbumCover()
    {
        if (_images == null || AlbumForPicture(_allReleases)?.ArtworkPath is not { } cover) return;
        var old = ImagePath;
        var path = await _images.UseAlbumCoverAsync(Artist, cover);
        if (string.IsNullOrEmpty(path)) return;
        ShowPortrait(old, path);
    }

    public void RemovePicture()
    {
        if (_images == null) return;
        var old = ImagePath;
        HeroWidePath = null;
        _images.RemoveImage(Artist);
        if (!string.IsNullOrEmpty(old)) ArtworkCache.Invalidate(old);
        ImagePath = null;
        _artistsVm?.MarkDirty();
    }

    public void Dispose()
    {
        StopArtistVideo();
        UnwatchArtistVideoSettings();
        UnwatchArtistArtSettings();
        _cts.Cancel();
        _cts.Dispose();
        _songsGeneration++; // stops an in-flight Songs-tab slice fill
        DisposeDiscography();
        _library.LibraryUpdated -= _libraryUpdatedHandler;
        _library.FavoritesChanged -= _favoritesChangedHandler;
        if (_images != null) _images.CacheCleared -= OnArtworkCacheCleared;
        _finishedPlays.Dispose();
    }
}

/// <summary>One tile on the Similar Artists tab.</summary>
public sealed partial class SimilarArtistRow : ObservableObject
{
    public required string Name { get; init; }
    public string ImagePath { get; init; } = string.Empty;
    public bool HasImage => ImagePath.Length > 0;
    /// <summary>True when the library has this artist: the tile opens their page; a
    /// stranger's tile is inert and dimmed.</summary>
    [ObservableProperty] private bool _isInLibrary;
}

/// <summary>One name in the artist page's GENRE fact; <see cref="Genre"/> is the library genre
/// it opens, or null when the library has no songs tagged with it (GitHub #220).</summary>
public sealed record GenreLink(string Text, string? Genre, bool IsLast)
{
    public bool CanOpen => Genre != null;
}
