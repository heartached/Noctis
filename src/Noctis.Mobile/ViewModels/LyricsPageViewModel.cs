using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Mobile.Services;
using Noctis.Models;
using Noctis.Services;
using Noctis.Localization;

namespace Noctis.Mobile.ViewModels;

/// <summary>
/// Phone lyrics. Loads the current track's lyrics off the UI thread (sidecar TTML/ELRC/LRC
/// through <see cref="ITrackFileAccess"/>, then embedded, then — when the song has nothing of
/// its own — the desktop's automatic online lookup, <see cref="Online"/>), and turns the audible position
/// into the active line and word sweep through the shared Core <see cref="LyricsTimeline"/>,
/// with the desktop's clock smoothing, latency compensation and lookaheads.
/// </summary>
public sealed partial class LyricsPageViewModel : ObservableObject, IDisposable
{
    /// <summary>Line size in DIPs at system font scale 1.0: Apple Music's phone lyrics (the
    /// owner's reference, 10-20: about 34 pt on a 440 pt wide iPhone, three or four words a line).</summary>
    public const double BaseFontSize = 34;

    private const int WordLookaheadMs = 80;

    // The desktop's normal-mode opacity ramp by distance from the active line (LyricsViewModel.UpdateLineOpacities).
    private static readonly double[] OpacityRamp = { 1.0, 0.55, 0.32, 0.18, 0.12, 0.08, 0.06, 0.04, 0.03, 0.02 };

    // Depth blur by distance: the desktop's ramp a step stronger, as Apple Music's phone lyrics
    // (owner's reference, 10-20) blur the next line more than the desktop page does.
    private static readonly double[] BlurRamp = { 0, 5, 8, 10 };
    private const double FarBlur = 12;

    /// <summary>While the user scrolls the lyrics themselves (Apple Music's browse), every line
    /// is sharp and at least this visible, so any of them can be read and tapped.</summary>
    internal const double BrowseOpacityFloor = 0.45;

    private readonly IAudioPlayer _player;
    private readonly NowPlayingViewModel _nowPlaying;
    private readonly ITrackFileAccess _files;
    private readonly IPersistenceService _persistence;
    private readonly Func<Func<LoadedLyrics>, Task<LoadedLyrics>> _runBackground;
    private readonly LyricsTimeline _timeline;
    // The phone's position source may land a poll a few ms behind the last: hold, don't step back.
    private readonly LyricsPlaybackClock _clock = new() { BackwardToleranceMs = BackwardToleranceMs };
    internal const double BackwardToleranceMs = 250;
    // After a seek or Play, the clock holds at the target until it passes it (the desktop's rule).
    private readonly LyricsSeekFloor _seekFloor = new();

    /// <summary>The player's last position poll and the wall time it was taken (see OnFrame).</summary>
    private sealed record PolledPosition(double Ms, double AtMs);
    private PolledPosition? _polled;
    private int _generation;
    private bool _settingsLoaded;
    // Settings changed by the user before InitializeAsync read the saved ones (Settings opens
    // while a cold start still loads the library): the load keeps these and saves them.
    private readonly HashSet<string> _setBeforeLoad = new();
    private bool _applyingSaved;
    private int _opacitySaveGeneration;
    private bool _disposed;

    public LyricsPageViewModel(IAudioPlayer player, NowPlayingViewModel nowPlaying, ITrackFileAccess files,
        IPersistenceService persistence, Func<Func<LoadedLyrics>, Task<LoadedLyrics>>? runBackground = null)
    {
        _player = player;
        _nowPlaying = nowPlaying;
        _files = files;
        _persistence = persistence;
        _runBackground = runBackground ?? (work => Task.Run(work));
        _timeline = new LyricsTimeline(Lines, TimeSpan.FromMilliseconds(WordLookaheadMs),
            TimeSpan.FromMilliseconds(WordLookaheadMs + LineMotion.HalfTravelMs));
        _nowPlaying.PropertyChanged += OnNowPlayingChanged;
        _nowPlaying.Seeked += OnSeeked;
        _player.PositionChanged += OnPlayerPolled;
    }

    /// <summary>A seek is a new start: the clock anchors on it and holds at its target until it
    /// has passed it, so a tapped line lights at once, not the line above it for the output
    /// latency first (the desktop's Seeked handler, LyricsSeekFloor).</summary>
    private void OnSeeked(object? sender, TimeSpan target)
    {
        _clock.Reset();
        _seekFloor.Set(target.TotalMilliseconds);
    }

    /// <summary>Stamps each poll where it is taken. Now Playing's Position gets the same value
    /// through a dispatcher post, which on a busy phone lands one or more long frames later.</summary>
    private void OnPlayerPolled(object? sender, TimeSpan position) =>
        Volatile.Write(ref _polled, new PolledPosition(position.TotalMilliseconds, NowMs()));

    /// <summary>
    /// Optional: the track the loader reads in place of the playing one (a desktop song's stand-in
    /// carrying the desktop's stored lyrics, see RemoteLyricsFileAccess.ForLoad). Runs inside the
    /// background work, just before <see cref="LyricsLoader.Load"/>, so it may block briefly
    /// (the app's runner is a pool thread, never the UI thread). A throw falls back to the
    /// playing track.
    /// </summary>
    public Func<Track, Track>? PrepareTrack { get; init; }

