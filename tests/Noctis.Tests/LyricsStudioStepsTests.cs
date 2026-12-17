using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Track = Noctis.Models.Track;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Lyrics;
using Noctis.Services.LyricsStudio;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-16, design D "Step by step": the Studio as 1 Pick songs, 2 Check the timing, 3 Save.
/// The flow (steps both ways, next / skip / back, one song from a song's menu, the batch run,
/// unsaved work), every command still reachable from the screen, the layout at several sizes,
/// and (NOCTIS_TEST_SKIA=1 + NOCTIS_STUDIO_STEP_SHOTS_DIR) pictures of every step and state.
/// </summary>
public class LyricsStudioStepsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "noctis-studio-steps-" + Guid.NewGuid().ToString("N")[..8]);

    public LyricsStudioStepsTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private static readonly string[] Lines =
    {
        "City lights are fading out", "Every window knows your name", "I keep walking through the rain",
        "Hoping you would do the same", "Hold the night a little longer", "Till the morning finds us here",
        "Every word is getting stronger", "Every line is getting near",
    };

    private static string Lrc(bool words = false)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < Lines.Length; i++)
        {
            var t = TimeSpan.FromSeconds(12.4 + i * 3.2);
            sb.Append($"[{(int)t.TotalMinutes:00}:{t.Seconds:00}.{t.Milliseconds / 10:00}]");
            if (!words) { sb.Append(Lines[i]).Append('\n'); continue; }
            var ws = Lines[i].Split(' ');
            for (var w = 0; w < ws.Length; w++)
            {
                var wt = t + TimeSpan.FromMilliseconds(w * 350);
                sb.Append($"<{(int)wt.TotalMinutes:00}:{wt.Seconds:00}.{wt.Milliseconds / 10:00}>{ws[w]} ");
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private Track Song(string title, string? lrc = null, bool explicitSong = false, string artist = "Drake")
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N")[..6] + ".mp3");
        if (lrc is not null) File.WriteAllText(Path.ChangeExtension(path, ".lrc"), lrc);
        return new Track { Title = title, Artist = artist, FilePath = path, Duration = TimeSpan.FromMinutes(3), IsExplicit = explicitSong };
    }

    private LyricsWriter Writer() => new(null!, null, new AppWrittenSidecarRegistry(Path.Combine(_root, "registry.json")), Path.Combine(_root, "cache"))
    {
        TrashFile = path => { File.Delete(path); return true; },
    };

    private LyricsStudioViewModel Studio(IReadOnlyList<Track> tracks, ILyricsStudioEngine? engine = null, PlayerViewModel? player = null,
        bool wordTimings = false, LyricsStudioDraftStore? drafts = null, bool modelInstalled = true)
    {
        var vm = new LyricsStudioViewModel(tracks, engine ?? new Engine(_root, modelInstalled), Writer(), new FakeLibraryService(), player,
            () => new AppSettings { LyricsStudioWordTimings = wordTimings, LyricsStudioLivePreview = true }, _ => { }, drafts);
        vm.Confirm = _ => Task.FromResult(true);
        vm.PickLyricsFile = () => Task.FromResult<string?>(null);
        return vm;
    }

    private static string LastState = "";

    private static async Task Until(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end && !condition())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(condition(), what + " · " + LastState);
    }

    // ── The flow ──────────────────────────────────────────────────────────

    [AvaloniaFact]
    public void AStudio_LandsOnChecking_ThePage_StartsItOnPicking()
    {
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two") });
        Assert.Equal(StudioStep.Check, vm.Step);

        var page = new LyricsStudioPageViewModel(new FakeLibraryService(), () => false, _ => vm) { Studio = vm };
        Assert.Equal(StudioStep.Pick, vm.Step);
        Assert.True(vm.IsPickStep);
        Assert.False(vm.IsPickDone);
        Assert.Same(vm, page.Studio);
    }

    [AvaloniaFact]
    public void Steps_GoBothWays_AndChecking_OpensTheFirstSongStillToDo()
    {
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two", Lrc()) });
        vm.Step = StudioStep.Pick;
        vm.Queue[0].Status = LyricsStudioViewModel.StudioStatus.Skipped;

        vm.GoToCheckCommand.Execute(null);
        Assert.Equal(StudioStep.Check, vm.Step);
        Assert.Same(vm.Queue[1], vm.Selected);
        Assert.True(vm.IsPickDone);
        Assert.False(vm.IsCheckDone);
        Assert.Equal(Localization.Loc.T("LyricsStudio.BatchProgress", 2, 2), vm.SongPositionText);

        vm.GoToSaveCommand.Execute(null);
        Assert.True(vm.IsSaveStep);
        Assert.True(vm.IsCheckDone);
        vm.GoToPickCommand.Execute(null);
        Assert.True(vm.IsPickStep);
    }

    [AvaloniaFact]
    public void WithNoSongs_CheckAndSave_StayShut()
    {
        var vm = Studio(Array.Empty<Track>());
        vm.Step = StudioStep.Pick;
        Assert.False(vm.HasSongs);
        vm.GoToCheckCommand.Execute(null);
        vm.GoToSaveCommand.Execute(null);
        Assert.Equal(StudioStep.Pick, vm.Step);
        vm.TimeAllCommand.Execute(null);
        Assert.Equal(StudioStep.Pick, vm.Step);
    }

    /// <summary>Design A (owner 12-17): "Looks right, next song" checks the song and opens the next one; the last
    /// one opens step 3, whose Save writes the checked songs (it used to save each song on the spot).</summary>
    [AvaloniaFact]
    public async Task LooksRightNext_Checks_OpensTheNextSong_TheLastOneEndsOnSave_WhereSaveWritesThem()
    {
        var a = Song("One", Lrc());
        var b = Song("Two", Lrc());
        var vm = Studio(new[] { a, b });
        vm.GoToCheckCommand.Execute(null);
        Assert.Same(vm.Queue[0], vm.Selected);
        Assert.True(vm.CanAcceptAndNext);

        vm.AcceptAndNextCommand.Execute(null);
        Assert.Equal(LyricsStudioViewModel.StudioStatus.Checked, vm.Queue[0].Status);
        Assert.Same(vm.Queue[1], vm.Selected);
        Assert.Equal(StudioStep.Check, vm.Step);

        vm.AcceptAndNextCommand.Execute(null);
        Assert.Equal(LyricsStudioViewModel.StudioStatus.Checked, vm.Queue[1].Status);
        Assert.Equal(StudioStep.Save, vm.Step);
        Assert.Equal(Localization.Loc.T("LyricsStudio.ReadyToSave", 2), vm.ResultsTitle);

        await vm.NextCommand.ExecuteAsync(null);
        Assert.All(vm.Queue, i => Assert.Equal(LyricsStudioViewModel.StudioStatus.Saved, i.Status));
        Assert.Contains(".lrc", vm.Queue[0].SavedFilesText);
        Assert.Equal(Localization.Loc.T("LyricsStudio.SavedCount", 2), vm.ResultsTitle);
        Assert.Equal(2, vm.Results.Count);
    }

    [AvaloniaFact]
    public async Task ADeclinedSave_KeepsTheSongsChecked()
    {
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two", Lrc()) });
        vm.GoToCheckCommand.Execute(null);
        vm.AcceptAndNextCommand.Execute(null);
        vm.Confirm = _ => Task.FromResult(false); // "1 of the 1 songs already have lyrics, replace?" — no
        vm.GoToSaveCommand.Execute(null);
        await vm.NextCommand.ExecuteAsync(null);
        Assert.Equal(LyricsStudioViewModel.StudioStatus.Checked, vm.Queue[0].Status);
        Assert.True(vm.HasChecked);
        Assert.False(vm.HasSaveReport);
    }

    [AvaloniaFact]
    public void SkipSong_LeavesItAsItIs_MovesOn_AndStep3_CanOpenItAgain()
    {
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two") });
        vm.GoToCheckCommand.Execute(null);
        vm.SkipSongCommand.Execute(null);
        Assert.Equal(LyricsStudioViewModel.StudioStatus.Skipped, vm.Queue[0].Status);
        Assert.Same(vm.Queue[1], vm.Selected);
        Assert.False(File.Exists(Path.ChangeExtension(vm.Queue[0].Track.FilePath!, ".elrc")));

        vm.SkipSongCommand.Execute(null);
        Assert.Equal(StudioStep.Save, vm.Step);
        Assert.Equal(Localization.Loc.T("LyricsStudio.NothingChecked"), vm.ResultsTitle);
        Assert.Contains(Localization.Loc.T("LyricsStudio.ResultsSkipped", 2), vm.ResultsDetail);

        // Step 3's row: back to step 2 on that song, ready to work on again.
        vm.OpenSongCommand.Execute(vm.Queue[0]);
        Assert.Equal(StudioStep.Check, vm.Step);
        Assert.Same(vm.Queue[0], vm.Selected);
        Assert.Equal(LyricsStudioViewModel.StudioStatus.Loaded, vm.Queue[0].Status);
        Assert.True(vm.HasReview);
    }

    [AvaloniaFact]
    public async Task ACheckedSong_IsNotSavedYet_UntilStep3Saves()
    {
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two", Lrc()) });
        vm.GoToCheckCommand.Execute(null);
        Assert.False(vm.ShowNotSavedYet);
        vm.ReviewLines[0].Text = "City lights are fading fast";
        vm.AcceptAndNextCommand.Execute(null);
        Assert.True(vm.ShowNotSavedYet);
        vm.GoToPickCommand.Execute(null);
        Assert.True(vm.ShowNotSavedYet);
        vm.GoToSaveCommand.Execute(null);
        await vm.NextCommand.ExecuteAsync(null);
        vm.GoToPickCommand.Execute(null);
        Assert.False(vm.ShowNotSavedYet);
    }

    [AvaloniaFact]
    public async Task LeavingStep2_KeepsTheEdit_AsADraft()
    {
        var drafts = new LyricsStudioDraftStore(Path.Combine(_root, "drafts"));
        var song = Song("One", Lrc());
        var vm = Studio(new[] { song }, drafts: drafts);
        vm.GoToCheckCommand.Execute(null);
        vm.ReviewLines[0].Text = "City lights are fading fast";
        vm.GoToPickCommand.Execute(null);
        Assert.True(drafts.TryLoad(song.Id, out var draft));
        Assert.Contains(draft.ToResult(song).Lines, l => l.Text == "City lights are fading fast");
        await Task.CompletedTask;
    }

    [AvaloniaFact]
    public async Task TimeAll_RunsTheBatch_OnStep2_FollowsTheSongBeingRun_AndNextOnlyOffersFinishedOnes()
    {
        var engine = new Engine(_root) { Gate = new TaskCompletionSource() };
        // The first song has its own .lrc: opening it before the run took it would load it and leave it out.
        var tracks = new[] { Song("One", Lrc()), Song("Two"), Song("Three") };
        var vm = Studio(tracks, engine, wordTimings: true);
        vm.Step = StudioStep.Pick;
        Assert.True(vm.ShowTimeAll);
        Assert.Equal(Localization.Loc.T("LyricsStudio.TimeAll", 3), vm.TimeAllText);

        var run = vm.TimeAllCommand.ExecuteAsync(null);
        await Until(() => vm.IsRunning && vm.Queue[0].Status == LyricsStudioViewModel.StudioStatus.Working, "the first song runs");
        Assert.Equal(StudioStep.Check, vm.Step);
        Assert.Same(vm.Queue[0], vm.Selected); // the song being run is the one shown
        Assert.True(vm.IsSelectedWorking);
        // Nothing finished yet: no other song is offered (a waiting one would leave the run).
        Assert.Null(vm.NextSongAfter(vm.Queue[0]));
        vm.GoToPickCommand.Execute(null);
        vm.GoToCheckCommand.Execute(null);
        Assert.Same(vm.Queue[0], vm.Selected);
        Assert.Equal(LyricsStudioViewModel.StudioStatus.Waiting, vm.Queue[1].Status);

        engine.Gate.SetResult();
        await run;
        Assert.All(vm.Queue, i => Assert.Equal(LyricsStudioViewModel.StudioStatus.Ready, i.Status));
        Assert.True(vm.HasReview);
    }

    [AvaloniaFact]
    public async Task WhileARunGoes_SkipSong_GoesToAFinishedSong_NotAWaitingOne()
    {
        var engine = new Engine(_root) { GateAfterFirst = new TaskCompletionSource() };
        var tracks = new[] { Song("One"), Song("Two"), Song("Three") };
        var vm = Studio(tracks, engine);
        var run = vm.TimeAllCommand.ExecuteAsync(null);
        await Until(() => vm.Queue[0].Status == LyricsStudioViewModel.StudioStatus.Ready
                          && vm.Queue[1].Status == LyricsStudioViewModel.StudioStatus.Working, "the second song runs");
        vm.Selected = vm.Queue[0];
        vm.SkipSongCommand.Execute(null);
        // The only other songs are working or waiting: step 2 follows the one being run.
        Assert.Same(vm.Queue[1], vm.Selected);
        Assert.Equal(LyricsStudioViewModel.StudioStatus.Waiting, vm.Queue[2].Status);
        engine.GateAfterFirst.SetResult();
        await run;
        Assert.Equal(LyricsStudioViewModel.StudioStatus.Ready, vm.Queue[2].Status); // the batch still reached it
    }

    [AvaloniaFact]
    public void PickSummary_SaysWhatARunWillDo()
    {
        var vm = Studio(new[] { Song("Lines", Lrc()), Song("Words", Lrc(words: true)), Song("None") }, wordTimings: true);
        vm.SkipAlreadyTimed = false;
        var text = vm.PickSummaryText;
        Assert.True(text.Length > 0, string.Join("|", vm.Queue.Select(i => i.ExistingFormat)) + " :: " + text);
        Assert.True(text.Contains(Localization.Loc.T("LyricsStudio.WillTimeWords", 1)) && text.Contains(Localization.Loc.T("LyricsStudio.WillRetime", 1))
            && text.Contains(Localization.Loc.T("LyricsStudio.WillLookUp", 1)), string.Join("|", vm.Queue.Select(i => i.ExistingFormat)) + " :: " + text);
        Assert.Contains(Localization.Loc.T("LyricsStudio.WillTimeWords", 1), text);
        Assert.Contains(Localization.Loc.T("LyricsStudio.WillRetime", 1), text);
        Assert.Contains(Localization.Loc.T("LyricsStudio.WillLookUp", 1), text);
        vm.SkipAlreadyTimed = true;
        Assert.Contains(Localization.Loc.T("LyricsStudio.WillSkipDone", 1), vm.PickSummaryText);
    }

    [AvaloniaFact]
    public void TheDialog_OneSong_LandsOnStep2_SeveralSongs_OnStep1()
    {
        var one = Studio(new[] { Song("One", Lrc()) });
        var dialog = new LyricsStudioDialog(one);
        try
        {
            Assert.Equal(StudioStep.Check, one.Step);
            Assert.Same(one.Queue[0], one.Selected);
            Assert.True(one.HasReview);
        }
        finally { dialog.Close(); }

        var album = Studio(new[] { Song("One", Lrc()), Song("Two"), Song("Three") });
        var dialog2 = new LyricsStudioDialog(album);
        try { Assert.Equal(StudioStep.Pick, album.Step); }
        finally { dialog2.Close(); }
    }

    [AvaloniaFact]
    public void ThePage_KeepsThePickerFormat_WithTheStudio_AndAnAdd_GivesAFreshPicker()
    {
        var library = new FakeLibraryService();
        var songs = new[] { Song("One"), Song("Two") };
        library.TrackList.AddRange(songs);
        var studio = Studio(songs);
        var page = new LyricsStudioPageViewModel(library, () => false, list => Studio(list)) { Studio = studio };
        var picker = page.Picker;
        studio.WordTimings = true;
        Assert.True(picker.WordTimings);

        picker.ToggleSelectCommand.Execute(new LyricsStudioPickRow { IsAlbum = false, Title = "Two", Subtitle = "", Tracks = new[] { songs[1] } });
        picker.ConfirmCommand.Execute(null);
        Dispatcher.UIThread.RunJobs();
        Assert.NotSame(picker, page.Picker);
        Assert.Equal(StudioStep.Pick, page.Studio!.Step);
        Assert.Equal(new[] { songs[1].Id }, page.Studio.Queue.Select(i => i.Track.Id));
        Assert.True(page.Studio.WordTimings);
    }

    // ── The panel: keys, every command on screen, the layout ─────────────

    private static void Settle(Window win, int ms = 60)
    {
        var sw = Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        } while (sw.ElapsedMilliseconds < ms);
        Dispatcher.UIThread.RunJobs();
    }

    private static Window Show(Control content, double width, double height, ThemeVariant? theme = null)
    {
        var win = new Window { Width = width, Height = height, Content = content, RequestedThemeVariant = theme ?? ThemeVariant.Dark };
        win.Show();
        Settle(win);
        return win;
    }

    [AvaloniaFact]
    public async Task Enter_OnStep2_IsLooksRightNextSong_ButNotWhileTyping()
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two", Lrc()) });
        vm.GoToCheckCommand.Execute(null);
        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = false };
        var win = Show(panel, 1400, 900);
        try
        {
            win.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            await Until(() => vm.Queue[0].Status == LyricsStudioViewModel.StudioStatus.Checked, "Enter checked the song");
            await Until(() => ReferenceEquals(vm.Selected, vm.Queue[1]), "and opened the next");

            // In a text box Enter is the text box's.
            var box = new TextBox();
            panel.GetVisualDescendants().OfType<Panel>().First().Children.Add(box);
            Settle(win);
            box.Focus();
            win.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Settle(win);
            Assert.Equal(LyricsStudioViewModel.StudioStatus.Loaded, vm.Queue[1].Status);
        }
        finally { win.Close(); }
    }

    /// <summary>Every command the Studio offers is bound to something on one of the steps (or in its menus).</summary>
    [AvaloniaFact]
    public void EveryStudioCommand_IsReachable_FromTheSteps()
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two") }, player: player);
        vm.ShowOnLyricsPage = (_, _) => Task.CompletedTask;
        vm.UpdateLivePreview = (_, _) => { };
        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = true };
        var win = Show(panel, 1400, 900);
        try
        {
            var bound = new HashSet<ICommand>();
            void Collect()
            {
                Settle(win);
                foreach (var c in panel.GetVisualDescendants().OfType<Button>()) if (c.Command is { } cmd) bound.Add(cmd);
                // A menu's items bind once it opens.
                foreach (var b in panel.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList())
                {
                    if (b.Flyout is not MenuFlyout menu) continue;
                    menu.ShowAt(b);
                    Settle(win);
                    foreach (var item in menu.Items.OfType<MenuItem>()) if (item.Command is { } cmd) bound.Add(cmd);
                    menu.Hide();
                    Settle(win);
                }
            }
            foreach (var step in new[] { StudioStep.Pick, StudioStep.Check, StudioStep.Save })
            {
                vm.Step = step;
                if (step == StudioStep.Check) vm.Selected = vm.Queue[0];
                Collect();
                if (step == StudioStep.Check)
                {
                    vm.SelectLine(vm.ReviewLines[0]);
                    vm.ToggleWordsCommand.Execute(vm.ReviewLines[2]);
                    Collect();
                    // The word strip's chips and Tap words (a line with words: its row opened).
                    vm.WordTimings = true;
                    vm.Selected = vm.Queue[1]; // no lyrics: the lyrics box
                    Collect();
                    vm.Selected = vm.Queue[0];
                    Collect();
                }
            }
            var missing = new List<string>();
            foreach (var p in typeof(LyricsStudioViewModel).GetProperties().Where(p => typeof(ICommand).IsAssignableFrom(p.PropertyType)))
            {
                var cmd = (ICommand)p.GetValue(vm)!;
                if (!bound.Contains(cmd)) missing.Add(p.Name);
            }
            // Reached by keys or by other parts of the screen rather than a button of their own:
            // Tap / CancelTap (the tap bar, Space / Esc), SelectWord / StartTap (the word strip),
            // DownloadModel / CancelModelDownload (the model card),
            // Close (the dialog's X), Skip (old "…" entry, now Skip song), and the step commands.
            // Design A (owner 12-17): the footer's Next runs TimeAll (step 1, switch on) and SaveChecked
            // (step 3); the card's Time every word runs UpgradeToWordTimings on loaded line timings;
            // the strip's segments run OpenSong (drawn, not buttons).
            var elsewhere = new[]
            {
                "TapCommand", "CancelTapCommand", "SelectWordCommand", "StartTapCommand", "DownloadModelCommand", "CancelModelDownloadCommand",
                "SkipCommand", "AlignDraftCommand", "ImportLyricsFileCommand", "TranscribeDraftCommand",
                "TimeAllCommand", "SaveCheckedCommand", "UpgradeToWordTimingsCommand",
            };
            Assert.True(!missing.Except(elsewhere).Any(), "not on screen: " + string.Join(", ", missing.Except(elsewhere)));
        }
        finally { win.Close(); }
    }

    // ── Step 2's buttons (owner 12-17, design A "One at a time") ─────────

    private static List<Button> Shown(Control root) =>
        root.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();

    /// <summary>
    /// Step 2 in design A: the strip (previous / next song, the song menu, the list's run) over the song's
    /// card; the card's head holds Skip song and the accent "Looks right, next song"; the Time every word
    /// card sits right above the tools (Play, speed, preview, Shift all lines) and the lyrics; the footer
    /// is Back and Next only. One button per action.
    /// </summary>
    [AvaloniaFact]
    public void Step2_StripHeadCardAndTools_HoldTheActions_OneButtonPerAction()
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two", Lrc()), Song("Three") }, player: player, wordTimings: true);
        vm.ShowOnLyricsPage = (_, _) => Task.CompletedTask;
        vm.UpdateLivePreview = (_, _) => { };
        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = false };
        var win = Show(panel, 1400, 900);
        try
        {
            vm.Step = StudioStep.Check;
            vm.Selected = vm.Queue[0];
            Settle(win);
            Assert.True(vm.HasReview);

            var footer = panel.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("studio-footer"));
            Assert.Equal(new ICommand?[] { vm.BackCommand, vm.NextCommand }, Shown(footer).Select(b => b.Command).ToArray());

            var strip = panel.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "SongStripRow");
            Assert.Contains(Shown(strip), b => ReferenceEquals(b.Command, vm.PreviousSongCommand));
            Assert.Contains(Shown(strip), b => ReferenceEquals(b.Command, vm.NextSongCommand));
            // Songs still waiting: the list's run sits on the strip.
            var run = Assert.Single(Shown(strip), b => ReferenceEquals(b.Command, vm.StartCommand));
            Assert.Equal(vm.TimeAllText, run.GetVisualDescendants().OfType<TextBlock>().Single().Text);

            var head = panel.GetVisualDescendants().OfType<Grid>().Single(g => g.Classes.Contains("song-head"));
            var actions = head.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Classes.Contains("song-actions"));
            // Skip song, Looks right (the accent), then "…" (the song's menu).
            Assert.Equal(new ICommand?[] { vm.SkipSongCommand, vm.AcceptAndNextCommand, null }, Shown(actions).Select(b => b.Command).ToArray());
            Assert.Contains("accent-btn", Shown(actions)[1].Classes);
            Assert.Contains("studio-more", Shown(actions)[2].Classes);
            Assert.Equal(Localization.Loc.T("LyricsStudio.LooksRight"), Shown(actions)[1].GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible).Text);

            // The card above the lyrics: Time every word (line times only, word timings chosen).
            var card = panel.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("word-card"));
            Assert.Equal(WordCardState.LineTimes, vm.WordCard);
            Assert.Single(Shown(card), b => ReferenceEquals(b.Command, vm.TimeEveryWordCommand));
            var listen = panel.GetVisualDescendants().OfType<WrapPanel>().Single(w => w.Classes.Contains("review-listen") && w.IsEffectivelyVisible);
            Assert.True(listen.TranslatePoint(default, panel)!.Value.Y > card.TranslatePoint(default, panel)!.Value.Y + card.Bounds.Height - 0.5);
            Assert.Single(Shown(listen), b => ReferenceEquals(b.Command, vm.PlayPauseSongCommand));
            Assert.Single(Shown(listen), b => ReferenceEquals(b.Command, vm.ToggleLivePreviewCommand));
            Assert.Contains(listen.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("studio-speed") && b.IsEffectivelyVisible);
            var shift = panel.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Classes.Contains("review-shift") && p.IsEffectivelyVisible);
            Assert.Equal(new ICommand?[] { vm.NudgeEarlierCommand, vm.NudgeLaterCommand }, shift.GetVisualDescendants().OfType<Button>().Select(b => b.Command).ToArray());
            // The preview pane offers no Play of its own.
            var pane = panel.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("studio-preview"));
            Assert.True(pane.IsEffectivelyVisible);
            Assert.Empty(Shown(pane));
            // (The step bar's own step buttons go to a step as Back does: they are the steps, not actions.)
            foreach (var group in Shown(panel).Where(b => b.Command is not null && b.CommandParameter is null && !b.Classes.Contains("step-btn")).GroupBy(b => b.Command))
                Assert.True(group.Count() == 1, $"{group.Count()} buttons for one command: {string.Join(", ", group.Select(b => b.Classes.FirstOrDefault()))}");

            // Every song opened (none waiting): the strip's run button goes; line timings, the card still offers words.
            vm.Selected = vm.Queue[1];
            vm.Selected = vm.Queue[0];
            vm.Queue[2].Status = LyricsStudioViewModel.StudioStatus.Skipped;
            vm.WordTimings = false;
            Settle(win);
            Assert.False(vm.ShowTimeAll);
            Assert.DoesNotContain(Shown(strip), b => ReferenceEquals(b.Command, vm.StartCommand));
            Assert.Equal(WordCardState.LineTimes, vm.WordCard);

            // A song with no lyrics: the lyrics box shows Play and the speed too, no preview toggle, no card.
            vm.Queue[2].Status = LyricsStudioViewModel.StudioStatus.Waiting;
            vm.Selected = vm.Queue[2];
            Settle(win);
            Assert.True(vm.IsComposing);
            Assert.False(card.IsEffectivelyVisible);
            var composeListen = panel.GetVisualDescendants().OfType<WrapPanel>().Single(w => w.Classes.Contains("review-listen") && w.IsEffectivelyVisible);
            Assert.Single(Shown(composeListen), b => ReferenceEquals(b.Command, vm.PlayPauseSongCommand));
            Assert.DoesNotContain(Shown(composeListen), b => ReferenceEquals(b.Command, vm.ToggleLivePreviewCommand));
        }
        finally { win.Close(); }
    }

    /// <summary>Play turns into Pause and Show preview into Hide preview without the pills changing width.</summary>
    [AvaloniaFact]
    public void Step2_PlayAndPreviewPills_SayWhatTheyDo_AndKeepTheirWidth()
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = Studio(new[] { Song("One", Lrc()) }, player: player);
        vm.UpdateLivePreview = (_, _) => { };
        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = false };
        var win = Show(panel, 1400, 900);
        try
        {
            vm.Step = StudioStep.Check;
            vm.Selected = vm.Queue[0];
            Settle(win);
            var listen = panel.GetVisualDescendants().OfType<WrapPanel>().Single(w => w.Classes.Contains("review-listen") && w.IsEffectivelyVisible);
            var play = Assert.Single(Shown(listen), b => ReferenceEquals(b.Command, vm.PlayPauseSongCommand));
            var toggle = Assert.Single(Shown(listen), b => ReferenceEquals(b.Command, vm.ToggleLivePreviewCommand));
            static string? Said(Button b) => b.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Opacity > 0.5).Text;

            Assert.Equal(Localization.Loc.T("LyricsStudio.LivePreviewPlay"), Said(play));
            Assert.Equal(vm.ShowLivePreview ? Localization.Loc.T("LyricsStudio.HidePreview") : Localization.Loc.T("LyricsStudio.ShowPreview"), Said(toggle));
            var (playWidth, toggleWidth) = (play.Bounds.Width, toggle.Bounds.Width);

            player.CurrentTrack = vm.Selected!.Track;
            player.State = PlaybackState.Playing;
            vm.RefreshPlayState();
            vm.ShowLivePreview = !vm.ShowLivePreview;
            Settle(win);
            Assert.True(vm.IsSongPlaying);
            Assert.Equal(Localization.Loc.T("Home.Pause"), Said(play));
            Assert.Equal(vm.ShowLivePreview ? Localization.Loc.T("LyricsStudio.HidePreview") : Localization.Loc.T("LyricsStudio.ShowPreview"), Said(toggle));
            Assert.Equal(playWidth, play.Bounds.Width, 1);
            Assert.Equal(toggleWidth, toggle.Bounds.Width, 1);
        }
        finally { win.Close(); }
    }

    /// <summary>Nothing of a step's bars leaves the panel, at the narrowest page and in a 4K window, at UI scale 80-150 %.</summary>
    [AvaloniaTheory]
    [InlineData(600, 640, 1.0)]
    [InlineData(1050, 800, 1.0)]
    [InlineData(1050, 800, 1.5)]
    [InlineData(1400, 900, 0.8)]
    [InlineData(3840, 2160, 1.0)]
    public void EveryStep_StaysInside_AtThisSize(double width, double height, double scale)
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        UiScale.Install();
        UiScale.SetFactor(scale);
        var vm = Studio(new[] { Song("A Very Long Title That Has To Trim Before The Badge Somewhere Far Away", Lrc(), explicitSong: true), Song("Two") });
        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = false };
        var win = Show(panel, width, height);
        try
        {
            foreach (var step in new[] { StudioStep.Pick, StudioStep.Check, StudioStep.Save })
            {
                vm.Step = step;
                if (step == StudioStep.Check) vm.Selected = vm.Queue[0];
                Settle(win, 120);
                var bounds = new Rect(panel.Bounds.Size);
                foreach (var b in panel.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Bounds.Width > 0))
                {
                    if (b.TranslatePoint(new Point(0, 0), panel) is not { } at) continue;
                    // Rows inside a scrolled list may sit below the fold; only the fixed bars are checked.
                    if (b.GetVisualAncestors().OfType<ScrollViewer>().Any()) continue;
                    var r = new Rect(at, b.Bounds.Size);
                    Assert.True(r.Left >= -0.5 && r.Right <= bounds.Right + 0.5 && r.Bottom <= bounds.Bottom + 0.5,
                        $"{step} at {width}x{height}@{scale}: {b.GetType().Name} '{(b.Content as TextBlock)?.Text ?? b.Name}' {r} outside {bounds}");
                }
            }
        }
        finally
        {
            win.Close();
            UiScale.SetFactor(1.0);
        }
    }

    // ── Pictures ─────────────────────────────────────────────────────────

    [AvaloniaFact]
    public async Task Steps_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_STUDIO_STEP_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        LyricsStudioPageShotsHelpers.EnsureAppStyles();

        foreach (var light in new[] { false, true })
        foreach (var width in new[] { 1500, 900, 640 })
        foreach (var scene in new[] { "pick", "check", "check-words", "working", "compose", "plain", "running", "saved", "failed", "model", "save", "empty", "rtl", "scale150", "de", "dialog" })
        {
            if (scene is "rtl" or "scale150" or "de" && (light || width != 1500)) continue;
            // 640 px (owner 12-17): step 2 in both themes, its other states dark.
            if (width == 640 && (light ? scene is not ("check" or "check-words") : scene is not ("pick" or "check" or "check-words" or "compose" or "running" or "save"))) continue;
            if (width == 900 && scene is "plain" or "saved" or "failed") continue;
            var theme = light ? ThemeVariant.Light : ThemeVariant.Dark;
            var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
            var lyrics = new LyricsViewModel(player, new StubLrcLib(), new StubNetEase(), new StubMetadata(), new TestPersistenceService(), new FakeLibraryService());
            var engine = new Engine(_root, scene != "model")
            {
                Gate = scene == "working" ? new TaskCompletionSource() : null,
                GateAfterFirst = scene == "running" ? new TaskCompletionSource() : null,
            };
            if (scene == "de") Localization.Loc.Instance.SetCulture("de");
            var tracks = new List<Track>
            {
                Song("GOOBA", Lrc(), explicitSong: true, artist: "6ix9ine"), Song("Bloody Blade", Lrc(words: true), artist: "Juice WRLD"),
                Song("Janice STFU", Lrc(), explicitSong: true), Song("30 HRS FREESTYLE", artist: "Juice WRLD"),
                Song("Skate (A Very Long Title That Has To Trim Before The Badge)", Lrc(), artist: "Bruno Mars, Anderson .Paak, Silk Sonic"),
                Song("Style", artist: "Taylor Swift"), Song("Into It", Lrc(), artist: "Chase Atlantic"), Song("Ditto", artist: "NewJeans"),
            };
            var vm = Studio(tracks, engine, player, wordTimings: true, modelInstalled: scene != "model");
            vm.ShowOnLyricsPage = (_, _) => Task.CompletedTask;
            var library = new FakeLibraryService();
            library.TrackList.AddRange(tracks);
            var page = new LyricsStudioPageViewModel(library, () => true, _ => vm)
            {
                Counts = SettingsViewModel.BuildLyricsStudioCounts(Enumerable.Repeat(LyricsFormat.Elrc, 11).Concat(Enumerable.Repeat(LyricsFormat.Lrc, 3832))
                    .Concat(Enumerable.Repeat(LyricsFormat.Plain, 145)).Concat(Enumerable.Repeat(LyricsFormat.None, 345)).ToList()),
            };
            if (scene != "empty") page.Studio = vm;
            else page.StatusText = "Every local song already has the chosen format.";
            await AccentTestHarnessAsync("#E74856", theme, async () =>
            {
                Control content = scene == "dialog"
                    ? new LyricsStudioPanel { DataContext = vm, ShowHeader = true, PreviewLyrics = lyrics }
                    : new LyricsStudioView { DataContext = page };
                if (scene == "scale150") { UiScale.Install(); UiScale.SetFactor(1.5); }
                var win = new Window
                {
                    Width = scene == "dialog" ? 1000 : width, Height = scene == "dialog" ? 720 : 1000, Content = content,
                    RequestedThemeVariant = theme,
                    Background = new SolidColorBrush(Color.Parse(light ? "#F4F4F6" : "#141414")),
                    FlowDirection = scene == "rtl" ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
                };
                win.Show();
                try
                {
                    Settle(win, 200);
                    if (content is LyricsStudioView)
                        foreach (var p in content.GetVisualDescendants().OfType<LyricsStudioPanel>()) p.PreviewLyrics = lyrics;
                    switch (scene)
                    {
                        case "check" or "check-words" or "dialog" or "scale150" or "rtl" or "de":
                            vm.Step = StudioStep.Check;
                            vm.Selected = vm.Queue[scene == "check-words" ? 1 : 2];
                            player.CurrentTrack = vm.Selected!.Track;
                            lyrics.EnsureLyricsForCurrentTrack();
                            vm.SelectLine(vm.ReviewLines[2]);
                            if (scene == "check-words") vm.ToggleWordsCommand.Execute(vm.ReviewLines[2]);
                            break;
                        case "working":
                            LastState = $"canStart={vm.CanStart} showTimeAll={vm.ShowTimeAll} model={vm.IsModelInstalled}";
                            _ = vm.TimeAllCommand.ExecuteAsync(null);
                            await Until(() => vm.Queue.Any(i => i.Status == LyricsStudioViewModel.StudioStatus.Working), "running");
                            vm.Tick();
                            break;
                        case "compose":
                            vm.Step = StudioStep.Check;
                            vm.Selected = vm.Queue[3];
                            break;
                        case "plain":
                            // Plain lyrics: the lyrics box, filled, ready to be timed.
                            vm.Step = StudioStep.Check;
                            vm.Selected = vm.Queue[3];
                            vm.Queue[3].DraftText = string.Join("\n", Lines);
                            break;
                        case "running":
                            // A run going: the first song is back and on screen, the rest are still being timed.
                            _ = vm.TimeAllCommand.ExecuteAsync(null);
                            await Until(() => vm.Queue[0].Status == LyricsStudioViewModel.StudioStatus.Ready, "the first song ready");
                            vm.Selected = vm.Queue[0];
                            vm.Tick();
                            break;
                        case "saved":
                            vm.Step = StudioStep.Check;
                            vm.Selected = vm.Queue[2];
                            await vm.SaveCommand.ExecuteAsync(null);
                            break;
                        case "failed":
                            vm.Step = StudioStep.Check;
                            vm.Queue[3].Status = LyricsStudioViewModel.StudioStatus.Failed;
                            vm.Queue[3].StatusText = "Couldn't decode the audio — ffmpeg exited with code 1";
                            vm.Selected = vm.Queue[3];
                            break;
                        case "save":
                            vm.Step = StudioStep.Check;
                            vm.Selected = vm.Queue[0];
                            vm.AcceptAndNextCommand.Execute(null);
                            vm.SkipSongCommand.Execute(null);
                            vm.Queue[5].Status = LyricsStudioViewModel.StudioStatus.Failed;
                            vm.Queue[5].StatusText = "Couldn't decode the audio — ffmpeg exited with code 1";
                            vm.Step = StudioStep.Save;
                            break;
                    }
                    Settle(win, 900);
                    var name = $"{(light ? "light" : "dark")}-{scene}-{(scene == "dialog" ? 1000 : width)}.png";
                    win.CaptureRenderedFrame()!.Save(Path.Combine(dir, name));
                }
                finally
                {
                    if (engine.Gate is { Task.IsCompleted: false } g) { vm.StopCommand.Execute(null); g.TrySetResult(); }
                    if (engine.GateAfterFirst is { Task.IsCompleted: false } g2) { vm.StopCommand.Execute(null); g2.TrySetResult(); }
                    if (scene == "de") Localization.Loc.Instance.SetCulture("en");
                    win.Close();
                    UiScale.SetFactor(1.0);
                }
            });
            if (scene == "dialog") break;
        }
    }

    private static async Task AccentTestHarnessAsync(string hex, ThemeVariant theme, Func<Task> probe)
    {
        Task? inner = null;
        AccentTestHarness.WithAccent(hex, theme, () => inner = probe());
        await inner!;
    }

    // ── Fakes ────────────────────────────────────────────────────────────

    private sealed class Engine(string root, bool installed = true) : ILyricsStudioEngine
    {
        /// <summary>Holds every song until set (a run in progress).</summary>
        public TaskCompletionSource? Gate { get; init; }
        /// <summary>Lets the first song finish, holds the rest.</summary>
        public TaskCompletionSource? GateAfterFirst { get; init; }
        private int _runs;

        public bool HasFfmpeg => true;
        public WhisperModelManager Models { get; } = installed ? StudioTestModel.Installed(root) : new WhisperModelManager(Path.Combine(root, "nomodel"));
        public IDisposable OpenSession(WhisperModelSize model) => new Handle();

        public async Task<LyricsStudioResult> ProcessAsync(Track track, LyricsStudioOptions options, IProgress<LyricsStudioProgress>? progress, CancellationToken ct)
        {
            progress?.Report(new LyricsStudioProgress(LyricsStudioStage.Listening, 0.4));
            if (Gate is { } gate) await gate.Task.WaitAsync(ct);
            if (Interlocked.Increment(ref _runs) > 1 && GateAfterFirst is { } after) await after.Task.WaitAsync(ct);
            var lines = Lines.Select((text, i) =>
            {
                var start = TimeSpan.FromSeconds(12.4 + i * 3.2);
                var words = text.Split(' ').Select((w, k) => new AlignedWord(w, start + TimeSpan.FromMilliseconds(k * 350), start + TimeSpan.FromMilliseconds(k * 350 + 300))).ToList();
                return new AlignedLine(text, start, start + TimeSpan.FromSeconds(3), words, 0.9, false);
            }).ToList();
            return new LyricsStudioResult(track, lines, LyricsStudioSource.ExistingLyrics, 0.93, "en", 40);
        }

        private sealed class Handle : IDisposable { public void Dispose() { } }
    }

    private sealed class StubLrcLib : ILrcLibService
    {
        public Task<LrcLibResult?> GetLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
        public Task<List<LrcLibResult>> SearchLyricsAsync(string artist, string trackName, CancellationToken ct = default)
            => Task.FromResult(new List<LrcLibResult>());
    }

    private sealed class StubNetEase : INetEaseService
    {
        public Task<LrcLibResult?> SearchLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
    }

    private sealed class StubMetadata : IMetadataService
    {
        public Track? ReadTrackMetadata(string filePath) => null;
        public Track? ReadTrackMetadata(string filePath, out byte[]? embeddedArt) { embeddedArt = null; return null; }
        public byte[]? ExtractAlbumArt(string filePath) => null;
        public bool WriteTrackMetadata(Track track) => false;
        public bool WriteTrackMetadata(Track track, string targetFilePath, string? titleOverride = null) => false;
        public bool WriteAlbumArt(string filePath, byte[]? imageData) => false;
        public bool WriteRating(string filePath, int rating, bool isDisliked) => false;
        bool IMetadataService.WriteAdvancedFields(string filePath, AdvancedTagIO.AdvancedFields fields,
            AdvancedTagIO.AdvancedFields original) => false;
        public AudioFileInfo? ReadFileInfo(string filePath) => null;
    }
}

/// <summary>The app's styles and icons for the Studio's headless tests (the shots test's recipe).</summary>
internal static class LyricsStudioPageShotsHelpers
{
    public static void EnsureAppStyles()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        // Merged by App.axaml: the preview pill's eye (MenuLineEye, IconsMenuExtra) and the success / warning /
        // error brushes (StatusBrushes: the saved pill, the done card, a failed save).
        var app = Avalonia.Application.Current!;
        foreach (var file in new[] { "IconsMenuExtra", "StatusBrushes" })
            if (!app.Resources.MergedDictionaries.OfType<Avalonia.Markup.Xaml.Styling.ResourceInclude>().Any(r => r.Source?.ToString().Contains(file) == true))
                app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri($"avares://Noctis.UI/Assets/{file}.axaml") });
    }
}
