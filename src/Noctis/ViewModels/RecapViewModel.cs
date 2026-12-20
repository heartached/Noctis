using System.Collections.ObjectModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using SkiaSharp;

namespace Noctis.ViewModels;

/// <summary>A row of the story's slide list: its name and length, or "skipped".</summary>
public sealed partial class RecapSlideRow : ObservableObject
{
    public RecapSlideRow(RecapSlideKind kind, int index, TimeSpan duration)
    {
        Kind = kind;
        Index = index;
        Name = Loc.T("Recap.Slide." + kind);
        LengthText = index >= 0 ? Loc.T("Recap.Seconds", ((int)duration.TotalSeconds).ToString(Loc.Instance.Culture)) : Loc.T("Recap.Skipped");
    }

    public RecapSlideKind Kind { get; }
    /// <summary>Position in the story; -1 when the slide is skipped (nothing to show).</summary>
    public int Index { get; }
    public string Name { get; }
    public string LengthText { get; }
    public bool IsSkipped => Index < 0;
    [ObservableProperty] private bool _isCurrent;
}

/// <summary>A year of the name's menu: "2025 Wrapped"; the one on screen marked.</summary>
public sealed record RecapYearOption(int Year, string Name, bool IsCurrent);

/// <summary>
/// Drives the recap story pop-up: the period (every period the Wrap offers), the story built for
/// it off the UI thread, the playback (<see cref="RecapPlayback"/>: auto-advance, steps, pause,
/// hold, speed, replay), mute, and the image export through the one painter. Audio goes through
/// <see cref="IRecapAudio"/> (nothing plays in phase 1); the main player is never touched.
/// </summary>
public partial class RecapViewModel : ViewModelBase, IDisposable
{
    private readonly IReadOnlyList<PlayHistoryEvent> _events;
    private readonly IReadOnlyList<Track> _tracks;
    private readonly IWrapArchiveService _archive;
    private readonly Func<string, string?> _artistImage;
    private readonly IRecapAudio _audio;
    private readonly RecapCoverLookup? _covers;
    /// <summary>Whether a song's file is there to play (the app: File.Exists); null: not checked.</summary>
    private readonly Func<string, bool>? _fileExists;
    /// <summary>How long the first story waits for covers of songs the library no longer holds.</summary>
    internal static readonly TimeSpan CoverWait = TimeSpan.FromSeconds(4);
    private readonly DateTime _today;
    private readonly DayOfWeek _firstDayOfWeek = WrapPeriod.FirstDayOfWeek;
    private readonly SKColor _accent;
    private readonly Task _initialized;
    private Dictionary<Guid, Track> _tracksById = new();
    private Dictionary<WrapPeriodKind, SortedSet<DateTime>>? _withPlays;
    private IReadOnlyList<WrapDay> _savedDays = Array.Empty<WrapDay>();
    private WrapPeriod _period;
    private int _generation;
    private bool _updatingPeriods;
    private bool _disposed;
    /// <summary>Opened without a period: the first story takes the year rule (<see cref="RecapSeason.StoryYear"/>)
    /// once the listening is known, unless the user picked another period first.</summary>
    private bool _followYearRule;
    private SortedSet<int> _enoughYears = new();

    /// <summary>Mute is kept for the session (the next story opens as the last one was left) and in
    /// settings.json (RecapMusicMuted, read by <see cref="RecapMusicApp.LoadMutedAsync"/>).</summary>
    private static bool _sessionMuted;
    internal static bool SessionMuted { get => _sessionMuted; set => _sessionMuted = value; }

