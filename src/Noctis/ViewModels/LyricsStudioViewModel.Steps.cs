using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Models;
using Noctis.Services.LyricsStudio;

namespace Noctis.ViewModels;

/// <summary>The Studio's three steps (owner 12-16, design D "Step by step").</summary>
public enum StudioStep { Pick, Check, Save }

/// <summary>
/// The step flow over the Studio (owner 12-16, design D): 1 Pick songs, 2 Check the timing, 3 Save.
/// State only: the run, the review, the nudges and the save are the Studio's own commands; the
/// steps say which of them is on screen and walk the queue song by song.
/// </summary>
public partial class LyricsStudioViewModel
{
    /// <summary>The step on screen. A Studio opened over songs lands on checking them; the sidebar page
    /// starts its Studio on picking.</summary>
    [ObservableProperty] private StudioStep _step = StudioStep.Check;

    /// <summary>Step 3's list: every song, the saved ones first, then the ones still to do.</summary>
    public ObservableCollection<StudioItem> Results { get; } = new();

    private bool _stepsWired;

    /// <summary>Called once from the constructor: the step texts follow the queue and its songs.</summary>
    private void InitSteps()
    {
        if (_stepsWired) return;
        _stepsWired = true;
        foreach (var item in Queue) item.PropertyChanged += OnQueueItemChanged;
        Queue.CollectionChanged += (_, e) =>
        {
            if (e.NewItems is not null)
                foreach (StudioItem item in e.NewItems) item.PropertyChanged += OnQueueItemChanged;
            if (e.OldItems is not null)
                foreach (StudioItem item in e.OldItems) item.PropertyChanged -= OnQueueItemChanged;
            RaiseQueueState();
        };
        PropertyChanged += OnOwnPropertyChanged;
    }

