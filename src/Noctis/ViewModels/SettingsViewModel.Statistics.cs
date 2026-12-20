using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>
/// Settings › Statistics in layout B (owner 12-20, "B, Tabs": "make sure all of the placements are
/// correct and the information is accurate"): Overview, Top played, Library and History, and a
/// period pill in the header. Every figure is the Statistics page's own for the same period (and
/// All devices, the library as the source): <see cref="StatisticsViewModel.ComputeForSettingsTab"/>
/// runs the page's code. Library figures do not follow the period; the streaks span the whole log,
/// as on the page (StatisticsReportTests.Streaks_SpanTheWholeLog_WhateverThePeriod).
/// </summary>
public partial class SettingsViewModel
{
    // ── Period pill ──

    /// <summary>The window every listening figure of the tab covers (All time until another is
    /// picked; remembered while the app runs, never saved).</summary>
    [ObservableProperty] private ListeningPeriod _statsPeriod = ListeningPeriod.AllTime;

    /// <summary>The pill's choices: the Statistics page's own four, in its words.</summary>
    public IReadOnlyList<StatsPeriodOption> StatsPeriodOptions { get; private set; } = BuildStatsPeriodOptions();

    private static IReadOnlyList<StatsPeriodOption> BuildStatsPeriodOptions() => new StatsPeriodOption[]
    {
        new(ListeningPeriod.Last7Days, "Stats.Period7Days"),
        new(ListeningPeriod.Last30Days, "Stats.Period30Days"),
        new(ListeningPeriod.ThisYear, "Stats.PeriodYear"),
        new(ListeningPeriod.AllTime, "Stats.PeriodAll"),
    };

    /// <summary>The pill's picked choice (two-way with its ComboBox).</summary>
    public StatsPeriodOption? StatsPeriodChoice
    {
        get => StatsPeriodOptions.FirstOrDefault(o => o.Period == StatsPeriod);
        set { if (value is not null) StatsPeriod = value.Period; }
    }

    partial void OnStatsPeriodChanged(ListeningPeriod value)
    {
        OnPropertyChanged(nameof(StatsPeriodChoice));
        RefreshLibraryStats();
    }

    /// <summary>The UI language changed: the pill's words, and every figure's words, again.</summary>
    private void RelabelStatistics()
    {
        StatsPeriodOptions = BuildStatsPeriodOptions();
        OnPropertyChanged(nameof(StatsPeriodOptions));
        OnPropertyChanged(nameof(StatsPeriodChoice));
        OnPropertyChanged(nameof(StatsEmptyText));
        if (SelectedSettingsTab == TabStatistics) RefreshLibraryStats();
    }

    /// <summary>The clock the periods are counted from (tests fix it).</summary>
    internal Func<DateTime> StatsNow { get; set; } = () => DateTime.Now;

    // ── Overview ──

    /// <summary>The log holds a play (any period): picks the empty line's words.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatsEmptyText))] private bool _statsHasPlayHistory;

    /// <summary>What a listening card says without plays in the period: "No plays recorded yet"
    /// for an empty log, "No plays in this period" otherwise (the page's two lines), in the
    /// language of the moment.</summary>
    public string StatsEmptyText => Loc.T(StatsHasPlayHistory ? "Stats.NoPlaysInPeriod" : "Statistics.NoPlaysRecordedYet");

    /// <summary>Local days of the period with a counted play.</summary>
    [ObservableProperty] private string _statsDaysWithMusic = "0";

    /// <summary>"18 days": the page's longest streak (whole log).</summary>
    [ObservableProperty] private string _statsLongestStreak = string.Empty;

    /// <summary>The page's Listening by Hour bars for the period (96 px high at the busiest hour).</summary>
    public BulkObservableCollection<StatsHourBar> StatsHourBars { get; } = new();

    /// <summary>"Most played at 7 PM": the busiest hour (the accent bar), in the user's clock format.</summary>
    [ObservableProperty] private string _statsPeakHourText = string.Empty;

    /// <summary>The hour axis under the bars: 12 AM, 6 AM, 12 PM, 6 PM, 11 PM (or 00:00 ... 23:00).</summary>
    [ObservableProperty] private string _statsAxis0 = string.Empty;
    [ObservableProperty] private string _statsAxis6 = string.Empty;
    [ObservableProperty] private string _statsAxis12 = string.Empty;
    [ObservableProperty] private string _statsAxis18 = string.Empty;
    [ObservableProperty] private string _statsAxis23 = string.Empty;

    /// <summary>An hour of the day in the user's clock format ("7 PM", "19:00"): the region's, as the
    /// page's play times ("t" in the current culture).</summary>
    internal static string StatsHourText(int hour) => RecapTexts.HourLabel(hour, CultureInfo.CurrentCulture);

    // ── Top played ──

    /// <summary>The page's Top Songs, first five (Top Artists / Albums: <see cref="TopArtists"/>, <see cref="TopAlbums"/>).</summary>
    public BulkObservableCollection<StatsRankRow> StatsTopSongs { get; } = new();

    // ── Library ──

    /// <summary>The page's Formats rows: one chip each, a click lists its songs (GitHub #281).</summary>
    public BulkObservableCollection<StatsFormatRow> StatsFormats { get; } = new();

