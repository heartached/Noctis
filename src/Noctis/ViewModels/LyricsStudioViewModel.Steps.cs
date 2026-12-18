using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.LyricsStudio;

namespace Noctis.ViewModels;

/// <summary>The Studio's three steps (owner 12-16, design D "Step by step").</summary>
public enum StudioStep { Pick, Check, Save }

/// <summary>Step 2's "Time every word" card (owner 12-17, design A): what the song on screen has, and what the card offers.</summary>
public enum WordCardState
{
    /// <summary>No review on screen (the lyrics box, a failed or saved song, nothing picked).</summary>
    Hidden,
    /// <summary>Only line times (or the format is line timings): Time every word.</summary>
    LineTimes,
    /// <summary>Some lines have word times: Time every word does the rest.</summary>
    SomeWords,
    /// <summary>Lullaby is running on this song: its progress, and Stop.</summary>
    Timing,
    /// <summary>Every word timed: Time again.</summary>
    AllWords,
}

/// <summary>A heading in step 3's list ("To save · 4").</summary>
public sealed record StudioResultGroup(string Title, int Count)
{
    public string Text => $"{Title} · {Count}";
}

/// <summary>A row of step 3's list: a song, with its group's heading over it when it is the group's first.
/// One kind of row, so a row scrolled out is re-bound to the next song, never rebuilt for a heading.</summary>
public sealed record StudioResultRow(LyricsStudioViewModel.StudioItem Item, StudioResultGroup? Group)
{
    public bool HasGroup => Group is not null;
}

/// <summary>
/// The step flow over the Studio (owner 12-16, design D; 12-17 design A "One at a time"): 1 Pick songs,
/// 2 Check the timing, 3 Save, with one footer on every step (Back, where you are, Next). "Looks right"
/// marks a song checked and opens the next one; step 3's Save writes every checked song. State only:
/// the run, the review, the nudges and the writes are the Studio's own commands.
/// </summary>
public partial class LyricsStudioViewModel
{
    /// <summary>The step on screen. A Studio opened over songs lands on checking them; the sidebar page
    /// starts its Studio on picking.</summary>
    [ObservableProperty] private StudioStep _step = StudioStep.Check;

