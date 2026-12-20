using System.Diagnostics;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// ViewModel for the Listening Statistics page: a listening summary for a chosen period
/// (Overview / Play History tabs) plus the library's static facts.
///
/// Every listening number comes from one source, the play log, through
/// <see cref="ListeningReportBuilder"/>. Total Plays and Top Artists/Albums used to read
/// <see cref="Track.PlayCount"/> while the other tiles read the log, so a re-added music
/// folder (fresh play counts, same log) showed "60 Total Plays" beside "102 Plays This Week".
/// </summary>
public partial class StatisticsViewModel : ViewModelBase
{
    private readonly ILibraryService _library;
    private readonly IPlayHistoryService _playHistory;
    private readonly ArtistImageService? _artistImages;

    // ── Tabs ──

    public const string TabOverview = "Overview";
    public const string TabQuality = "Quality";
    public const string TabHistory = "History";

    [ObservableProperty] private string _selectedTab = TabOverview;

    /// <summary>Raised by the top-bar Back button (shown when opened from
    /// Settings → "View All Stats") so the shell can return to the section the
    /// user was in before opening Settings.</summary>
    public event EventHandler? BackRequested;

    [RelayCommand]
    private void GoBack() => BackRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Settable so the segmented tab pill can bind its radio buttons two-way.</summary>
    public bool IsOverviewTabSelected
    {
        get => SelectedTab == TabOverview;
        set { if (value) SelectedTab = TabOverview; }
    }

    public bool IsQualityTabSelected => SelectedTab == TabQuality;

    public bool IsHistoryTabSelected
    {
        get => SelectedTab == TabHistory;
        set { if (value && !IsLastFmSource) SelectedTab = TabHistory; }
    }

    partial void OnSelectedTabChanged(string value)
    {
        OnPropertyChanged(nameof(IsOverviewTabSelected));
        OnPropertyChanged(nameof(IsQualityTabSelected));
        OnPropertyChanged(nameof(IsHistoryTabSelected));
    }

    [RelayCommand]
    private void SelectTab(string tab) => SelectedTab = tab;

    /// <summary>Opens the Noctis Wrap recap dialog over the current play log.</summary>
    [RelayCommand]
    private async Task OpenWrap()
    {
        var vm = new WrapViewModel(_playHistory, _library,
            App.Services?.GetService<IWrapArchiveService>());
        await Views.WrapDialog.ShowAsync(vm);
    }

    /// <summary>Opens the listening story, "2026 Wrapped" (its year by <see cref="RecapSeason.StoryYear"/>), over the current play log.</summary>
    [RelayCommand]
    private async Task OpenRecap()
    {
        await RecapMusicApp.LoadMutedAsync();
        var vm = new RecapViewModel(_playHistory, _library, App.Services?.GetService<IWrapArchiveService>(), audio: RecapMusicApp.Create(), fileExists: File.Exists);
        await Views.RecapDialog.ShowAsync(vm);
    }

    // ── Period ──

    /// <summary>The window every listening figure covers. Streaks always span the whole log.</summary>
    [ObservableProperty] private ListeningPeriod _period = ListeningPeriod.Last30Days;

    public bool IsLast7DaysSelected
    {
        get => Period == ListeningPeriod.Last7Days;
        set { if (value) Period = ListeningPeriod.Last7Days; }
    }

    public bool IsLast30DaysSelected
    {
        get => Period == ListeningPeriod.Last30Days;
        set { if (value) Period = ListeningPeriod.Last30Days; }
    }

    public bool IsThisYearSelected
    {
        get => Period == ListeningPeriod.ThisYear;
        set { if (value && !IsLastFmSource) Period = ListeningPeriod.ThisYear; }
    }

    public bool IsAllTimeSelected
    {
        get => Period == ListeningPeriod.AllTime;
        set { if (value) Period = ListeningPeriod.AllTime; }
    }

    partial void OnPeriodChanged(ListeningPeriod value)
    {
        OnPropertyChanged(nameof(IsLast7DaysSelected));
        OnPropertyChanged(nameof(IsLast30DaysSelected));
        OnPropertyChanged(nameof(IsThisYearSelected));
        OnPropertyChanged(nameof(IsAllTimeSelected));
        Refresh();
    }

    // ── Listening summary (the selected period) ──

    [ObservableProperty] private bool _hasPlayHistory;
    [ObservableProperty] private bool _hasPeriodPlays;
    [ObservableProperty] private string _periodCaption = "";
    [ObservableProperty] private string _logCoverageText = "";

    [ObservableProperty] private string _playsText = "0";
    [ObservableProperty] private string _playsTip = "";
    [ObservableProperty] private bool _hasDelta;
    [ObservableProperty] private bool _isDeltaUp;
    [ObservableProperty] private bool _isDeltaDown;
    [ObservableProperty] private string _deltaText = "";
    [ObservableProperty] private string _deltaCaption = "";
    [ObservableProperty] private string _deltaTip = "";

    [ObservableProperty] private string _listeningTimeText = "";
    [ObservableProperty] private string _listeningDetailText = "";
    [ObservableProperty] private string _streakText = "";
    [ObservableProperty] private string _longestStreakText = "";
    [ObservableProperty] private string _uniqueArtistsText = "0";
    [ObservableProperty] private string _uniqueTracksText = "";

    [ObservableProperty] private string _peakHourText = "";

    /// <summary>The "nothing to show" card, and what it says (the play log's or Last.fm's).</summary>
    [ObservableProperty] private bool _isEmptyNoteVisible;
    [ObservableProperty] private string _emptyTitle = Loc.T("Stats.NoHistoryTitle");
    [ObservableProperty] private string _emptyText = Loc.T("Statistics.NoPlaysRecordedYet");

    public BulkObservableCollection<StatsArtistTile> TopArtists { get; } = new();
    public BulkObservableCollection<StatsRankRow> TopAlbums { get; } = new();
    public BulkObservableCollection<StatsRankRow> TopTracks { get; } = new();
    public BulkObservableCollection<StatsHourBar> HourBars { get; } = new();
    public BulkObservableCollection<StatsSkipRow> MostSkipped { get; } = new();
    public BulkObservableCollection<StatsRankRow> ForgottenFavorites { get; } = new();