    public IReadOnlyList<WrapKindOption> Kinds { get; } = Enum.GetValues<WrapPeriodKind>()
        .Select(k => new WrapKindOption(k, WrapPeriod.KindName(k))).ToList();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasPeriodChoice))] private WrapKindOption _selectedKind;
    [ObservableProperty] private List<WrapPeriodOption> _periods = new();
    [ObservableProperty] private WrapPeriodOption? _selectedPeriodOption;
    public bool HasPeriodChoice => SelectedKind.Kind != WrapPeriodKind.AllTime;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowSpinner))] private bool _isLoading = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowSpinner), nameof(HasStory), nameof(CanExport), nameof(StoryName))] private RecapAssets? _assets;
    public bool ShowSpinner => IsLoading && Assets == null;
    public bool HasStory => Assets != null;
    public bool CanExport => Assets?.Story.IsEnough == true;

    public ObservableCollection<RecapSlideRow> SlideRows { get; } = new();

    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsNormalSpeed), nameof(IsFastSpeed))] private double _speed = 1;
    public bool IsNormalSpeed { get => Speed == 1; set { if (value) Speed = 1; } }
    public bool IsFastSpeed { get => Speed == 1.5; set { if (value) Speed = 1.5; } }

    [ObservableProperty] private bool _isMuted;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private int _currentIndex;
    [ObservableProperty] private bool _isOnEndCard;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusLine), nameof(HasStatusLine))] private string _statusText = string.Empty;
    /// <summary>Cross-fades only and numbers without counting (the app's / the system's reduce motion).</summary>
    [ObservableProperty] private bool _reducedMotion;

    /// <summary>The clock and position (null until a story is ready).</summary>
    public RecapPlayback? Playback { get; private set; }
    public RecapStory? Story => Assets?.Story;
    public IRecapAudio Audio => _audio;

    /// <summary>The build in flight (tests await it).</summary>
    public Task Loading { get; private set; } = Task.CompletedTask;

    /// <summary>Anything on screen changed (a slide, pause, mute, the story): the view draws again.</summary>
    public event EventHandler? Changed;

    public string Title => Loc.T("Recap.Name");

    /// <summary>The story's name at the top left: "2026 Wrapped" (the label every picture carries).</summary>
    public string StoryName => Assets?.Texts.Label ?? Loc.T("Recap.LabelFormat", Title, _period.Label(Loc.Instance.Culture));

    /// <summary>The years with enough listening for a story, newest first (the name's menu).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasYearChoice))] private IReadOnlyList<RecapYearOption> _yearOptions = Array.Empty<RecapYearOption>();
    /// <summary>More than one year to choose: the name is a button that opens the years.</summary>
    public bool HasYearChoice => YearOptions.Count > 1;

    /// <summary>On the end card with everything shown: Play / Pause plays the story again.</summary>
    [ObservableProperty] private bool _isFinished;

    /// <summary>The song playing now (bottom left), or null when nothing plays.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasNowPlaying))] private RecapClip? _nowPlaying;
    public bool HasNowPlaying => NowPlaying != null;

    public RecapViewModel(IPlayHistoryService playHistory, ILibraryService library,
        IWrapArchiveService? archive = null, WrapPeriod? start = null, Func<string, string?>? artistImage = null,
        IRecapAudio? audio = null, DateTime? today = null, SKColor? accent = null, RecapCoverLookup? covers = null,
        Func<string, bool>? fileExists = null)
    {
        _covers = covers ?? RecapCoverLookup.ForApp();
        _fileExists = fileExists;
        _events = playHistory.Events;
        _tracks = library.Tracks;
        _archive = archive ?? new WrapArchiveService();
        _artistImage = artistImage ?? WrapViewModel.CachedArtistImage;
        _audio = audio ?? new NullRecapAudio();
        _today = (today ?? DateTime.Now).Date;
        _accent = accent ?? AppAccent();
        _isMuted = _sessionMuted;
        _audio.SetMuted(_isMuted);

        // No period asked for: the year rule, the clock's guess until the listening is known.
        _followYearRule = start == null;
        _period = start ?? RecapSeason.PeriodOf(RecapSeason.StoryYear(_today, _ => true));
        _selectedKind = Kinds.First(k => k.Kind == _period.Kind);
        _periods = new List<WrapPeriodOption> { Option(_period) };
        _selectedPeriodOption = _periods[0];
        _initialized = Task.Run(Initialize);
        Loading = LoadAsync();
    }

    /// <summary>The app's accent (a slide with black and white artwork takes it).</summary>
    internal static SKColor AppAccent()
    {
        try
        {
            if (Avalonia.Application.Current is { } app
                && app.TryGetResource("SystemAccentColor", app.ActualThemeVariant, out var value)
                && value is Avalonia.Media.Color c)
                return new SKColor(c.R, c.G, c.B);
        }
        catch { /* not on the UI thread, or no app: the default red */ }
        return new SKColor(0xE8, 0x4A, 0x5A);
    }

    // ── Periods: what the Wrap offers (the running one, every one with plays, every saved one) ──

    private void Initialize()
    {
        var byId = new Dictionary<Guid, Track>(_tracks.Count);
        foreach (var t in _tracks) byId[t.Id] = t;
        _tracksById = byId;
        _archive.EnsureArchived(_events, _tracksById, _today.Year);
        _savedDays = _archive.Days;
        var withPlays = WrapPeriodIndex.PeriodsWithPlays(_events, _firstDayOfWeek);
        foreach (var day in _savedDays)
        {
            if (day.Plays == 0) continue;
            foreach (var (kind, starts) in withPlays)
                starts.Add(WrapPeriod.Containing(kind, day.Date, _firstDayOfWeek).Start);
        }
        _withPlays = withPlays;

        // The years the name's menu offers: every year with plays (or saved) that has enough
        // listening for a story, read as the story reads it.
        var years = new SortedSet<int> { _today.Year };
        if (withPlays.TryGetValue(WrapPeriodKind.Year, out var yearStarts)) years.UnionWith(yearStarts.Select(d => d.Year));
        years.UnionWith(_archive.ArchivedStarts(WrapPeriodKind.Year).Select(d => d.Year));
        var now = NowLocal();
        _enoughYears = new SortedSet<int>(years.Where(y => y <= _today.Year
            && RecapOffer.HasEnough(_events, _tracksById, _archive, _savedDays, y, now)));
    }

    private static WrapPeriodOption Option(WrapPeriod p) => new(p, p.Label(Loc.Instance.Culture));

    private List<WrapPeriodOption> PeriodsOf(WrapPeriodKind kind)
    {
        if (kind == WrapPeriodKind.AllTime) return new List<WrapPeriodOption> { Option(WrapPeriod.AllTime) };
        var starts = new SortedSet<DateTime> { WrapPeriod.Containing(kind, _today, _firstDayOfWeek).Start };
        if (_withPlays != null && _withPlays.TryGetValue(kind, out var with)) starts.UnionWith(with.Where(d => d <= _today));
        starts.UnionWith(_archive.ArchivedStarts(kind));
        return starts.Reverse().Select(d => Option(new WrapPeriod(kind, d))).ToList();
    }

    private void SetPeriods(List<WrapPeriodOption> periods, WrapPeriod select)
    {
        _updatingPeriods = true;
        try
        {
            if (!periods.SequenceEqual(Periods)) Periods = periods;
            _period = select;
            SelectedPeriodOption = Periods.FirstOrDefault(o => o.Period == select) ?? Option(select);
        }
        finally { _updatingPeriods = false; }
    }

    partial void OnSelectedKindChanged(WrapKindOption value)
    {
        if (_period.Kind == value.Kind) return;
        _followYearRule = false;
        var anchor = _period.IsAllTime || _period.End > _today ? _today : _period.Start;
        var target = WrapPeriod.Containing(value.Kind, anchor, _firstDayOfWeek);
        var periods = _withPlays == null ? new List<WrapPeriodOption> { Option(target) } : PeriodsOf(value.Kind);
        if (periods.All(o => o.Period != target))
            target = periods.OrderBy(o => Math.Abs((o.Period.Start - target.Start).Ticks)).First().Period;
        SetPeriods(periods, target);
        Loading = LoadAsync();
    }

    partial void OnSelectedPeriodOptionChanged(WrapPeriodOption? value)
    {
        if (_updatingPeriods || value == null || value.Period == _period) return;
        _followYearRule = false;
        _period = value.Period;
        Loading = LoadAsync();
    }

    /// <summary>The period the story is for.</summary>
    public WrapPeriod Period => _period;

    /// <summary>The name's menu: the story for <paramref name="year"/>.</summary>
    [RelayCommand]
    private void ShowYear(int year)
    {
        var target = RecapSeason.PeriodOf(year);
        _followYearRule = false;
        if (_period == target) return;
        _period = target;
        SelectedKind = Kinds.First(k => k.Kind == WrapPeriodKind.Year);
        SetPeriods(_withPlays == null ? new List<WrapPeriodOption> { Option(target) } : PeriodsOf(WrapPeriodKind.Year), target);
        OnPropertyChanged(nameof(StoryName));
        Loading = LoadAsync();
    }

    private void UpdateYearOptions()
    {
        var current = _period.Kind == WrapPeriodKind.Year ? _period.Start.Year : (int?)null;
        var options = _enoughYears.Reverse().Select(y => new RecapYearOption(y, RecapOffer.NameOf(y), y == current)).ToList();
        if (!options.SequenceEqual(YearOptions)) YearOptions = options;
    }

    private DateTime NowLocal()
    {
        var now = DateTime.Now;
        return now.Date == _today ? now : _today.AddDays(1).AddTicks(-1);
    }

    private async Task LoadAsync()
    {
        var generation = ++_generation;
        IsLoading = true;
        RecapAssets? assets = null;
        List<WrapPeriodOption>? periods = null;
        var period = _period;
        var kind = period.Kind;
        try
        {
            await _initialized;
            if (_disposed || generation != _generation) return;
            if (_followYearRule)
            {
                // The year rule once the listening is known: last year had too little, this year.
                _followYearRule = false;
                var year = RecapSeason.StoryYear(_today, _enoughYears.Contains);
                if (year != _period.Start.Year) SetPeriods(new List<WrapPeriodOption> { Option(RecapSeason.PeriodOf(year)) }, RecapSeason.PeriodOf(year));
                period = _period;
                OnPropertyChanged(nameof(StoryName));
            }
            UpdateYearOptions();
            RecapStory Build()
            {
                // A finished period of a finished year: the Wrap's saved figures, as the Wrap shows them.
                var saved = !period.IsAllTime && period.End <= new DateTime(_today.Year, 1, 1) ? _archive.GetPeriod(period) : null;
                // A song whose file is gone gives way to one that can play; a song the library no
                // longer holds takes its looked-up cover (disk only here).
                return RecapStoryBuilder.Build(_events, _tracksById, period, NowLocal(), saved, _savedDays, _artistImage,
                    _fileExists, _covers == null ? null : _covers.Cached);
            }
            RecapStory story;
            (story, periods) = await Task.Run(() => (Build(), PeriodsOf(kind)));
            if (_disposed || generation != _generation) return;
            // Covers the story shows and nothing on disk has (songs removed from the library):
            // looked up once, within a short wait, then the story is built again with them.
            if (_covers is { MissingCount: > 0 } covers)
            {
                var found = await covers.FetchMissingAsync(CoverWait);
                if (_disposed || generation != _generation) return;
                if (found > 0) story = await Task.Run(Build);
                if (_disposed || generation != _generation) return;
            }
            // The words follow the UI language: made here, on the UI thread.
            var texts = new RecapTexts(story);
            assets = await Task.Run(() => new RecapAssets(story, texts, _accent));
        }
        catch (Exception ex)
        {
            DebugLogger.Log(DebugLogger.Category.UI, DebugLogger.Level.Error, "Recap build failed", ex.Message);
        }

        if (_disposed || generation != _generation)
        {
            assets?.Release();
            return;
        }
        if (periods != null && SelectedKind.Kind == kind) SetPeriods(periods, _period);
        if (assets != null) Show(assets);
        IsLoading = false;
    }

    /// <summary>Puts a prepared story on screen from its first slide.</summary>
    internal void Show(RecapAssets assets)
    {
        var old = Assets;
        if (Playback != null) Playback.SlideChanged -= OnSlideChanged;
        var story = assets.Story;
        Playback = new RecapPlayback(story.Slides.Select(s => s.Duration).ToList()) { Speed = Speed };
        Playback.SlideChanged += OnSlideChanged;
        Assets = assets;
        old?.Release();

        SlideRows.Clear();
        if (story.IsEnough)
        {
            foreach (var kind in Enum.GetValues<RecapSlideKind>())
            {
                if (kind == RecapSlideKind.NotEnough) continue;
                var i = story.IndexOf(kind);
                SlideRows.Add(new RecapSlideRow(kind, i, i >= 0 ? story.Slides[i].Duration : TimeSpan.Zero));
            }
        }
        IsPaused = false;
        IsFinished = false;
        StatusText = string.Empty;
        _audio.Stop();
        UpdateYearOptions();
        OnSlideChanged(0);
    }

    private void OnSlideChanged(int index)
    {
        CurrentIndex = index;
        foreach (var row in SlideRows) row.IsCurrent = row.Index == index;
        var story = Story;
        IsOnEndCard = story != null && story.Slides[index].Kind == RecapSlideKind.End;
        if (story != null) _audio.Cue(story.Slides[index].Clip, story.Slides[index].Duration, index + 1 < story.Slides.Count ? story.Slides[index + 1].Clip : null);
        IsFinished = Playback?.Finished == true;
        UpdateNowPlaying();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Real time passed (the view's frame loop; tests drive it by hand).</summary>
    public void Tick(double ms)
    {
        Playback?.Advance(ms);
        IsFinished = Playback?.Finished == true;
        UpdateNowPlaying();
    }

    /// <summary>The song playing now: the slide's song while it sounds (not muted, not on the end
    /// card, not silent: a missing file, Exclusive Mode); null otherwise, and the corner is empty.</summary>
    public void UpdateNowPlaying()
    {
        var story = Story;
        RecapClip? clip = null;
        if (story != null && !IsMuted && _audio.State == RecapMusicState.Playing
            && CurrentIndex >= 0 && CurrentIndex < story.Slides.Count && story.Slides[CurrentIndex].Kind != RecapSlideKind.End)
            clip = story.Slides[CurrentIndex].Clip;
        if (!Equals(clip, NowPlaying)) NowPlaying = clip;
    }

    /// <summary>Whether the clock still moves (the view keeps asking for frames only then).</summary>
    public bool IsAnimating => Playback is { } p && !p.IsStopped && !p.Finished;

    public RecapChrome Chrome(double clockMs) =>
        new(Playback?.Fills() ?? Array.Empty<double>(), IsPaused || Playback?.Held == true, IsMuted, clockMs, CanSaveVideo) { ChipNote = ChipNote() };

    /// <summary>The now-playing chip's words when it does not name the song playing.</summary>
    public string? ChipNote() => IsMuted ? Loc.T("Recap.MusicMuted") : _audio.State switch
    {
        RecapMusicState.Exclusive => Loc.T("Recap.MusicOffExclusive"),
        RecapMusicState.Silent => Loc.T("Recap.NothingPlaying"),
        _ => null,
    };

    partial void OnSpeedChanged(double value)
    {
        if (Playback != null) Playback.Speed = value;
        _audio.SetSpeed(value);
    }

    partial void OnIsMutedChanged(bool value)
    {
        _sessionMuted = value;
        RecapMusicApp.RememberMuted(value);
        _audio.SetMuted(value);
        UpdateNowPlaying();
        Changed?.Invoke(this, EventArgs.Empty);
    }

    partial void OnIsPausedChanged(bool value)
    {
        Playback?.SetPaused(value);
        _audio.SetPaused(value || Playback?.Held == true);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand] private void TogglePause() => IsPaused = !IsPaused;

    /// <summary>The Play / Pause button: pauses and plays on; on the finished end card, plays the story again.</summary>
    [RelayCommand]
    private void PlayPause()
    {
        if (IsFinished) Replay();
        else IsPaused = !IsPaused;
    }
    [RelayCommand] private void ToggleMute() => IsMuted = !IsMuted;
    [RelayCommand] private void SetNormalSpeed() => Speed = 1;
    [RelayCommand] private void SetFastSpeed() => Speed = 1.5;

    [RelayCommand]
    private void Next() => Playback?.Next();

    [RelayCommand]
    private void Previous() => Playback?.Previous();

    [RelayCommand]
    private void Replay()
    {
        if (Playback == null) return;
        _audio.Stop();
        IsPaused = false;
        Playback.Replay();
    }

    [RelayCommand]
    private void JumpTo(RecapSlideRow? row)
    {
        if (row is { IsSkipped: false }) Playback?.Jump(row.Index);
    }

    /// <summary>A progress segment clicked: that slide from its start.</summary>
    public void JumpToSlide(int index)
    {
        if (Playback is { } p && index >= 0 && index < p.Count) p.Jump(index);
    }

    /// <summary>The pointer held on the story pauses it until it lets go.</summary>
    public void SetHeld(bool held)
    {
        if (Playback == null || Playback.Held == held) return;
        Playback.SetHeld(held);
        _audio.SetPaused(held || IsPaused);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    // ── Images: the same painter, each slide in its built pose ──

    private static string Safe(string text)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(text.Select(c => Array.IndexOf(invalid, c) >= 0 ? '-' : c).ToArray()).Trim();
    }

    /// <summary>"Afterglow 2026 07 Top songs.png".</summary>
    public string FileNameFor(int index)
    {
        var story = Story;
        var label = Assets?.Texts.Label ?? Title;
        if (story == null || index < 0 || index >= story.Slides.Count) return Safe(label) + ".png";
        return Safe($"{label} {index + 1:00} {Loc.T("Recap.Slide." + story.Slides[index].Kind)}") + ".png";
    }

    /// <summary>The PNG of slide <paramref name="index"/> (1080 x 1920); call off the UI thread.</summary>
    public byte[]? RenderPng(int index)
    {
        var assets = Assets;
        if (assets == null || !assets.TryRetain()) return null;
        try { return RecapPainter.RenderPng(assets, Math.Clamp(index, 0, assets.Story.Slides.Count - 1)); }
        finally { assets.Release(); }
    }

    /// <summary>Every slide as a PNG into <paramref name="folder"/>; returns the files written.</summary>
    public async Task<IReadOnlyList<string>> SaveAllAsync(string folder)
    {
        var assets = Assets;
        if (assets == null || !assets.TryRetain()) return Array.Empty<string>();
        var names = Enumerable.Range(0, assets.Story.Slides.Count).Select(FileNameFor).ToList();
        try
        {
            return await Task.Run(() =>
            {
                var written = new List<string>();
                for (var i = 0; i < assets.Story.Slides.Count; i++)
                {
                    var path = Path.Combine(folder, names[i]);
                    File.WriteAllBytes(path, RecapPainter.RenderPng(assets, i));
                    written.Add(path);
                }
                return (IReadOnlyList<string>)written;
            });
        }
        finally { assets.Release(); }
    }

    public void ReportStatus(string text) => StatusText = text;

    // One status line at a time (above the bottom-right corner): the newest wins.
    partial void OnStatusTextChanged(string value)
    {
        if (value.Length == 0) return;
        VideoStatus = string.Empty;
        SavedVideoPath = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _generation++;
        CancelVideo();
        if (Playback != null) Playback.SlideChanged -= OnSlideChanged;
        _audio.Stop();
        _audio.Dispose();
        var assets = Assets;
        Assets = null;
        assets?.Release();
    }
}