    /// <summary>Step 3's list: the songs group by group, each group's first song carrying its heading.</summary>
    public ObservableCollection<StudioResultRow> Results { get; } = new();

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
                OnPropertyChanged(nameof(LooksRightText));
                OnPropertyChanged(nameof(SelectedArtworkPath));
                OnPropertyChanged(nameof(IsSongPlaying));
                RaiseWordCard();
                break;
            case nameof(CanSave):
            case nameof(HasReview):
                OnPropertyChanged(nameof(CanAcceptAndNext));
                break;
            case nameof(WordTimings):
                OnPropertyChanged(nameof(FormatHint));
                RaiseQueueState();
                RaiseWordCard();
                break;
            case nameof(IsRunning):
                if (IsRunning) _ranOnce = true;
                RaiseQueueState();
                RaiseWordCard();
                break;
            case nameof(CanStart):
            case nameof(OnlineLyrics):
            case nameof(SkipAlreadyTimed):
            case nameof(TimeOnNext):
            case nameof(IsSavingChecked):
                RaiseQueueState();
                break;
            case nameof(IsLrcRedSyncing):
            case nameof(IsModelInstalled):
                RaiseWordCard();
                break;
        }
    }

    private void RaiseQueueState()
    {
        OnPropertyChanged(nameof(HasSongs));
        OnPropertyChanged(nameof(WaitingCount));
        OnPropertyChanged(nameof(ShowTimeAll));
        OnPropertyChanged(nameof(TimeAllText));
        OnPropertyChanged(nameof(PickSummaryText));
        OnPropertyChanged(nameof(QueueCountText));
        OnPropertyChanged(nameof(SongPositionText));
        OnPropertyChanged(nameof(CanAcceptAndNext));
        OnPropertyChanged(nameof(LooksRightText));
        OnPropertyChanged(nameof(ResultsTitle));
        OnPropertyChanged(nameof(ResultsDetail));
        OnPropertyChanged(nameof(ShowRunIdleStatus));
        OnPropertyChanged(nameof(CheckedCount));
        OnPropertyChanged(nameof(HasChecked));
        RaiseFooter();
    }

    private void RaiseFooter()
    {
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(FooterLead));
        OnPropertyChanged(nameof(FooterRest));
        OnPropertyChanged(nameof(ShowNotSavedYet));
        OnPropertyChanged(nameof(NextText));
        OnPropertyChanged(nameof(NextName));
        OnPropertyChanged(nameof(NextTip));
        OnPropertyChanged(nameof(CanGoNext));
        OnPropertyChanged(nameof(NextShowsArrow));
        OnPropertyChanged(nameof(SaveStepDone));
        OnPropertyChanged(nameof(ShowTimeOnNext));
        OnPropertyChanged(nameof(TimeOnNextDetail));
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
        RaiseFooter();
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

    // ── The footer, the same on every step: Back | where you are | Next ──

    private int CountWhere(Func<StudioItem, bool> match) => Queue.Count(match);

    /// <summary>Songs marked "Looks right", waiting for step 3's Save.</summary>
    public int CheckedCount => CountWhere(i => i.Status == StudioStatus.Checked);
    public bool HasChecked => CheckedCount > 0;
    private int SavedInQueue => CountWhere(i => i.Status == StudioStatus.Saved);
    /// <summary>Songs still to look at: not checked, saved or skipped.</summary>
    private int LeftCount => CountWhere(i => i.Status is not (StudioStatus.Checked or StudioStatus.Saved or StudioStatus.Skipped));

    public bool CanGoBack => Step != StudioStep.Pick;

    [RelayCommand]
    private void Back()
    {
        if (Step == StudioStep.Save) GoToCheck();
        else if (Step == StudioStep.Check) GoToPick();
    }

    /// <summary>The footer's first words, in bold: "40 songs", "Step 2 of 3", "4 to save".</summary>
    public string FooterLead => Step switch
    {
        StudioStep.Pick => QueueCountText,
        StudioStep.Check => Loc("LyricsStudio.StepOf", 2, 3),
        _ => HasChecked ? Loc("LyricsStudio.ToSave", CheckedCount) : Loc("LyricsStudio.SavedCount", SavedInQueue),
    };

    /// <summary>The rest of the footer's line: the format and the run (step 1), how far the checking is (step 2), what is left (step 3).</summary>
    public string FooterRest
    {
        get
        {
            var parts = new List<string>();
            switch (Step)
            {
                case StudioStep.Pick:
                    parts.Add(Loc(WordTimings ? "LyricsStudio.WordTimings" : "LyricsStudioSettings.CountLine"));
                    if (TimeOnNext && ShowTimeAll) parts.Add(Loc("LyricsStudio.GetTimed", WaitingCount));
                    break;
                case StudioStep.Check:
                    parts.Add(Loc("LyricsStudio.CheckedOf", CheckedCount + SavedInQueue, Queue.Count));
                    var skipped = CountWhere(i => i.Status == StudioStatus.Skipped);
                    if (skipped > 0) parts.Add(Loc("LyricsStudio.ResultsSkipped", skipped));
                    parts.Add(Loc("LyricsStudio.ToGo", LeftCount));
                    break;
                default:
                    if (LeftCount > 0) parts.Add(Loc("LyricsStudio.NotChecked", LeftCount));
                    break;
            }
            return parts.Count == 0 ? string.Empty : "· " + string.Join(" · ", parts);
        }
    }

    /// <summary>Checked songs are only drafts until step 3 writes them: the footer says so on steps 1 and 2.</summary>
    public bool ShowNotSavedYet => HasChecked && Step != StudioStep.Save;

    /// <summary>"Next" on steps 1 and 2 (owner 12-18: the arrow after it, like Back's), then "Save 4 songs"
    /// (or "Pick more songs" once saved).</summary>
    public string NextText => Step switch
    {
        StudioStep.Pick or StudioStep.Check => Loc("LyricsStudio.Next"),
        _ => HasChecked ? (CheckedCount == 1 ? Loc("LyricsStudio.SaveOneSong") : Loc("LyricsStudio.SaveSongs", CheckedCount))
            : SavedInQueue > 0 ? Loc("LyricsStudio.PickMore") : Loc("LyricsStudio.StepSave"),
    };

    /// <summary>Next's screen-reader name and tooltip: where it goes ("Next: Check the timing", "Next: Save"),
    /// so the short "Next" is never ambiguous; on step 3 the button's own words.</summary>
    public string NextName => Step switch
    {
        StudioStep.Pick => Loc("LyricsStudio.NextStep", Loc("LyricsStudio.StepCheck")),
        StudioStep.Check => Loc("LyricsStudio.NextStep", Loc("LyricsStudio.StepSave")),
        _ => NextText,
    };

    /// <summary>Next's tooltip: where it goes on steps 1 and 2; none on step 3, whose button says it all.</summary>
    public string? NextTip => Step == StudioStep.Save ? null : NextName;

    public bool CanGoNext => Step switch
    {
        StudioStep.Save => !IsSavingChecked && (HasChecked || SavedInQueue > 0),
        _ => HasSongs,
    };

    /// <summary>An arrow on Next while it moves between steps (Next, Pick more songs); Save writes, and the
    /// greyed Save with nothing checked goes nowhere: no arrow, no icon (owner 12-18).</summary>
    public bool NextShowsArrow => Step != StudioStep.Save || !HasChecked && SavedInQueue > 0;

    /// <summary>Step 3 with nothing checked: the per-song pop-up hides Pick more songs there; its round X closes it
    /// (owner 12-17 evening: no Done beside the X).</summary>
    public bool SaveStepDone => Step == StudioStep.Save && !HasChecked;

    [RelayCommand]
    private async Task Next()
    {
        switch (Step)
        {
            case StudioStep.Pick:
                if (TimeOnNext) await TimeAll();
                else GoToCheck();
                break;
            case StudioStep.Check:
                GoToSave();
                break;
            default:
                if (HasChecked) await SaveChecked();
                else if (SavedInQueue > 0) GoToPick();
                break;
        }
    }

    // ── Step 1: pick ──

    /// <summary>Songs a Start would run now (the ones never opened or run).</summary>
    public int WaitingCount => Queue.Count(i => i.Status == StudioStatus.Waiting);

    /// <summary>The waiting songs can be timed now (the batch run, unattended).</summary>
    public bool ShowTimeAll => CanStart && WaitingCount > 0;

    /// <summary>Step 1's switch: Next times the waiting songs too (on), or only opens them one by one (off).
    /// For this Studio only; it starts on.</summary>
    [ObservableProperty] private bool _timeOnNext = true;

    /// <summary>The switch shows while there are songs a run would time.</summary>
    public bool ShowTimeOnNext => ShowTimeAll;

    public string TimeOnNextDetail => Loc(TimeOnNext ? "LyricsStudio.TimeOnNextOn" : "LyricsStudio.TimeOnNextOff");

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

    /// <summary>Run every waiting song and go on to checking them as they come in (step 1's Next with the switch on).</summary>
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

    /// <summary>A row of the list (step 1, the song strip and menu, step 3): that song, on step 2. A skipped song is opened again.</summary>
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

    /// <summary>The strip's arrows: the song before or after in the list (round the ends), whatever its state.</summary>
    [RelayCommand]
    private void PreviousSong() => StepSong(-1);

    [RelayCommand]
    private void NextSong() => StepSong(1);

    private void StepSong(int by)
    {
        if (Queue.Count == 0) return;
        var i = Selected is { } s ? Queue.IndexOf(s) : -1;
        var next = i < 0 ? 0 : ((i + by) % Queue.Count + Queue.Count) % Queue.Count;
        OpenSong(Queue[next]);
    }

    /// <summary>"Looks right": the review on screen can be checked (or the song is checked or saved already, and Next only moves on).</summary>
    public bool CanAcceptAndNext => CanSave || Selected is { Status: StudioStatus.Saved or StudioStatus.Checked };

    /// <summary>"Looks right, next song", or "Looks right" on the last song still to check (it opens step 3).</summary>
    public string LooksRightText => NextSongAfter(Selected) is null ? Loc("LyricsStudio.LooksRightLast") : Loc("LyricsStudio.LooksRight");

    /// <summary>The run line in step 2's bar when nothing runs: why the last run stopped, or failed.</summary>
    public bool ShowRunIdleStatus => !IsRunning && _ranOnce && !string.IsNullOrWhiteSpace(RunStatusText);

    /// <summary>A run went this session: its last word ("Finished · 3 ready", "Stopped.", why it could not start) is worth showing.</summary>
    private bool _ranOnce;

    partial void OnRunStatusTextChanged(string value) => OnPropertyChanged(nameof(ShowRunIdleStatus));

    /// <summary>
    /// "Looks right, next song" (Enter): marks the song checked, its lines (edits included) kept as a
    /// draft that survives leaving the page and a restart, and opens the next song still to check
    /// (step 3 after the last). Nothing is written here: step 3's Save writes every checked song;
    /// the song's menu still has "Save this song now".
    /// </summary>
    [RelayCommand]
    private void AcceptAndNext()
    {
        if (Selected is not { } item) return;
        if (CanSave) MarkChecked(item);
        else if (item.Status is not (StudioStatus.Saved or StudioStatus.Checked)) return;
        GoOnFrom(item);
    }

    private void MarkChecked(StudioItem item)
    {
        CancelTap();
        var lines = ReviewLines.Select(l => l.ToAlignedLine()).Where(l => l.Text.Length > 0).ToList();
        item.Result = item.Result! with { Lines = lines };
        item.Status = StudioStatus.Checked;
        item.StatusText = string.Empty;
        _draftSaveCts?.Cancel();
        _drafts?.Save(item.Track.Id, LyricsStudioDraft.From(item.Result, lines, isChecked: true));
        _reviewDirty = false;
        RaiseReviewChanged();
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
        bool Open(StudioItem i) => !ReferenceEquals(i, current) && i.Status is not (StudioStatus.Saved or StudioStatus.Skipped or StudioStatus.Checked);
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

    /// <summary>Step 2's Play / Pause: pauses the song under review, or plays it from just before the
    /// picked line (else its first).</summary>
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

    // ── Step 2's "Time every word" card (owner 12-17: "easy to see, in a different placement") ──

    private int WordTimedLines => ReviewLines.Count(l => l.HasWordTimings);

    public WordCardState WordCard
    {
        get
        {
            if (Selected is { Status: StudioStatus.Working } || IsReviewFrozen) return WordCardState.Timing;
            if (!HasReview || Selected is { Status: StudioStatus.Saved } || ReviewLines.Count == 0) return WordCardState.Hidden;
            var timed = WordTimedLines;
            if (timed == 0) return WordCardState.LineTimes;
            if (timed < ReviewLines.Count) return WordCardState.SomeWords;
            return WordTimings ? WordCardState.AllWords : WordCardState.LineTimes;
        }
    }

    public bool ShowWordCard => WordCard != WordCardState.Hidden;
    public bool WordCardTiming => WordCard == WordCardState.Timing;
    public bool WordCardDone => WordCard == WordCardState.AllWords;
    /// <summary>The card offers Time every word (line times only, or some words).</summary>
    public bool WordCardOffers => WordCard is WordCardState.LineTimes or WordCardState.SomeWords;
    /// <summary>The share of lines with word times, for the card's bar while only some have them.</summary>
    public bool WordCardShowsShare => WordCard == WordCardState.SomeWords;
    public double WordCardShare => ReviewLines.Count == 0 ? 0 : WordTimedLines / (double)ReviewLines.Count;

    public string WordCardTitle => WordCard switch
    {
        WordCardState.Timing => Loc(WordTimings ? "LyricsStudio.WordsTiming" : "LyricsStudio.LinesTiming"),
        WordCardState.AllWords => Loc("LyricsStudio.WordsDone"),
        _ => Loc("LyricsStudio.Upgrade"),
    };

    /// <summary>The card's second line (while timing, the song's own stage text is shown instead).</summary>
    public string WordCardDetail
    {
        get
        {
            var timed = WordTimedLines;
            return WordCard switch
            {
                WordCardState.AllWords => Loc("LyricsStudio.WordsDoneSub", ReviewLines.Count, ReviewLines.Sum(l => l.Words.Count)),
                WordCardState.SomeWords => Loc("LyricsStudio.WordsPartSub", timed, ReviewLines.Count),
                WordCardState.LineTimes when timed > 0 => Loc("LyricsStudio.WordsLrcSub"),
                WordCardState.LineTimes => Loc("LyricsStudio.WordsLineSub"),
                _ => string.Empty,
            };
        }
    }

    /// <summary>Lullaby can run on the song on screen now.</summary>
    private bool CanRetime => !IsRunning && !IsLrcRedSyncing && IsModelInstalled && HasFfmpeg
        && Selected is { Status: StudioStatus.Loaded or StudioStatus.Ready or StudioStatus.Checked } && ReviewLines.Count > 0;

    /// <summary>Every line has its words already (line timings chosen): the card only switches the format.</summary>
    private bool WordsAlreadyTimed => !WordTimings && ReviewLines.Count > 0 && WordTimedLines == ReviewLines.Count;

    public bool CanTimeEveryWord => WordsAlreadyTimed || CanRetime;
    public bool CanTimeAgain => CanRetime;

    private void RaiseWordCard()
    {
        OnPropertyChanged(nameof(WordCard));
        OnPropertyChanged(nameof(ShowWordCard));
        OnPropertyChanged(nameof(WordCardTiming));
        OnPropertyChanged(nameof(WordCardDone));
        OnPropertyChanged(nameof(WordCardOffers));
        OnPropertyChanged(nameof(WordCardShowsShare));
        OnPropertyChanged(nameof(WordCardShare));
        OnPropertyChanged(nameof(WordCardTitle));
        OnPropertyChanged(nameof(WordCardDetail));
        OnPropertyChanged(nameof(CanTimeEveryWord));
        OnPropertyChanged(nameof(CanTimeAgain));
    }

    /// <summary>
    /// The card's "Time every word": Lullaby gives every word of the song on screen its own time and the
    /// Studio writes word timings. Line timings chosen with the words already there: only the format
    /// changes. Loaded line-level lyrics keep their line times as anchors (Upgrade).
    /// </summary>
    [RelayCommand]
    private async Task TimeEveryWord()
    {
        if (WordsAlreadyTimed)
        {
            WordTimings = true;
            return;
        }
        if (!CanRetime) return;
        if (ReviewCanUpgrade && Selected is { Status: StudioStatus.Loaded })
        {
            await UpgradeToWordTimings();
            return;
        }
        WordTimings = true;
        await RetimeSelectedAsync(confirm: false);
    }

    /// <summary>"Time again" (the card once every word is timed, and the song's menu): Lullaby times the
    /// song on screen again from the lines shown, after asking. Nothing is written until it is checked and saved.</summary>
    [RelayCommand]
    private Task TimeAgain() => RetimeSelectedAsync(confirm: true);

    private async Task RetimeSelectedAsync(bool confirm)
    {
        if (!CanRetime || Selected is not { } current) return;
        if (confirm && !await ConfirmAsync($"Time again will replace the timings shown for “{current.Title}” with a fresh run of Lullaby.\n\nNothing is written to disk until you check it and save."))
            return;
        if (!CanRetime || !ReferenceEquals(Selected, current)) return;
        var dirty = _reviewDirty;
        var shownLines = ReviewLines.Select(l => l.ToAlignedLine()).Where(l => l.Text.Length > 0).OrderBy(l => l.Start).ToList();
        // The song's own lines, as edited here, stay the anchors (as Time every word on loaded lyrics does).
        if (dirty && current.Existing is { } loaded)
            current.Existing = loaded with { Lines = shownLines };
        Requeue(current);
        // The user's own lyrics (pasted, lrc.red's, or edited on screen) are what Lullaby times again.
        if (current.BeforeRerun?.Result is { Source: LyricsStudioSource.PastedLyrics or LyricsStudioSource.LrcRed } || dirty && current.Existing is null)
            current.SourceOverride = shownLines.Select(l => l.Text).ToList();
        await RunAsync(new List<StudioItem> { current });
    }

    // ── Step 3: save ──

    /// <summary>A step 3 Save is writing the checked songs.</summary>
    [ObservableProperty] private bool _isSavingChecked;

    /// <summary>After a Save: which songs could not be written (each keeps its own error and stays checked).</summary>
    [ObservableProperty] private string _saveReport = string.Empty;

    partial void OnSaveReportChanged(string value) => OnPropertyChanged(nameof(HasSaveReport));
    public bool HasSaveReport => SaveReport.Length > 0;

    /// <summary>"4 songs ready to save", "3 saved", or "Nothing checked yet".</summary>
    public string ResultsTitle => HasChecked
        ? (CheckedCount == 1 ? Loc("LyricsStudio.ReadyToSaveOne") : Loc("LyricsStudio.ReadyToSave", CheckedCount))
        : SavedInQueue > 0 ? Loc("LyricsStudio.SavedCount", SavedInQueue) : Loc("LyricsStudio.NothingChecked");

    /// <summary>The rest in one line: not checked, still to time, skipped, failed; then what a Save writes.</summary>
    public string ResultsDetail
    {
        get
        {
            var parts = new List<string>();
            void Add(int n, string key) { if (n > 0) parts.Add(Loc(key, n)); }
            Add(CountWhere(i => i.Status is StudioStatus.Ready or StudioStatus.Loaded), "LyricsStudio.ResultsNotChecked");
            Add(CountWhere(i => i.Status is StudioStatus.Working or StudioStatus.Waiting or StudioStatus.NeedsLyrics), "LyricsStudio.ResultsToDo");
            Add(CountWhere(i => i.Status == StudioStatus.Skipped), "LyricsStudio.ResultsSkipped");
            Add(CountWhere(i => i.Status == StudioStatus.Failed), "LyricsStudio.ResultsFailed");
            if (HasChecked && SavedInQueue > 0) Add(SavedInQueue, "LyricsStudio.ResultsSavedAlready");
            var line = string.Join(" · ", parts);
            return HasChecked ? (line.Length > 0 ? line + ". " : string.Empty) + Loc("LyricsStudio.OnlyCheckedWritten") : line;
        }
    }

    /// <summary>What step 3's Save writes for a checked song: ".elrc and .lrc", "and the tags", "and .ttml".</summary>
    public string WillWriteText
    {
        get
        {
            var files = !WordTimings || LyricsFiles == LyricsStudioFiles.LrcOnly ? ".lrc"
                : LyricsFiles == LyricsStudioFiles.ElrcOnly ? ".elrc" : ".elrc + .lrc";
            if (SaveTtml) files += " + .ttml";
            if (EmbedTags) files += " + " + Loc("LyricsStudio.SavedIntoTags");
            return Loc("LyricsStudio.WillWrite", files);
        }
    }

    /// <summary>Step 3's groups, in this order; empty groups are left out.</summary>
    private static readonly (string Key, Func<StudioItem, bool> Match)[] ResultGroups =
    {
        ("LyricsStudio.GroupToSave", i => i.Status == StudioStatus.Checked),
        ("LyricsStudio.GroupSaved", i => i.Status == StudioStatus.Saved),
        ("LyricsStudio.GroupNotChecked", i => i.Status is StudioStatus.Ready or StudioStatus.Loaded),
        ("LyricsStudio.GroupNotTimed", i => i.Status is StudioStatus.Waiting or StudioStatus.Working or StudioStatus.NeedsLyrics),
        ("LyricsStudio.GroupFailed", i => i.Status == StudioStatus.Failed),
        ("LyricsStudio.GroupSkipped", i => i.Status == StudioStatus.Skipped),
    };

    private void RebuildResults()
    {
        Results.Clear();
        foreach (var (key, match) in ResultGroups)
        {
            var songs = Queue.Where(match).ToList();
            if (songs.Count == 0) continue;
            var group = new StudioResultGroup(Loc(key), songs.Count);
            for (var i = 0; i < songs.Count; i++) Results.Add(new StudioResultRow(songs[i], i == 0 ? group : null));
        }
        OnPropertyChanged(nameof(ResultsTitle));
        OnPropertyChanged(nameof(ResultsDetail));
        OnPropertyChanged(nameof(WillWriteText));
    }

    /// <summary>
    /// Step 3's "Save N songs": writes every checked song, in list order, after one question when any of
    /// them already has lyrics a save replaces. A song that fails keeps its error on its row, stays
    /// checked (its draft too) and is named in <see cref="SaveReport"/>; the others are saved.
    /// </summary>
    [RelayCommand]
    private async Task SaveChecked()
    {
        if (IsSavingChecked) return;
        // Edits made on the song on screen since it was checked.
        if (Selected is { Status: StudioStatus.Checked } onScreen) PersistDraft(onScreen);
        var items = Queue.Where(i => i is { Status: StudioStatus.Checked, Result: not null }).ToList();
        if (items.Count == 0) return;
        IsSavingChecked = true;
        SaveReport = string.Empty;
        try
        {
            var intoTags = EmbedTags || SafeSaveTarget().WritesTags();
            // Off the UI thread: folder listings for every song.
            var replacing = await Task.Run(() => items.Count(i =>
            {
                try
                {
                    return ExistingLyricsFiles(i.Track).Count > 0
                        || intoTags && (!string.IsNullOrWhiteSpace(i.Track.Lyrics) || !string.IsNullOrWhiteSpace(i.Track.SyncedLyrics));
                }
                catch { return false; }
            }));
            var bin = OperatingSystem.IsWindows() ? "Recycle Bin" : "Trash";
            if (replacing > 0 && !await ConfirmAsync(Loc("LyricsStudio.SaveReplaceConfirm", replacing, items.Count, bin)))
                return;
            var failed = new List<StudioItem>();
            foreach (var item in items)
            {
                if (item is not { Status: StudioStatus.Checked, Result: { } result }) continue;
                var lines = result.Lines.Where(l => l.Text.Length > 0).ToList();
                try { await WriteAsync(item, lines); }
                catch (Exception ex)
                {
                    item.StatusText = Loc("LyricsStudio.SaveFailed", ex.Message);
                    failed.Add(item);
                    DebugLogger.Warn(DebugLogger.Category.Lyrics, "LyricsStudio.SaveCheckedFailed", $"{item.Title} | {ex.GetType().Name}: {ex.Message}");
                }
            }
            if (failed.Count > 0)
            {
                SaveReport = Loc("LyricsStudio.SaveFailedCount", failed.Count, string.Join(", ", failed.Select(i => i.Title)));
                try { ShowNotice?.Invoke(SaveReport); }
                catch (Exception ex) { DebugLogger.Warn(DebugLogger.Category.Lyrics, "LyricsStudio.NoticeFailed", ex.Message); }
            }
            if (Selected is { Status: StudioStatus.Saved }) RaiseReviewChanged();
        }
        finally
        {
            IsSavingChecked = false;
            RebuildResults();
            RaiseQueueState();
        }
    }
}