    /// <summary>
    /// The Play History tab as one virtualized list: <see cref="StatsHistoryHeader"/> (hour
    /// chart, Most Skipped, Forgotten Favorites), then day headers and play rows. The old tab
    /// was an ItemsControl in a ScrollViewer, which realizes every row.
    /// </summary>
    public BulkObservableCollection<object> HistoryFeed { get; } = new();

    /// <summary>Number of play rows in <see cref="HistoryFeed"/>.</summary>
    [ObservableProperty] private int _recentPlayCount;

    // ── Library (static facts, not period-bound) ──

    [ObservableProperty] private int _totalTracks;
    [ObservableProperty] private string _totalTracksText = "0";
    [ObservableProperty] private string _totalAlbumsText = "0";
    [ObservableProperty] private string _totalArtistsText = "0";
    [ObservableProperty] private string _totalDuration = "";
    [ObservableProperty] private string _likedText = "0";
    [ObservableProperty] private string _avgTrackLength = "";
    [ObservableProperty] private string _losslessPercentText = "";
    [ObservableProperty] private string _hiResPercentText = "";
    [ObservableProperty] private string _avgSampleRateText = "";
    [ObservableProperty] private string _avgBitDepthText = "";

    public BulkObservableCollection<StatsFormatRow> FormatBreakdown { get; } = new();

    /// <summary>The Library block, the same one the Settings › Statistics tab shows.</summary>
    [ObservableProperty] private StatsLibrarySummary _librarySummary = StatsLibrarySummary.Empty;

    private readonly StatsHistoryHeader _historyHeader;

    public StatisticsViewModel(ILibraryService library, IPlayHistoryService playHistory,
        ArtistImageService? artistImages = null, SettingsViewModel? settings = null,
        LastFmStatsService? lastFmStats = null)
    {
        _library = library;
        _playHistory = playHistory;
        _artistImages = artistImages;
        _historyHeader = new StatsHistoryHeader(this);
        HistoryFeed.Add(_historyHeader);
        InitLastFm(settings, lastFmStats);
    }

    // Bumped by every refresh: a pass that finishes after a newer one started is dropped.
    private int _refreshGeneration;

    /// <summary>
    /// Recomputes all statistics. Called on every navigation to the view and on a period
    /// change — play counts and the play log change without a LibraryUpdated event,
    /// so caching here would show stale numbers.
    /// </summary>
    public void Refresh() => _ = RefreshAsync();

    /// <summary>
    /// Recomputes all statistics off the UI thread. Only the snapshot and the property
    /// writes stay on the UI thread; the previous numbers stay up until the new ones land.
    /// </summary>
    public async Task RefreshAsync()
    {
        var generation = ++_refreshGeneration;
        // GitHub #222: with Last.fm as the source, the listening figures come from the account;
        // the library facts below still come from here. A read still running for an older
        // source or period stops now.
        var lastFm = BeginLastFmRefresh();

        // Snapshot on the caller's (UI) thread: the library collections are mutated by
        // scans and watcher batches, so the background pass must not enumerate them live.
        var tracks = _library.Tracks.ToArray();
        var albums = _library.Albums.ToArray();
        var artists = _library.Artists.ToArray();
        var events = _playHistory.Events; // already an immutable published snapshot
        // The story button's name, "2026 Wrapped": its year may need last year's listening (once a day).
        _ = RecapOffer.Instance.Refresh(_playHistory, tracks, App.Services?.GetService<IWrapArchiveService>());
        // The device pill (StatisticsViewModel.Devices.cs): every figure below counts its plays.
        var devices = new DeviceScan(events, _device, OwnIds(), _playHistory.DeviceNames);
        var period = Period;
        var playlistsNow = PlaylistsNow();
        var images = _artistImages ?? App.Services?.GetService<ArtistImageService>();
        // The Library block counts playlists like the Settings tab does (playlists.json).
        var playlists = _settings?.RefreshPlaylistCountAsync() ?? Task.CompletedTask;

        var stats = await Task.Run(() => devices.Label(Compute(tracks, albums, artists, devices.Run(), period, DateTime.Now, images, playlistsNow)))
            .ConfigureAwait(false);
        await playlists.ConfigureAwait(false);

        await Dispatcher.UIThread.InvokeAsync(() =>
        {
            if (generation != _refreshGeneration) return;
            ApplyDevices(devices);
            ApplyLibrary(stats);
            if (lastFm == null) ApplyListening(stats);
        });

        if (lastFm != null)
            await RefreshLastFmAsync(lastFm, generation, tracks, albums, artists, images, force: false).ConfigureAwait(false);
    }

    /// <summary>Everything the view shows, computed without touching the UI.</summary>
    internal sealed class StatisticsResult
    {
        public bool HasPlayHistory;
        public bool HasPeriodPlays;
        public string PeriodCaption = "";
        public string LogCoverageText = "";
        public string PlaysText = "";
        public string PlaysTip = "";
        public bool HasDelta, IsDeltaUp, IsDeltaDown;
        public string DeltaText = "", DeltaCaption = "", DeltaTip = "";
        public string ListeningTimeText = "", ListeningDetailText = "";
        public string StreakText = "", LongestStreakText = "";
        /// <summary>The period's longest streak alone ("5 days"), and the period's days with music (Settings › Statistics).</summary>
        public string LongestStreakDaysText = "", DaysWithMusicText = "";
        public string UniqueArtistsText = "", UniqueTracksText = "";
        public string PeakHourText = "";
        /// <summary>The busiest hour of the period (the accent bar), -1 without plays.</summary>
        public int PeakHour = -1;
        public string EmptyTitle = Loc.T("Stats.NoHistoryTitle");
        public string EmptyText = Loc.T("Statistics.NoPlaysRecordedYet");
        public List<StatsArtistTile> TopArtists = new();
        public List<StatsRankRow> TopAlbums = new();
        public List<StatsRankRow> TopTracks = new();
        public List<StatsHourBar> HourBars = new();
        public List<StatsSkipRow> MostSkipped = new();
        public List<StatsRankRow> ForgottenFavorites = new();
        public List<object> HistoryRows = new();
        /// <summary>The period's plays cut off within 30 s (Clear history takes them too).</summary>
        public List<Guid> ShortPlayIds = new();
        public int RecentPlayCount;
        public PlaylistsResult Playlists = new();

