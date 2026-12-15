using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.Mobile.ViewModels;

/// <summary>One ranked song, artist or album of the Listening Stats page.</summary>
public sealed record ListeningStatsRow(int Rank, string Title, string Subtitle, string PlaysText, Track? Track, Guid AlbumId, string? ArtworkPath)
{
    public string RankText => Rank.ToString(CultureInfo.InvariantCulture);
    public bool HasSubtitle => !string.IsNullOrEmpty(Subtitle);

    /// <summary>What a screen reader says: "1, Work, Rihanna, 42 plays".</summary>
    public string AccessibleName => HasSubtitle ? $"{RankText}, {Title}, {Subtitle}, {PlaysText}" : $"{RankText}, {Title}, {PlaysText}";
}

/// <summary>
/// Listening Stats (Discord #mobile-beta, Duckyvictus 11-29: the desktop's Statistics page on the
/// phone, with a summary card; Jafezy 11-22: on Home and in Settings): the figures of one period - today, the last 7 or 30 days, this
/// year or all time - from the desktop page's own calculation (<see cref="ListeningReportBuilder"/>
/// over the play log, shared through Noctis.UI), so the two never disagree on what a play is.
///
/// What the phone has: its own play log (<see cref="LibraryViewModel.History"/>, every play made
/// on this phone for as long as Settings › Listening History keeps them). The computer's plays
/// reach the phone only as each song's count and last play (the account sync), not as dated
/// plays, so no period can hold them: the page counts the phone's plays and says so.
///
/// One instance on the shell, shared by Home's card and Settings › Listening History (the phone's
/// existing history page, which the card opens and these figures extend), so the card shows the
/// period last picked there. The report is built off the UI thread, and a new play refreshes it a
/// moment after the song change (never inside it).
/// </summary>
public sealed partial class ListeningStatsViewModel : ObservableObject
{
    private readonly ShellViewModel _shell;
    private int _generation;
    private ListeningReport? _report;

    public ListeningStatsViewModel(ShellViewModel shell)
    {
        _shell = shell;
        _shell.Player.PlayRecorded += (_, _) => ScheduleRefresh();
        _shell.Library.Refreshed += (_, _) => ScheduleRefresh();
    }

    /// <summary>Runs the report's build; tests run it in place.</summary>
    internal Func<Func<ListeningReport>, Task<ListeningReport>> RunBackground { get; set; } = work => Task.Run(work);

    /// <summary>The clock the periods are measured from; tests pin it.</summary>
    internal Func<DateTime> NowLocal { get; set; } = () => DateTime.Now;