    private void OnQueueItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(StudioItem.Status)) RaiseQueueState();
    }

    private void OnOwnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(Selected):
                OnPropertyChanged(nameof(SongPositionText));
                OnPropertyChanged(nameof(HasSelected));
                OnPropertyChanged(nameof(CanAcceptAndNext));
                OnPropertyChanged(nameof(ReviewUnsaved));
                OnPropertyChanged(nameof(SelectedArtworkPath));
                OnPropertyChanged(nameof(IsSongPlaying));
                OnPropertyChanged(nameof(ShowTimeAgain));
                break;
            case nameof(CanSave):
            case nameof(HasReview):
                OnPropertyChanged(nameof(CanAcceptAndNext));
                OnPropertyChanged(nameof(ReviewUnsaved));
                break;
            case nameof(WordTimings):
                OnPropertyChanged(nameof(FormatHint));
                OnPropertyChanged(nameof(ShowTimeAgain));
                RaiseQueueState();
                break;
            case nameof(IsRunning):
                if (IsRunning) _ranOnce = true;
                RaiseQueueState();
                break;
            case nameof(CanStart):
            case nameof(OnlineLyrics):
            case nameof(SkipAlreadyTimed):
                RaiseQueueState();
                break;
        }
    }

    private void RaiseQueueState()
    {
        OnPropertyChanged(nameof(HasSongs));
        OnPropertyChanged(nameof(WaitingCount));
        OnPropertyChanged(nameof(ShowTimeAll));
        OnPropertyChanged(nameof(ShowTimeAgain));
        OnPropertyChanged(nameof(TimeAllText));
        OnPropertyChanged(nameof(PickSummaryText));
        OnPropertyChanged(nameof(QueueCountText));
        OnPropertyChanged(nameof(SongPositionText));
        OnPropertyChanged(nameof(CanAcceptAndNext));
        OnPropertyChanged(nameof(ResultsTitle));
        OnPropertyChanged(nameof(ResultsDetail));
        OnPropertyChanged(nameof(ShowRunIdleStatus));
    }

    partial void OnStepChanging(StudioStep oldValue, StudioStep newValue)
    {
        // Leaving the review keeps its edits (as moving to another song does) and ends tap mode.
        if (oldValue == StudioStep.Check && newValue != StudioStep.Check)
        {
            CancelTap();
            if (Selected is { } current) PersistDraft(current);
        }
    }

    partial void OnStepChanged(StudioStep value)
    {
        if (value == StudioStep.Check && Selected is null && NextSongAfter(null) is { } first) Selected = first;
        if (value == StudioStep.Save) RebuildResults();
        OnPropertyChanged(nameof(IsPickStep));
        OnPropertyChanged(nameof(IsCheckStep));
        OnPropertyChanged(nameof(IsSaveStep));
        OnPropertyChanged(nameof(IsPickDone));
        OnPropertyChanged(nameof(IsCheckDone));
    }

    public bool IsPickStep => Step == StudioStep.Pick;
    public bool IsCheckStep => Step == StudioStep.Check;
    public bool IsSaveStep => Step == StudioStep.Save;
    /// <summary>The step bar's check marks: a step behind the one on screen is done.</summary>
    public bool IsPickDone => Step > StudioStep.Pick;
    public bool IsCheckDone => Step > StudioStep.Check;

    public bool HasSongs => Queue.Count > 0;
    public bool HasSelected => Selected is not null;
    public string? SelectedArtworkPath => Selected?.Track.AlbumArtworkPath;

    [RelayCommand]
    private void GoToPick() => Step = StudioStep.Pick;

    [RelayCommand]
    private void GoToCheck()
    {
        if (!HasSongs) return;
        // Step 2 always has a song on screen when the queue has one.
        if (Selected is null && NextSongAfter(null) is { } first) Selected = first;
        Step = StudioStep.Check;
    }

    [RelayCommand]
    private void GoToSave()
    {
        if (HasSongs) Step = StudioStep.Save;
    }

    // ── Step 1: pick ──

    /// <summary>Songs a Start would run now (the ones never opened or run).</summary>
    public int WaitingCount => Queue.Count(i => i.Status == StudioStatus.Waiting);

    /// <summary>Step 1's main button times the waiting songs (the batch run, unattended); with none
    /// waiting, or nothing able to run, it only goes on to checking.</summary>
    public bool ShowTimeAll => CanStart && WaitingCount > 0;

    /// <summary>The one line beside the format pill: what the chosen format does.</summary>
    public string FormatHint => Loc(WordTimings ? "StudioPicker.HintWord" : "StudioPicker.HintLine");

    public string TimeAllText => WaitingCount == 1 ? Loc("LyricsStudio.TimeOne") : Loc("LyricsStudio.TimeAll", WaitingCount);

    /// <summary>"40 songs" over step 1's list.</summary>
    public string QueueCountText => Queue.Count == 1 ? Loc("StudioPicker.OneSong") : Loc("StudioPicker.SongCount", Queue.Count);

    /// <summary>What a run will do to the songs in the list, by what they have now and the format chosen.</summary>
    public string PickSummaryText
    {
        get
        {
            int have = 0, lines = 0, plain = 0, none = 0;
            foreach (var item in Queue)
            {
                if (item.Status is not (StudioStatus.Waiting or StudioStatus.Loaded)) continue;
                var format = item.ExistingFormat;
                if (LyricsFormatDetector.AlreadyHas(format, WordTimings)) have++;
                else if (format == LyricsFormat.Lrc) lines++;
                else if (format == LyricsFormat.Plain) plain++;
                else none++;
            }
            var parts = new List<string>();
            if (lines > 0) parts.Add(Loc("LyricsStudio.WillTimeWords", lines));
            if (plain > 0) parts.Add(Loc("LyricsStudio.WillTimePlain", plain));
            if (none > 0) parts.Add(Loc(OnlineLyrics ? "LyricsStudio.WillLookUp" : "LyricsStudio.WillPaste", none));
            if (have > 0) parts.Add(Loc(SkipAlreadyTimed ? "LyricsStudio.WillSkipDone" : "LyricsStudio.WillRetime", have));
            parts.Add(Loc("LyricsStudio.WillNothingSaved"));
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Step 1's main button: run every waiting song and go on to checking them as they come in.</summary>
    [RelayCommand]
    private async Task TimeAll()
    {
        if (!ShowTimeAll)
        {
            GoToCheck();
            return;
        }
        // The run takes its songs first, then step 2 opens: opening a waiting song before would read
        // its own lyrics and take it out of the run. Step 2 then follows the song being run.
        var run = Start();
        Step = StudioStep.Check;
        await run;
    }

    /// <summary>A row of the list (step 1, the song menu, step 3): that song, on step 2. A skipped song is opened again.</summary>
    [RelayCommand]
    private void OpenSong(StudioItem? item)
    {
        if (item is null || !Queue.Contains(item)) return;
        if (item.Status == StudioStatus.Skipped)
        {
            item.Result = null;
            item.Status = StudioStatus.Waiting;
            item.StatusText = string.Empty;
        }
        Selected = item;
        Step = StudioStep.Check;
    }

    // ── Step 2: check ──

    /// <summary>"Song 3 of 40".</summary>
    public string SongPositionText => Selected is { } s && Queue.IndexOf(s) is var i and >= 0
        ? Loc("LyricsStudio.BatchProgress", i + 1, Queue.Count)
        : QueueCountText;

    /// <summary>"Looks right, next": saves the review (or, already saved, only moves on).</summary>
    public bool CanAcceptAndNext => CanSave || Selected is { Status: StudioStatus.Saved };

    /// <summary>The review on screen is not on disk: a fresh result, or the song's own lyrics edited here.</summary>
    public bool ReviewUnsaved => Selected is { Status: StudioStatus.Ready } || Selected is { Status: StudioStatus.Loaded } && _reviewDirty;

    /// <summary>The run line in step 2's bar when nothing runs: why the last run stopped, or failed.</summary>
    public bool ShowRunIdleStatus => !IsRunning && _ranOnce && !string.IsNullOrWhiteSpace(RunStatusText);

    /// <summary>A run went this session: its last word ("Finished · 3 ready", "Stopped.", why it could not start) is worth showing.</summary>
    private bool _ranOnce;

    partial void OnRunStatusTextChanged(string value) => OnPropertyChanged(nameof(ShowRunIdleStatus));

    [RelayCommand]
    private async Task AcceptAndNext()
    {
        if (Selected is not { } item) return;
        if (CanSave)
        {
            // Asked first when it replaces lyrics; a "no" (or a failed save) keeps the song on screen.
            if (await SaveSelectedAsync() is null) return;
            RaiseReviewChanged();
        }
        else if (item.Status != StudioStatus.Saved) return;
        GoOnFrom(item);
    }

    /// <summary>Leaves the song as it is on disk: a result or lyrics typed for it are let go (as Skip did).
    /// A song being run is left to finish.</summary>
    [RelayCommand]
    private void SkipSong()
    {
        if (Selected is not { } item) return;
        if (item.Status is not (StudioStatus.Working or StudioStatus.Saved or StudioStatus.Skipped))
        {
            CancelTap();
            item.Status = StudioStatus.Skipped;
            item.StatusText = "Skipped";
            _drafts?.Delete(item.Track.Id);
            _reviewDirty = false;
        }
        GoOnFrom(item);
        RaiseReviewChanged();
    }

    /// <summary>The next song to check, or step 3 when none is left.</summary>
    private void GoOnFrom(StudioItem item)
    {
        if (NextSongAfter(item) is { } next) Selected = next;
        else Step = StudioStep.Save;
    }

    /// <summary>
    /// The next song that still needs a look, in list order after <paramref name="current"/>. While a
    /// run goes, only finished results (or the song being run): opening a waiting song would read its
    /// own lyrics and take it out of the run.
    /// </summary>
    internal StudioItem? NextSongAfter(StudioItem? current)
    {
        var index = current is null ? -1 : Queue.IndexOf(current);
        bool Open(StudioItem i) => !ReferenceEquals(i, current) && i.Status is not (StudioStatus.Saved or StudioStatus.Skipped);
        if (IsRunning)
        {
            bool Ready(StudioItem i) => !ReferenceEquals(i, current) && i.Status == StudioStatus.Ready;
            return Queue.Skip(index + 1).FirstOrDefault(Ready) ?? Queue.FirstOrDefault(Ready)
                ?? (_working is { } working && !ReferenceEquals(working, current) ? working : null);
        }
        return Queue.Skip(index + 1).FirstOrDefault(Open) ?? Queue.Take(Math.Max(0, index)).FirstOrDefault(Open);
    }

    /// <summary>A run reached a song: with step 2 on screen and nothing open, it is the one shown.</summary>
    private void FollowWorkingSong(StudioItem item)
    {
        if (Step == StudioStep.Check && Selected is null) Selected = item;
    }

    /// <summary>The song under review is the one playing, and it plays.</summary>
    public bool IsSongPlaying => LivePreviewOnSong && _player is { State: PlaybackState.Playing };

    /// <summary>Step 2's Play / Pause (the Listen row, 12-17; was the round button in the bar under the song): pauses the song under review, or plays it from just before
    /// the picked line (else its first).</summary>
    [RelayCommand]
    private async Task PlayPauseSong()
    {
        if (_player is null || Selected is null) return;
        if (LivePreviewOnSong)
        {
            _player.PlayPauseCommand.Execute(null);
            return;
        }
        var from = SelectedLine?.Start ?? (ReviewLines.Count > 0 ? ReviewLines[0].Start : TimeSpan.Zero);
        await PlayFromTime(from - TimeSpan.FromSeconds(2));
    }

    /// <summary>The player started, paused or changed song (the panel follows it while on screen).</summary>
    internal void RefreshPlayState() => OnPropertyChanged(nameof(IsSongPlaying));

    // ── Step 3: save ──

    private int CountWhere(Func<StudioItem, bool> match) => Queue.Count(match);

    /// <summary>"3 saved".</summary>
    public string ResultsTitle => Loc("LyricsStudio.SavedCount", CountWhere(i => i.Status == StudioStatus.Saved));

    /// <summary>The rest in one line: skipped, failed, not saved yet, not checked.</summary>
    public string ResultsDetail
    {
        get
        {
            var parts = new List<string>();
            void Add(int n, string key) { if (n > 0) parts.Add(Loc(key, n)); }
            Add(CountWhere(i => i.Status == StudioStatus.Ready), "LyricsStudio.ResultsUnsaved");
            Add(CountWhere(i => i.Status is StudioStatus.Working or StudioStatus.Waiting or StudioStatus.Loaded or StudioStatus.NeedsLyrics), "LyricsStudio.ResultsToDo");
            Add(CountWhere(i => i.Status == StudioStatus.Skipped), "LyricsStudio.ResultsSkipped");
            Add(CountWhere(i => i.Status == StudioStatus.Failed), "LyricsStudio.ResultsFailed");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Step 3's order: saved, waiting to be saved, still to do, failed, skipped.</summary>
    private static int ResultOrder(StudioItem item) => item.Status switch
    {
        StudioStatus.Saved => 0,
        StudioStatus.Ready => 1,
        StudioStatus.Failed => 3,
        StudioStatus.Skipped => 4,
        _ => 2,
    };

    private void RebuildResults()
    {
        Results.Clear();
        foreach (var item in Queue.Select((item, i) => (item, i)).OrderBy(p => ResultOrder(p.item)).ThenBy(p => p.i))
            Results.Add(item.item);
        OnPropertyChanged(nameof(ResultsTitle));
        OnPropertyChanged(nameof(ResultsDetail));
    }
}