        public int TotalTracks;
        public string TotalTracksText = "", TotalAlbumsText = "", TotalArtistsText = "";
        public string TotalDuration = "", LikedText = "", AvgTrackLength = "";
        public string LosslessPercentText = "", HiResPercentText = "";
        public string AvgSampleRateText = "", AvgBitDepthText = "";
        public List<StatsFormatRow> FormatBreakdown = new();
        public StatsLibrarySummary Library = StatsLibrarySummary.Empty;
    }

    internal static StatisticsResult Compute(
        IReadOnlyList<Track> tracks,
        IReadOnlyList<Album> albums,
        IReadOnlyList<Artist> artists,
        IReadOnlyList<PlayHistoryEvent> events,
        ListeningPeriod period,
        DateTime nowLocal,
        ArtistImageService? artistImages,
        IReadOnlyList<Playlist>? playlists = null)
        => Compute(tracks, albums, artists, events, period, nowLocal, artistImages, playlists, settingsTab: false);

    /// <summary>The first rows of each top list the Settings › Statistics tab shows.</summary>
    internal const int SettingsTopCount = 5;

    /// <summary>The newest plays the Settings › Statistics tab lists (its History).</summary>
    internal const int SettingsRecentCount = 20;

    /// <summary>
    /// Settings › Statistics (layout B, owner 12-20): the page's own figures for the period, by
    /// the page's own code, so the two can never disagree. Only what the tab shows: the first
    /// five of each top list, the newest twenty plays, no skip / forgotten / playlist lists.
    /// </summary>
    internal static StatisticsResult ComputeForSettingsTab(
        IReadOnlyList<Track> tracks,
        IReadOnlyList<Album> albums,
        IReadOnlyList<Artist> artists,
        IReadOnlyList<PlayHistoryEvent> events,
        ListeningPeriod period,
        DateTime nowLocal,
        ArtistImageService? artistImages)
        => Compute(tracks, albums, artists, events, period, nowLocal, artistImages, null, settingsTab: true);

    private static StatisticsResult Compute(
        IReadOnlyList<Track> tracks,
        IReadOnlyList<Album> albums,
        IReadOnlyList<Artist> artists,
        IReadOnlyList<PlayHistoryEvent> events,
        ListeningPeriod period,
        DateTime nowLocal,
        ArtistImageService? artistImages,
        IReadOnlyList<Playlist>? playlists,
        bool settingsTab)
    {
        var sw = Stopwatch.StartNew();
        var r = new StatisticsResult();
        ComputeLibrary(r, tracks, albums.Count, artists.Count);

        var resolver = new PlayEventResolver(tracks);
        var report = ListeningReportBuilder.Build(events, resolver, period, nowLocal,
            recentLimit: settingsTab ? SettingsRecentCount : int.MaxValue);
        var albumsById = new Dictionary<Guid, Album>(albums.Count);
        foreach (var a in albums) albumsById[a.Id] = a;

        ComputeSummary(r, report, nowLocal);
        if (settingsTab)
        {
            var top = new ListeningReport
            {
                TopArtists = report.TopArtists.Take(SettingsTopCount).ToList(),
                TopAlbums = report.TopAlbums.Take(SettingsTopCount).ToList(),
                TopTracks = report.TopTracks.Take(SettingsTopCount).ToList(),
            };
            r.TopArtists = ArtistTiles(top, artists, artistImages);
            r.TopAlbums = AlbumRows(top, albumsById);
            r.TopTracks = TrackRows(top, albumsById);
        }
        else
        {
            r.TopArtists = ArtistTiles(report, artists, artistImages);
            r.TopAlbums = AlbumRows(report, albumsById);
            r.TopTracks = TrackRows(report, albumsById);
        }
        ComputeHours(r, report);
        BuildHistoryRows(r, report, nowLocal);
        if (!settingsTab)
        {
            r.MostSkipped = SkipRows(report);
            r.ForgottenFavorites = ForgottenFavoriteRows(tracks, report, albumsById, nowLocal);
            r.Playlists = ComputePlaylists(events, report, playlists);
        }

        DebugLog.Write("Statistics",
            $"refresh{(settingsTab ? " (Settings tab)" : "")}: {events.Count} logged plays, {tracks.Count} tracks, {period}: {report.Plays} plays, " +
            $"computed in {sw.ElapsedMilliseconds} ms");
        return r;
    }

    /// <summary>The listening figures (summary, top lists, Play History).</summary>
    private void ApplyListening(StatisticsResult r)
    {
        HasPlayHistory = r.HasPlayHistory;
        HasPeriodPlays = r.HasPeriodPlays;
        PeriodCaption = r.PeriodCaption;
        LogCoverageText = r.LogCoverageText;
        PlaysText = r.PlaysText;
        PlaysTip = r.PlaysTip;
        HasDelta = r.HasDelta;
        IsDeltaUp = r.IsDeltaUp;
        IsDeltaDown = r.IsDeltaDown;
        DeltaText = r.DeltaText;
        DeltaCaption = r.DeltaCaption;
        DeltaTip = r.DeltaTip;
        ListeningTimeText = r.ListeningTimeText;
        ListeningDetailText = r.ListeningDetailText;
        StreakText = r.StreakText;
        LongestStreakText = r.LongestStreakText;
        UniqueArtistsText = r.UniqueArtistsText;
        UniqueTracksText = r.UniqueTracksText;
        PeakHourText = r.PeakHourText;

        TopArtists.ReplaceAll(r.TopArtists);
        TopAlbums.ReplaceAll(r.TopAlbums);
        TopTracks.ReplaceAll(r.TopTracks);
        HourBars.ReplaceAll(r.HourBars);
        MostSkipped.ReplaceAll(r.MostSkipped);
        ForgottenFavorites.ReplaceAll(r.ForgottenFavorites);
        RecentPlayCount = r.RecentPlayCount;
        _shortPlayIds = r.ShortPlayIds;
        HistoryFeed.ReplaceAll(r.HistoryRows.Prepend(_historyHeader));
        ApplyPlaylists(r.Playlists);
        IsEmptyNoteVisible = !r.HasPlayHistory;
        EmptyTitle = r.EmptyTitle;
        EmptyText = r.EmptyText;
    }