    [ObservableProperty] private string _statsAvgBitDepth = string.Empty;
    [ObservableProperty] private string _statsAvgSampleRate = string.Empty;

    /// <summary>A Formats chip was clicked: the shell lists its songs, as the page's row does.</summary>
    public event EventHandler<(FormatSongsScope Scope, int Count)>? OpenFormatSongsRequested;

    [RelayCommand]
    private void OpenStatsFormat(StatsFormatRow? row)
    {
        if (row != null) OpenFormatSongsRequested?.Invoke(this, (FormatSongsScope.ForFormat(row.Label), row.Count));
    }

    // ── History ──

    /// <summary>The newest plays of the period as the page lists them: day headings and plays
    /// (<see cref="StatsDayHeader"/>, <see cref="StatsPlayRow"/>), at most
    /// <see cref="StatisticsViewModel.SettingsRecentCount"/> plays.</summary>
    public BulkObservableCollection<object> StatsRecentPlays { get; } = new();

    /// <summary>Asks before Clear history. Tests answer it; the app shows the page's confirmation.</summary>
    internal Func<Views.ConfirmationRequest, Task<bool>> ConfirmClearStatsHistory { get; set; } =
        async request => (await Views.ConfirmationDialog.ShowAsync(request)).Confirmed;

    /// <summary>
    /// The page's Clear history for the picked period: every play of the period (not only the few
    /// listed here) and its plays cut off within 30 s, after the page's question with the count.
    /// </summary>
    [RelayCommand]
    private async Task ClearStatsHistory()
    {
        var tracks = _library.Tracks.ToArray();
        var events = _playHistory.Events;
        var period = StatsPeriod;
        var now = StatsNow();
        var (shown, ids) = await Task.Run(() => StatisticsViewModel.HistoryPlays(
            ListeningReportBuilder.Build(events, new PlayEventResolver(tracks), period, now)));
        if (shown == 0 || ids.Count == 0) return;
        if (!await ConfirmClearStatsHistory(StatisticsViewModel.ClearHistoryRequest(shown))) return;
        if (await StatisticsViewModel.RemovePlaysAsync(_playHistory, _library, ids) > 0)
            await RefreshLibraryStatsAsync();
    }

    /// <summary>The tab's share of a refresh (on the UI thread): the figures the old tab did not have.</summary>
    private void ApplyStatsTab(StatisticsViewModel.StatisticsResult r)
    {
        StatsHasPlayHistory = r.HasPlayHistory;
        StatsDaysWithMusic = r.DaysWithMusicText;
        StatsLongestStreak = r.LongestStreakDaysText;
        StatsHourBars.ReplaceAll(r.HourBars);
        StatsPeakHourText = r.PeakHour >= 0 ? Loc.T("Recap.MostPlayedAt", StatsHourText(r.PeakHour)) : string.Empty;
        StatsAxis0 = StatsHourText(0);
        StatsAxis6 = StatsHourText(6);
        StatsAxis12 = StatsHourText(12);
        StatsAxis18 = StatsHourText(18);
        StatsAxis23 = StatsHourText(23);
        StatsTopSongs.ReplaceAll(r.TopTracks);
        StatsFormats.ReplaceAll(r.FormatBreakdown);
        StatsAvgBitDepth = r.AvgBitDepthText;
        StatsAvgSampleRate = r.AvgSampleRateText;
        StatsRecentPlays.ReplaceAll(r.HistoryRows.Where(row => row is StatsDayHeader or StatsPlayRow));
    }

    // ── Kept up to date while shown ──

    /// <summary>The play log the figures were computed from (a published snapshot: a new one per
    /// logged or removed play).</summary>
    private IReadOnlyList<PlayHistoryEvent>? _statsEventsSeen;
    private DispatcherTimer? _statsWatchTimer;

    /// <summary>How often the shown tab looks whether the play log changed (a reference compare).</summary>
    internal static TimeSpan StatsWatchInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>While Settings shows this tab, a play logged (or removed, or synced in) refreshes it:
    /// the log is looked at every <see cref="StatsWatchInterval"/>, and only a new log recomputes
    /// (off the UI thread). The timer stops itself once the tab or Settings is left.</summary>
    private void StartStatsWatch()
    {
        _statsWatchTimer ??= new DispatcherTimer(StatsWatchInterval, DispatcherPriority.Background, (_, _) => StatsWatchTick());
        _statsWatchTimer.Interval = StatsWatchInterval;
        _statsWatchTimer.Start();
    }

    private void StopStatsWatch() => _statsWatchTimer?.Stop();

    private void StatsWatchTick()
    {
        if (SelectedSettingsTab != TabStatistics || !SafeIsSettingsShown())
        {
            StopStatsWatch();
            return;
        }
        if (!ReferenceEquals(_playHistory.Events, _statsEventsSeen)) RefreshLibraryStats();
    }
}

/// <summary>One choice of the Settings › Statistics period pill. Its words are read when shown (the
/// language at startup can be set after the view model is made); a language switch rebuilds the list.</summary>
public sealed record StatsPeriodOption(ListeningPeriod Period, string LabelKey)
{
    public string Label => Loc.T(LabelKey);

    public override string ToString() => Label;
}
