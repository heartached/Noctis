using System.Globalization;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Services;

namespace Noctis.ViewModels;

/// <summary>A choice in the Wrap's period-kind picker ("Week", "Month" …).</summary>
public sealed record WrapKindOption(WrapPeriodKind Kind, string Name)
{
    public override string ToString() => Name;
}

/// <summary>A choice in the Wrap's period picker ("December 2026", "Q3 2026" …).</summary>
public sealed record WrapPeriodOption(WrapPeriod Period, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// Drives the Noctis Wrap dialog: a Last.fm-report-style recap of a week, month, quarter, half
/// year, year or all time from the play log (top album hero, cover grid, artist portraits,
/// listening clock, timeline, comparison with the previous period of the same kind) and the
/// share card. Any past period with plays can be opened (Discord 12-05): the play log is kept
/// (250,000 plays) and finished years are frozen with their months, quarters and halves.
///
/// Everything heavy runs off the UI thread: the archive check, the track index and each
/// period's build happen on the thread pool and land through <see cref="Loading"/>, so a
/// large play log never stalls the dialog's open animation.
/// </summary>
public partial class WrapViewModel : ViewModelBase, IDisposable
{
    private readonly IPlayHistoryService _playHistory;
    private readonly ILibraryService _library;
    private readonly IWrapArchiveService _archive;
    private readonly Func<string, string?> _artistImageLookup;
    private readonly DateTime _today;
    private readonly int _currentYear;
    private readonly DayOfWeek _firstDayOfWeek = WrapPeriod.FirstDayOfWeek;
    private readonly IReadOnlyList<Models.PlayHistoryEvent> _events;
    private readonly IReadOnlyList<Models.Track> _tracks;
    private Dictionary<Guid, Models.Track> _tracksById = new();
    private Dictionary<WrapPeriodKind, SortedSet<DateTime>>? _withPlays;
    private IReadOnlyList<WrapDay> _savedDays = Array.Empty<WrapDay>();
    private readonly Task _initialized;
    private WrapStats _stats = new();
    private int _loadGeneration;
    private bool _disposed;
    // Set while the period list is replaced, so the drop-down's passing null is not a choice.
    private bool _updatingPeriods;

    /// <summary>Week, Month, Quarter, Half year, Year, All time.</summary>
    public IReadOnlyList<WrapKindOption> Kinds { get; } = Enum.GetValues<WrapPeriodKind>()
        .Select(k => new WrapKindOption(k, WrapPeriod.KindName(k))).ToList();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPeriodChoice))]
    [NotifyCanExecuteChangedFor(nameof(PreviousPeriodCommand), nameof(NextPeriodCommand))]
    private WrapKindOption _selectedKind;

    /// <summary>The periods of the chosen kind that have plays (and the running one), newest first.</summary>
    [ObservableProperty] private List<WrapPeriodOption> _periods = new();

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PreviousPeriodCommand), nameof(NextPeriodCommand))]
    private WrapPeriodOption? _selectedPeriodOption;

    /// <summary>The period on screen (or being built). Setting it picks its kind too.</summary>
    public WrapPeriod SelectedPeriod
    {
        get => _selectedPeriod;
        set
        {
            if (value.Kind != SelectedKind.Kind)
            {
                _selectedPeriod = value;
                SelectedKind = Kinds.First(k => k.Kind == value.Kind);
                return;
            }
            SelectedPeriodOption = OptionFor(value);
        }
    }
    private WrapPeriod _selectedPeriod;

    /// <summary>All time is one period: no period picker.</summary>
    public bool HasPeriodChoice => SelectedKind.Kind != WrapPeriodKind.AllTime;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowSpinner), nameof(ShowEmpty))]
    private bool _isLoading = true;

    [ObservableProperty] private string _periodLabel = "";
    /// <summary>Under the title: what the recap covers ("8,470 plays · recorded since Jun 11").</summary>
    [ObservableProperty] private string _coverageText = "";
    [ObservableProperty] private string _totalPlaysText = "0";
    [ObservableProperty] private string _totalMinutesText = "0";
    [ObservableProperty] private string _uniqueTracksText = "0";
    [ObservableProperty] private string _uniqueArtistsText = "0";
    [ObservableProperty] private string _newArtistsText = "";
    [ObservableProperty] private string _uniqueAlbumsText = "0";
    [ObservableProperty] private string _losslessText = "0%";
    [ObservableProperty] private string _hiResText = "0%";
    [ObservableProperty] private string _topGenreText = "—";
    [ObservableProperty] private string _dailyAverageText = "";
    [ObservableProperty] private string _activeDaysText = "";
    [ObservableProperty] private string _longestStreakText = "";
    [ObservableProperty] private string _longestStreakRangeText = "";
    [ObservableProperty] private string _mostActiveDayText = "";
    [ObservableProperty] private string _mostActiveDayDetailText = "";
    [ObservableProperty] private string _minutesDeltaText = "";
    [ObservableProperty] private bool _isMinutesDeltaDown;
    [ObservableProperty] private string _playsDeltaText = "";
    [ObservableProperty] private bool _isPlaysDeltaDown;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowSpinner), nameof(ShowEmpty))]
    private bool _hasData;

    /// <summary>First build still running: a spinner where the report goes.</summary>
    public bool ShowSpinner => IsLoading && !HasData;
    /// <summary>Built, and nothing was played in the period.</summary>
    public bool ShowEmpty => !IsLoading && !HasData;

    // Hero: the most-played album.
    [ObservableProperty] private WrapEntry? _topAlbum;

    [ObservableProperty] private List<WrapEntry> _topTracks = new();
    [ObservableProperty] private List<WrapEntry> _topArtists = new();
    [ObservableProperty] private List<WrapEntry> _topAlbums = new();
    [ObservableProperty] private List<WrapEntry> _topGenres = new();

    // Charts
    [ObservableProperty] private IReadOnlyList<int> _clockValues = Array.Empty<int>();
    [ObservableProperty] private string _peakHourText = "";
    [ObservableProperty] private IReadOnlyList<int> _timelineValues = Array.Empty<int>();
    [ObservableProperty] private IReadOnlyList<string> _timelineLabels = Array.Empty<string>();
    [ObservableProperty] private int _timelineHighlight = -1;
    [ObservableProperty] private string _timelineTitle = "";
    [ObservableProperty] private bool _hasCharts;

    // Share card export
    [ObservableProperty] private bool _isSquare = true;
    [ObservableProperty] private bool _isStory;
    [ObservableProperty] private Bitmap? _preview;
    [ObservableProperty] private string _statusText = string.Empty;

    /// <summary>Last rendered PNG — what Save/Copy exports.</summary>
    public byte[]? CurrentPng { get; private set; }

    /// <summary>The build in flight for the current selection (tests await it).</summary>
    public Task Loading { get; private set; } = Task.CompletedTask;

    /// <summary>The stats on screen.</summary>
    public WrapStats Stats => _stats;

    // The sources the recap story opened from this dialog reads (RecapViewModel).
    internal IPlayHistoryService PlayHistory => _playHistory;
    internal ILibraryService Library => _library;
    internal IWrapArchiveService Archive => _archive;

    /// <summary>"Noctis Wrap December 2026.png": the period's name, without characters a file
    /// name cannot hold (a culture's date can carry a slash).</summary>
    public string SuggestedFileName
    {
        get
        {
            var invalid = Path.GetInvalidFileNameChars();
            var label = new string(PeriodLabel.Select(c => Array.IndexOf(invalid, c) >= 0 ? '-' : c).ToArray());
            return $"Noctis Wrap {label}.png";
        }
    }

    public WrapViewModel(IPlayHistoryService playHistory, ILibraryService library,
        IWrapArchiveService? archive = null, Func<string, string?>? artistImageLookup = null,
        DateTime? today = null)
    {
        _playHistory = playHistory;
        _library = library;
        _archive = archive ?? new WrapArchiveService();
        _artistImageLookup = artistImageLookup ?? CachedArtistImage;
        _today = (today ?? DateTime.Now).Date;
        _currentYear = _today.Year;

        // Snapshots only (both are swapped, never mutated, by their services): the reads
        // below happen on the thread pool.
        _events = _playHistory.Events;
        _tracks = _library.Tracks;

        // Opens on this year, as it always did.
        _selectedKind = Kinds.First(k => k.Kind == WrapPeriodKind.Year);
        _selectedPeriod = Current(WrapPeriodKind.Year);
        _periods = new List<WrapPeriodOption> { Option(_selectedPeriod) };
        _selectedPeriodOption = _periods[0];
        _initialized = Task.Run(Initialize);
        Loading = LoadAsync();
    }

    /// <summary>Track index, freezing finished years (with their months, quarters and halves)
    /// before the capped play log trims them away, and which periods have plays. Thread pool.</summary>
    private void Initialize()
    {
        var byId = new Dictionary<Guid, Models.Track>(_tracks.Count);
        foreach (var t in _tracks)
            byId[t.Id] = t;
        _tracksById = byId;
        _archive.EnsureArchived(_events, _tracksById, _currentYear);
        _savedDays = _archive.Days;
        var withPlays = WrapPeriodIndex.PeriodsWithPlays(_events, _firstDayOfWeek);
        // The days saved before the capped log trimmed them: their weeks (and any other period)
        // stay on offer, grouped by today's first day of the week.
        foreach (var day in _savedDays)
        {
            if (day.Plays == 0) continue;
            foreach (var (kind, starts) in withPlays)
                starts.Add(WrapPeriod.Containing(kind, day.Date, _firstDayOfWeek).Start);
        }
        _withPlays = withPlays;
    }

    /// <summary>The running period of <paramref name="kind"/>.</summary>
    private WrapPeriod Current(WrapPeriodKind kind) => WrapPeriod.Containing(kind, _today, _firstDayOfWeek);

    private static WrapPeriodOption Option(WrapPeriod period) => new(period, period.Label(Loc.Instance.Culture));

    private WrapPeriodOption OptionFor(WrapPeriod period) =>
        Periods.FirstOrDefault(o => o.Period == period) ?? Option(period);

    /// <summary>The kind's periods to offer: the running one, every one the log has plays in and
    /// every one the archive saved; newest first. All time is the one period.</summary>
    private List<WrapPeriodOption> PeriodsOf(WrapPeriodKind kind)
    {
        if (kind == WrapPeriodKind.AllTime) return new List<WrapPeriodOption> { Option(WrapPeriod.AllTime) };
        var starts = new SortedSet<DateTime> { Current(kind).Start };
        if (_withPlays != null && _withPlays.TryGetValue(kind, out var withPlays))
            starts.UnionWith(withPlays.Where(d => d <= _today));
        starts.UnionWith(_archive.ArchivedStarts(kind));
        return starts.Reverse().Select(d => Option(new WrapPeriod(kind, d))).ToList();
    }

    /// <summary>Puts the list for the chosen kind in place and keeps <paramref name="select"/> chosen.</summary>
    private void SetPeriods(List<WrapPeriodOption> periods, WrapPeriod select)
    {
        _updatingPeriods = true;
        try
        {
            if (!periods.SequenceEqual(Periods)) Periods = periods;
            var option = Periods.FirstOrDefault(o => o.Period == select) ?? Option(select);
            _selectedPeriod = select;
            // A new ItemsSource can drop the drop-down's selection; hand it the period again.
            if (SelectedPeriodOption != option) SelectedPeriodOption = option;
            else OnPropertyChanged(nameof(SelectedPeriodOption));
        }
        finally { _updatingPeriods = false; }
        PreviousPeriodCommand.NotifyCanExecuteChanged();
        NextPeriodCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedKindChanged(WrapKindOption value)
    {
        // Keep the place in time: the new kind's period where the one on screen starts (today
        // for a running one), else the nearest one with plays.
        WrapPeriod target;
        if (_selectedPeriod.Kind == value.Kind)
        {
            target = _selectedPeriod; // set through SelectedPeriod with another kind
        }
        else
        {
            var anchor = _selectedPeriod.IsAllTime || _selectedPeriod.End > _today ? _today : _selectedPeriod.Start;
            target = WrapPeriod.Containing(value.Kind, anchor, _firstDayOfWeek);
        }
        var periods = _withPlays == null ? new List<WrapPeriodOption> { Option(Current(value.Kind)) } : PeriodsOf(value.Kind);
        if (periods.All(o => o.Period != target))
            target = periods.OrderBy(o => Math.Abs((o.Period.Start - target.Start).Ticks))
                .ThenByDescending(o => o.Period.Start).First().Period;
        SetPeriods(periods, target);
        Loading = LoadAsync();
    }

    partial void OnSelectedPeriodOptionChanged(WrapPeriodOption? value)
    {
        if (_updatingPeriods || value == null || value.Period == _selectedPeriod) return;
        _selectedPeriod = value.Period;
        Loading = LoadAsync();
    }

    private int SelectedIndex => SelectedPeriodOption is { } o ? Periods.IndexOf(o) : -1;

    private bool CanGoPrevious() => HasPeriodChoice && SelectedIndex >= 0 && SelectedIndex < Periods.Count - 1;

    private bool CanGoNext() => HasPeriodChoice && SelectedIndex > 0;

    /// <summary>The older period with plays before the one on screen.</summary>
    [RelayCommand(CanExecute = nameof(CanGoPrevious))]
    private void PreviousPeriod()
    {
        if (CanGoPrevious()) SelectedPeriodOption = Periods[SelectedIndex + 1];
    }

    /// <summary>The newer period after the one on screen.</summary>
    [RelayCommand(CanExecute = nameof(CanGoNext))]
    private void NextPeriod()
    {
        if (CanGoNext()) SelectedPeriodOption = Periods[SelectedIndex - 1];
    }

    /// <summary>A finished period of a finished year comes from the archive when it was saved
    /// (the year's snapshot is the record, as before); anything else is built from the log.</summary>
    private (WrapStats Stats, bool Partial) BuildStats(WrapPeriod period)
    {
        if (!period.IsAllTime && period.End <= new DateTime(_currentYear, 1, 1)
            && _archive.GetPeriod(period) is { } saved)
            return (saved, !_archive.IsPeriodComplete(period));
        return (WrapStatsBuilder.Build(_events, _tracksById, period, NowLocal(), _savedDays), false);
    }

    /// <summary>Now, on the day the dialog opened for (tests pin the day).</summary>
    private DateTime NowLocal()
    {
        var now = DateTime.Now;
        return now.Date == _today ? now : _today.AddDays(1).AddTicks(-1);
    }

    private async Task LoadAsync()
    {
        var generation = ++_loadGeneration;
        IsLoading = true;
        var period = _selectedPeriod;
        var kind = period.Kind;

        WrapStats stats;
        var partial = false;
        List<WrapPeriodOption>? periods = null;
        try
        {
            await _initialized;
            (stats, partial, periods) = await Task.Run(() =>
            {
                var (built, isPartial) = BuildStats(period);
                Decorate(built);
                return (built, isPartial, PeriodsOf(kind));
            });
        }
        catch (Exception ex)
        {
            DebugLogger.Log(DebugLogger.Category.UI, DebugLogger.Level.Error, "Wrap build failed", ex.Message);
            stats = new WrapStats { PeriodLabel = period.ToString() };
        }

        if (_disposed || generation != _loadGeneration) return;
        if (periods != null && SelectedKind.Kind == kind)
            SetPeriods(periods, _selectedPeriod);
        Apply(stats, period, partial);
        IsLoading = false;
    }

    /// <summary>Display-only extras: artist portraits from the app's cache (file checks, so
    /// off the UI thread) and the genre bars' lengths.</summary>
    private void Decorate(WrapStats stats)
    {
        foreach (var artist in stats.TopArtists)
        {
            try { artist.ImagePath = _artistImageLookup(artist.Name); }
            catch { artist.ImagePath = null; }
        }
        var maxGenre = stats.TopGenres.Count > 0 ? stats.TopGenres.Max(g => g.Plays) : 0;
        foreach (var genre in stats.TopGenres)
            genre.BarFraction = maxGenre > 0 ? genre.Plays / (double)maxGenre : 0;
    }

    /// <summary>
    /// The portrait the Artists page and Home's Top Artists show: ArtistImageService's cache,
    /// keyed by the artist id (custom pictures included). Nothing is downloaded here.
    /// </summary>
    internal static string? CachedArtistImage(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        if (App.Services?.GetService(typeof(ArtistImageService)) is not ArtistImageService images) return null;
        var id = LibraryService.ComputeArtistId(name);
        if (images.IsImageRemoved(id)) return null;
        var path = images.GetCachedImagePath(id);
        return File.Exists(path) ? path : null;
    }

    private void Apply(WrapStats stats, WrapPeriod period, bool partial = false)
    {
        var culture = Loc.Instance.Culture;
        _stats = stats;
        _shownPeriod = period;
        PeriodLabel = period.Label(culture);
        HasData = stats.TotalPlays > 0;

        TotalPlaysText = stats.TotalPlays.ToString("N0", culture);
        TotalMinutesText = stats.TotalMinutes.ToString("N0", culture);
        UniqueTracksText = stats.UniqueTracks.ToString("N0", culture);
        UniqueArtistsText = stats.UniqueArtists.ToString("N0", culture);
        NewArtistsText = stats.NewArtists is int n && n > 0
            ? Loc.T("Wrap.NewCount", n.ToString("N0", culture))
            : string.Empty;
        UniqueAlbumsText = stats.UniqueAlbums.ToString("N0", culture);
        LosslessText = WrapStatsBuilder.FormatShare(stats.LosslessPercent);
        HiResText = WrapStatsBuilder.FormatShare(stats.HiResPercent);
        TopGenreText = stats.TopGenre;

        var coverage = new List<string>();
        if (stats.RecordedSince is { } since)
            coverage.Add(Loc.T("Wrap.RecordedSince", WrapPeriod.MonthDay(since, culture)));
        if (stats.ShortPlays > 0)
            coverage.Add(stats.ShortPlays == 1
                ? Loc.T("Wrap.OneShortPlayLeftOut")
                : Loc.T("Wrap.ShortPlaysLeftOut", stats.ShortPlays.ToString("N0", culture)));
        // A saved month, quarter or half that began before the log did already says "Recorded
        // since"; the note is for one saved from a log that had no start date to say.
        if (partial && (period.Kind == WrapPeriodKind.Year || stats.RecordedSince == null))
            coverage.Add(Loc.T(period.Kind == WrapPeriodKind.Year ? "Wrap.PartialYear" : "Wrap.PartialPeriod"));
        CoverageText = string.Join(" · ", coverage);

        DailyAverageText = stats.DaysCovered > 0
            ? Loc.T("Wrap.MinutesShort", Math.Round(stats.AverageMinutesPerDay).ToString("N0", culture))
            : "—";
        ActiveDaysText = stats.DaysCovered > 0
            ? Loc.T("Wrap.ActiveDaysOf", stats.ActiveDays.ToString("N0", culture), stats.DaysCovered.ToString("N0", culture))
            : "—";
        LongestStreakText = stats.LongestStreakDays > 0 ? FormatDays(stats.LongestStreakDays) : "—";
        LongestStreakRangeText = stats.LongestStreakStart is { } streakStart && stats.LongestStreakDays > 1
            ? $"{WrapPeriod.MonthDay(streakStart, culture)} – {WrapPeriod.MonthDay(streakStart.AddDays(stats.LongestStreakDays - 1), culture)}"
            : string.Empty;
        MostActiveDayText = stats.MostActiveDay is { } busiest ? WrapPeriod.MonthDay(busiest, culture) : "—";
        MostActiveDayDetailText = stats.MostActiveDay != null
            ? $"{WrapStatsBuilder.FormatPlays(stats.MostActiveDayPlays)} · {Loc.T("Wrap.MinutesShort", stats.MostActiveDayMinutes.ToString("N0", culture))}"
            : string.Empty;

        (MinutesDeltaText, IsMinutesDeltaDown) = Delta(stats.TotalMinutes, stats.Previous?.Minutes, stats, period, culture);
        (PlaysDeltaText, IsPlaysDeltaDown) = Delta(stats.TotalPlays, stats.Previous?.Plays, stats, period, culture);

        TopAlbum = stats.TopAlbums.Count > 0 ? stats.TopAlbums[0] : null;
        TopTracks = stats.TopTracks.ToList();
        TopArtists = stats.TopArtists.ToList();
        TopAlbums = stats.TopAlbums.ToList();
        TopGenres = stats.TopGenres.ToList();

        var clock = stats.PlaysByHour is { Length: 24 } hours ? hours : new int[24];
        ClockValues = clock;
        var peak = clock.Max() > 0 ? Array.IndexOf(clock, clock.Max()) : -1;
        PeakHourText = peak >= 0
            ? Loc.T("Wrap.PeakHour", DateTime.Today.AddHours(peak).ToString("t", culture))
            : string.Empty;

        TimelineValues = stats.Timeline.Select(b => b.Plays).ToList();
        var unit = TimelineUnitOf(stats);
        TimelineLabels = TimelineLabelsOf(stats.Timeline, unit, culture);
        TimelineHighlight = stats.Timeline.Count > 0 && stats.Timeline.Any(b => b.Plays > 0)
            ? stats.Timeline.Select((b, i) => (b.Plays, i)).MaxBy(x => x.Plays).i
            : -1;
        TimelineTitle = Loc.T(unit switch
        {
            TimelineUnit.Day => "Wrap.PlaysPerDay",
            TimelineUnit.Week => "Wrap.PlaysPerWeek",
            TimelineUnit.Year => "Wrap.PlaysPerYear",
            _ => "Wrap.PlaysPerMonth",
        });
        HasCharts = HasData && (clock.Any(v => v > 0) || stats.Timeline.Count > 0);

        StatusText = string.Empty;
        InvalidateCards();
        RefreshPreview();
    }

    internal enum TimelineUnit { Day, Week, Month, Year }

    /// <summary>What one bar of the timeline is, from the bars themselves (snapshots saved before
    /// periods had kinds carry months of a year or days of a month).</summary>
    internal static TimelineUnit TimelineUnitOf(WrapStats stats)
    {
        var t = stats.Timeline;
        if (t.Count < 2) return stats.IsMonth ? TimelineUnit.Day : TimelineUnit.Month;
        var days = (t[1].Start - t[0].Start).TotalDays;
        return days switch
        {
            <= 1 => TimelineUnit.Day,
            <= 7 => TimelineUnit.Week,
            < 365 => TimelineUnit.Month,
            _ => TimelineUnit.Year,
        };
    }

    /// <summary>The bars' captions: weekday names for a week, every fifth day of a month, a
    /// quarter's months at their first week, month names (every third past a year) and years.</summary>
    internal static List<string> TimelineLabelsOf(IReadOnlyList<WrapBucket> buckets, TimelineUnit unit, CultureInfo culture)
    {
        var f = culture.DateTimeFormat;
        return buckets.Select((b, i) => unit switch
        {
            TimelineUnit.Day when buckets.Count <= 7 => f.GetAbbreviatedDayName(b.Start.DayOfWeek),
            TimelineUnit.Day => i == 0 || (i + 1) % 5 == 0 ? b.Start.Day.ToString(culture) : string.Empty,
            TimelineUnit.Week => i == 0 || b.Start.Day <= 7 ? f.GetAbbreviatedMonthName(b.Start.Month) : string.Empty,
            TimelineUnit.Year => b.Start.Year.ToString(culture),
            _ => buckets.Count <= 12 || i % 3 == 0 ? f.GetAbbreviatedMonthName(b.Start.Month) : string.Empty,
        }).ToList();
    }

    private string FormatDays(int days) =>
        days == 1 ? Loc.T("Wrap.OneDay") : Loc.T("Wrap.DaysCount", days.ToString("N0", Loc.Instance.Culture));

    /// <summary>"+12% vs Sep 1 – Sep 9": the change against the previous period of the same kind
    /// (the same stretch of it while this one runs). Empty when there is nothing honest to
    /// compare (no data back then, or none at all).</summary>
    private static (string Text, bool Down) Delta(long current, long? previous, WrapStats stats, WrapPeriod period, CultureInfo culture)
    {
        if (previous is not > 0 || stats.Previous is not { } prev) return (string.Empty, false);
        var change = (current - previous.Value) * 100.0 / previous.Value;
        var label = PreviousLabel(prev, period, culture);
        var rounded = Math.Round(change);
        if (rounded == 0) return (Loc.T("Wrap.SameAs", label), false);
        var sign = rounded > 0 ? "+" : "−";
        return (Loc.T("Wrap.DeltaVs", $"{sign}{Math.Abs(rounded).ToString("N0", culture)}%", label), rounded < 0);
    }

    /// <summary>The previous period's name ("September", "Q3 2026"), or the stretch of it compared.</summary>
    internal static string PreviousLabel(WrapComparison prev, WrapPeriod period, CultureInfo culture)
    {
        var before = period.Previous;
        if (prev.Start == before.Start && prev.End == before.End)
            return before.Label(culture, withYear: false);
        return WrapPeriod.RangeLabel(prev.Start, prev.End.AddDays(-1), culture,
            withYear: period.Kind is WrapPeriodKind.Year or WrapPeriodKind.HalfYear);
    }

    partial void OnIsSquareChanged(bool value)
    {
        if (value) { IsStory = false; RefreshPreview(); }
    }

    partial void OnIsStoryChanged(bool value)
    {
        if (value) { IsSquare = false; RefreshPreview(); }
    }

    [RelayCommand]
    private void SelectSquare() => IsSquare = true;

    [RelayCommand]
    private void SelectStory() => IsStory = true;

    /// <summary>What the share card shows for the stats on screen.</summary>
    internal WrapCardSpec BuildCardSpec() => BuildCardSpec(IsStory ? ShareCardFormat.Story : ShareCardFormat.Square);

    // The period the stats on screen are for (the card names it, in the UI language).
    private WrapPeriod _shownPeriod;

    private WrapCardSpec BuildCardSpec(ShareCardFormat format) => new()
    {
        PeriodLabel = _shownPeriod.Label(Loc.Instance.Culture),
        TopArtists = _stats.TopArtists.Select(e => e.Name).ToList(),
        TopTracks = _stats.TopTracks.Select(e => e.Name).ToList(),
        TotalMinutes = _stats.TotalMinutes,
        TotalPlays = _stats.TotalPlays,
        LosslessPercent = _stats.LosslessPercent,
        TopGenre = _stats.TopGenre,
        ArtworkPath = _stats.TopAlbumArtworkPath,
        TopAlbum = _stats.TopAlbums.Count > 0 ? _stats.TopAlbums[0].Name : null,
        TopAlbumArtist = _stats.TopAlbums.Count > 0 ? _stats.TopAlbums[0].Subtitle : null,
        TopAlbumPlays = _stats.TopAlbums.Count > 0 ? _stats.TopAlbums[0].Plays : 0,
        AlbumCoverPaths = _stats.TopAlbums.Select(a => a.ArtworkPath).ToList(),
        Format = format,
    };

    // Both card shapes, rendered once per set of stats. The 1:1 / 9:16 segments used to
    // re-render on every click — ~0.4 s for 1:1 and ~1.2 s for 9:16 (owner 10-09: "isn't
    // changing in real time"); now the second shape renders in the background right after the
    // first, so a click swaps to it at once. The cache owns the bitmaps (Preview borrows one).
    private readonly Dictionary<ShareCardFormat, (byte[] Png, Bitmap Bitmap)> _cards = new();
    private readonly HashSet<ShareCardFormat> _rendering = new();
    private int _cardEpoch;

    // Cards dropped from the cache that may still be on screen: the preview the dialog shows
    // (Preview) and the one it is cross-fading away from (the previous Preview). Owner 11-26:
    // the card flickered on Full year / This month because a stats change nulled Preview and
    // disposed both cards at once, so the well showed "No data" until the new card landed.
    private readonly List<Bitmap> _retired = new();
    private Bitmap? _fadingOut;

    /// <summary>Card renders started (tests: one per shape per stats change).</summary>
    internal int CardRenderCount { get; private set; }

    /// <summary>No card render in flight (tests).</summary>
    internal bool CardsSettled => _rendering.Count == 0;

    private ShareCardFormat SelectedFormat => IsStory ? ShareCardFormat.Story : ShareCardFormat.Square;

    /// <summary>Drops both cached cards (the stats changed); in-flight renders are ignored.
    /// The card on screen stays until its replacement is ready (or clearPreview).</summary>
    private void InvalidateCards(bool clearPreview = false)
    {
        _cardEpoch++;
        _rendering.Clear();
        CurrentPng = null;
        foreach (var card in _cards.Values) _retired.Add(card.Bitmap);
        _cards.Clear();
        if (clearPreview) Preview = null;
        DisposeRetired();
    }

    // Only noted here: this runs before the view hears of the change, and the view still
    // draws the outgoing card until then. Every setter calls DisposeRetired afterwards.
    partial void OnPreviewChanged(Bitmap? oldValue, Bitmap? newValue) => _fadingOut = oldValue;

    /// <summary>True once the dialog closed and the cards were released.</summary>
    internal bool IsDisposed => _disposed;

    /// <summary>Disposes retired cards that are neither shown nor fading out.</summary>
    private void DisposeRetired()
    {
        for (var i = _retired.Count - 1; i >= 0; i--)
        {
            var b = _retired[i];
            if (!_disposed && (ReferenceEquals(b, Preview) || ReferenceEquals(b, _fadingOut))) continue;
            _retired.RemoveAt(i);
            b.Dispose();
        }
    }

    private void RefreshPreview()
    {
        if (!HasData)
        {
            InvalidateCards(clearPreview: true);
            return;
        }

        var format = SelectedFormat;
        if (_cards.TryGetValue(format, out var card))
        {
            CurrentPng = card.Png;
            Preview = card.Bitmap;
            DisposeRetired();
        }
        else
        {
            RenderCard(format);
        }
        // Warm the other shape so the next click is instant.
        var other = format == ShareCardFormat.Story ? ShareCardFormat.Square : ShareCardFormat.Story;
        RenderCard(other);
    }

    private void RenderCard(ShareCardFormat format)
    {
        if (_cards.ContainsKey(format) || !_rendering.Add(format)) return;
        var epoch = _cardEpoch;
        var spec = BuildCardSpec(format);
        CardRenderCount++;
        Task.Run(() =>
        {
            try
            {
                var png = ShareCardRenderer.RenderWrapCard(spec);
                using var ms = new MemoryStream(png);
                // The preview well is ~330 px wide: a 720 px decode looks the same there and
                // scales far faster than the 1080-wide card on every swap. Save/Copy keep the PNG.
                var bitmap = Bitmap.DecodeToWidth(ms, 720, BitmapInterpolationMode.HighQuality);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_disposed || epoch != _cardEpoch)
                    {
                        bitmap.Dispose();
                        return;
                    }
                    _rendering.Remove(format);
                    _cards[format] = (png, bitmap);
                    if (SelectedFormat == format)
                    {
                        CurrentPng = png;
                        Preview = bitmap;
                        DisposeRetired();
                    }
                });
            }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => { if (epoch == _cardEpoch) _rendering.Remove(format); });
                DebugLogger.Log(DebugLogger.Category.UI, DebugLogger.Level.Error,
                    "Wrap card render failed", ex.Message);
            }
        });
    }

    public void ReportStatus(string message) => StatusText = message;

    /// <summary>
    /// Releases the rendered share card. A fresh WrapViewModel is created per OpenWrap and
    /// nothing released the final Preview when the dialog closed, so every open/close cycle
    /// leaked a full-size bitmap plus its PNG byte array until the finalizer ran.
    /// </summary>
    public void Dispose()
    {
        _disposed = true;
        // In-flight renders see a new card epoch (InvalidateCards) and drop their bitmap.
        _loadGeneration++;
        InvalidateCards(clearPreview: true);
    }
}