    /// <summary>The Library card: what's on disk, whatever the source.</summary>
    private void ApplyLibrary(StatisticsResult r)
    {
        TotalTracks = r.TotalTracks;
        TotalTracksText = r.TotalTracksText;
        TotalAlbumsText = r.TotalAlbumsText;
        TotalArtistsText = r.TotalArtistsText;
        TotalDuration = r.TotalDuration;
        LikedText = r.LikedText;
        AvgTrackLength = r.AvgTrackLength;
        LosslessPercentText = r.LosslessPercentText;
        HiResPercentText = r.HiResPercentText;
        AvgSampleRateText = r.AvgSampleRateText;
        AvgBitDepthText = r.AvgBitDepthText;
        FormatBreakdown.ReplaceAll(r.FormatBreakdown);
        LibrarySummary = r.Library with { Playlists = _settings?.TotalPlaylists ?? 0 };
    }

    // ── Listening summary ──

    private static void ComputeSummary(StatisticsResult r, ListeningReport report, DateTime nowLocal)
    {
        r.HasPlayHistory = report.LoggedPlays > 0;
        r.HasPeriodPlays = report.Plays > 0;
        r.PeriodCaption = DescribePeriod(report, nowLocal);
        r.LogCoverageText = report.FirstPlayLocal is not { } first ? ""
            : report.LoggedShortPlays > 0
                ? Loc.T("Stats.LogCoverageShort", ShortDate(first), PlaysLabel(report.LoggedPlays), Count(report.LoggedShortPlays))
                : Loc.T("Stats.LogCoverage", ShortDate(first), PlaysLabel(report.LoggedPlays));
        r.PlaysTip = Loc.T("Stats.PlaysTip", Count(report.ShortPlays));

        r.PlaysText = Count(report.Plays);
        if (report.PreviousPlays is { } previous && (previous > 0 || report.Plays > 0))
        {
            r.HasDelta = true;
            r.DeltaCaption = report.Period switch
            {
                ListeningPeriod.Last7Days => Loc.T("Stats.VsPrevious7Days"),
                ListeningPeriod.Last30Days => Loc.T("Stats.VsPrevious30Days"),
                _ => Loc.T("Stats.VsLastYear"),
            };
            r.DeltaTip = Loc.T("Stats.DeltaTip", Count(report.Plays), Count(previous));
            (r.DeltaText, r.IsDeltaUp, r.IsDeltaDown) = FormatDelta(report.Plays, previous);
        }
        else
        {
            r.DeltaCaption = r.PeriodCaption;
        }

        r.ListeningTimeText = FormatDuration(TimeSpan.FromTicks(report.ListenedTicks));
        r.ListeningDetailText = Loc.T("Stats.ListenedDetail", Count(report.CompletedPlays), Count(report.SkippedPlays));
        r.StreakText = DaysLabel(report.CurrentStreakDays);
        // The page's line is the record over the whole log; the Settings tab's figure sits among
        // the period's figures and counts inside the period.
        r.LongestStreakDaysText = DaysLabel(report.PeriodLongestStreakDays);
        r.LongestStreakText = Loc.T("Stats.LongestStreak", DaysLabel(report.LongestStreakDays));
        r.DaysWithMusicText = Count(report.PlayDays);
        r.UniqueArtistsText = Count(report.UniqueArtists);
        r.UniqueTracksText = report.UniqueTracks == 1
            ? Loc.T("Stats.SongCountOne")
            : Loc.T("Stats.SongCountMany", Count(report.UniqueTracks));
    }

    internal static (string Text, bool Up, bool Down) FormatDelta(int plays, int previous)
    {
        if (plays == previous) return (Loc.T("Stats.DeltaSame"), false, false);
        if (previous == 0) return (Loc.T("Stats.DeltaNew"), true, false);
        var change = (plays - previous) * 100.0 / previous;
        var magnitude = Math.Abs(change) < 1 ? "<1%" : $"{Math.Round(Math.Abs(change)).ToString("N0", CultureInfo.CurrentCulture)}%";
        return change > 0 ? ($"▲ {magnitude}", true, false) : ($"▼ {magnitude}", false, true);
    }

    private static string DescribePeriod(ListeningReport report, DateTime nowLocal) => report.Period switch
    {
        ListeningPeriod.Last7Days => Loc.T("Stats.RangeLast7Days"),
        ListeningPeriod.Last30Days => Loc.T("Stats.RangeLast30Days"),
        ListeningPeriod.ThisYear => Loc.T("Stats.RangeThisYear", nowLocal.Year),
        _ => report.FirstPlayLocal is { } first
            ? Loc.T("Stats.RangeAllTimeSince", ShortDate(first))
            : Loc.T("Stats.RangeAllTime"),
    };

    internal static List<StatsArtistTile> ArtistTiles(ListeningReport report, IReadOnlyList<Artist> artists,
        ArtistImageService? images)
    {
        var tiles = new List<StatsArtistTile>(report.TopArtists.Count);
        if (report.TopArtists.Count == 0) return tiles;

        var byName = new Dictionary<string, Artist>(artists.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var a in artists)
            if (!string.IsNullOrWhiteSpace(a.Name)) byName.TryAdd(a.Name.Trim(), a);

        for (var i = 0; i < report.TopArtists.Count; i++)
        {
            var entry = report.TopArtists[i];
            byName.TryGetValue(entry.Name, out var artist);
            tiles.Add(new StatsArtistTile
            {
                Rank = i + 1,
                Name = artist?.Name ?? entry.Name,
                PlaysText = PlaysLabel(entry.Plays),
                Plays = entry.Plays,
                // An artist only in the play history (its files left the library) still has the
                // portrait cached under its name's id (owner 10-09: Chase Atlantic showed blank).
                ImagePath = CachedArtistPhoto(artist ?? new Artist { Id = LibraryService.ComputeArtistId(entry.Name), Name = entry.Name }, images),
            });
        }
        return tiles;
    }

    /// <summary>
    /// The portrait the Artists page and Home already cached — never a download. Prefers the
    /// path the image service put on the library artist, then the cache file the service names
    /// for that artist (a portrait fetched in an earlier session), unless the user removed it.
    /// </summary>
    internal static string? CachedArtistPhoto(Artist artist, ArtistImageService? images)
    {
        if (!string.IsNullOrEmpty(artist.ImagePath)) return artist.ImagePath;
        if (images == null) return null;
        try
        {
            if (images.IsImageRemoved(artist.Id) || !images.HasCachedImage(artist.Id)) return null;
            return images.GetCachedImagePath(artist.Id);
        }
        catch (Exception)
        {
            return null; // an unreadable cache folder just means a placeholder
        }
    }