    /// <summary>Optional: the online lookup for a song with no lyrics of its own (the desktop's
    /// automatic search; the Android head passes LRCLIB). Asked only while
    /// <see cref="FindLyricsOnline"/> is on.</summary>
    public IOnlineLyricsSource? Online { get; init; }

    /// <summary>The lines the page shows: synced, or plain (pre-activated, never swept).</summary>
    public BulkObservableCollection<LyricLine> Lines { get; } = new();

    /// <summary>
    /// Marks which lines read right to left, by their own letters and the desktop's rule
    /// (TextDirection.LineDirections, #269): a Persian line sits right with its words from the
    /// right, an English line left, whatever the song's other lines or the phone's language.
    /// </summary>
    internal static void ApplyLineDirections(IReadOnlyList<LyricLine> lines)
    {
        var texts = new string[lines.Count];
        for (var i = 0; i < texts.Length; i++) texts[i] = lines[i].Text ?? "";
        var rtl = new bool[texts.Length];
        Noctis.Controls.TextDirection.LineDirections(texts, rtl);
        for (var i = 0; i < texts.Length; i++)
            if (lines[i].IsRightToLeft != rtl[i]) lines[i].SetRightToLeft(rtl[i]);
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(WantsFrames))] private bool _isSynced;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText), nameof(ShowsEmptyState), nameof(CanSearchOnline))] private bool _hasLyrics;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText), nameof(ShowsEmptyState), nameof(CanSearchOnline))] private bool _isLoading;
    [ObservableProperty] private int _activeLineIndex = -1;

    /// <summary>The line the page scrolls to: the newest started line, except while an earlier
    /// line is still being sung over it (a duet, an overlapping TTML voice) - then the earliest
    /// of those, so the list never scrolls past a line before its end
    /// (<see cref="LyricsTimeline.ScrollIndex"/>, as the desktop's ScrollLineIndex).</summary>
    [ObservableProperty] private int _scrollLineIndex = -1;
    [ObservableProperty] private bool _hasTranslations;
    [ObservableProperty] private bool _hasRomanizations;
    [ObservableProperty] private bool _showTranslation = true;
    [ObservableProperty] private bool _showRomanization = true;

    /// <summary>The background-vocal (adlib) row under a line, as the desktop's setting.</summary>
    [ObservableProperty] private bool _showBackgroundVocals = true;

    /// <summary>Floor for the dimmed lines, in percent (0–60), as the desktop's Minimum Line Opacity.</summary>
    [ObservableProperty] private int _minLineOpacity = AppSettings.LyricsMinLineOpacityDefault;

    /// <summary>One unbroken word for a word TTML splits into timed syllables (desktop issue #32).</summary>
    [ObservableProperty] private bool _joinSplitWords;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText))] private bool _isRawFallback;

    /// <summary>The desktop's LRCLIB switch (Settings → Lyrics → Find Lyrics Online): a song with
    /// no lyrics of its own is looked up online.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusDetail))] private bool _findLyricsOnline = true;

    /// <summary>True while the online lookup for the current song runs.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText), nameof(StatusDetail), nameof(ShowsEmptyState), nameof(CanSearchOnline))]
    private bool _isSearchingOnline;

    /// <summary>The online source lists the song as instrumental.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusText), nameof(StatusDetail), nameof(CanSearchOnline))] private bool _isInstrumental;

    /// <summary>The shown song was looked up online this time (automatically, or Search Lyrics
    /// with the automatic search off), so its empty state says none were found online.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusDetail))] private bool _searchedOnline;

    /// <summary>The online lookup failed (offline, timed out, LRCLIB busy), not missed.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(StatusDetail))] private bool _onlineLookupFailed;

    /// <summary>Where the shown lyrics came from (online ones get a credit under the last line).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SourceCredit))] private LyricsSource _source;

    /// <summary>The desktop's Glow and Lift: sung words float up and held notes swell and glow.</summary>
    [ObservableProperty] private bool _wordMotion = true;

    /// <summary>The user is scrolling the lyrics (the page sets it, and clears it a few seconds
    /// after the last touch): every line sharp and readable, as in Apple Music.</summary>
    [ObservableProperty] private bool _isBrowsing;

    /// <summary>Android's system font scale. Avalonia scales by density only, so the head
    /// passes Configuration.FontScale in and the page sizes lyric text from it.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LineFontSize), nameof(LayerFontSize))]
    private double _fontScale = 1.0;

    /// <summary>The user's lyrics text size (Settings), on top of the system font scale.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LineFontSize), nameof(LayerFontSize))]
    private double _textScale = 1.0;

    /// <summary>Width of the lyrics column in dp (the page reports it on resize); 0 until laid out.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(AutoBaseFontSize), nameof(LineFontSize), nameof(LayerFontSize))]
    private double _viewWidth;

    /// <summary>Lyric text sized to the screen, as Apple Music's: about 30 at an iPhone's 393 pt
    /// width, smaller on a narrower phone (a Galaxy S23 is 360 dp: the fixed 34 filled it with
    /// three-word lines, owner 11-14), never above <see cref="BaseFontSize"/> on a wide one.</summary>
    public double AutoBaseFontSize => ViewWidth > 0
        ? Math.Clamp(ViewWidth * WidthFontRatio, MinAutoFontSize, BaseFontSize)
        : BaseFontSize;

    public const double WidthFontRatio = 0.076, MinAutoFontSize = 22;

    public double LineFontSize => AutoBaseFontSize * FontScale * TextScale;

    /// <summary>Translation / romanization / background-vocal rows: 0.6 of the line, the
    /// desktop's background-vocal ratio.</summary>
    public double LayerFontSize => LineFontSize * 0.6;

    /// <summary>True while the page should run its per-frame loop.</summary>
    public bool WantsFrames => IsSynced && _nowPlaying.IsPlaying;

    // Some line carries word timing (a sweep, held notes, word float): those move every frame.
    private bool _hasWordTiming;

    /// <summary>
    /// Whether the lines move on every frame now: a word-timed song sweeps its words, and the
    /// "..." intro and interlude dots fill. Plain synced lines (LRC) only change when a line
    /// starts (or, with a known end, stops overlapping the next), so between those the page needs
    /// no frames (<see cref="MsToNextChange"/>): S23 (11-22), the render thread ran 63% at
    /// 120 Hz on an LRC song whose line changed every few seconds.
    /// </summary>
    public bool AnimatesEveryFrame
    {
        get
        {
            if (_hasWordTiming) return true;
            foreach (var i in _timeline.ActiveIndices)
                if (i >= 0 && i < Lines.Count && Lines[i].IsIntroPlaceholder) return true;
            return false;
        }
    }

    /// <summary>Plain lines activate this early on the audible clock (the timeline's line lookahead).</summary>
    private static readonly double LineLookaheadMs = WordLookaheadMs + LineMotion.HalfTravelMs;

    /// <summary>
    /// Milliseconds of audio until the plain lines next change, at wall time
    /// <paramref name="nowMs"/>: 0 when the shown line is already stale (a seek, or frames that
    /// stopped across a start), infinity when nothing is left to change. Estimated from the last
    /// position poll, without touching the frame clock.
    /// </summary>
    public double MsToNextChange(double nowMs)
    {
        if (!IsSynced || Lines.Count == 0) return double.PositiveInfinity;
        var raw = _nowPlaying.Position.TotalMilliseconds;
        var rawAt = Volatile.Read(ref _polled) is { } polled && polled.Ms == raw ? polled.AtMs : nowMs;
        var audible = raw + (_nowPlaying.IsPlaying ? Math.Max(0, nowMs - rawAt) : 0) - _player.OutputLatency.TotalMilliseconds;
        var clock = audible + LineLookaheadMs;
        // The newest line started on that clock; the timeline shows another one (or none) only
        // when it has not caught up yet.
        var started = -1;
        var next = double.PositiveInfinity;
        for (var i = 0; i < Lines.Count; i++)
        {
            if (Lines[i].Timestamp is not { } start) continue;
            if (start.TotalMilliseconds <= clock) started = i;
            else
            {
                next = start.TotalMilliseconds - clock;
                break;
            }
        }
        if (started >= 0 && started != _timeline.ActiveIndex) return 0;
        // A lit line with a known end leaves the set when it ends (an overlapping voice).
        foreach (var i in _timeline.ActiveIndices)
        {
            if (i < 0 || i >= Lines.Count || LyricsTimeline.SungEnd(Lines[i]) is not { } end) continue;
            var left = end.TotalMilliseconds - clock;
            if (left > 0 && left < next) next = left;
        }
        return Math.Max(0, next);
    }

    public string StatusText =>
        IsSearchingOnline ? Loc.T("Mobile.Lyrics.Searching")
        : IsLoading ? Loc.T("Mobile.Lyrics.Loading")
        : IsInstrumental ? Loc.T("Mobile.Lyrics.Instrumental")
        : !HasLyrics ? Loc.T("Mobile.Lyrics.None")
        : IsRawFallback ? Loc.T("Mobile.Lyrics.NotSynced")
        : string.Empty;

    /// <summary>The line under the empty state's title.</summary>
    public string StatusDetail =>
        IsSearchingOnline ? string.Empty
        : IsInstrumental ? Loc.T("Mobile.Lyrics.InstrumentalDetail")
        // LRCLIB busy (503) or no network read as "none were found online" (emulator 10-20).
        : OnlineLookupFailed ? Loc.T("Mobile.Lyrics.OnlineFailedDetail")
        : (FindLyricsOnline || SearchedOnline) && Online != null
            ? Loc.T("Mobile.Lyrics.NoneOnlineDetail")
            : Loc.T("Mobile.Lyrics.NoneDetail");

    /// <summary>The empty state shows once the local load is done: no lyrics, searching
    /// online, or instrumental. (The local load takes milliseconds; flashing a "Loading" title
    /// on every track change read as a glitch.)</summary>
    public bool ShowsEmptyState => !HasLyrics && (!IsLoading || IsSearchingOnline);

    /// <summary>The empty state's Search Lyrics (Discord #mobile-beta, Duckyvictus 12-01): this
    /// song looked up online now, whatever Find Lyrics Online says. Not while it is being looked
    /// up, and not for a song its lyrics or the service call instrumental.</summary>
    public bool CanSearchOnline => Online != null && !HasLyrics && !IsLoading && !IsSearchingOnline && !IsInstrumental;

    /// <summary>The empty state's button: the playing song looked up online, its result shown
    /// in place (the lyrics, "none were found online", or the service could not be reached).</summary>
    [RelayCommand]
    private Task SearchOnline() => CanSearchOnline ? LoadAsync(_nowPlaying.CurrentTrack, searchOnline: true) : Task.CompletedTask;

    /// <summary>
    /// The song menu's Search Lyrics: <paramref name="track"/> looked up online whatever Find
    /// Lyrics Online says, after its own lyrics (the loader's order: sidecar, tags, then what an
    /// earlier lookup kept), so a song that has some is never sent. A hit is kept (lyrics_cache)
    /// and shows from then on, offline and with the automatic search off. The playing song's
    /// page shows the result as it comes.
    /// </summary>
    public async Task<LyricsSearchOutcome> SearchSongAsync(Track track)
    {
        if (Online is not { } online) return LyricsSearchOutcome.Unavailable;
        if (_nowPlaying.CurrentTrack is { } current && current.Id == track.Id)
        {
            if (HasLyrics && !IsLoading) return Source == LyricsSource.Online ? LyricsSearchOutcome.Found : LyricsSearchOutcome.HasOwn;
            await LoadAsync(current, searchOnline: true);
            return HasLyrics ? (Source == LyricsSource.Online ? LyricsSearchOutcome.Found : LyricsSearchOutcome.HasOwn)
                : IsInstrumental ? LyricsSearchOutcome.Instrumental
                : OnlineLookupFailed ? LyricsSearchOutcome.Failed
                : LyricsSearchOutcome.NotFound;
        }

        var join = JoinSplitWords;
        var prepare = PrepareTrack;
        var lookups = Lookups;
        var uiLanguage = Loc.Instance.Culture.Name;
        LoadedLyrics own;
        try
        {
            own = await _runBackground(() =>
            {
                var prepared = Prepared(track, prepare);
                return LyricsLoader.Load(prepared, _files, join, prepared.SourceType == SourceType.NoctisServer ? null : lookups, uiLanguage);
            });
        }
        catch (Exception ex)
        {
            DebugLog.Write("Lyrics", $"Search Lyrics local load failed for {track.Title}: {ex.Message}");
            own = LoadedLyrics.None;
        }
        if (own.Source == LyricsSource.Instrumental) return LyricsSearchOutcome.Instrumental;
        if (own.Lines.Count > 0) return LyricsSearchOutcome.HasOwn;

        var found = await FindOnlineAsync(online, track);
        return found is { Failed: true } ? LyricsSearchOutcome.Failed
            : found is { Instrumental: true } ? LyricsSearchOutcome.Instrumental
            : found != null ? LyricsSearchOutcome.Found
            : LyricsSearchOutcome.NotFound;
    }

    /// <summary>What a song's Search Lyrics came to, as the menu's notice says it.</summary>
    public static string OutcomeNotice(LyricsSearchOutcome outcome, string title) => outcome switch
    {
        LyricsSearchOutcome.Found => Loc.T("Mobile.Lyrics.SearchFound", title),
        LyricsSearchOutcome.HasOwn => Loc.T("Mobile.Lyrics.SearchHasOwn", title),
        LyricsSearchOutcome.Instrumental => Loc.T("Mobile.Lyrics.SearchInstrumental", title),
        LyricsSearchOutcome.Failed => Loc.T("Lyrics.SearchFailedOffline"),
        _ => Loc.T("Mobile.Lyrics.SearchNotFound", title),
    };
    /// <summary>Credit under the last line for lyrics fetched online.</summary>
    public string SourceCredit => Source == LyricsSource.Online ? Loc.T("Mobile.Lyrics.FromLrclib") : string.Empty;

    public static double NowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;

    /// <summary>A slider's settings save waits this long after its last step, so a drag writes
    /// settings.json once, not once per step.</summary>
    internal static TimeSpan SliderSaveDelay { get; set; } = TimeSpan.FromMilliseconds(350);

    /// <summary>Settings first (layer toggles, opacity floor, split-word joining), then the current track.</summary>
    public Task InitializeAsync() => InitializeAsync(null);

    /// <param name="saved">The start's one read (ShellViewModel.InitializeAsync); null = read here.</param>
    public async Task InitializeAsync(AppSettings? saved)
    {
        try
        {
            var settings = saved ?? await _persistence.LoadSettingsAsync();
            // A switch flipped while this load ran keeps the user's value, not the file's: the
            // load used to put the saved value back, and the flip was lost (never saved either).
            _applyingSaved = true;
            try
            {
                if (Saved(nameof(ShowTranslation))) ShowTranslation = settings.LyricsShowTranslations;
                if (Saved(nameof(ShowRomanization))) ShowRomanization = settings.LyricsShowRomanization;
                if (Saved(nameof(ShowBackgroundVocals))) ShowBackgroundVocals = settings.LyricsShowBackgroundVocals;
                if (Saved(nameof(MinLineOpacity))) MinLineOpacity = Math.Clamp(settings.LyricsMinLineOpacity, 0, 60);
                if (Saved(nameof(JoinSplitWords))) JoinSplitWords = settings.LyricsJoinSplitWords;
                if (Saved(nameof(TextScale))) TextScale = Math.Clamp(settings.MobileLyricsTextScale, 0.8, 1.6);
                if (Saved(nameof(FindLyricsOnline))) FindLyricsOnline = settings.LrcLibEnabled;
                WordMotion = settings.LyricsGlowAndLift;
            }
            finally
            {
                _applyingSaved = false;
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Lyrics", $"Settings load failed: {ex.Message}");
        }
        _settingsLoaded = true;
        // TextScale is the Settings page's to save (its own slider); the rest are saved here.
        if (_setBeforeLoad.Any(name => name != nameof(TextScale))) PersistLayerToggles();
        await LoadAsync(_nowPlaying.CurrentTrack);
    }

    private bool Saved(string setting) => !_setBeforeLoad.Contains(setting);

    /// <summary>A setting changed before the saved ones were read: true (and remembered) when the
    /// user changed it, so InitializeAsync keeps it.</summary>
    private bool SetBeforeLoad(string setting)
    {
        if (_settingsLoaded) return false;
        if (!_applyingSaved) _setBeforeLoad.Add(setting);
        return true;
    }

    partial void OnShowTranslationChanged(bool value) => PersistLayerToggles(nameof(ShowTranslation));

    partial void OnShowRomanizationChanged(bool value) => PersistLayerToggles(nameof(ShowRomanization));

    partial void OnShowBackgroundVocalsChanged(bool value) => PersistLayerToggles(nameof(ShowBackgroundVocals));

    partial void OnTextScaleChanged(double value) => SetBeforeLoad(nameof(TextScale));

    partial void OnWordMotionChanged(bool value) => _timeline.WordMotion = value;

    /// <summary>Switched on with nothing shown, the current song is looked up straight away.</summary>
    partial void OnFindLyricsOnlineChanged(bool value)
    {
        if (SetBeforeLoad(nameof(FindLyricsOnline))) return;
        PersistLayerToggles();
        if (value && !HasLyrics && !IsLoading && !IsInstrumental) _ = LoadAsync(_nowPlaying.CurrentTrack);
    }

    /// <summary>Browsing lifts the blur and the far lines' fade; ending it puts the ramp back.</summary>
    partial void OnIsBrowsingChanged(bool value)
    {
        if (IsSynced && Lines.Count > 0) ApplyOpacities(ActiveLineIndex);
    }

    /// <summary>Re-floors the shown lines in place (the desktop's RefreshFocusDimming); the save
    /// waits for the slider to settle.</summary>
    partial void OnMinLineOpacityChanged(int value)
    {
        if (IsSynced && Lines.Count > 0) ApplyOpacities(ActiveLineIndex);
        if (SetBeforeLoad(nameof(MinLineOpacity))) return;
        var generation = ++_opacitySaveGeneration;
        PendingSave = SaveAfterSliderSettlesAsync(generation);
    }

    /// <summary>Joining changes how the TTML is parsed, not how it is drawn: the current track
    /// goes back through the load path, as on the desktop.</summary>
    partial void OnJoinSplitWordsChanged(bool value)
    {
        if (SetBeforeLoad(nameof(JoinSplitWords))) return;
        PersistLayerToggles();
        _ = LoadAsync(_nowPlaying.CurrentTrack);
    }

    private async Task SaveAfterSliderSettlesAsync(int generation)
    {
        await Task.Delay(SliderSaveDelay);
        if (generation != Volatile.Read(ref _opacitySaveGeneration)) return;   // a later step saves
        await SaveLayerTogglesAsync();
    }

    /// <summary>The latest lyrics-settings save; tests await it instead of racing the file write.</summary>
    internal Task PendingSave { get; private set; } = Task.CompletedTask;

    /// <summary>settings.json writes so far; tests count them.</summary>
    internal int SaveCount;

    private void PersistLayerToggles(string? setting = null)
    {
        if (setting != null ? SetBeforeLoad(setting) : !_settingsLoaded) return;   // saved once loaded
        PendingSave = SaveLayerTogglesAsync();
    }

    private async Task SaveLayerTogglesAsync()
    {
        try
        {
            // One update, so no other phone save lands between the read and the write (a pin, a
            // player-bar switch: the stale copy written after it undid it). The values are read
            // inside, as the latest: two quick flips saved in either order end on the last one.
            await _persistence.UpdateSettingsAsync(settings =>
            {
                settings.LyricsShowTranslations = ShowTranslation;
                settings.LyricsShowRomanization = ShowRomanization;
                settings.LyricsShowBackgroundVocals = ShowBackgroundVocals;
                settings.LyricsMinLineOpacity = MinLineOpacity;
                settings.LyricsJoinSplitWords = JoinSplitWords;
                settings.LrcLibEnabled = FindLyricsOnline;
            });
            Interlocked.Increment(ref SaveCount);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Lyrics", $"Layer toggle save failed: {ex.Message}");
        }
    }

    private void OnNowPlayingChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(NowPlayingViewModel.CurrentTrack):
                _ = LoadAsync(_nowPlaying.CurrentTrack);
                break;
            case nameof(NowPlayingViewModel.IsPlaying):
                // Play after a pause: the paused page showed the raw position, and the clock
                // restarts the output latency behind it, so a line starting at the pause point
                // gave way to the line above for that long. Held there until the clock passes it
                // (set, not kept: a floor left from before the pause is not this play's).
                if (_nowPlaying.IsPlaying) _seekFloor.Set(_nowPlaying.Position.TotalMilliseconds);
                OnPropertyChanged(nameof(WantsFrames));
                break;
            case nameof(NowPlayingViewModel.Position) when !_nowPlaying.IsPlaying:
                // A seek while paused: no frame loop is running, so follow it here.
                OnFrame(NowMs());
                break;
        }
    }

    /// <summary>What each song's lookup found (no sidecar, its tags' lyrics), so its next play skips
    /// those slow provider calls (<see cref="LyricsLookupCache"/>). Phone songs only: a desktop
    /// song's lyrics come from the desktop (RemoteLyricsFileAccess), which may gain them later.</summary>
    public LyricsLookupCache Lookups { get; } = new();

    /// <summary>A rescan finished: sidecars may have come or gone, so every song is looked up
    /// afresh (folder listings too).</summary>
    public void ForgetLookups()
    {
        Lookups.Clear();
        _files.ForgetFolders();
        _prefetched = null;
    }

    /// <summary>The next song's lyrics, read while this one plays (<see cref="StartPrefetch"/>).</summary>
    private sealed record Prefetch(Track Track, bool Join, string Language, Task<LoadedLyrics> Result);
    private Prefetch? _prefetched;

    /// <summary>The song whose lyrics were last read ahead (tests read it).</summary>
    internal Track? PrefetchedTrack => _prefetched?.Track;

    /// <summary>That read-ahead's work (tests await it).</summary>
    internal Task? PrefetchResult => _prefetched?.Result;

    private static bool IsSameSong(Track a, Track b) =>
        ReferenceEquals(a, b) || (a.Id == b.Id && a.FilePath == b.FilePath);

    /// <summary>The song's own lyrics (sidecars, stored, its tags; a desktop song's from the
    /// desktop), parsed: blocking I/O for the background runner.</summary>
    private LoadedLyrics LoadLocal(Track track, Func<Track, Track>? prepare, bool join, LyricsLookupCache lookups, string uiLanguage)
    {
        var prepared = Prepared(track, prepare);
        return LyricsLoader.Load(prepared, _files, join, prepared.SourceType == SourceType.NoctisServer ? null : lookups, uiLanguage);
    }

    /// <summary>
    /// Duckyvictus (11-26): with the lyrics page open, a new song's lyrics took a moment to
    /// appear. Every song change read the new song's lyrics only then: its folder through SAF,
    /// its sidecar, its tags (the audio file opened) and, for a song on the computer, a round
    /// trip to the desktop (up to RemoteLyricsFileAccess's timeout), with the page
    /// blank meanwhile. Now the song that would come next (<see cref="NowPlayingViewModel.PeekNext"/>)
    /// is read and parsed in the background as soon as this one's lyrics are on the page, and
    /// the change takes them at once. Only its own lyrics: the online lookup still waits for
    /// the song to play (a skipped song asks LRCLIB nothing).
    /// </summary>
    private void StartPrefetch(Track current, bool join, string uiLanguage)
    {
        Track? next;
        try
        {
            next = _nowPlaying.PeekNext();
        }
        catch (Exception ex)
        {
            DebugLog.Write("Lyrics", $"Next song unknown: {ex.GetType().Name}");
            return;
        }
        if (next == null || IsSameSong(next, current))
        {
            _prefetched = null;
            return;
        }
        if (_prefetched is { } known && IsSameSong(known.Track, next) && known.Join == join && known.Language == uiLanguage) return;
        var prepare = PrepareTrack;
        var lookups = Lookups;
        Task<LoadedLyrics> result;
        try
        {
            result = _runBackground(() => LoadLocal(next, prepare, join, lookups, uiLanguage));
        }
        catch (Exception ex)
        {
            DebugLog.Write("Lyrics", $"Read-ahead failed for {next.Title}: {ex.Message}");
            return;
        }
        // A read-ahead that is never used (the queue changed) must not leave its failure unobserved.
        _ = result.ContinueWith(t => DebugLog.Write("Lyrics", $"Read-ahead failed for {next.Title}: {t.Exception?.GetBaseException().Message}"),
            CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        _prefetched = new Prefetch(next, join, uiLanguage, result);
    }

    /// <summary>The read-ahead for <paramref name="track"/>, taken (used once), or null.</summary>
    private Task<LoadedLyrics>? TakePrefetched(Track track, bool join, string uiLanguage)
    {
        var known = _prefetched;
        _prefetched = null;
        return known != null && IsSameSong(known.Track, track) && known.Join == join && known.Language == uiLanguage
            ? known.Result
            : null;
    }

    private async Task LoadAsync(Track? track, bool searchOnline = false)
    {
        var generation = ++_generation;
        // Loading before anything is cleared, and the result in place before it ends: the empty
        // state ("No Lyrics") never shows for a song still being looked up, not even between two
        // of these writes (beta 6: blank, then "No Lyrics" for a moment, then the lyrics).
        IsLoading = track != null;
        _timeline.Reset();
        _clock.Reset();
        _seekFloor.Clear();   // the last seek was in another song
        ActiveLineIndex = -1;
        ScrollLineIndex = -1;
        Lines.ReplaceAll(Array.Empty<LyricLine>());
        _hasWordTiming = false;
        IsSynced = false;
        HasLyrics = false;
        HasTranslations = false;
        HasRomanizations = false;
        IsRawFallback = false;
        IsSearchingOnline = false;
        IsInstrumental = false;
        OnlineLookupFailed = false;
        SearchedOnline = false;
        Source = LyricsSource.None;
        if (track == null) return;

        var join = JoinSplitWords;
        var prepare = PrepareTrack;
        var lookups = Lookups;
        // A TTML with several translations shows the one in the app's language.
        var uiLanguage = Loc.Instance.Culture.Name;
        LoadedLyrics result;
        try
        {
            // Read ahead while the song before played: already done, it is on the page in this
            // same turn, with no blank frame between the two songs.
            result = await (TakePrefetched(track, join, uiLanguage)
                            ?? _runBackground(() => LoadLocal(track, prepare, join, lookups, uiLanguage)));
        }
        catch (Exception ex)
        {
            DebugLog.Write("Lyrics", $"Load failed for {track.Title}: {ex.Message}");
            result = LoadedLyrics.None;
        }

        if (generation != _generation || _disposed) return;   // a newer track won

        // Its own lyrics only say it is instrumental (GitHub #236): shown as such, not looked up.
        if (result.Source == LyricsSource.Instrumental) IsInstrumental = true;

        // Nothing of its own: the desktop's automatic online lookup (LyricsViewModel goes
        // online in exactly this case), or Search Lyrics. With the automatic search off, what an
        // earlier lookup kept for the song still shows (the lyrics' order: sidecar, tags, kept).
        else if (result.Lines.Count == 0 && Online is { } online)
        {
            OnlineLyrics? found;
            if (FindLyricsOnline || searchOnline)
            {
                IsSearchingOnline = true;
                found = await FindOnlineAsync(online, track);
                if (generation != _generation || _disposed) return;
                IsSearchingOnline = false;
                SearchedOnline = true;
            }
            else
            {
                found = await FindCachedAsync(online, track);
                if (generation != _generation || _disposed) return;
            }
            if (found is { Failed: true })
            {
                OnlineLookupFailed = true;
            }
            else if (found is { Instrumental: true })
            {
                IsInstrumental = true;
            }
            else if (found != null)
            {
                try
                {
                    result = await _runBackground(() => LyricsLoader.FromOnlineText(found.Text) ?? LoadedLyrics.None);
                }
                catch (Exception ex)
                {
                    DebugLog.Write("Lyrics", $"Online lyrics parse failed for {track.Title}: {ex.Message}");
                }
                if (generation != _generation || _disposed) return;
            }
        }

        Source = result.Source;
        ApplyLineDirections(result.Lines);
        Lines.ReplaceAll(result.Lines);
        _hasWordTiming = result.Lines.Any(l => l.HasWords || l.HasBackgroundWords || l.HasTransliterationWords);
        IsSynced = result.IsSynced;
        HasLyrics = result.Lines.Count > 0;
        IsRawFallback = result.Source == LyricsSource.SidecarUnparsed;
        HasTranslations = result.Lines.Any(l => l.HasTranslation);
        HasRomanizations = result.Lines.Any(l => l.HasTransliteration);
        IsLoading = false;
        if (IsSynced)
        {
            ApplyOpacities(-1);
            OnFrame(NowMs());
        }
        StartPrefetch(track, join, uiLanguage);
    }

    private static async Task<OnlineLyrics?> FindOnlineAsync(IOnlineLyricsSource online, Track track)
    {
        try
        {
            return await online.FindAsync(track, CancellationToken.None);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Lyrics", $"Online lookup failed for {track.Title}: {ex.GetType().Name}");
            return OnlineLyrics.Unreachable;
        }
    }

    private static async Task<OnlineLyrics?> FindCachedAsync(IOnlineLyricsSource online, Track track)
    {
        try
        {
            return await online.FindCachedAsync(track, CancellationToken.None);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Lyrics", $"Kept online lyrics read failed for {track.Title}: {ex.GetType().Name}");
            return null;
        }
    }

    private static Track Prepared(Track track, Func<Track, Track>? prepare)
    {
        if (prepare == null) return track;
        try
        {
            return prepare(track) ?? track;
        }
        catch (Exception ex)
        {
            DebugLog.Write("Lyrics", $"Prepare failed for {track.Title}: {ex.GetType().Name}");
            return track;
        }
    }

    /// <summary>
    /// Advances the timeline to the audible position at wall time <paramref name="nowMs"/>.
    /// Called per rendered frame by the page while <see cref="WantsFrames"/>, and on paused seeks.
    /// </summary>
    /// <summary>The audible position the last frame drew (tests read it).</summary>
    internal double LastAudibleMs { get; private set; }

    public void OnFrame(double nowMs)
    {
        if (!IsSynced || Lines.Count == 0) return;
        var raw = _nowPlaying.Position.TotalMilliseconds;
        double audible;
        if (_nowPlaying.IsPlaying && !_nowPlaying.IsSeeking)
        {
            // The clock is told when the reading was taken, not when this frame first saw it:
            // a poll delivered behind a 200 ms frame otherwise read as the song being 200 ms
            // behind, the sweep slowed, then sped up at the next poll ("desyncs and syncs").
            var rawAt = Volatile.Read(ref _polled) is { } polled && polled.Ms == raw ? polled.AtMs : nowMs;
            var latency = _player.OutputLatency.TotalMilliseconds;
            audible = _seekFloor.Apply(_clock.Sample(raw, rawAt, nowMs) - latency, latency);
        }
        else
        {
            // Paused, or a scrub steering the position: follow it verbatim, re-anchor after
            // (as the desktop's GetPlaybackPosition).
            _clock.Reset();
            audible = raw;
        }

        LastAudibleMs = audible;
        var position = TimeSpan.FromMilliseconds(Math.Max(0, audible));
        var step = _timeline.Update(position);
        // The list sets off toward the next word-timed line ScrollLeadMs before its first word,
        // once the lit lines have been sung (the desktop's lead, LyricsTimeline.Lead): the line
        // has landed when the voice starts, and it comes in bright and sharp as the list moves.
        var scroll = _timeline.Lead(position, ScrollLead);
        // Also re-ramp when an overlapping (duet) line joins or leaves the lit set
        // while the active line stays.
        if (!step.ActiveSetChanged)
        {
            if (scroll == ScrollLineIndex) return;
            ScrollLineIndex = scroll;
            ApplyOpacities(ActiveLineIndex);
            return;
        }
        // The scroll target is resolved before the active index is published, so the page's
        // handler of either change reads a settled pair.
        ScrollLineIndex = scroll;
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        ActiveLineIndex = step.ActiveIndex;
        ApplyOpacities(step.ActiveIndex);
        Services.FrameStallMonitor.AddTime("lyric line restyle", System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }

    private static readonly TimeSpan ScrollLead = TimeSpan.FromMilliseconds(LineMotion.ScrollLeadMs);

    /// <summary>Before the first line (<paramref name="active"/> &lt; 0) every line is at full
    /// opacity and sharp, as the desktop's UpdateLineOpacities(-1) does: nothing is sung yet, so
    /// nothing should read as dimmed. Otherwise the opacity and depth-blur ramps run from the
    /// nearest lit line, so overlapping duet lines all sit in full focus. While
    /// <see cref="IsBrowsing"/>, no line is blurred and none fades below the browse floor.</summary>
    private void ApplyOpacities(int active)
    {
        IReadOnlyList<int> lit = _timeline.ActiveIndices;
        // While the list leads into the next line, focus is on that line alone (the desktop's
        // UpdateLineOpacities): the lead only starts once every lit line has been sung.
        if (active >= 0 && ScrollLineIndex == active + 1)
        {
            active = ScrollLineIndex;
            lit = Array.Empty<int>();
        }
        var floor = Math.Clamp(MinLineOpacity, 0, 60) / 100.0;
        if (IsBrowsing) floor = Math.Max(floor, BrowseOpacityFloor);
        for (var i = 0; i < Lines.Count; i++)
        {
            var line = Lines[i];
            if (active < 0)
            {
                Set(line, 1.0, 0);
                continue;
            }
            var distance = LyricsTimeline.DistanceToNearestActive(i, active, lit);
            // Lines already sung recede a step faster than the ones to come: in Apple Music
            // the line just sung is a soft ghost under the header.
            if (distance > 0 && i < active) distance++;
            var ramp = distance < OpacityRamp.Length ? OpacityRamp[distance] : 0;
            var blur = IsBrowsing || Services.LyricsDiagnostics.NoLineBlur ? 0 : distance < BlurRamp.Length ? BlurRamp[distance] : FarBlur;
            Set(line, Math.Max(ramp, floor), blur);
        }

        // Only on change: each write re-renders the line (and its blur).
        static void Set(LyricLine line, double opacity, double blur)
        {
            if (line.LineOpacity != opacity) line.LineOpacity = opacity;
            if (line.BlurRadius != blur) line.BlurRadius = blur;
        }
    }

    [RelayCommand]
    private void SeekToLine(LyricLine? line)
    {
        if (!IsSynced || line?.Timestamp is not { } timestamp) return;
        _nowPlaying.Seek(timestamp);   // Seeked anchors the clock on it
        _timeline.Rewind();
    }

    public void Dispose()
    {
        _disposed = true;
        _nowPlaying.PropertyChanged -= OnNowPlayingChanged;
        _nowPlaying.Seeked -= OnSeeked;
        _player.PositionChanged -= OnPlayerPolled;
    }
}

/// <summary>What Search Lyrics found for one song (<see cref="LyricsPageViewModel.SearchSongAsync"/>).</summary>
public enum LyricsSearchOutcome
{
    /// <summary>Lyrics were found online (and kept), or were already kept from an earlier lookup.</summary>
    Found,
    /// <summary>None online.</summary>
    NotFound,
    /// <summary>The service lists the song as instrumental, or its own lyrics say so.</summary>
    Instrumental,
    /// <summary>Offline, timed out, or the service failed.</summary>
    Failed,
    /// <summary>The song has lyrics of its own (a sidecar file or its tags): nothing was asked.</summary>
    HasOwn,
    /// <summary>No online source on this build (tests).</summary>
    Unavailable,
}