    /// <summary>How long after a play (or a library refresh) the figures are rebuilt: after the
    /// song change has drawn, and once for a burst of them.</summary>
    internal static TimeSpan RefreshDelay { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The latest rebuild; tests await it.</summary>
    internal Task PendingRefresh { get; private set; } = Task.CompletedTask;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsToday), nameof(IsWeek), nameof(IsMonth), nameof(IsYear), nameof(IsAllTime))]
    private ListeningPeriod _period = ListeningPeriod.AllTime;

    public bool IsToday => Period == ListeningPeriod.Today;
    public bool IsWeek => Period == ListeningPeriod.Last7Days;
    public bool IsMonth => Period == ListeningPeriod.Last30Days;
    public bool IsYear => Period == ListeningPeriod.ThisYear;
    public bool IsAllTime => Period == ListeningPeriod.AllTime;

    /// <summary>The phone's log holds a play at all: Home's card shows.</summary>
    [ObservableProperty] private bool _hasHistory;

    /// <summary>The period holds a play: the figures show, else "No plays in this period".</summary>
    [ObservableProperty] private bool _hasPlays;

    [ObservableProperty] private string _rangeText = string.Empty;
    [ObservableProperty] private string _playsText = "0";
    [ObservableProperty] private string _listenedText = string.Empty;
    [ObservableProperty] private string _songsText = "0";
    [ObservableProperty] private string _artistsText = "0";
    [ObservableProperty] private string _streakText = string.Empty;
    [ObservableProperty] private string _longestStreakText = string.Empty;
    [ObservableProperty] private string _topSongTitle = string.Empty;
    [ObservableProperty] private string _topSongArtist = string.Empty;
    [ObservableProperty] private bool _hasTopSong;
    [ObservableProperty] private IReadOnlyList<ListeningStatsRow> _topSongs = Array.Empty<ListeningStatsRow>();
    [ObservableProperty] private IReadOnlyList<ListeningStatsRow> _topArtists = Array.Empty<ListeningStatsRow>();
    [ObservableProperty] private IReadOnlyList<ListeningStatsRow> _topAlbums = Array.Empty<ListeningStatsRow>();
    [ObservableProperty] private bool _hasTopArtists;
    [ObservableProperty] private bool _hasTopAlbums;

    /// <summary>The card's screen-reader name: its figures in one sentence.</summary>
    public string CardName => HasPlays
        ? Loc.T("Mobile.Stats.CardName", RangeText, PlaysText, ListenedText, SongsText)
        : Loc.T("Mobile.Stats.Title");

    partial void OnPeriodChanged(ListeningPeriod value) => Refresh();

    [RelayCommand]
    private void SetPeriod(ListeningPeriod period) => Period = period;

    private void ScheduleRefresh()
    {
        var generation = ++_generation;
        PendingRefresh = DelayedRefreshAsync(generation);
    }

    private async Task DelayedRefreshAsync(int generation)
    {
        await Task.Delay(RefreshDelay);
        if (generation == _generation) await RefreshAsync();
    }

    /// <summary>Rebuilds the figures now (the page opened, the period changed, the log was cleared).</summary>
    public void Refresh() => PendingRefresh = RefreshAsync();

    private async Task RefreshAsync()
    {
        var generation = ++_generation;
        // Snapshots on this thread: the log's is immutable, the library's list is copied.
        var events = _shell.Library.History?.Events ?? Array.Empty<PlayHistoryEvent>();
        var tracks = _shell.Library.Service.Tracks.ToArray();
        var period = Period;
        var now = NowLocal();
        ListeningReport report;
        try
        {
            report = await RunBackground(() => ListeningReportBuilder.Build(events, new PlayEventResolver(tracks), period, now));
        }
        catch (Exception ex)
        {
            DebugLog.Write("Stats", $"Listening stats failed: {ex.Message}");
            return;
        }
        if (generation != _generation) return;   // a newer rebuild (another period) wins
        Apply(report, events.Count > 0, now);
    }

    private void Apply(ListeningReport report, bool hasHistory, DateTime now)
    {
        _report = report;
        var culture = Loc.Instance.Culture;
        string Count(int n) => n.ToString("N0", culture);

        HasHistory = hasHistory;
        HasPlays = report.Plays > 0;
        RangeText = report.Period switch
        {
            ListeningPeriod.Today => Loc.T("Stats.Today"),
            ListeningPeriod.Last7Days => Loc.T("Stats.RangeLast7Days"),
            ListeningPeriod.Last30Days => Loc.T("Stats.RangeLast30Days"),
            ListeningPeriod.ThisYear => Loc.T("Stats.RangeThisYear", now.Year),
            _ => Loc.T("Stats.RangeAllTime"),
        };
        PlaysText = Count(report.Plays);
        ListenedText = ListeningHistoryViewModel.FormatTotal(report.ListenedTicks);
        SongsText = Count(report.UniqueTracks);
        ArtistsText = Count(report.UniqueArtists);
        StreakText = Days(report.CurrentStreakDays);
        LongestStreakText = Loc.T("Stats.StreakLabel") + " · " + Loc.T("Stats.LongestStreak", Days(report.LongestStreakDays));

        var top = report.TopTracks.FirstOrDefault();
        HasTopSong = top != null;
        TopSongTitle = top?.Name ?? string.Empty;
        TopSongArtist = top?.Subtitle ?? string.Empty;

        // Each top song's plays and, when it is still in the library, the time it was heard in
        // the period (Duckyvictus 11-21): the report's own per-play listening time, added up.
        var heard = new Dictionary<Guid, long>();
        foreach (var play in report.Recent)
            if (play.Track is { } t) heard[t.Id] = heard.GetValueOrDefault(t.Id) + play.ListenedTicks;
        TopSongs = Rows(report.TopTracks, artwork: r => r.Track?.AlbumArtworkPath,
            heard: r => r.Track is { } t && heard.TryGetValue(t.Id, out var ticks) && ticks > 0 ? ticks : null);
        TopArtists = Rows(report.TopArtists, artwork: r => _shell.ArtistPhotos?.CachedPhoto(r.Name) ?? r.Track?.AlbumArtworkPath);
        TopAlbums = Rows(report.TopAlbums, artwork: r => r.Track?.AlbumArtworkPath);
        HasTopArtists = TopArtists.Count > 0;
        HasTopAlbums = TopAlbums.Count > 0;
        OnPropertyChanged(nameof(CardName));
    }

    private static string Days(int days) =>
        days == 1 ? Loc.T("Stats.DayCountOne") : Loc.T("Stats.DayCountMany", days.ToString("N0", Loc.Instance.Culture));

    private static IReadOnlyList<ListeningStatsRow> Rows(IReadOnlyList<ListeningRank> ranks, Func<ListeningRank, string?> artwork,
        Func<ListeningRank, long?>? heard = null) =>
        ranks.Select((r, i) =>
        {
            var plays = Loc.Plural("Mobile.Count.Plays", r.Plays);
            if (heard?.Invoke(r) is { } ticks) plays = $"{plays} · {ListeningHistoryViewModel.FormatTotal(ticks)}";
            return new ListeningStatsRow(i + 1, r.Name, r.Subtitle, plays, r.Track, r.AlbumId, artwork(r));
        }).ToList();

    /// <summary>A top song tapped: it plays (a song that left the library has nothing to play).</summary>
    [RelayCommand]
    private void PlaySong(ListeningStatsRow? row)
    {
        if (row?.Track is { } track) _shell.Player.PlayTracks(new[] { track }, 0);
    }

    /// <summary>The UI language changed: the figures' words re-read.</summary>
    public void Relabel()
    {
        if (_report is { } report) Apply(report, HasHistory, NowLocal());
    }
}