    internal static List<StatsRankRow> AlbumRows(ListeningReport report, IReadOnlyDictionary<Guid, Album> albumsById)
    {
        var max = report.TopAlbums.Count > 0 ? report.TopAlbums[0].Plays : 0;
        return report.TopAlbums.Select((entry, i) =>
        {
            albumsById.TryGetValue(entry.AlbumId, out var album);
            return new StatsRankRow
            {
                Rank = i + 1,
                Title = album?.Name ?? entry.Name,
                Subtitle = album?.Artist ?? entry.Subtitle,
                PlaysText = PlaysLabel(entry.Plays),
                Plays = entry.Plays,
                ArtworkPath = NonEmpty(album?.ArtworkPath) ?? NonEmpty(entry.Track?.AlbumArtworkPath),
                Fraction = max > 0 ? (double)entry.Plays / max : 0,
                AlbumId = entry.AlbumId,
            };
        }).ToList();
    }

    private static List<StatsRankRow> TrackRows(ListeningReport report, IReadOnlyDictionary<Guid, Album> albumsById)
    {
        var max = report.TopTracks.Count > 0 ? report.TopTracks[0].Plays : 0;
        return report.TopTracks.Select((entry, i) => new StatsRankRow
        {
            Rank = i + 1,
            Title = entry.Name,
            Subtitle = entry.Subtitle,
            PlaysText = PlaysLabel(entry.Plays),
            Plays = entry.Plays,
            ArtworkPath = NonEmpty(entry.Track?.AlbumArtworkPath),
            Fraction = max > 0 ? (double)entry.Plays / max : 0,
            AlbumId = entry.AlbumId,
        }).ToList();
    }

    private static void ComputeHours(StatisticsResult r, ListeningReport report)
    {
        (r.HourBars, r.PeakHourText) = HourChart(report.HourCounts);
        r.PeakHour = r.HourBars.FirstOrDefault(b => b.IsPeak)?.Hour ?? -1;
    }

    /// <summary>The Listening by Hour bars and the peak line for plays per hour (also one
    /// playlist's, Top Playlists).</summary>
    internal static (List<StatsHourBar> Bars, string PeakText) HourChart(IReadOnlyList<int> counts)
    {
        var bars = new List<StatsHourBar>(24);
        var max = counts.Max();
        var total = counts.Sum();
        var peak = max > 0 ? Array.IndexOf(counts.ToArray(), max) : -1;

        for (var hour = 0; hour < 24; hour++)
        {
            var count = counts[hour];
            var fraction = max > 0 ? (double)count / max : 0;
            bars.Add(new StatsHourBar
            {
                Hour = hour,
                Count = count,
                Fraction = fraction,
                BarHeight = count == 0 ? 0 : Math.Max(StatsHourBar.MinBarHeight, fraction * StatsHourBar.ChartHeight),
                IsPeak = hour == peak,
                Label = hour % 3 == 0 ? $"{hour:00}" : string.Empty,
                Tooltip = Loc.T("Stats.HourTip", $"{hour:00}:00", $"{hour:00}:59", PlaysLabel(count)),
            });
        }

        return (bars, peak >= 0
            ? Loc.T("Stats.PeakHour", $"{peak:00}:00", Percent(max, total))
            : "");
    }

    private static List<StatsSkipRow> SkipRows(ListeningReport report) =>
        report.MostSkipped.Select(s => new StatsSkipRow
        {
            Title = s.Title,
            Subtitle = s.Artist,
            RateText = $"{Math.Round(s.Rate * 100).ToString("N0", CultureInfo.CurrentCulture)}%",
            DetailText = Loc.T("Stats.SkipDetail", Count(s.Skips), Count(s.Plays)),
            Fraction = s.Rate,
            ArtworkPath = NonEmpty(s.Track?.AlbumArtworkPath),
        }).ToList();

    /// <summary>
    /// Loved or 4★+ songs not played in six months. "Last played" is the later of the
    /// track's own LastPlayed and its last logged play: a re-added file starts with no
    /// LastPlayed while the log still remembers it.
    /// </summary>
    private static List<StatsRankRow> ForgottenFavoriteRows(IReadOnlyList<Track> tracks, ListeningReport report,
        IReadOnlyDictionary<Guid, Album> albumsById, DateTime nowLocal)
    {
        const int MaxRows = 5;
        var nowUtc = nowLocal.ToUniversalTime();
        var cutoff = nowUtc.AddMonths(-6);
        return tracks
            .Where(t => (t.IsFavorite || t.Rating >= 4) && !t.IsDisliked)
            .Select(t =>
            {
                DateTime? last = t.LastPlayed;
                if (report.LastPlayedUtc.TryGetValue(t.Id, out var logged) && (last == null || logged > last))
                    last = logged;
                return (Track: t, Last: last);
            })
            .Where(x => x.Last == null || x.Last < cutoff)
            .OrderBy(x => x.Last ?? DateTime.MinValue)
            .Take(MaxRows)
            .Select(x => new StatsRankRow
            {
                Title = x.Track.Title,
                Subtitle = x.Track.Artist,
                PlaysText = x.Last == null
                    ? Loc.T("Stats.NeverPlayed")
                    : Loc.T("Stats.LastPlayed", FormatAge(nowUtc - x.Last.Value)),
                ArtworkPath = NonEmpty(x.Track.AlbumArtworkPath),
                AlbumId = x.Track.AlbumId,
            })
            .ToList();
    }

