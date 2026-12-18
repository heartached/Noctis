using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Lyrics;
using Noctis.Services.LyricsStudio;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;
using Track = Noctis.Models.Track;
using Status = Noctis.ViewModels.LyricsStudioViewModel.StudioStatus;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17, Lyrics Studio design A "One at a time": one footer on every step (Back | where you are |
/// Next), "Looks right" marks a song checked and opens the next song (step 3's Save writes every checked
/// song), the song strip, the Time every word card in its states, checked songs kept across a restart,
/// and (NOCTIS_TEST_SKIA=1 + NOCTIS_STUDIO_A_SHOTS_DIR) pictures of every step and state.
/// </summary>
public class LyricsStudioDesignATests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "noctis-studio-a-" + Guid.NewGuid().ToString("N")[..8]);

    public LyricsStudioDesignATests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private static readonly string[] Lines =
    {
        "City lights are fading out", "Every window knows your name", "I keep walking through the rain",
        "Hoping you would do the same", "Hold the night a little longer", "Till the morning finds us here",
        "Every word is getting stronger", "Every line is getting near",
    };

    private static string Lrc(bool words = false, int count = 8)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            var text = Lines[i % Lines.Length];
            var t = TimeSpan.FromSeconds(12.4 + i * 3.2);
            sb.Append($"[{(int)t.TotalMinutes:00}:{t.Seconds:00}.{t.Milliseconds / 10:00}]");
            if (!words) { sb.Append(text).Append('\n'); continue; }
            var ws = text.Split(' ');
            for (var w = 0; w < ws.Length; w++)
            {
                var wt = t + TimeSpan.FromMilliseconds(w * 350);
                sb.Append($"<{(int)wt.TotalMinutes:00}:{wt.Seconds:00}.{wt.Milliseconds / 10:00}>{ws[w]} ");
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }

    private Track Song(string title, string? lrc = null, bool explicitSong = false, string artist = "Drake", string? folder = null)
    {
        var dir = folder is null ? _root : Path.Combine(_root, folder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, Guid.NewGuid().ToString("N")[..6] + ".mp3");
        if (lrc is not null) File.WriteAllText(Path.ChangeExtension(path, ".lrc"), lrc);
        return new Track { Title = title, Artist = artist, FilePath = path, Duration = TimeSpan.FromMinutes(3), IsExplicit = explicitSong };
    }

    private LyricsWriter Writer() => new(null!, null, new AppWrittenSidecarRegistry(Path.Combine(_root, "registry.json")), Path.Combine(_root, "cache"))
    {
        TrashFile = path => { File.Delete(path); return true; },
    };

    private LyricsStudioViewModel Studio(IReadOnlyList<Track> tracks, ILyricsStudioEngine? engine = null, PlayerViewModel? player = null,
        bool wordTimings = false, LyricsStudioDraftStore? drafts = null, bool modelInstalled = true, FakeLibraryService? library = null)
    {
        var vm = new LyricsStudioViewModel(tracks, engine ?? new Engine(_root, modelInstalled), Writer(), library ?? new FakeLibraryService(), player,
            () => new AppSettings { LyricsStudioWordTimings = wordTimings, LyricsStudioLivePreview = true }, _ => { }, drafts);
        vm.Confirm = _ => Task.FromResult(true);
        vm.PickLyricsFile = () => Task.FromResult<string?>(null);
        return vm;
    }

    private static async Task Until(Func<bool> condition, string what, int timeoutMs = 5000)
    {
        var end = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < end && !condition())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(condition(), what);
    }

    private static string L(string key, params object[] args) => Localization.Loc.T(key, args);

    // ── The footer: Back | where you are | Next, on every step ─────────────

    [AvaloniaFact]
    public void Footer_BackAndNext_OnEachStep_SayWhereTheyGo_AndWhenTheyAreOff()
    {
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two", Lrc()), Song("Three", Lrc()) });
        vm.Step = StudioStep.Pick;

        // Step 1: no Back; Next (owner 12-18: just "Next", the screen reader hears where) goes to checking.
        Assert.False(vm.CanGoBack);
        Assert.Equal(L("LyricsStudio.Next"), vm.NextText);
        Assert.Equal(L("LyricsStudio.NextStep", L("LyricsStudio.StepCheck")), vm.NextName);
        Assert.Equal(vm.NextName, vm.NextTip);
        Assert.True(vm.CanGoNext);
        Assert.Equal(L("StudioPicker.SongCount", 3), vm.FooterLead);
        vm.NextCommand.Execute(null);
        Assert.Equal(StudioStep.Check, vm.Step);
        Assert.Same(vm.Queue[0], vm.Selected);

        // Step 2: Back goes to step 1, Next to step 3 (on even with songs left to check).
        Assert.True(vm.CanGoBack);
        Assert.Equal(L("LyricsStudio.Next"), vm.NextText);
        Assert.Equal(L("LyricsStudio.NextStep", L("LyricsStudio.StepSave")), vm.NextName);
        Assert.True(vm.CanGoNext);
        Assert.Equal(L("LyricsStudio.StepOf", 2, 3), vm.FooterLead);
        Assert.Contains(L("LyricsStudio.CheckedOf", 0, 3), vm.FooterRest);
        Assert.Contains(L("LyricsStudio.ToGo", 3), vm.FooterRest);
        vm.BackCommand.Execute(null);
        Assert.Equal(StudioStep.Pick, vm.Step);
        vm.NextCommand.Execute(null);

        // Step 3 with nothing checked: a disabled Save. Checked songs: "Save N songs".
        vm.NextCommand.Execute(null);
        Assert.Equal(StudioStep.Save, vm.Step);
        Assert.Equal(L("LyricsStudio.StepSave"), vm.NextText);
        Assert.False(vm.CanGoNext);
        Assert.False(vm.NextShowsArrow);
        Assert.Equal(L("LyricsStudio.NothingChecked"), vm.ResultsTitle);
        vm.BackCommand.Execute(null);
        Assert.Equal(StudioStep.Check, vm.Step);
        vm.AcceptAndNextCommand.Execute(null);
        vm.AcceptAndNextCommand.Execute(null);
        Assert.True(vm.ShowNotSavedYet);
        vm.GoToSaveCommand.Execute(null);
        Assert.Equal(L("LyricsStudio.SaveSongs", 2), vm.NextText);
        Assert.Equal(vm.NextText, vm.NextName);
        Assert.Null(vm.NextTip);
        Assert.False(vm.NextShowsArrow);
        Assert.True(vm.CanGoNext);
        Assert.False(vm.ShowNotSavedYet);
        Assert.Equal(L("LyricsStudio.ToSave", 2), vm.FooterLead);
        Assert.Equal(L("LyricsStudio.ReadyToSave", 2), vm.ResultsTitle);
    }

    [AvaloniaFact]
    public void WithNoSongs_NextIsOff()
    {
        var vm = Studio(Array.Empty<Track>());
        vm.Step = StudioStep.Pick;
        Assert.False(vm.CanGoNext);
        vm.NextCommand.Execute(null);
        Assert.Equal(StudioStep.Pick, vm.Step);
    }

    /// <summary>Owner 12-18: going on to step 2 (Next, or the step bar) only opens it; nothing is timed
    /// until the user asks there. The song on screen shows its own lyrics state and the explicit buttons.</summary>
    [AvaloniaFact]
    public async Task EnteringStep2_ByNextOrTheStepBar_TimesNothing()
    {
        var engine = new Engine(_root);
        var vm = Studio(new[] { Song("One"), Song("Two", Lrc()) }, engine);
        vm.Step = StudioStep.Pick;
        Assert.DoesNotContain(L("LyricsStudio.TimeAll", 2), vm.FooterRest);
        await vm.NextCommand.ExecuteAsync(null);
        Assert.Equal(StudioStep.Check, vm.Step);
        Assert.Same(vm.Queue[0], vm.Selected);

        vm.GoToPickCommand.Execute(null);
        vm.GoToCheckCommand.Execute(null);
        vm.GoToSaveCommand.Execute(null);
        vm.BackCommand.Execute(null);
        Assert.Equal(StudioStep.Check, vm.Step);
        await Task.Delay(50);
        Dispatcher.UIThread.RunJobs();

        Assert.False(vm.IsRunning);
        Assert.Equal(0, engine.Runs);
        Assert.Equal(Status.Waiting, vm.Queue[1].Status);
        // The explicit ask is there: "Time 2 songs" (the open one has no lyrics yet and still waits), the footer counts every song.
        Assert.Equal(Status.Waiting, vm.Queue[0].Status);
        Assert.True(vm.ShowTimeAll);
        Assert.Equal(L("LyricsStudio.TimeAll", 2), vm.TimeAllText);
        Assert.Contains(L("LyricsStudio.ToGo", 2), vm.FooterRest);
        Assert.False(vm.ShowRunIdleStatus);
    }

    /// <summary>The explicit asks still time: step 2's "Time N songs" (Start) and TimeAll.</summary>
    [AvaloniaFact]
    public async Task TheExplicitButtons_StillStartARun()
    {
        var engine = new Engine(_root);
        var vm = Studio(new[] { Song("One"), Song("Two") }, engine);
        vm.Step = StudioStep.Pick;
        await vm.NextCommand.ExecuteAsync(null);
        Assert.Equal(0, engine.Runs);
        await vm.StartCommand.ExecuteAsync(null);
        Assert.Equal(2, engine.Runs);
        Assert.All(vm.Queue, i => Assert.Equal(Status.Ready, i.Status));

        var engine2 = new Engine(_root);
        var other = Studio(new[] { Song("Three") }, engine2);
        other.Step = StudioStep.Pick;
        await other.TimeAllCommand.ExecuteAsync(null);
        Assert.Equal(1, engine2.Runs);
        Assert.Equal(StudioStep.Check, other.Step);
    }

    /// <summary>A run going on is neither restarted nor stopped by moving between the steps.</summary>
    [AvaloniaFact]
    public async Task ARunInProgress_SurvivesStepSwitches()
    {
        var engine = new Engine(_root) { Gate = new TaskCompletionSource() };
        var vm = Studio(new[] { Song("One"), Song("Two") }, engine);
        vm.GoToCheckCommand.Execute(null);
        var run = vm.StartCommand.ExecuteAsync(null);
        await Until(() => vm.IsRunning, "the run started");
        foreach (var go in new Action[]
        {
            () => vm.GoToPickCommand.Execute(null), () => vm.NextCommand.Execute(null), () => vm.NextCommand.Execute(null),
            () => vm.BackCommand.Execute(null), () => vm.GoToSaveCommand.Execute(null), () => vm.GoToCheckCommand.Execute(null),
        })
        {
            go();
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.IsRunning);
        }
        engine.Gate.SetResult();
        await run;
        Assert.Equal(2, engine.Runs);
        Assert.All(vm.Queue, i => Assert.Equal(Status.Ready, i.Status));
    }

    // ── Step changes glide (owner 12-18) ───────────────────────────────────

    private static double OffsetX(Visual v) => v.RenderTransform?.Value.M31 ?? 0;

    private static Control Page(LyricsStudioPanel panel, string name) =>
        panel.GetVisualDescendants().OfType<Control>().Single(c => c.Name == name);

    /// <summary>After the glides: only the step on screen shows, every step at rest (opaque, no offset, takes clicks).</summary>
    private static void AssertStepsAtRest(LyricsStudioPanel panel, string shown)
    {
        foreach (var name in new[] { "PickStep", "CheckStep", "SaveStep" })
        {
            var page = Page(panel, name);
            Assert.Equal(name == shown, page.IsVisible);
            Assert.Equal(1, page.Opacity, 3);
            Assert.Equal(0, OffsetX(page), 3);
            Assert.True(page.IsHitTestVisible);
            // A step not on screen is settled (no glide armed, nothing holding it); the one shown may keep its glide armed.
            if (name != shown) Assert.Null(page.Transitions);
        }
    }

    /// <summary>The step bar after the cross-fade: the step on screen has the accent dot and number, a step
    /// behind it the done dot and the check, a step ahead the plain dot and number; the joins behind are filled.</summary>
    private static void AssertStepBar(LyricsStudioPanel panel, StudioStep step)
    {
        foreach (var (name, s) in new[] { ("StepPickButton", StudioStep.Pick), ("StepCheckButton", StudioStep.Check), ("StepSaveButton", StudioStep.Save) })
        {
            var button = Named(panel, name);
            double Layer(string cls) => button.GetVisualDescendants().OfType<Control>().Single(c => c.Classes.Contains(cls) && (cls != "step-num" || !c.Classes.Contains("on"))).Opacity;
            double OnNumber() => button.GetVisualDescendants().OfType<TextBlock>().Single(c => c.Classes.Contains("step-num") && c.Classes.Contains("on")).Opacity;
            var current = s == step;
            var done = s < step;
            Assert.Equal(current ? 1 : 0, Layer("step-dot-on"), 3);
            Assert.Equal(current ? 1 : 0, OnNumber(), 3);
            Assert.Equal(current || done ? 0 : 1, Layer("step-num"), 3);
            Assert.Equal(current || done ? 0 : 1, Layer("step-dot"), 3);
            if (s != StudioStep.Save)
            {
                Assert.Equal(done ? 1 : 0, Layer("step-dot-done"), 3);
                Assert.Equal(done ? 1 : 0, Layer("step-check"), 3);
            }
            Assert.Equal(current ? 1 : 0.6, button.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Classes.Contains("step-name")).Opacity, 3);
        }
        var fills = panel.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("step-line-fill")).ToList();
        Assert.Equal(2, fills.Count);
        Assert.Equal(step > StudioStep.Pick ? 1 : 0, fills[0].RenderTransform!.Value.M11, 3);
        Assert.Equal(step > StudioStep.Check ? 1 : 0, fills[1].RenderTransform!.Value.M11, 3);
    }

    /// <summary>Lets the glides run out (the Settings switch tests' pump: the short sleeps let the dispatcher's
    /// timers come due); the step's first layout can take a while here, and its glide only starts after it.</summary>
    private static void Land(Window win)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 3000)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
            var pages = win.GetVisualDescendants().OfType<Control>().Where(c => c.Name is "PickStep" or "CheckStep" or "SaveStep").ToList();
            // The step bar's layers sit at an end value (0, the names' 0.6, or 1), its joins empty or full.
            var bar = win.GetVisualDescendants().OfType<Control>().Where(c => c.Classes.Any(k => k.StartsWith("step-"))).ToList();
            var barAtRest = bar.All(c => c.Opacity is 0 or 0.6 or 1)
                && bar.Where(c => c.Classes.Contains("step-line-fill")).All(c => c.RenderTransform?.Value.M11 is 0 or 1);
            if (barAtRest && pages.Count(p => p.IsVisible) == 1 && pages.All(p => p.Opacity == 1 && OffsetX(p) == 0))
                break;
        }
        Settle(win, 100);
    }

    [AvaloniaFact]
    public void StepChange_Forward_GlidesInFromTheRight_TheOldStepFadesOut_AndAllEndsAtRest()
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two", Lrc()) });
        vm.Step = StudioStep.Pick;
        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = false };
        var win = Show(panel, 1400, 900);
        try
        {
            AssertStepsAtRest(panel, "PickStep");
            AssertStepBar(panel, StudioStep.Pick);
            var footer = Named(panel, "StudioNextButton");
            var footerAt = footer.TranslatePoint(default, panel);

            vm.NextCommand.Execute(null);
            var pick = Page(panel, "PickStep");
            var check = Page(panel, "CheckStep");
            // The new step starts transparent, a few px to the right; the old one is still drawn, takes no clicks, fading out.
            Assert.True(check.IsVisible);
            Assert.Equal(0, check.Opacity);
            Assert.Equal(LyricsStudioPanel.StepEnterOffset, OffsetX(check), 3);
            Assert.True(pick.IsVisible);
            Assert.False(pick.IsHitTestVisible);
            Assert.Equal(0, pick.GetBaseValue(Visual.OpacityProperty).Value);

            Dispatcher.UIThread.RunJobs(); // after the step's layout: the glide is armed toward rest
            Assert.Equal(2, check.Transitions?.Count);
            Assert.Equal(1, check.GetBaseValue(Visual.OpacityProperty).Value);
            Assert.True(check.Opacity < 1, "the glide jumped straight to its end");

            Land(win);
            AssertStepsAtRest(panel, "CheckStep");
            AssertStepBar(panel, StudioStep.Check);
            Assert.Equal(footerAt, footer.TranslatePoint(default, panel)); // the footer never moved

            vm.GoToSaveCommand.Execute(null); // the step bar's Save
            Assert.Equal(LyricsStudioPanel.StepEnterOffset, OffsetX(Page(panel, "SaveStep")), 3);
            Land(win);
            AssertStepsAtRest(panel, "SaveStep");
            AssertStepBar(panel, StudioStep.Save);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void StepChange_Back_GlidesInFromTheLeft_AndFocusOnAHiddenBackLandsOnTheStep()
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two", Lrc()) });
        vm.Step = StudioStep.Check;
        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = false };
        var win = Show(panel, 1400, 900);
        try
        {
            var back = Named(panel, "StudioBackButton");
            back.Focus();
            vm.BackCommand.Execute(null);
            var pick = Page(panel, "PickStep");
            Assert.Equal(-LyricsStudioPanel.StepEnterOffset, OffsetX(pick), 3);
            Assert.Equal(0, pick.Opacity);
            Assert.False(back.IsVisible); // step 1 has no Back
            Assert.True(Named(panel, "StepPickButton").IsFocused);
            Land(win);
            AssertStepsAtRest(panel, "PickStep");
            AssertStepBar(panel, StudioStep.Pick);

            // Quick clicks: a change mid-glide settles the moving steps and glides from the new start.
            vm.GoToSaveCommand.Execute(null);
            Settle(win, 30);
            vm.GoToCheckCommand.Execute(null);
            Assert.Equal(-LyricsStudioPanel.StepEnterOffset, OffsetX(Page(panel, "CheckStep")), 3);
            Assert.False(Page(panel, "PickStep").IsVisible);
            Land(win);
            AssertStepsAtRest(panel, "CheckStep");
            AssertStepBar(panel, StudioStep.Check);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void StepChange_WithReduceMotion_IsInstant()
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var vm = Studio(new[] { Song("One", Lrc()) });
        vm.Step = StudioStep.Pick;
        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = false };
        var win = Show(panel, 1400, 900);
        try
        {
            Noctis.Controls.TransportGlyph.SetReduceMotion(win, true);
            Settle(win);
            Assert.Contains("motion-off", panel.Classes);
            vm.NextCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            AssertStepsAtRest(panel, "CheckStep");
            AssertStepBar(panel, StudioStep.Check);
            vm.BackCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            AssertStepsAtRest(panel, "PickStep");
            AssertStepBar(panel, StudioStep.Pick);
        }
        finally { win.Close(); }
    }

    // ── Next song is not next step ─────────────────────────────────────────

    [AvaloniaFact]
    public void LooksRight_ChecksTheSong_WritesNothing_AndOpensTheNextSong_TheLastOneOpensStep3()
    {
        var a = Song("One", Lrc());
        var b = Song("Two", Lrc());
        var vm = Studio(new[] { a, b });
        vm.GoToCheckCommand.Execute(null);
        var lrcBefore = File.ReadAllText(Path.ChangeExtension(a.FilePath!, ".lrc"));
        vm.ReviewLines[0].Text = "City lights are fading fast";
        Assert.Equal(L("LyricsStudio.LooksRight"), vm.LooksRightText);

        vm.AcceptAndNextCommand.Execute(null);
        Assert.Equal(Status.Checked, vm.Queue[0].Status);
        Assert.Equal("City lights are fading fast", vm.Queue[0].Result!.Lines[0].Text);
        Assert.Equal(lrcBefore, File.ReadAllText(Path.ChangeExtension(a.FilePath!, ".lrc")));
        Assert.False(File.Exists(Path.ChangeExtension(a.FilePath!, ".elrc")));
        Assert.Same(vm.Queue[1], vm.Selected);
        Assert.Equal(StudioStep.Check, vm.Step);
        // The last song still to check: "Looks right" alone, and it opens step 3.
        Assert.Equal(L("LyricsStudio.LooksRightLast"), vm.LooksRightText);
        vm.AcceptAndNextCommand.Execute(null);
        Assert.Equal(StudioStep.Save, vm.Step);
        Assert.Equal(2, vm.CheckedCount);
        Assert.All(vm.Queue, i => Assert.Equal(Status.Checked, i.Status));
    }

    [AvaloniaFact]
    public void TheFootersNext_GoesToStep3_TheStripsArrows_MoveBetweenSongs_NeitherChecksAnything()
    {
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two", Lrc()), Song("Three", Lrc()) });
        vm.GoToCheckCommand.Execute(null);
        vm.NextSongCommand.Execute(null);
        Assert.Same(vm.Queue[1], vm.Selected);
        vm.PreviousSongCommand.Execute(null);
        vm.PreviousSongCommand.Execute(null);
        Assert.Same(vm.Queue[2], vm.Selected); // round the end
        Assert.Equal(L("LyricsStudio.BatchProgress", 3, 3), vm.SongPositionText);
        vm.NextCommand.Execute(null);
        Assert.Equal(StudioStep.Save, vm.Step);
        Assert.Equal(0, vm.CheckedCount);
        Assert.DoesNotContain(vm.Queue, i => i.Status == Status.Checked);
    }

    // ── The Time every word card ──────────────────────────────────────────

    [AvaloniaFact]
    public async Task WordCard_LineTimes_Timing_AllWords_AndTimeAgain()
    {
        var engine = new Engine(_root) { Gate = new TaskCompletionSource() };
        var vm = Studio(new[] { Song("One", Lrc()) }, engine, wordTimings: true);
        vm.GoToCheckCommand.Execute(null);

        // Only line times: Time every word.
        Assert.Equal(WordCardState.LineTimes, vm.WordCard);
        Assert.True(vm.ShowWordCard && vm.WordCardOffers && vm.CanTimeEveryWord);
        Assert.Equal(L("LyricsStudio.Upgrade"), vm.WordCardTitle);
        Assert.Equal(L("LyricsStudio.WordsLineSub"), vm.WordCardDetail);

        // Timing: progress and Stop.
        var run = vm.TimeEveryWordCommand.ExecuteAsync(null);
        await Until(() => vm.Selected!.Status == Status.Working, "the song runs");
        Assert.Equal(WordCardState.Timing, vm.WordCard);
        Assert.True(vm.WordCardTiming);
        Assert.Equal(L("LyricsStudio.WordsTiming"), vm.WordCardTitle);

        // Every word timed: Time again.
        engine.Gate.SetResult();
        await run;
        Assert.Equal(WordCardState.AllWords, vm.WordCard);
        Assert.True(vm.WordCardDone);
        Assert.Equal(L("LyricsStudio.WordsDone"), vm.WordCardTitle);
        Assert.Equal(L("LyricsStudio.WordsDoneSub", vm.ReviewLines.Count, vm.ReviewLines.Sum(l => l.Words.Count)), vm.WordCardDetail);
        Assert.True(vm.CanTimeAgain);
        await vm.TimeAgainCommand.ExecuteAsync(null);
        Assert.Equal(2, engine.Runs);
        Assert.Equal(WordCardState.AllWords, vm.WordCard);
    }

    [AvaloniaFact]
    public void WordCard_SomeWords_SaysHowMany_LineTimingsWithWords_OnlySwitchesTheFormat()
    {
        var partly = Lrc(words: true).Split('\n').Select((l, i) => i < 3 ? l : System.Text.RegularExpressions.Regex.Replace(l, "<[^>]+>", "")).ToArray();
        var vm = Studio(new[] { Song("One", string.Join('\n', partly)), Song("Two", Lrc(words: true)) }, wordTimings: true);
        vm.GoToCheckCommand.Execute(null);
        Assert.Equal(WordCardState.SomeWords, vm.WordCard);
        Assert.Equal(L("LyricsStudio.WordsPartSub", 3, 8), vm.WordCardDetail);
        Assert.Equal(3 / 8.0, vm.WordCardShare, 3);

        // Line timings chosen, the words there: the card only switches the format, no run.
        vm.WordTimings = false;
        vm.Selected = vm.Queue[1];
        Assert.Equal(WordCardState.LineTimes, vm.WordCard);
        Assert.Equal(L("LyricsStudio.WordsLrcSub"), vm.WordCardDetail);
        vm.TimeEveryWordCommand.Execute(null);
        Assert.True(vm.WordTimings);
        Assert.False(vm.IsRunning);
        Assert.Equal(WordCardState.AllWords, vm.WordCard);
    }

    // ── Checked songs survive leaving and a restart; Save writes only them ──

    [AvaloniaFact]
    public async Task CheckedSongs_SurviveARestart_AndThePage_ListsThemAgain()
    {
        var drafts = new LyricsStudioDraftStore(Path.Combine(_root, "drafts"));
        var a = Song("One", Lrc());
        var b = Song("Two", Lrc());
        var vm = Studio(new[] { a, b }, drafts: drafts);
        vm.GoToCheckCommand.Execute(null);
        vm.ReviewLines[0].Text = "City lights are fading fast";
        vm.AcceptAndNextCommand.Execute(null);
        Assert.True(drafts.TryLoad(a.Id, out var draft));
        Assert.True(draft.Checked);
        Assert.Equal(new[] { a.Id }, drafts.ListCheckedTrackIds());
        vm.Detach(); // the app closes

        // A new Studio over the same songs: the checked one is back, checked, with its edit.
        var again = Studio(new[] { a, b }, drafts: drafts);
        Assert.Equal(Status.Checked, again.Queue[0].Status);
        Assert.Equal("City lights are fading fast", again.Queue[0].Result!.Lines[0].Text);
        Assert.True(again.HasChecked);

        // The page after a restart: its own pick no longer holds the checked song, it is added.
        var library = new FakeLibraryService();
        var c = Song("Three");
        library.TrackList.AddRange(new[] { a, b, c });
        LyricsStudioViewModel? made = null;
        var page = new LyricsStudioPageViewModel(library, () => false, list => made = Studio(list, drafts: drafts, library: library),
            detectFormats: (tracks, _, _) => tracks.Select(t => t == c ? LyricsFormat.None : LyricsFormat.Lrc).ToList(),
            checkedDraftIds: () => drafts.ListCheckedTrackIds());
        await page.RefreshAsync();
        Assert.NotNull(made);
        Assert.Equal(new[] { c.Id, a.Id }, made!.Queue.Select(i => i.Track.Id));
        Assert.Equal(Status.Checked, made.Queue[1].Status);
        // A page with checked songs keeps its Studio on the next visit.
        Assert.True(page.IsBusy);
    }

    [AvaloniaFact]
    public async Task Save_WritesOnlyTheCheckedSongs_AndKeepsTheOnesThatFail()
    {
        var drafts = new LyricsStudioDraftStore(Path.Combine(_root, "drafts"));
        var ok = Song("Good", Lrc());
        var bad = Song("Broken", Lrc(), folder: "broken");
        var unchecked1 = Song("Left alone", Lrc());
        var vm = Studio(new[] { ok, bad, unchecked1 }, drafts: drafts);
        vm.GoToCheckCommand.Execute(null);
        vm.ReviewLines[0].Text = "Saved line one";
        vm.AcceptAndNextCommand.Execute(null);
        vm.AcceptAndNextCommand.Execute(null);
        Assert.Equal(2, vm.CheckedCount);
        // The second song's lyrics file can no longer be written: a folder stands where its .lrc goes.
        var badLrc = Path.ChangeExtension(bad.FilePath!, ".lrc");
        File.Delete(badLrc);
        Directory.CreateDirectory(badLrc);
        var notCheckedLrc = File.ReadAllText(Path.ChangeExtension(unchecked1.FilePath!, ".lrc"));

        vm.GoToSaveCommand.Execute(null);
        Assert.Equal(L("LyricsStudio.SaveSongs", 2), vm.NextText);
        await vm.NextCommand.ExecuteAsync(null);

        Assert.Equal(Status.Saved, vm.Queue[0].Status);
        Assert.Contains("Saved line one", File.ReadAllText(Path.ChangeExtension(ok.FilePath!, ".lrc")));
        Assert.False(drafts.TryLoad(ok.Id, out _));
        // The failed one: still checked, its draft kept, its error on its row and named in the report.
        Assert.Equal(Status.Checked, vm.Queue[1].Status);
        Assert.StartsWith(L("LyricsStudio.SaveFailed", "").TrimEnd(), vm.Queue[1].StatusText);
        Assert.True(drafts.TryLoad(bad.Id, out var kept) && kept.Checked);
        Assert.True(vm.HasSaveReport);
        Assert.Contains("Broken", vm.SaveReport);
        Assert.Contains(vm.Results.Select(r => r.Group).OfType<StudioResultGroup>(), g => g.Title == L("LyricsStudio.GroupToSave") && g.Count == 1);
        Assert.Contains(vm.Queue[1], vm.Results.Select(r => r.Item));
        // The song nobody checked is untouched.
        Assert.Equal(Status.Loaded, vm.Queue[2].Status);
        Assert.Equal(notCheckedLrc, File.ReadAllText(Path.ChangeExtension(unchecked1.FilePath!, ".lrc")));
        Assert.Equal(L("LyricsStudio.SaveOneSong"), vm.NextText);
    }

    [AvaloniaFact]
    public void Step3_Groups_TheSongs_InOrder()
    {
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two", Lrc()), Song("Three"), Song("Four", Lrc()) });
        vm.GoToCheckCommand.Execute(null);
        vm.AcceptAndNextCommand.Execute(null);   // One checked
        vm.SkipSongCommand.Execute(null);        // Two skipped
        vm.Queue[3].Status = Status.Failed;
        vm.GoToSaveCommand.Execute(null);
        var groups = vm.Results.Select(r => r.Group).OfType<StudioResultGroup>().Select(g => g.Title).ToList();
        Assert.Equal(new[] { L("LyricsStudio.GroupToSave"), L("LyricsStudio.GroupNotTimed"), L("LyricsStudio.GroupFailed"), L("LyricsStudio.GroupSkipped") }, groups);
        Assert.Contains(L("LyricsStudio.OnlyCheckedWritten"), vm.ResultsDetail);
    }

    // ── The view: one footer, one look for every button, the strip ────────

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

    private static Button Named(Control root, string name) =>
        root.GetVisualDescendants().OfType<Button>().Single(b => b.Name == name);

    /// <summary>Owner 12-18: Next reads "Next" with the arrow after it (Back's arrow, the other way), the accent
    /// pill on every step; Back is the accent pill too, but only where there is a step to go back to (step 1 has
    /// none: no Back there). Step 3's Save is text only (no save icon). Same height, Back left, Next right.</summary>
    [AvaloniaFact]
    public void TheFooter_IsOneOnEveryStep_BackLeft_NextRight()
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two", Lrc()) });
        vm.Step = StudioStep.Pick;
        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = false };
        var win = Show(panel, 1400, 900);
        try
        {
            static List<LineIcon> Icons(Button b) => b.GetVisualDescendants().OfType<LineIcon>().Where(i => i.IsEffectivelyVisible).ToList();
            static TextBlock Text(Button b) => b.GetVisualDescendants().OfType<TextBlock>().Single(t => t.IsEffectivelyVisible);
            foreach (var (step, check) in new[] { (StudioStep.Pick, false), (StudioStep.Check, false), (StudioStep.Save, false), (StudioStep.Save, true) })
            {
                if (check)
                {
                    vm.Step = StudioStep.Check;
                    vm.Selected = vm.Queue[0];
                    vm.AcceptAndNextCommand.Execute(null);
                }
                vm.Step = step;
                Settle(win);
                var back = Named(panel, "StudioBackButton");
                var next = Named(panel, "StudioNextButton");
                Assert.Same(vm.BackCommand, back.Command);
                Assert.Same(vm.NextCommand, next.Command);
                Assert.Equal(step != StudioStep.Pick, back.IsEffectivelyVisible);
                Assert.Contains("accent-btn", next.Classes);
                Assert.DoesNotContain("pill-outline", next.Classes);
                Assert.Equal(vm.NextName, AutomationProperties.GetName(next));
                Assert.Equal(vm.NextText, Text(next).Text);
                var n = next.TranslatePoint(default, panel)!.Value;
                Assert.True(n.X + next.Bounds.Width > panel.Bounds.Width - 40, $"{step}: next {n}");
                if (step == StudioStep.Save)
                {
                    // "Save 1 song" (or the greyed "Save"): the words alone.
                    Assert.Equal(check ? L("LyricsStudio.SaveOneSong") : L("LyricsStudio.StepSave"), Text(next).Text);
                    Assert.Equal(check, next.IsEnabled);
                    Assert.Empty(Icons(next));
                }
                else
                {
                    Assert.Equal(L("LyricsStudio.Next"), Text(next).Text);
                    Assert.True(next.IsEnabled);
                    // The arrow after the word, the same size and stroke as Back's.
                    var arrow = Assert.Single(Icons(next));
                    Assert.True(arrow.TranslatePoint(default, next)!.Value.X > Text(next).TranslatePoint(default, next)!.Value.X);
                    Assert.Equal((15d, 15d, 2d), (arrow.Width, arrow.Height, arrow.StrokeThickness));
                }
                if (step == StudioStep.Pick) continue;
                Assert.Contains("accent-btn", back.Classes);
                Assert.DoesNotContain("pill-outline", back.Classes);
                Assert.True(back.IsEnabled);
                var backArrow = Assert.Single(Icons(back));
                Assert.True(backArrow.TranslatePoint(default, back)!.Value.X < Text(back).TranslatePoint(default, back)!.Value.X);
                var b = back.TranslatePoint(default, panel)!.Value;
                Assert.True(b.X < 40, $"{step}: back {b}");
                Assert.Equal(b.Y, n.Y, 1);
                Assert.Equal(back.Bounds.Height, next.Bounds.Height, 1);
            }
        }
        finally { win.Close(); }
    }

    /// <summary>Owner 12-17 evening: the per-song pop-up had a Done at the bottom right doing what its round X does.
    /// Saved, nothing left to check: no button at the right of the footer, the X closes it.</summary>
    [AvaloniaFact]
    public void ThePerSongPopUp_NothingLeftToSave_HasNoDone_ItsXCloses()
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var vm = Studio(new[] { Song("One", Lrc()) });
        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = true };
        var win = Show(panel, 1000, 720);
        try
        {
            vm.Step = StudioStep.Save;
            Settle(win);
            Assert.True(vm.SaveStepDone);
            var visible = panel.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToList();
            Assert.DoesNotContain(visible, b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == Localization.Loc.T("Common.Done")));
            Assert.False(Named(panel, "StudioNextButton").IsEffectivelyVisible);
            var close = Assert.Single(visible, b => ReferenceEquals(b.Command, vm.CloseCommand));
            Assert.Contains("dialog-close", close.Classes);
        }
        finally { win.Close(); }
    }

    /// <summary>One look (owner 12-17): every pill button of the Studio 34 high, 13 px, Inter SemiBold, whether its
    /// Content is a string or a TextBlock; the grey or the accent fill.</summary>
    [AvaloniaFact]
    public void EveryPillButton_IsOneHeight_OneFont_WhateverItsContent()
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = Studio(new[] { Song("One", Lrc()), Song("Two") }, player: player);
        vm.UpdateLivePreview = (_, _) => { };
        var page = new LyricsStudioPageViewModel(new FakeLibraryService(), () => false, _ => vm) { Studio = vm };
        var view = new LyricsStudioView { DataContext = page };
        var win = Show(view, 1400, 900);
        try
        {
            var seen = 0;
            void Check()
            {
                Settle(win, 120);
                foreach (var b in view.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("studio-btn")))
                {
                    Assert.True(Math.Abs(b.Bounds.Height - 34) < 0.5, $"{b.Name ?? b.Classes.FirstOrDefault()} is {b.Bounds.Height} high");
                    Assert.Equal(13, b.FontSize);
                    Assert.Equal(FontWeight.SemiBold, b.FontWeight);
                    var texts = b.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text)).ToList();
                    foreach (var t in texts)
                        Assert.Contains("Inter SemiBold", t.FontFamily.ToString());
                    Assert.True(b.Classes.Contains("pill-outline") || b.Classes.Contains("accent-btn") || b.Classes.Contains("studio-options")
                        || b.Classes.Contains("step-song-menu") || b.Classes.Contains("studio-tap-btn"),
                        $"{b.Name}: neither the grey nor the accent pill");
                    seen++;
                }
            }
            foreach (var step in new[] { StudioStep.Pick, StudioStep.Check, StudioStep.Save })
            {
                vm.Step = step;
                if (step == StudioStep.Check) vm.Selected = vm.Queue[0];
                Check();
                if (step == StudioStep.Check)
                {
                    vm.Selected = vm.Queue[1];
                    Check();
                }
            }
            // The Add songs tab: the coverage card's and the picker's buttons (a string Content among them).
            vm.Step = StudioStep.Pick;
            Settle(win);
            view.GetVisualDescendants().OfType<RadioButton>().Single(r => r.Name == "AddTab").IsChecked = true;
            Check();
            Assert.True(seen > 12, $"only {seen} buttons seen");
        }
        finally { win.Close(); }
    }

    /// <summary>The strip draws once per change of a song's state or of the song on screen, never for a run's
    /// progress; 400 songs fit (a window around the current one) and a click opens that song.</summary>
    [AvaloniaFact]
    public void TheStrip_IsCheap_FitsManySongs_AndAClickOpensTheSong()
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var tracks = Enumerable.Range(0, 400).Select(i => new Track { Title = $"Song {i}", Artist = "A", FilePath = Path.Combine(_root, $"s{i}.mp3"), Duration = TimeSpan.FromMinutes(3) }).ToList();
        var vm = Studio(tracks);
        vm.GoToCheckCommand.Execute(null);
        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = false };
        var win = Show(panel, 1400, 900);
        try
        {
            var strip = panel.GetVisualDescendants().OfType<StudioSongStrip>().Single();
            Assert.True(strip.IsEffectivelyVisible);
            var (start, count, pitch, _) = strip.Layout(strip.Bounds.Width);
            Assert.True(count < 400 && pitch >= StudioSongStrip.MinPitch - 0.01, $"{count} songs at {pitch:0.0} px");
            Assert.Equal(0, start);

            var before = strip.InvalidateCount;
            vm.Queue[0].Progress = 0.5;
            vm.Queue[0].ProgressText = "50%";
            vm.Queue[0].StatusText = "Listening · 50%";
            Settle(win);
            Assert.Equal(before, strip.InvalidateCount);
            vm.Queue[3].Status = Status.Skipped;
            Assert.Equal(before + 1, strip.InvalidateCount);

            // A click on the 11th segment opens the 11th song.
            var at = strip.TranslatePoint(new Point(pitch * 10 + pitch / 2, strip.Bounds.Height / 2), win)!.Value;
            win.MouseDown(at, MouseButton.Left);
            win.MouseUp(at, MouseButton.Left);
            Settle(win);
            Assert.Same(vm.Queue[10], vm.Selected);

            // Far down the list, the window follows the song on screen.
            vm.Selected = vm.Queue[300];
            Settle(win);
            (start, count, _, _) = strip.Layout(strip.Bounds.Width);
            Assert.InRange(300, start, start + count - 1);

            // 40 songs: every one drawn.
            var few = Studio(tracks.Take(40).ToList());
            few.GoToCheckCommand.Execute(null);
            panel.DataContext = few;
            Settle(win);
            Assert.Equal(40, strip.Layout(strip.Bounds.Width).Count);
        }
        finally { win.Close(); }
    }

    /// <summary>At the smallest window (780 wide: about 700 for the page) and in long languages nothing of
    /// the footer leaves the panel and the footer stays above the floating player's room.</summary>
    [AvaloniaTheory]
    [InlineData("en", 700, 560)]
    [InlineData("de", 700, 700)]
    [InlineData("ru", 700, 700)]
    [InlineData("fr", 700, 700)]
    [InlineData("de", 1500, 900)]
    public void Narrow_AndLongLanguages_NothingLeavesThePanel(string culture, double width, double height)
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        Localization.Loc.Instance.SetCulture(culture);
        try
        {
            var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
            var vm = Studio(new[] { Song("A Very Long Title That Has To Trim Before The Badge Somewhere Far Away", Lrc(), explicitSong: true), Song("Two"), Song("Three", Lrc(words: true)) },
                player: player, wordTimings: true);
            vm.UpdateLivePreview = (_, _) => { };
            var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = false };
            var win = Show(panel, width, height);
            try
            {
                foreach (var (step, song) in new[] { (StudioStep.Pick, 0), (StudioStep.Check, 0), (StudioStep.Check, 1), (StudioStep.Check, 2), (StudioStep.Save, 0) })
                {
                    vm.Step = step;
                    if (step == StudioStep.Check) vm.Selected = vm.Queue[song];
                    if (step == StudioStep.Check && song == 2) vm.SelectLine(vm.ReviewLines[1]);
                    Settle(win, 120);
                    var bounds = new Rect(panel.Bounds.Size);
                    foreach (var b in panel.GetVisualDescendants().OfType<Control>().Where(c => c is Button or StudioSongStrip && c.IsEffectivelyVisible && c.Bounds.Width > 0))
                    {
                        if (b.GetVisualAncestors().OfType<ScrollViewer>().Any()) continue;
                        if (b.TranslatePoint(new Point(0, 0), panel) is not { } at) continue;
                        var r = new Rect(at, b.Bounds.Size);
                        Assert.True(r.Left >= -0.5 && r.Right <= bounds.Right + 0.5 && r.Bottom <= bounds.Bottom + 0.5,
                            $"{culture} {step}/{song} at {width}x{height}: {b.GetType().Name} {b.Name} {r} outside {bounds}");
                    }
                    // The song's head stays one row (narrow: Skip song as its icon), and the lyrics keep room.
                    if (step == StudioStep.Check)
                    {
                        var head = panel.GetVisualDescendants().OfType<Grid>().Single(g => g.Classes.Contains("song-head"));
                        var actions = head.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Classes.Contains("song-actions"));
                        Assert.True(actions.TranslatePoint(default, head)!.Value.Y < 20, $"{culture} {step}/{song}: the song's buttons wrapped under its title");
                        if (vm.HasReview && height >= 700)
                        {
                            var lyrics = panel.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "ReviewScroller");
                            Assert.True(lyrics.Bounds.Height >= 60, $"{culture} {step}/{song}: {lyrics.Bounds.Height:0} px for the lyrics");
                        }
                    }
                    // The footer's buttons never overlap its text.
                    var back = Named(panel, "StudioBackButton");
                    var next = Named(panel, "StudioNextButton");
                    var text = panel.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "StudioFooterText");
                    var tx = text.TranslatePoint(default, panel)!.Value.X;
                    Assert.Equal(step != StudioStep.Pick, back.IsEffectivelyVisible);
                    if (back.IsEffectivelyVisible)
                        Assert.True(back.TranslatePoint(default, panel)!.Value.X + back.Bounds.Width <= tx + 0.5, $"{culture} {step}: Back over the status");
                    Assert.True(tx + text.Bounds.Width <= next.TranslatePoint(default, panel)!.Value.X + 0.5, $"{culture} {step}: the status under Next");
                }
            }
            finally { win.Close(); }
        }
        finally { Localization.Loc.Instance.SetCulture("en"); }
    }

    // ── A run over lines the song had: they stay on screen (owner 12-17) ──

    private static List<string> Texts(LyricsStudioViewModel vm) => vm.ReviewLines.Select(l => l.Text).ToList();

    [AvaloniaTheory]
    [InlineData(false)] // stopped
    [InlineData(true)]  // failed
    public async Task TimeEveryWord_KeepsTheLinesOnScreen_ReadOnly_AndStoppedOrFailed_BringsThemBackAsTheyWere(bool fail)
    {
        var engine = new Engine(_root) { Gate = new TaskCompletionSource(), Fail = fail };
        var vm = Studio(new[] { Song("One", Lrc()) }, engine, wordTimings: true);
        vm.GoToCheckCommand.Execute(null);
        vm.ReviewLines[1].Text = "Every window knows my name";
        vm.ReviewLines[3].Shift(TimeSpan.FromMilliseconds(300));
        var before = Texts(vm);
        var starts = vm.ReviewLines.Select(l => l.Start).ToList();
        Assert.False(vm.IsReviewFrozen);

        var run = vm.TimeEveryWordCommand.ExecuteAsync(null);
        await Until(() => vm.Selected!.Status == Status.Working, "the song runs");
        // The lines it started from, edits included, read only; the card times; no stage view.
        Assert.True(vm.IsReviewFrozen);
        Assert.True(vm.ShowLines);
        Assert.False(vm.ShowStageView);
        Assert.False(vm.IsComposing);
        Assert.Equal(before, Texts(vm));
        Assert.Equal(WordCardState.Timing, vm.WordCard);
        Assert.False(vm.CanSave);
        // Nothing edits them while the run goes.
        vm.NudgeEarlierCommand.Execute(null);
        vm.SelectLine(vm.ReviewLines[2]);
        Assert.False(vm.NudgeSelectionBy(TimeSpan.FromMilliseconds(100)));
        Assert.Equal(starts, vm.ReviewLines.Select(l => l.Start).ToList());

        if (fail) engine.Gate.SetResult();
        else vm.StopCommand.Execute(null);
        await run;

        // Back exactly as they were, edits included, editable again.
        Assert.False(vm.IsReviewFrozen);
        Assert.Equal(Status.Loaded, vm.Selected!.Status);
        Assert.Equal(before, Texts(vm));
        Assert.Equal(starts, vm.ReviewLines.Select(l => l.Start).ToList());
        Assert.True(vm.CanSave);
        Assert.Equal(WordCardState.LineTimes, vm.WordCard);
    }

    [AvaloniaFact]
    public async Task TheTimedLines_ReplaceTheKeptOnes_WhenTheResultLands()
    {
        var engine = new Engine(_root) { Gate = new TaskCompletionSource() };
        var vm = Studio(new[] { Song("One", Lrc()) }, engine, wordTimings: true);
        vm.GoToCheckCommand.Execute(null);
        var run = vm.TimeEveryWordCommand.ExecuteAsync(null);
        await Until(() => vm.IsReviewFrozen, "frozen");
        Assert.All(vm.ReviewLines, l => Assert.False(l.HasWordTimings));
        engine.Gate.SetResult();
        await run;
        Assert.False(vm.IsReviewFrozen);
        Assert.Equal(Status.Ready, vm.Selected!.Status);
        Assert.All(vm.ReviewLines, l => Assert.True(l.HasWordTimings));
        Assert.Equal(WordCardState.AllWords, vm.WordCard);
    }

    [AvaloniaFact]
    public async Task ASongWithNoLines_KeepsTheStageView()
    {
        var engine = new Engine(_root) { Gate = new TaskCompletionSource() };
        var vm = Studio(new[] { Song("No lyrics") }, engine);
        vm.Step = StudioStep.Pick;
        var run = vm.TimeAllCommand.ExecuteAsync(null);
        await Until(() => vm.Selected is { Status: Status.Working }, "the song runs");
        Assert.False(vm.IsReviewFrozen);
        Assert.True(vm.ShowStageView);
        Assert.Empty(vm.ReviewLines);
        engine.Gate.SetResult();
        await run;
    }

    /// <summary>On screen: the kept lines stay where they were scrolled, take no clicks, the nudge bar and the
    /// shift go, the stages are in the card; the timed lines land at the same scroll position.</summary>
    [AvaloniaFact]
    public async Task TheKeptLines_StayWhereTheyWereScrolled_AndTheResultLandsThere()
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var engine = new Engine(_root) { Gate = new TaskCompletionSource() };
        var vm = Studio(new[] { Song("One", Lrc(count: 30)) }, engine, wordTimings: true);
        vm.GoToCheckCommand.Execute(null);
        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = false };
        var win = Show(panel, 1400, 640);
        try
        {
            var scroller = panel.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "ReviewScroller");
            Assert.True(scroller.Extent.Height > scroller.Viewport.Height + 40, $"nothing to scroll ({scroller.Extent.Height} in {scroller.Viewport.Height})");
            scroller.Offset = new Vector(0, 40);
            Settle(win);
            var offset = scroller.Offset.Y;
            Assert.True(offset > 0);

            var run = vm.TimeEveryWordCommand.ExecuteAsync(null);
            await Until(() => vm.Selected!.Status == Status.Working, "the song runs");
            Settle(win);
            var rows = panel.GetVisualDescendants().OfType<KeptRowsItemsControl>().Single();
            Assert.True(rows.IsEffectivelyVisible);
            Assert.Contains("frozen", rows.Classes);
            Assert.False(rows.IsHitTestVisible);
            Assert.True(rows.Opacity < 0.6);
            Assert.Equal(offset, scroller.Offset.Y, 1);
            Assert.False(panel.GetVisualDescendants().OfType<Grid>().Single(g => g.Classes.Contains("review-nudge")).IsEffectivelyVisible);
            Assert.DoesNotContain(panel.GetVisualDescendants().OfType<Border>(), b => b.Classes.Contains("nudge-pill") && b.IsEffectivelyVisible);
            var card = panel.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("word-card"));
            Assert.True(card.GetVisualDescendants().OfType<Panel>().Single(i => i.Classes.Contains("word-stages")).IsEffectivelyVisible);
            Assert.Equal(3, card.GetVisualDescendants().OfType<Border>().Count(b => b.Classes.Contains("stage-step") && b.IsEffectivelyVisible));
            Assert.Contains(card.GetVisualDescendants().OfType<Button>(), b => ReferenceEquals(b.Command, vm.StopCommand) && b.IsEffectivelyVisible);

            engine.Gate.SetResult();
            await run;
            Settle(win);
            Assert.DoesNotContain("frozen", rows.Classes);
            Assert.True(rows.IsHitTestVisible);
            Assert.Equal(offset, scroller.Offset.Y, 1);
        }
        finally { win.Close(); }
    }

    // ── A low window (owner 12-17): at least four lines ──

    /// <summary>Step 2 at 780 x 500 and 780 x 600 (the page is the window less the rail, 74 px, and a 32 px
    /// title bar): at least four whole lines show, the footer is on screen, nothing overlaps.</summary>
    [AvaloniaTheory]
    [InlineData(500, false)]
    [InlineData(600, false)]
    [InlineData(500, true)]
    [InlineData(600, true)]
    public void ALowWindow_ShowsAtLeastFourLines(double windowHeight, bool light)
    {
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = Studio(new[] { Song("A Very Long Title That Has To Trim Before The Badge Somewhere", Lrc(count: 12), explicitSong: true), Song("Two") },
            player: player, wordTimings: true);
        vm.UpdateLivePreview = (_, _) => { };
        var page = new LyricsStudioPageViewModel(new FakeLibraryService(), () => true, _ => vm) { Studio = vm };
        var view = new LyricsStudioView { DataContext = page };
        var win = Show(view, 780 - 74, windowHeight - 32, light ? ThemeVariant.Light : ThemeVariant.Dark);
        try
        {
            vm.GoToCheckCommand.Execute(null);
            Settle(win, 150);
            var panel = view.GetVisualDescendants().OfType<LyricsStudioPanel>().Single();
            var scroller = panel.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Name == "ReviewScroller");
            int WholeLines() => panel.GetVisualDescendants().OfType<Border>()
                .Where(b => b.Classes.Contains("review-line") && b.IsEffectivelyVisible)
                .Select(b => new Rect(b.TranslatePoint(default, scroller)!.Value, b.Bounds.Size))
                .Count(r => r.Top >= -0.5 && r.Bottom <= scroller.Viewport.Height + 0.5);
            string Where(Control c) => $"{c.GetType().Name}.{string.Join(".", c.Classes)}#{c.Name}:{c.TranslatePoint(default, view)!.Value.Y:0}+{c.Bounds.Height:0}";
            var layout = string.Join(" | ", panel.GetVisualDescendants().OfType<Control>()
                .Where(c => c.IsEffectivelyVisible && (c.Name is "StepBar" or "SongStripRow" or "ReviewScroller" or "WordCard" || c.Classes.Contains("song-head") || c.Classes.Contains("studio-footer") || c.Classes.Contains("song-card") || c.Classes.Contains("review-top")))
                .Select(Where));
            Assert.True(WholeLines() >= 4, $"{WholeLines()} whole lines in a {scroller.Viewport.Height:0} px list at 780 x {windowHeight}: {layout}");

            // The footer whole and on screen, above the floating player's room; nothing of the card over the list.
            var footer = panel.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("studio-footer"));
            var f = new Rect(footer.TranslatePoint(default, view)!.Value, footer.Bounds.Size);
            Assert.True(f.Bottom <= view.Bounds.Height - 96 + 0.5, $"footer {f} in {view.Bounds.Height}");
            Assert.True(footer.Bounds.Height >= 40);
            var card = panel.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("word-card"));
            Assert.True(card.TranslatePoint(new Point(0, card.Bounds.Height), view)!.Value.Y <= scroller.TranslatePoint(default, view)!.Value.Y + 0.5);
            foreach (var b in panel.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Bounds.Width > 0
                         && !b.GetVisualAncestors().OfType<ScrollViewer>().Any()))
            {
                var r = new Rect(b.TranslatePoint(default, panel)!.Value, b.Bounds.Size);
                Assert.True(r.Left >= -0.5 && r.Right <= panel.Bounds.Width + 0.5 && r.Bottom <= panel.Bounds.Height + 0.5, $"{b.Name} {r} outside {panel.Bounds}");
            }
            // Picking a line brings the nudge bar back (fewer lines then, never under the card).
            vm.SelectLine(vm.ReviewLines[1]);
            Settle(win, 120);
            Assert.True(panel.GetVisualDescendants().OfType<Grid>().Single(g => g.Classes.Contains("review-nudge")).IsEffectivelyVisible);
            Assert.True(WholeLines() >= 2, $"{WholeLines()} whole lines with the nudge bar");
        }
        finally { win.Close(); }
    }

    // ── Pictures ─────────────────────────────────────────────────────────

    /// <summary>Owner 12-18: the footer on each step (Next →, the red Back from step 2, Save text only) in
    /// English, German and Persian. NOCTIS_TEST_SKIA=1 + NOCTIS_STUDIO_FOOTER_SHOTS_DIR.</summary>
    [AvaloniaFact]
    public void Footer1218_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_STUDIO_FOOTER_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        foreach (var culture in new[] { "en", "de", "fa" })
        {
            Localization.Loc.Instance.SetCulture(culture);
            try
            {
                foreach (var step in new[] { StudioStep.Pick, StudioStep.Check, StudioStep.Save })
                {
                    var vm = Studio(new[] { Song("GOOBA", Lrc(), artist: "6ix9ine"), Song("Bloody Blade", Lrc(), artist: "Juice WRLD"), Song("Ditto", artist: "NewJeans") });
                    vm.UpdateLivePreview = (_, _) => { };
                    AccentTestHarness.WithAccent("#E74856", ThemeVariant.Dark, () =>
                    {
                        var panel = new LyricsStudioPanel { DataContext = vm, ShowHeader = false };
                        var win = new Window
                        {
                            Width = 1000, Height = 640, Content = panel, RequestedThemeVariant = ThemeVariant.Dark,
                            Background = new SolidColorBrush(Color.Parse("#141414")),
                        };
                        win.Show();
                        try
                        {
                            Settle(win, 200);
                            if (step != StudioStep.Pick)
                            {
                                vm.Step = StudioStep.Check;
                                vm.Selected = vm.Queue[0];
                                if (step == StudioStep.Save) vm.AcceptAndNextCommand.Execute(null);
                            }
                            vm.Step = step;
                            Settle(win, 600);
                            win.CaptureRenderedFrame()!.Save(Path.Combine(dir, $"footer-{culture}-{step.ToString().ToLowerInvariant()}.png"));
                        }
                        finally { win.Close(); }
                    });
                }
            }
            finally { Localization.Loc.Instance.SetCulture("en"); }
        }
    }

    [AvaloniaFact]
    public async Task DesignA_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_STUDIO_A_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        LyricsStudioPageShotsHelpers.EnsureAppStyles();
        var only = Environment.GetEnvironmentVariable("NOCTIS_STUDIO_A_SCENES")?.Split(',', StringSplitOptions.RemoveEmptyEntries);

        // 1600 and 780 windows: the page is the window less the sidebar rail (~74 px).
        foreach (var light in new[] { false, true })
        foreach (var window in new[] { 1600, 780 })
        foreach (var scene in new[] { "pick", "pick-add", "check-lines", "check-words", "timing", "compose", "failed", "checked", "save", "save-failed", "strip40", "strip400", "de", "ru", "fr", "dialog", "low500", "low600", "timing-low" })
        {
            if (only is not null && !only.Contains(scene)) continue;
            if (scene is "de" or "ru" or "fr" or "strip400" && light) continue;
            if (scene is "dialog" && window != 1600) continue;
            var theme = light ? ThemeVariant.Light : ThemeVariant.Dark;
            var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
            var lyrics = new LyricsViewModel(player, new StubLrcLib(), new StubNetEase(), new StubMetadata(), new TestPersistenceService(), new FakeLibraryService());
            var engine = new Engine(_root) { Gate = scene is "timing" or "timing-low" ? new TaskCompletionSource() : null };
            if (scene is "de" or "ru" or "fr") Localization.Loc.Instance.SetCulture(scene);
            var tracks = new List<Track>
            {
                Song("GOOBA", Lrc(), explicitSong: true, artist: "6ix9ine"), Song("Bloody Blade", Lrc(words: true), artist: "Juice WRLD"),
                Song("Janice STFU", Lrc(), explicitSong: true), Song("30 HRS FREESTYLE", artist: "Juice WRLD"),
                Song("Skate (A Very Long Title That Has To Trim Before The Badge)", Lrc(), artist: "Bruno Mars, Anderson .Paak, Silk Sonic"),
                Song("Style", artist: "Taylor Swift"), Song("Into It", Lrc(), artist: "Chase Atlantic"), Song("Ditto", artist: "NewJeans"),
            };
            if (scene is "strip40" or "strip400")
                for (var i = tracks.Count; i < (scene == "strip40" ? 40 : 400); i++) tracks.Add(Song($"Song {i + 1}", i % 3 == 0 ? Lrc() : null, artist: "Various"));
            var library = new FakeLibraryService();
            library.TrackList.AddRange(tracks);
            var vm = Studio(tracks, engine, player, wordTimings: true, library: library);
            vm.ShowOnLyricsPage = (_, _) => Task.CompletedTask;
            var page = new LyricsStudioPageViewModel(library, () => true, _ => vm)
            {
                Counts = SettingsViewModel.BuildLyricsStudioCounts(Enumerable.Repeat(LyricsFormat.Elrc, 1010).Concat(Enumerable.Repeat(LyricsFormat.Lrc, 818))
                    .Concat(Enumerable.Repeat(LyricsFormat.Plain, 1395)).Concat(Enumerable.Repeat(LyricsFormat.None, 1589)).ToList()),
                Studio = vm,
            };
            await AccentTestHarnessAsync("#E74856", theme, async () =>
            {
                Control content = scene == "dialog"
                    ? new LyricsStudioPanel { DataContext = vm, ShowHeader = true, PreviewLyrics = lyrics }
                    : new LyricsStudioView { DataContext = page };
                var width = scene == "dialog" ? 1000 : window - 74;
                // Low scenes: the window's height less a 32 px system title bar.
                var height = scene == "dialog" ? 720 : scene is "low500" or "timing-low" ? 468 : scene == "low600" ? 568 : window == 780 ? 820 : 1000;
                var win = new Window
                {
                    Width = width, Height = height, Content = content, RequestedThemeVariant = theme,
                    Background = new SolidColorBrush(Color.Parse(light ? "#F4F4F6" : "#141414")),
                };
                win.Show();
                try
                {
                    Settle(win, 200);
                    if (content is LyricsStudioView)
                        foreach (var p in content.GetVisualDescendants().OfType<LyricsStudioPanel>()) p.PreviewLyrics = lyrics;
                    void Open(int i)
                    {
                        vm.Step = StudioStep.Check;
                        vm.Selected = vm.Queue[i];
                        player.CurrentTrack = vm.Selected!.Track;
                        lyrics.EnsureLyricsForCurrentTrack();
                    }
                    switch (scene)
                    {
                        case "pick-add":
                            content.GetVisualDescendants().OfType<RadioButton>().Single(r => r.Name == "AddTab").IsChecked = true;
                            break;
                        case "check-lines" or "de" or "ru" or "fr" or "dialog" or "low500" or "low600":
                            Open(2);
                            if (scene is not ("low500" or "low600")) vm.SelectLine(vm.ReviewLines[2]);
                            break;
                        case "check-words":
                            Open(1);
                            vm.SelectLine(vm.ReviewLines[2]);
                            vm.ToggleWordsCommand.Execute(vm.ReviewLines[2]);
                            break;
                        case "timing" or "timing-low":
                            Open(2);
                            _ = vm.TimeEveryWordCommand.ExecuteAsync(null);
                            await Until(() => vm.Selected!.Status == Status.Working, "timing");
                            vm.Tick();
                            break;
                        case "compose":
                            Open(3);
                            break;
                        case "failed":
                            vm.Queue[5].Status = Status.Failed;
                            vm.Queue[5].StatusText = "Couldn't decode the audio: ffmpeg exited with code 1";
                            Open(5);
                            break;
                        case "checked":
                            Open(0);
                            vm.AcceptAndNextCommand.Execute(null);
                            vm.AcceptAndNextCommand.Execute(null);
                            break;
                        case "strip40" or "strip400":
                            Open(0);
                            for (var i = 0; i < 6; i++) vm.AcceptAndNextCommand.Execute(null);
                            vm.SkipSongCommand.Execute(null);
                            vm.Queue[9].Status = Status.Failed;
                            vm.Queue[12].Status = Status.NeedsLyrics;
                            break;
                        case "save" or "save-failed":
                            Open(0);
                            vm.AcceptAndNextCommand.Execute(null);
                            vm.AcceptAndNextCommand.Execute(null);
                            vm.SkipSongCommand.Execute(null);
                            vm.Queue[5].Status = Status.Failed;
                            vm.Queue[5].StatusText = "Couldn't decode the audio: ffmpeg exited with code 1";
                            vm.Step = StudioStep.Save;
                            if (scene == "save-failed")
                            {
                                var lrc = Path.ChangeExtension(vm.Queue[1].Track.FilePath!, ".lrc");
                                vm.WordTimings = false;
                                if (File.Exists(lrc)) File.Delete(lrc);
                                Directory.CreateDirectory(lrc);
                                await vm.NextCommand.ExecuteAsync(null);
                            }
                            break;
                    }
                    Settle(win, 900);
                    var name = $"{(light ? "light" : "dark")}-{scene}-{(scene == "dialog" ? 1000 : window)}.png";
                    win.CaptureRenderedFrame()!.Save(Path.Combine(dir, name));
                }
                finally
                {
                    if (engine.Gate is { Task.IsCompleted: false } g) { vm.StopCommand.Execute(null); g.TrySetResult(); }
                    if (scene is "de" or "ru" or "fr") Localization.Loc.Instance.SetCulture("en");
                    win.Close();
                }
            });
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
        /// <summary>The run fails once the gate opens.</summary>
        public bool Fail { get; set; }
        private int _runs;
        public int Runs => _runs;

        public bool HasFfmpeg => true;
        public WhisperModelManager Models { get; } = installed ? StudioTestModel.Installed(root) : new WhisperModelManager(Path.Combine(root, "nomodel"));
        public IDisposable OpenSession(WhisperModelSize model) => new Handle();

        public async Task<LyricsStudioResult> ProcessAsync(Track track, LyricsStudioOptions options, IProgress<LyricsStudioProgress>? progress, CancellationToken ct)
        {
            progress?.Report(new LyricsStudioProgress(LyricsStudioStage.Listening, 0.4));
            if (Gate is { } gate) await gate.Task.WaitAsync(ct);
            Interlocked.Increment(ref _runs);
            if (Fail) throw new InvalidOperationException("Couldn't decode the audio");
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