    private static void BuildHistoryRows(StatisticsResult r, ListeningReport report, DateTime nowLocal)
    {
        var rows = r.HistoryRows;
        r.ShortPlayIds = report.ShortRecent.Where(e => e.Id != null).Select(e => e.Id!.Value).ToList();
        if (report.Recent.Count == 0)
        {
            rows.Add(new StatsFeedEmpty
            {
                Text = report.LoggedPlays == 0 ? Loc.T("Statistics.NoPlaysRecordedYet") : Loc.T("Stats.NoPlaysInPeriod"),
            });
            return;
        }

        var culture = CultureInfo.CurrentCulture;
        // Weekday and month names in the UI language, beside its "Today" and "Yesterday".
        var language = Loc.Instance.Culture;
        var today = nowLocal.Date;
        // A day's x takes the plays of the day cut off within 30 s too (they show nowhere).
        var shortByDay = ShortPlayIdsByDay(report);
        var i = 0;
        while (i < report.Recent.Count)
        {
            var day = report.Recent[i].PlayedLocal.Date;
            var end = i;
            while (end < report.Recent.Count && report.Recent[end].PlayedLocal.Date == day) end++;

            rows.Add(new StatsDayHeader
            {
                Text = DayLabel(day, today, language),
                CountText = PlaysLabel(end - i),
                PlayIds = PlayIdsOf(report, i, end, shortByDay.GetValueOrDefault(day)),
            });
            for (; i < end; i++)
            {
                var play = report.Recent[i];
                rows.Add(new StatsPlayRow
                {
                    Title = play.Track?.Title ?? play.Event.Title,
                    Artist = play.Track?.Artist ?? play.Event.Artist,
                    Album = play.Track != null && Track.IsRealAlbumName(play.Track.Album) ? play.Track.Album : string.Empty,
                    TimeText = play.PlayedLocal.ToString("t", culture),
                    Skipped = play.Event.Skipped,
                    ArtworkPath = NonEmpty(play.Track?.AlbumArtworkPath),
                    PlayId = play.Event.Id,
                    Device = play.Event.Device,
                });
            }
        }
        r.RecentPlayCount = report.Recent.Count;
    }

    // ── Library ──

    private static void ComputeLibrary(StatisticsResult r, IReadOnlyList<Track> tracks, int albumCount, int artistCount)
    {
        long durationTicks = 0;
        int lossless = 0, hiRes = 0, liked = 0;
        long rateSum = 0, depthSum = 0;
        int rateCount = 0, depthCount = 0;
        var formats = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var t in tracks)
        {
            durationTicks += t.Duration.Ticks;
            if (t.IsLossless) lossless++;
            if (t.IsHiResLossless) hiRes++;
            if (t.IsFavorite) liked++;
            if (t.SampleRate > 0) { rateSum += t.SampleRate; rateCount++; }
            if (t.BitsPerSample > 0) { depthSum += t.BitsPerSample; depthCount++; }
            var label = FormatLabel(t);
            formats[label] = formats.GetValueOrDefault(label) + 1;
        }

        var total = tracks.Count;
        r.Library = StatsLibrarySummary.From(total, albumCount, artistCount, durationTicks, lossless, hiRes, liked);
        r.TotalTracks = total;
        r.TotalTracksText = Count(total);
        r.TotalAlbumsText = Count(albumCount);
        r.TotalArtistsText = Count(artistCount);
        r.TotalDuration = FormatDuration(TimeSpan.FromTicks(durationTicks));
        r.LikedText = Count(liked);
        // The library's own average. This chip used to show the average logged play,
        // which on a log of songs that left the library is the 3.5-minute fallback (3:30).
        r.AvgTrackLength = total > 0 ? FormatClock(TimeSpan.FromTicks(durationTicks / total)) : "0:00";
        r.LosslessPercentText = Percent(lossless, total);
        r.HiResPercentText = Percent(hiRes, total);
        r.AvgSampleRateText = rateCount > 0
            ? $"{(rateSum / (double)rateCount / 1000.0).ToString("0.#", CultureInfo.CurrentCulture)} kHz"
            : "N/A";
        r.AvgBitDepthText = depthCount > 0
            ? $"{(depthSum / (double)depthCount).ToString("0", CultureInfo.CurrentCulture)}-bit"
            : "N/A";

        var max = formats.Count > 0 ? formats.Values.Max() : 0;
        r.FormatBreakdown = formats
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new StatsFormatRow
            {
                Label = kv.Key,
                Count = kv.Value,
                Fraction = max > 0 ? (double)kv.Value / max : 0,
                ValueText = $"{Count(kv.Value)} · {Percent(kv.Value, total)}",
            })
            .ToList();
    }

    /// <summary>Display label for the format breakdown: codec short name when known,
    /// otherwise a label derived from the codec string or file extension. Also what decides
    /// which songs a row's list shows (<see cref="FormatSongsScope"/>, GitHub #281).</summary>
    internal static string FormatLabel(Track track)
    {
        var shortName = track.CodecShortName;
        if (!string.IsNullOrEmpty(shortName)) return shortName;

        var codec = (track.Codec ?? string.Empty).ToLowerInvariant();
        if (codec.Contains("mpeg") || codec.Contains("mp3")) return "MP3";
        if (codec.Contains("aac")) return "AAC";
        if (codec.Contains("vorbis")) return "OGG";
        if (codec.Contains("opus")) return "OPUS";
        if (codec.Contains("wma") || codec.Contains("windows media")) return "WMA";

        var ext = Path.GetExtension(track.FilePath).TrimStart('.').ToUpperInvariant();
        return string.IsNullOrEmpty(ext) ? "Unknown" : ext;
    }

    // ── Formatting helpers ──

    private static string? NonEmpty(string? path) => string.IsNullOrEmpty(path) ? null : path;

    /// <summary>A count with the culture's digit grouping ("123,456"): every figure on this page
    /// and on the Settings › Statistics tab.</summary>
    internal static string Count(long count) => count.ToString("N0", CultureInfo.CurrentCulture);

    internal static string PlaysLabel(int plays) =>
        plays == 1 ? Loc.T("Stats.PlayCountOne") : Loc.T("Stats.PlayCountMany", Count(plays));

    private static string DaysLabel(int days) =>
        days == 1 ? Loc.T("Stats.DayCountOne") : Loc.T("Stats.DayCountMany", Count(days));

    /// <summary>
    /// Share of a total. A non-zero share under 0.1% reads "&lt;0.1%": "0.#" rounded one MP3 in
    /// a 4,353-track library to "0%" (owner screenshot 10-09, "MP3 0%").
    /// </summary>
    internal static string Percent(long part, long total)
    {
        if (total <= 0 || part <= 0) return "0%";
        var pct = part * 100.0 / total;
        if (pct < 0.05) return $"<{0.1.ToString("0.0", CultureInfo.CurrentCulture)}%";
        return $"{pct.ToString("0.#", CultureInfo.CurrentCulture)}%";
    }

    /// <summary>"4:00", or "1:15:00" from an hour up (m\:ss alone dropped the hours).</summary>
    internal static string FormatClock(TimeSpan span) =>
        span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"m\:ss");

    /// <summary>Every duration on this page and the Settings tab, library length and time listened
    /// alike ("14d 12h 10m", "3h 5m", "42 min", in the UI language). Listening time used its own
    /// hours-only format ("348h 10m") beside the library's days, so one screen read two ways.</summary>
    internal static string FormatDuration(TimeSpan duration) => DurationText.Short(duration);

    /// <summary>"Dec 14, 2025", "14. Dez. 2025": the UI language's words and order, as the album
    /// page's dates (owner 11-30). A fixed "MMM d, yyyy" in the regional culture wrote
    /// "Verlauf seit Dec 14, 2025" in German on an English Windows.</summary>
    private static string ShortDate(DateTime local) =>
        LocalDateFormat.Date(local, Loc.Instance.Culture, shortMonth: true);

    private static string DayLabel(DateTime day, DateTime today, CultureInfo culture)
    {
        if (day == today) return Loc.T("Stats.Today");
        if (day == today.AddDays(-1)) return Loc.T("Stats.Yesterday");
        return day.Year == today.Year
            ? $"{day.ToString("dddd", culture)}, {day.ToString(culture.DateTimeFormat.MonthDayPattern, culture)}"
            : day.ToString("D", culture);
    }

    private static string FormatAge(TimeSpan age)
    {
        if (age.TotalDays >= 365)
        {
            var years = (int)(age.TotalDays / 365);
            return years == 1 ? Loc.T("Stats.YearAgo") : Loc.Plural("Stats.YearsAgo", years);
        }
        var months = Math.Max(1, (int)(age.TotalDays / 30));
        return months == 1 ? Loc.T("Stats.MonthAgo") : Loc.Plural("Stats.MonthsAgo", months);
    }
}

// ── Row models (display-ready; built off the UI thread) ──

/// <summary>One portrait in the Top Artists row.</summary>
public sealed class StatsArtistTile
{
    public int Rank { get; init; }
    public string Name { get; init; } = string.Empty;
    public string PlaysText { get; init; } = string.Empty;
    /// <summary>The play count alone, for lists whose column header says "Plays" once.</summary>
    public int Plays { get; init; }
    public string PlaysCountText => StatisticsViewModel.Count(Plays);
    public string? ImagePath { get; init; }
    public bool HasImage => !string.IsNullOrEmpty(ImagePath);
    /// <summary>GitHub #222: a Last.fm artist the library has; a click opens its page.</summary>
    public bool IsLinked { get; init; }
}

/// <summary>A ranked album or song (Top Albums / Top Songs), or a Forgotten Favorite (Rank 0).</summary>
public sealed class StatsRankRow
{
    public int Rank { get; init; }
    public string RankText => Rank > 0 ? Rank.ToString(CultureInfo.CurrentCulture) : string.Empty;
    public bool IsPodium => Rank is >= 1 and <= 3;
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string PlaysText { get; init; } = string.Empty;
    /// <summary>The play count alone, for lists whose column header says "Plays" once.</summary>
    public int Plays { get; init; }
    public string PlaysCountText => StatisticsViewModel.Count(Plays);
    public string? ArtworkPath { get; init; }
    public bool HasArtwork => !string.IsNullOrEmpty(ArtworkPath);
    /// <summary>Plays relative to the list's leader (0–1).</summary>
    public double Fraction { get; init; }
    public Guid AlbumId { get; init; }
    /// <summary>GitHub #222: a Last.fm album or song the library has; a click opens its album.</summary>
    public bool IsLinked { get; init; }
    /// <summary>The row whose details are shown (Top Playlists: the playlist of the hour chart).</summary>
    public bool IsPicked { get; init; }
}

/// <summary>One hour column of the Listening by Hour chart.</summary>
public sealed class StatsHourBar
{
    public const double ChartHeight = 96;
    public const double MinBarHeight = 3;

    public int Hour { get; init; }
    public int Count { get; init; }
    public double Fraction { get; init; }
    public double BarHeight { get; init; }
    public bool IsPeak { get; init; }
    /// <summary>Axis label every third hour ("00", "03" … "21"), empty otherwise.</summary>
    public string Label { get; init; } = string.Empty;
    public string Tooltip { get; init; } = string.Empty;
}

/// <summary>A Most Skipped row.</summary>
public sealed class StatsSkipRow
{
    public string Title { get; init; } = string.Empty;
    public string Subtitle { get; init; } = string.Empty;
    public string RateText { get; init; } = string.Empty;
    public string DetailText { get; init; } = string.Empty;
    /// <summary>Skip rate (0–1), drawn as the row's bar.</summary>
    public double Fraction { get; init; }
    public string? ArtworkPath { get; init; }
    public bool HasArtwork => !string.IsNullOrEmpty(ArtworkPath);
}

/// <summary>A Format Breakdown bar.</summary>
public sealed class StatsFormatRow
{
    public string Label { get; init; } = string.Empty;
    /// <summary>Songs counted under the label: the length of its list (GitHub #281).</summary>
    public int Count { get; init; }
    /// <summary>The count alone (Settings › Statistics' Formats chips).</summary>
    public string CountText => StatisticsViewModel.Count(Count);
    /// <summary>The row's tooltip and accessible name (a click lists its songs).</summary>
    public string OpenTip => Loc.T("Stats.FormatRowTip", Label);
    public double Fraction { get; init; }
    public string ValueText { get; init; } = string.Empty;
}

/// <summary>First item of the Play History feed: the hour chart and the two short lists.</summary>
public sealed class StatsHistoryHeader
{
    public StatsHistoryHeader(StatisticsViewModel owner) => Owner = owner;
    public StatisticsViewModel Owner { get; }
}

/// <summary>A day heading in the Play History feed.</summary>
public sealed class StatsDayHeader
{
    public string Text { get; init; } = string.Empty;
    public string CountText { get; init; } = string.Empty;
    /// <summary>The day's plays shown (Remove this day's plays).</summary>
    public IReadOnlyList<Guid> PlayIds { get; init; } = Array.Empty<Guid>();
}

/// <summary>One logged play in the Play History feed.</summary>
public sealed class StatsPlayRow
{
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    /// <summary>Empty when the song left the library (the log keeps no album).</summary>
    public string Album { get; init; } = string.Empty;
    public string TimeText { get; init; } = string.Empty;
    public bool Skipped { get; init; }
    public string? ArtworkPath { get; init; }
    public bool HasArtwork => !string.IsNullOrEmpty(ArtworkPath);
    /// <summary>The logged play (Remove from history).</summary>
    public Guid? PlayId { get; init; }
    /// <summary>The device that logged the play (null: this computer).</summary>
    public string? Device { get; init; }
    /// <summary>Its name on the row ("Galaxy S23"), only while plays come from more than one
    /// device and All devices is picked (StatisticsViewModel.Devices); empty otherwise.</summary>
    public string DeviceText { get; set; } = string.Empty;
    public bool HasDeviceText => DeviceText.Length > 0;
}

/// <summary>The feed's empty state (no plays in the period, or none logged yet).</summary>
public sealed class StatsFeedEmpty
{
    public string Text { get; init; } = string.Empty;
}

/// <summary>
/// The library's audio quality as Apple Music's three tiers, which never overlap: Hi-Res
/// Lossless (<see cref="Track.IsHiResLossless"/>), Lossless (the rest of
/// <see cref="Track.IsLossless"/>: CD quality up to 24-bit/48 kHz) and Lossy. The tab used to
/// show "475 Lossless · 3 Hi-Res Lossless · 5 Lossy" for 480 songs: Hi-Res was counted twice.
/// </summary>
public sealed record StatsQualitySplit
{
    /// <summary>A tier this small still gets a visible sliver of the bar.</summary>
    internal const double MinSegment = 0.012;

    public int HiRes { get; init; }
    public int Lossless { get; init; }
    public int Lossy { get; init; }
    public int Total => HiRes + Lossless + Lossy;

    public bool HasHiRes => HiRes > 0;
    public bool HasLossless => Lossless > 0;
    public bool HasLossy => Lossy > 0;

    /// <summary>Share of the bar per tier (0–1, summing to 1 when there are songs).</summary>
    public double HiResFraction { get; init; }
    public double LosslessFraction { get; init; }
    public double LossyFraction { get; init; }

    /// <summary>"452 · 6.2%" — count and share, like the Formats rows.</summary>
    public string HiResText => Line(HiRes);
    public string LosslessText => Line(Lossless);
    public string LossyText => Line(Lossy);

    /// <summary>"98.7% lossless": both lossless tiers together.</summary>
    public string LosslessShareText => Loc.T("Stats.LosslessShare", StatisticsViewModel.Percent(HiRes + Lossless, Total));

    private string Line(int n) => $"{StatisticsViewModel.Count(n)} · {StatisticsViewModel.Percent(n, Total)}";

    public static StatsQualitySplit From(int hiRes, int losslessIncludingHiRes, int total)
    {
        var lossless = Math.Max(0, losslessIncludingHiRes - hiRes);
        var lossy = Math.Max(0, total - losslessIncludingHiRes);
        var shares = new[] { hiRes, lossless, lossy }
            .Select(n => n <= 0 || total <= 0 ? 0 : Math.Max(MinSegment, (double)n / total))
            .ToArray();
        var sum = shares.Sum();
        return new StatsQualitySplit
        {
            HiRes = hiRes, Lossless = lossless, Lossy = lossy,
            HiResFraction = sum > 0 ? shares[0] / sum : 0,
            LosslessFraction = sum > 0 ? shares[1] / sum : 0,
            LossyFraction = sum > 0 ? shares[2] / sum : 0,
        };
    }
}

/// <summary>
/// The Library block both surfaces show (Settings › Statistics and the Statistics page): the
/// same six figures, formatted once, and the quality split. Display-ready, built off the UI
/// thread in one pass over the library.
/// </summary>
public sealed record StatsLibrarySummary
{
    public static StatsLibrarySummary Empty { get; } = Build(Array.Empty<Track>(), 0, 0);

    public int Songs { get; init; }
    public bool HasSongs => Songs > 0;
    public string SongsText { get; init; } = "0";
    public string AlbumsText { get; init; } = "0";
    public string ArtistsText { get; init; } = "0";
    public int Playlists { get; init; }
    public string PlaylistsText => StatisticsViewModel.Count(Playlists);
    /// <summary>No playlists yet: the figure is drawn quieter than the real ones.</summary>
    public bool IsPlaylistsZero => Playlists == 0;
    public string DurationText { get; init; } = "";
    public string AvgLengthText { get; init; } = "0:00";
    public int Liked { get; init; }
    public string LikedText => StatisticsViewModel.Count(Liked);
    public bool IsLikedZero => Liked == 0;
    public StatsQualitySplit Quality { get; init; } = StatsQualitySplit.From(0, 0, 0);

    public static StatsLibrarySummary Build(IReadOnlyList<Track> tracks, int albumCount, int artistCount)
    {
        long durationTicks = 0;
        int lossless = 0, hiRes = 0, liked = 0;
        foreach (var t in tracks)
        {
            durationTicks += t.Duration.Ticks;
            if (t.IsLossless) lossless++;
            if (t.IsHiResLossless) hiRes++;
            if (t.IsFavorite) liked++;
        }
        return From(tracks.Count, albumCount, artistCount, durationTicks, lossless, hiRes, liked);
    }

    /// <summary>The summary from sums a caller's own pass over the library already has.</summary>
    internal static StatsLibrarySummary From(int total, int albumCount, int artistCount,
        long durationTicks, int lossless, int hiRes, int liked)
    {
        return new StatsLibrarySummary
        {
            Songs = total,
            SongsText = StatisticsViewModel.Count(total),
            AlbumsText = StatisticsViewModel.Count(albumCount),
            ArtistsText = StatisticsViewModel.Count(artistCount),
            DurationText = StatisticsViewModel.FormatDuration(TimeSpan.FromTicks(durationTicks)),
            AvgLengthText = total > 0 ? StatisticsViewModel.FormatClock(TimeSpan.FromTicks(durationTicks / total)) : "0:00",
            Liked = liked,
            Quality = StatsQualitySplit.From(hiRes, lossless, total),
        };
    }
}
