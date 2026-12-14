using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Mobile.Services;
using Noctis.Mobile.ViewModels;
using Noctis.Mobile.Views;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Phone lyrics, the line glide on the compositor (LyricsPage.StartCompositorGlide): the scroll
/// offset jumps to the target at once and the render thread plays the motion back on the
/// list's composition Translation, so the UI thread does no per-frame work. What the user sees
/// and touches must still be the glide: the lines stand where they stood when it starts, move
/// on the line curve, land on the anchor, and a tap during the glide seeks to the line under
/// the finger (Avalonia hit-tests the compositor's last frame).
/// </summary>
public class MobileLyricsCompositorGlideTests
{
    private readonly ITestOutputHelper _o;
    public MobileLyricsCompositorGlideTests(ITestOutputHelper o) => _o = o;

    private sealed class NoPicker : IFolderPicker
    {
        public Task<string?> PickFolderAsync() => Task.FromResult<string?>(null);
    }

    private sealed record Rig(ShellViewModel Shell, FakeAudioPlayer Player, Window Window, LyricsPage Page,
        ScrollViewer Scroll, ItemsControl List);

    private static async Task<Rig> Open(string? sidecar = null, string extension = ".lrc")
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        var library = new FakeLibraryService();
        var persistence = new PersistenceService(root);
        var player = new FakeAudioPlayer();
        var files = new FakeTrackFiles();
        // Sixty plain lines a second apart, from 0:10 (after the parser's intro line).
        files.Sidecars[extension] = sidecar ?? string.Join('\n', Enumerable.Range(0, 60).Select(i => $"[{(10 + i) / 60:00}:{(10 + i) % 60:00}.00]line {i}"));
        var nowPlaying = new NowPlayingViewModel(player, library, persistence, marshal: a => a());
        var shell = new ShellViewModel(new LibraryViewModel(library, persistence, new NoPicker(), marshal: a => a()), nowPlaying,
            new LyricsPageViewModel(player, nowPlaying, files, persistence, work => Task.FromResult(work())));
        var view = new ShellView { DataContext = shell };
        var window = new Window { Width = 412, Height = 915, Content = view };
        Ticks.Clear();
        window.Show();
        window.UpdateLayout();
        shell.Player.PlayTracks(new[] { new Track { Id = Guid.NewGuid(), Title = "Song", Artist = "T", FilePath = "content://x/1", Duration = TimeSpan.FromSeconds(90) } }, 0);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!shell.Lyrics.HasLyrics && DateTime.UtcNow < deadline) await Task.Delay(10);
        // Paused: only the test moves the lines (no frame loop of the page's own).
        shell.Player.TogglePlayPauseCommand.Execute(null);
        Assert.False(shell.Player.IsPlaying);
        shell.OpenNowPlayingCommand.Execute(null);
        shell.ToggleLyricsCommand.Execute(null);
        window.UpdateLayout();
        var page = view.GetLogicalDescendants().OfType<LyricsPage>().Single();
        page.HideControlsIfPlaying();
        var rig = new Rig(shell, player, window, page, page.FindControl<ScrollViewer>("LyricsScroll")!,
            page.FindControl<ItemsControl>("LyricsList")!);
        Motion.FinishAll();
        Frames(rig, 5);
        window.UpdateLayout();
        page.ScrollToLine(10, animate: false);
        window.UpdateLayout();
        Frames(rig, 10);
        Assert.NotNull(rig.List.ContainerFromIndex(13));
        return rig;
    }

    private static void Frames(Rig rig, int count)
    {
        for (var i = 0; i < count; i++)
        {
            Dispatcher.UIThread.RunJobs();
            var start = LyricsPageViewModel.NowMs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Ticks.Add((start, LyricsPageViewModel.NowMs()));
            Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>Each frame's tick, from its start to its end (<see cref="LyricsPageViewModel.NowMs"/>).
    /// The render thread samples its animations inside the tick, so the frame on screen shows them
    /// as they stood somewhere in it, not at the moment it returned: with real Skia
    /// (NOCTIS_TEST_SKIA=1, drawing on the CPU) a tick of the lyrics took up to ~35 ms here
    /// (12-14, other test runs on the machine), and the lines moved on through it.</summary>
    private static readonly List<(double Start, double End)> Ticks = new();

    /// <summary>How far the lines may have moved on since the frame on screen, on this travel
    /// (at most ~0.4 px/ms), half a pixel of rounding in.</summary>
    private static double SlackSinceLastFrame() => 0.5 + 0.4 * (LyricsPageViewModel.NowMs() - Ticks[^1].Start);

    /// <summary>How far into a compositor animation set off at <paramref name="setAt"/> the frame
    /// on screen is: it started between the change and the end of the first tick after it, and
    /// the screen shows the last tick's sample. The render thread's frame time is not the wall
    /// clock's to the millisecond: with real Skia a line's fade was seen up to ~35 ms further on
    /// than the wall clock allowed (12-14), about the longest tick of such a run, so the range
    /// widens by the longest tick both ways (well under a millisecond with the drawing stubs).</summary>
    private static (double Lo, double Hi) ShownAt(double setAt)
    {
        var first = Ticks.First(t => t.Start >= setAt);
        var last = Ticks[^1];
        var longest = LongestTickSince(setAt);
        return (last.Start - first.End - longest, last.End - setAt + longest);
    }

    /// <summary>The longest frame tick since <paramref name="since"/> (ms).</summary>
    private static double LongestTickSince(double since) => Ticks.Where(t => t.Start >= since).Max(t => t.End - t.Start);

    /// <summary>The glide is still on the compositor, as the test needs it to be at this point.
    /// With real Skia a touch press alone took 150-470 ms here (12-14): when the whole glide
    /// (<see cref="LineMotion.DurationMs"/>) has gone by meanwhile there is no glide left to
    /// test, which is said (a skip), not failed. Over before that, it fails.</summary>
    private static void StillGliding(Rig rig, Stopwatch clock)
    {
        if (rig.Page.IsGlidingOnCompositor) return;
        if (clock.Elapsed.TotalMilliseconds >= LineMotion.DurationMs)
            Assert.Skip($"the glide was over {clock.Elapsed.TotalMilliseconds:0} ms in (frames up to {Ticks.Max(t => t.End - t.Start):0} ms, a touch press slow): nothing left to touch mid-glide");
        Assert.Fail($"the glide stopped {clock.Elapsed.TotalMilliseconds:0} ms in, short of its {LineMotion.DurationMs} ms");
    }

    /// <summary>Runs frames until <paramref name="ms"/> after <paramref name="clock"/> started.</summary>
    private static void RunUntil(Rig rig, Stopwatch clock, double ms)
    {
        while (clock.Elapsed.TotalMilliseconds < ms)
        {
            Frames(rig, 1);
            Thread.Sleep(4);
        }
    }

    private static Control Row(Rig rig, int index) => rig.List.ContainerFromIndex(index)!;

    /// <summary>The middle of line <paramref name="index"/>'s text (its line button) in window
    /// coordinates, as laid out (no composition Translation). Not the row's middle: the button is
    /// as wide as its text, from the left, and with real fonts (NOCTIS_TEST_SKIA=1) "line 12" is
    /// 99 px wide in a 356 px row, so the row's middle hit no line at all (the stub font's
    /// 220 px reached it). Vertically the button sits in the row's middle.</summary>
    private static Point LaidOutCentre(Rig rig, int index)
    {
        var button = LineButton(rig, index);
        return button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), rig.Window)!.Value;
    }

    /// <summary>The middle of line <paramref name="index"/>'s text where the last frame shows it:
    /// laid out, moved by the list's composition Translation (the glide) and by its row's own
    /// (the cascade's lag behind the list, a line below the sung one).</summary>
    private static Point ShownCentre(Rig rig, int index) =>
        LaidOutCentre(rig, index) + new Point(0, ShownTranslationY(rig) + ShownTranslationY(Row(rig, index)));

    /// <summary>The lyric line on screen under <paramref name="at"/> (the compositor's hit test).</summary>
    private static int LineAt(Rig rig, Point at)
    {
        var hit = rig.Window.InputHitTest(at) as Visual;
        var button = hit?.GetSelfAndVisualAncestors().OfType<Button>().FirstOrDefault(b => b.Classes.Contains("lyric-line"));
        return button?.DataContext is LyricLine line ? rig.Shell.Lyrics.Lines.IndexOf(line) : -1;
    }

    [AvaloniaFact]
    public async Task TheGlide_StartsWhereTheLinesStand_MovesOnTheCurve_AndLandsOnTheAnchor()
    {
        var rig = await Open();
        try
        {
            var before12 = LaidOutCentre(rig, 12);
            Assert.Equal(12, LineAt(rig, before12));
            var startOffset = rig.Scroll.Offset.Y;

            var clock = Stopwatch.StartNew();
            var set = LyricsPageViewModel.NowMs();
            rig.Page.ScrollToLine(11, animate: true);
            Assert.True(rig.Page.IsGlidingOnCompositor);
            var target = rig.Scroll.Offset.Y;          // the layout jumped to the target at once...
            var delta = target - startOffset;
            Assert.True(delta > 20, $"a line's travel ({delta:0} px)");
            Frames(rig, 1);
            Assert.Equal(target, rig.Scroll.Offset.Y);
            // ...and the screen did not: line 12 is still under the point it stood on.
            Assert.Equal(12, LineAt(rig, before12));

            // Mid-glide the lines stand on the line curve between the two places, at the frame's
            // moment (ShownAt; a frame of slack for the render thread's start), and the line is
            // hit where it is shown. Not where the wall clock after the frame puts the curve: with
            // real Skia that place fell between two lines once in 20 runs (12-14).
            RunUntil(rig, clock, 120);
            var t = clock.Elapsed.TotalMilliseconds;
            var (lo, hi) = ShownAt(set);
            var shown = ShownTranslationY(rig);
            var now11 = LaidOutCentre(rig, 11) + new Point(0, shown);
            _o.WriteLine($"travel {delta:0} px, at {t:0} ms still {shown:0.0} px to go");
            // The desktop's glide (12-07): a spring picked by the room before the line; these
            // line-timed lines leave no room to measure, so it is the quick one.
            var spring = rig.Page.GlideSpring!.Value;
            Assert.Equal(LineMotion.QuickSpring, spring);
            Assert.InRange(shown, delta * (1 - spring.Step(hi / 1000)) - 0.5,
                delta * (1 - spring.Step(Math.Max(0, lo - 40) / 1000)) + 0.5);
            Assert.InRange(shown, delta * 0.2, delta * 0.8);
            Assert.Equal(11, LineAt(rig, now11));
            Assert.True(rig.Page.IsGlidingOnCompositor);
            Assert.False(rig.Page.IsFrameLoopRunning);   // no UI frames for the glide

            // Landed: the line on the anchor, the glide over, the offset where it was sent.
            RunUntil(rig, clock, LineMotion.DurationMs + 8 * LineMotion.CascadeDelayPerLineMs + 150);
            Assert.False(rig.Page.IsGlidingOnCompositor);
            Assert.Equal(target, rig.Scroll.Offset.Y);
            var row = Row(rig, 11);
            var top = row.TranslatePoint(default, rig.Scroll)!.Value.Y;
            var expected = rig.Scroll.Viewport.Height * LyricsPage.AnchorRatio - row.Bounds.Height / 2;
            Assert.InRange(top, expected - 2, expected + 2);
            Assert.Equal(11, LineAt(rig, LaidOutCentre(rig, 11)));
            Assert.Equal(12, LineAt(rig, LaidOutCentre(rig, 12)));
        }
        finally
        {
            rig.Window.Close();
        }
    }

    /// <summary>A tap mid-glide seeks to the line under the finger (what is on screen, not where
    /// the layout already put it). The finger landing does not stop the glide (beta 5 regression,
    /// 11-23: a touch froze the lines where they stood, for as long as it rested); the lift does,
    /// on the line as shown, so the line Button sees the tap where the finger is and the seek
    /// glides on from there.</summary>
    [AvaloniaFact]
    public async Task ATapDuringTheGlide_SeeksToTheLineUnderTheFinger_AndTheGlideRunsOn()
    {
        var rig = await Open();
        try
        {
            var startOffset = rig.Scroll.Offset.Y;
            var clock = Stopwatch.StartNew();
            rig.Page.ScrollToLine(11, animate: true);
            var delta = rig.Scroll.Offset.Y - startOffset;
            Frames(rig, 1);
            RunUntil(rig, clock, 80);
            // The finger lands on line 13 where it is on screen now, well short of its new place.
            var shown = ShownTranslationY(rig);
            Assert.True(shown > delta * 0.2, $"{shown:0} of {delta:0} px still to go");
            var at = ShownCentre(rig, 13);
            Assert.Equal(13, LineAt(rig, at));
            var finger = rig.Window.TouchBegin(at);
            Frames(rig, 1);
            StillGliding(rig, clock);                       // the finger alone stops nothing
            var before = ShownTranslationY(rig);
            Frames(rig, 2);
            Thread.Sleep(10);
            Frames(rig, 1);
            StillGliding(rig, clock);
            Assert.True(ShownTranslationY(rig) < before);   // still moving
            var underFinger = LaidOutCentre(rig, 13).Y + ShownTranslationY(rig);
            // The line on screen under the finger as it lifts. Line 13 still with the drawing
            // stubs (the lift ~160 ms into the glide). With real Skia on the CPU
            // (NOCTIS_TEST_SKIA=1) the press itself (TouchBegin) took 150-470 ms here (12-14,
            // against 10-70 ms with the stubs; the glide runs on the wall clock), the lift came
            // ~350-460 ms in, and the glide had carried line 13 ~60 px up: line 14 was under the
            // finger, or the gap between two lines.
            var lifted = LineAt(rig, at);
            if (lifted < 0)
                Assert.Skip($"the lift came {clock.Elapsed.TotalMilliseconds:0} ms into the glide (frames of {Ticks.Average(t => t.End - t.Start):0} ms each): "
                    + "it carried the lines on until the finger rested between two, no line to tap");
            Assert.True(lifted >= 13, $"line {lifted} under the finger");
            rig.Window.TouchEnd(finger, at);
            var slack = Math.Max(3, SlackSinceLastFrame());
            Frames(rig, 1);
            Assert.Equal(rig.Shell.Lyrics.Lines[lifted].Timestamp, rig.Player.Seeks.LastOrDefault());
            Assert.False(rig.Shell.Lyrics.IsBrowsing);
            // The lift stopped the glide on the line as shown (the seek's own glide goes on from
            // there): no jump under the finger. The lift falls between two frames, so the lines
            // stop where the glide has them at that moment: at most a frame's motion on from the
            // last frame shown (~3 px at the phone's rate; the hand-over itself is exact,
            // AnInterruptedGlide_...), or the motion since that frame's tick when frames are slower.
            Assert.InRange(LaidOutCentre(rig, 13).Y + ShownTranslationY(rig) - underFinger, -slack, slack);
            Assert.DoesNotContain(":pressed", LineButton(rig, lifted).Classes);   // the Button let go
        }
        finally
        {
            rig.Window.Close();
        }
    }

    /// <summary>A drag mid-glide takes the lines over: the glide stops where they stand once the
    /// finger has moved far enough to scroll, and the list follows the finger from there (the
    /// line under it stays under it), browsing.</summary>
    [AvaloniaFact]
    public async Task ADragDuringTheGlide_StopsItWhereTheLinesStand_AndTheListFollowsTheFinger()
    {
        var rig = await Open();
        try
        {
            var startOffset = rig.Scroll.Offset.Y;
            var clock = Stopwatch.StartNew();
            rig.Page.ScrollToLine(11, animate: true);
            var delta = rig.Scroll.Offset.Y - startOffset;
            Frames(rig, 1);
            RunUntil(rig, clock, 100);
            var at = ShownCentre(rig, 13);
            Assert.Equal(13, LineAt(rig, at));
            var finger = rig.Window.TouchBegin(at);
            Frames(rig, 1);
            StillGliding(rig, clock);
            // Small moves (a shaky tap) do not take over.
            rig.Window.TouchMove(finger, at + new Point(0, 2));
            Frames(rig, 1);
            StillGliding(rig, clock);
            // A real drag does: 60 px down in steps. The glide runs on until the finger has moved
            // far enough for the scroller to start (it then moves the list by the finger's travel
            // past that start distance: 55 px here), and stops on the lines as shown.
            var startLine = LaidOutCentre(rig, 13).Y + ShownTranslationY(rig);
            var dragFrom = LyricsPageViewModel.NowMs();
            for (var y = 10; y <= 60; y += 10)
            {
                rig.Window.TouchMove(finger, at + new Point(0, y));
                Frames(rig, 1);
            }
            Assert.False(rig.Page.IsGlidingOnCompositor);
            Assert.True(rig.Shell.Lyrics.IsBrowsing);
            Assert.Equal(0, ShownTranslationY(rig), 3);
            var moved = LaidOutCentre(rig, 13).Y + ShownTranslationY(rig) - startLine;
            rig.Window.TouchEnd(finger, at + new Point(0, 60));
            Frames(rig, 1);
            _o.WriteLine($"finger moved 60 px: line 13 moved {moved:0.0} px (55 by the scroller, less what the glide still moved it up before the take-over)");
            // No jump at the take-over: the glide's last bit up (a few px at most) and the drag.
            // The frame shown before it is the glide's at its tick, give or take that tick (see
            // ShownAt): up to ~0.4 px/ms of it (one 0.5 px over in 20 runs with real Skia, 12-14).
            Assert.InRange(moved, 55 - 5, 55.5 + 0.4 * LongestTickSince(dragFrom));
            _o.WriteLine($"glide of {delta:0} px taken over by a drag");
        }
        finally
        {
            rig.Window.Close();
        }
    }

    /// <summary>
    /// S23 (11-23, round 4 build): after Lyrics was opened and closed again with its Lyrics
    /// button, Now Playing ran at 1.2-1.4 MB/s and 56% render thread (6% before Lyrics was ever
    /// opened), the stall monitor showing the lyrics' glide, frame loop and keep-alive still
    /// running under it. Closed, the lyrics page does nothing: through line changes no glide
    /// starts, no line's look animates, the frame loop and keep-alive are off; opened again, it
    /// stands on the sung line at once.
    /// </summary>
    [AvaloniaFact]
    public async Task ClosedAgain_TheLyricsDoNothingThroughLineChanges_AndOpenOnTheSungLine()
    {
        var rig = await Open();
        try
        {
            var keepAlive = rig.Page.FindControl<RenderKeepAlive>("KeepAlive")!;
            rig.Shell.Player.TogglePlayPauseCommand.Execute(null);   // playing
            Assert.True(rig.Shell.Player.IsPlaying);
            rig.Player.RaisePositionChanged(TimeSpan.FromSeconds(21.5));
            var clock = Stopwatch.StartNew();
            RunUntil(rig, clock, 300);
            // A glide in flight, then back to Now Playing with the lyrics page's own Lyrics
            // button, as on the phone: the glide ends with the page.
            rig.Page.ScrollToLine(rig.Shell.Lyrics.ScrollLineIndex + 1, animate: true);
            Assert.True(rig.Page.IsGlidingOnCompositor);
            rig.Page.FindControl<Button>("LyricsButton")!.Command!.Execute(null);
            Assert.False(rig.Shell.IsLyricsOpen);
            RunUntil(rig, clock, 1300);                              // the fade out has run
            Motion.FinishAll();
            Frames(rig, 2);
            Assert.False(rig.Page.IsVisible);
            Assert.False(rig.Page.IsGlidingOnCompositor);
            Assert.Equal(0, ShownTranslationY(rig), 3);

            var pulses = keepAlive.Pulses;
            var glides = 0;
            rig.Shell.Lyrics.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(LyricsPageViewModel.ScrollLineIndex) && rig.Page.IsGlidingOnCompositor) glides++;
            };
            var looks = 0;
            foreach (var c in rig.List.GetRealizedContainers())
                c.GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("lyric-line")).PropertyChanged += (_, e) =>
                {
                    if (e.Property == Visual.OpacityProperty || e.Property == Visual.EffectProperty) looks++;
                };
            // Three line changes while closed (a line a second from 0:10).
            for (var s = 22; s <= 24; s++)
            {
                rig.Player.RaisePositionChanged(TimeSpan.FromSeconds(s + 0.5));
                clock.Restart();
                RunUntil(rig, clock, 400);
                Assert.False(rig.Page.IsGlidingOnCompositor);
                Assert.False(rig.Page.IsFrameLoopRunning);
                Assert.False(keepAlive.IsRunning);
            }
            Assert.Equal(0, glides);
            Assert.Equal(pulses, keepAlive.Pulses);
            _o.WriteLine($"closed: {looks} line look changes, {keepAlive.Pulses - pulses} keep-alive pulses");

            // Opened again: on the sung line at once, no glide to it.
            rig.Shell.ToggleLyricsCommand.Execute(null);
            Frames(rig, 3);
            rig.Window.UpdateLayout();
            Frames(rig, 2);
            var sung = rig.Shell.Lyrics.ScrollLineIndex;
            Assert.True(sung >= 13, $"sung line {sung}");
            var row = Row(rig, sung);
            var top = row.TranslatePoint(default, rig.Scroll)!.Value.Y;
            var expected = rig.Scroll.Viewport.Height * LyricsPage.AnchorRatio - row.Bounds.Height / 2;
            Assert.InRange(top, expected - 2, expected + 2);
        }
        finally
        {
            rig.Window.Close();
        }
    }

    /// <summary>A line's button (the visual its opacity and blur are on).</summary>
    private static Button LineButton(Rig rig, int index) =>
        Row(rig, index).GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("lyric-line"));

    /// <summary>The render thread's opacity of a line (what is on screen).</summary>
    private static double ShownOpacity(Rig rig, int index)
    {
        var visual = Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(LineButton(rig, index))!;
        var server = typeof(Avalonia.Rendering.Composition.CompositionVisual)
            .GetProperty("Server", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly)!
            .GetValue(visual)!;
        var serverVisual = typeof(Avalonia.Rendering.Composition.CompositionVisual).Assembly
            .GetType("Avalonia.Rendering.Composition.Server.ServerCompositionVisual")!;
        return (float)serverVisual.GetProperty("Opacity")!.GetValue(server)!;
    }

    /// <summary>
    /// A line's dimming fades on the compositor (LineFade): the line's Opacity changes once, at
    /// once, and the render thread eases what is shown over the old transition's 0.5 s on its
    /// curve. The blur steps through three radii over the old 0.4 s (one effect change each,
    /// then the target) instead of a new effect on every frame. A row shown afresh takes both at once.
    /// </summary>
    [AvaloniaFact]
    public async Task TheLineFade_RunsOnTheCompositor_AndTheBlurSteps()
    {
        var rig = await Open();
        try
        {
            var line = rig.Shell.Lyrics.Lines[14];
            var button = LineButton(rig, 14);
            line.LineOpacity = 0.9;
            line.BlurRadius = 0;
            var settle = Stopwatch.StartNew();
            RunUntil(rig, settle, 700);
            Assert.Equal(0.9, ShownOpacity(rig, 14), 3);
            Assert.Null(button.Effect);

            var opacityChanges = 0;
            var effects = new List<double>();
            button.PropertyChanged += (_, e) =>
            {
                if (e.Property == Visual.OpacityProperty) opacityChanges++;
                else if (e.Property == Visual.EffectProperty) effects.Add((e.NewValue as Avalonia.Media.IBlurEffect)?.Radius ?? 0);
            };
            var clock = Stopwatch.StartNew();
            line.LineOpacity = 0.3;
            line.BlurRadius = 6;
            var set = LyricsPageViewModel.NowMs();
            Assert.Equal(0.3, button.Opacity, 3);                 // the UI side at once
            Frames(rig, 1);
            RunUntil(rig, clock, 250);
            var t = clock.Elapsed.TotalMilliseconds;
            var (lo, hi) = ShownAt(set);
            var shown = ShownOpacity(rig, 14);
            var ease = new Avalonia.Animation.Easings.CubicEaseInOut();
            _o.WriteLine($"at {t:0} ms: shown opacity {shown:0.000}");
            // On the curve at the frame's moment, a frame of slack for the render thread's start.
            Assert.InRange(shown, 0.9 - 0.6 * ease.Ease(Math.Min(1, hi / 500)) - 0.01, 0.9 - 0.6 * ease.Ease(Math.Max(0, (lo - 40) / 500)) + 0.01);
            RunUntil(rig, clock, 650);
            Assert.Equal(0.3, ShownOpacity(rig, 14), 3);
            Assert.Equal(1, opacityChanges);

            _o.WriteLine($"blur radii shown: {string.Join(", ", effects.Select(r => r.ToString("0.0")))}");
            var blurEase = new Avalonia.Animation.Easings.CubicEaseOut();
            // At once, then every 133 ms: the eased radius at the middle of each third, then 6.
            var expected = new[] { 0.5 / 3, 1.5 / 3, 2.5 / 3 }.Select(t => Math.Round(6 * blurEase.Ease(t), 1)).Append(6.0).Distinct();
            Assert.Equal(expected, effects.Select(r => Math.Round(r, 1)));

            // Far away and back: a row handed another line shows that line's look at once.
            rig.Page.ScrollToLine(45, animate: false);
            Frames(rig, 3);
            rig.Page.ScrollToLine(10, animate: false);
            Frames(rig, 2);
            foreach (var i in new[] { 11, 12, 13 })
            {
                var l = rig.Shell.Lyrics.Lines[i];
                Assert.Equal(l.LineOpacity, ShownOpacity(rig, i), 3);
                Assert.Equal(l.BlurRadius, (LineButton(rig, i).Effect as Avalonia.Media.IBlurEffect)?.Radius ?? 0, 1);
            }
        }
        finally
        {
            rig.Window.Close();
        }
    }

    /// <summary>The render thread's Translation of the lyric list (what is on screen).</summary>
    private static double ShownTranslationY(Rig rig) => ShownTranslationY(rig.List);

    /// <summary>The render thread's Translation of <paramref name="control"/>.</summary>
    private static double ShownTranslationY(Visual control)
    {
        var visual = Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(control)!;
        var server = typeof(Avalonia.Rendering.Composition.CompositionVisual)
            .GetProperty("Server", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly)!
            .GetValue(visual)!;
        var serverVisual = typeof(Avalonia.Rendering.Composition.CompositionVisual).Assembly
            .GetType("Avalonia.Rendering.Composition.Server.ServerCompositionVisual")!;
        return ((Vector3D)serverVisual.GetProperty("Translation")!.GetValue(server)!).Y;
    }

    /// <summary>
    /// A glide stopped mid-way (here by browsing) hands over to the scroll offset without a jump,
    /// even when its first frame came late: the glide's clock starts when the compositor's does
    /// (at the commit that carries it), not when it was asked for. Measured on screen: the active
    /// line's place in the frame before the stop and the frame after. Before (11-23) the page's
    /// clock ran up to a frame ahead of the render thread's, a jump of up to ~3 px on the phone.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(12)]
    public async Task AnInterruptedGlide_HandsOverWithoutAJump(int lateMs)
    {
        var rig = await Open();
        try
        {
            var clock = Stopwatch.StartNew();
            rig.Page.ScrollToLine(11, animate: true);
            Assert.True(rig.Page.IsGlidingOnCompositor);
            Thread.Sleep(lateMs);                            // the first frame comes late
            Frames(rig, 1);
            RunUntil(rig, clock, 150 + lateMs);
            Dispatcher.UIThread.RunJobs();
            var tick = LyricsPageViewModel.NowMs();   // before the tick: its frame is sampled inside it
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            // Where the content is shown, as a scroll offset (the layout rounds the list to whole
            // pixels wherever it stops; that is not the hand-over's).
            var target = rig.Scroll.Offset.Y;
            var before = target - ShownTranslationY(rig);
            rig.Page.BeginBrowse();
            var gap = LyricsPageViewModel.NowMs() - tick;
            var after = rig.Scroll.Offset.Y;
            Frames(rig, 2);
            Assert.False(rig.Page.IsGlidingOnCompositor);
            Assert.Equal(0, ShownTranslationY(rig), 6);
            // The stop falls a moment after the last frame shown: the lines may have moved on by
            // the glide's speed over that moment (at most ~0.4 px/ms on this travel). The moment
            // counts from the start of the frame's tick, not its end (Ticks).
            var slack = 0.5 + 0.4 * gap;
            _o.WriteLine($"first frame {lateMs} ms late: shown at {before:0.00} before the stop, {after:0.00} after ({after - before:+0.00;-0.00} px, stop {gap:0.0} ms after the frame)");
            Assert.InRange(after - before, -slack, slack);
        }
        finally
        {
            rig.Window.Close();
        }
    }

    /// <summary>
    /// A line change while the list still glides (fast rap, a tap mid-glide) takes over from what
    /// is on screen: the list where it is shown AND each line below the sung one where its
    /// stagger has it, so nothing jumps (the desktop's LineGlide hand-over). Before (12-14) the
    /// phone stopped the glide first: the list kept its place but every lagging line below
    /// dropped its lag in one frame (a pop of ~10-20 px on a line-sized travel).
    /// </summary>
    [AvaloniaFact]
    public async Task ANewGlideMidGlide_TakesOverTheListAndTheLinesBelow_WithoutAJump()
    {
        var rig = await Open();
        try
        {
            var clock = Stopwatch.StartNew();
            rig.Page.ScrollToLine(11, animate: true);
            Frames(rig, 1);
            RunUntil(rig, clock, 100);
            Dispatcher.UIThread.RunJobs();
            var tick = LyricsPageViewModel.NowMs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            double Shown(int i) => LaidOutCentre(rig, i).Y + ShownTranslationY(rig) + ShownTranslationY(Row(rig, i));
            var lag13 = ShownTranslationY(Row(rig, 13));
            var before12 = Shown(12);
            var before13 = Shown(13);
            if (!rig.Page.IsGlidingOnCompositor) Assert.Skip("the first glide was over before the hand-over (slow frames)");

            rig.Page.ScrollToLine(12, animate: true);          // the next line, mid-glide
            Assert.True(rig.Page.IsGlidingOnCompositor);
            Dispatcher.UIThread.RunJobs();
            var tick2 = LyricsPageViewModel.NowMs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            var after12 = Shown(12);
            var after13 = Shown(13);
            // Between the two frames the lines moved on at the glide's speed (well under 0.6 px/ms).
            var slack = 1 + 0.6 * (tick2 - tick);
            _o.WriteLine($"line 13 lagged {lag13:0.0} px; across the hand-over line 12 moved {after12 - before12:+0.0;-0.0} px, line 13 {after13 - before13:+0.0;-0.0} px ({tick2 - tick:0} ms between the frames)");
            Assert.True(Math.Abs(lag13) > 3, $"line 13 lagged only {lag13:0.0} px: nothing to hand over");
            Assert.InRange(after12 - before12, -slack, slack);
            Assert.InRange(after13 - before13, -slack, slack);

            // And it lands on the new line.
            clock.Restart();
            RunUntil(rig, clock, 1400);
            Assert.False(rig.Page.IsGlidingOnCompositor);
            var row = Row(rig, 12);
            var top = row.TranslatePoint(default, rig.Scroll)!.Value.Y;
            var expected = rig.Scroll.Viewport.Height * LyricsPage.AnchorRatio - row.Bounds.Height / 2;
            Assert.InRange(top, expected - 2, expected + 2);
            Assert.Equal(0, ShownTranslationY(Row(rig, 13)), 3);
        }
        finally
        {
            rig.Window.Close();
        }
    }

    /// <summary>The glide's spring follows the room before the line, as on the desktop (12-07,
    /// Apple Music measured): word-timed lines whose words end long before the next line glide
    /// on the soft base spring; a line that follows closely on the quick one.</summary>
    [AvaloniaFact]
    public async Task TheGlideSpring_FollowsTheRoomBeforeTheLine()
    {
        // Word-timed lines 3 s apart from 0:10, each sung for 0.5 s (2.5 s of room), except
        // line 20, which follows line 19 0.3 s after its last word.
        static string Stamp(double s) => FormattableString.Invariant($"{(int)s / 60:00}:{s % 60:00.00}");
        var elrc = string.Join('\n', Enumerable.Range(0, 60).Select(i =>
        {
            var start = 10 + 3.0 * i - (i == 20 ? 2.2 : 0);
            return $"[{Stamp(start)}]<{Stamp(start)}>line <{Stamp(start + 0.25)}>{i}<{Stamp(start + 0.5)}>";
        }));
        var rig = await Open(elrc, ".elrc");
        try
        {
            var lines = rig.Shell.Lyrics.Lines;
            var room = LyricsTimeline.RoomMs(lines, 11);
            Assert.InRange(room, 2400, 2600);
            rig.Page.ScrollToLine(11, animate: true);
            Assert.Equal(LineMotion.BaseSpring, rig.Page.GlideSpring);

            var close = Enumerable.Range(0, lines.Count).First(i => lines[i].Text?.EndsWith(" 20") == true);
            Assert.InRange(LyricsTimeline.RoomMs(lines, close), 250, 350);
            rig.Page.ScrollToLine(close, animate: true);
            Assert.Equal(LineMotion.QuickSpring, rig.Page.GlideSpring);
        }
        finally
        {
            rig.Window.Close();
        }
    }

    /// <summary>The intro / break dots are the desktop's (82aa0193, #283, #284): they fill one
    /// after another with the gap's progress, and breathe in scale (DotsBreath, shared with the
    /// desktop) only while the line is sung and the song plays; paused they hold their size.
    /// Before (12-14) the phone pulsed their opacity on a style animation whenever the line was
    /// lit, paused or not, and never showed the progress.</summary>
    [AvaloniaFact]
    public async Task TheDots_FillWithTheGap_AndBreatheOnlyWhileTheSongPlays()
    {
        var rig = await Open();
        try
        {
            var intro = rig.Shell.Lyrics.Lines[0];
            Assert.True(intro.IsIntroPlaceholder);
            rig.Page.ScrollToLine(0, animate: false);
            rig.Window.UpdateLayout();
            Frames(rig, 2);
            var dots = Row(rig, 0).GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "IntroDots");
            var ellipses = dots.Children.OfType<Avalonia.Controls.Shapes.Ellipse>().ToList();
            Assert.Equal(3, ellipses.Count);
            Assert.False(DotsBreath.GetIsPlaying(dots));               // Open() paused the song

            intro.IsActive = true;
            intro.InterludeProgress = 0.5;
            Frames(rig, 1);
            Assert.True(DotsBreath.GetIsActive(dots));
            for (var i = 0; i < 3; i++)
                Assert.Equal(InterludeDots.DotLevel(0.5, i), ellipses[i].Opacity, 3);
            var scale = Assert.IsType<Avalonia.Media.ScaleTransform>(dots.RenderTransform);
            Assert.Equal(1, scale.ScaleX, 6);                          // paused: no breath

            rig.Shell.Player.TogglePlayPauseCommand.Execute(null);       // play
            Assert.True(DotsBreath.GetIsPlaying(dots));
            var clock = Stopwatch.StartNew();
            RunUntil(rig, clock, 400);
            Assert.True(scale.ScaleX < 0.999, $"breathing: {scale.ScaleX:0.0000}");
            rig.Shell.Player.TogglePlayPauseCommand.Execute(null);       // pause: holds its size
            var held = scale.ScaleX;
            clock.Restart();
            RunUntil(rig, clock, 200);
            Assert.Equal(held, scale.ScaleX, 6);
        }
        finally
        {
            rig.Window.Close();
        }
    }

    /// <summary>A jump longer than the realised buffer (a seek far off) still glides, frame by
    /// frame as before, and lands.</summary>
    [AvaloniaFact]
    public async Task AFarJump_GlidesFrameByFrame_AndLands()
    {
        var rig = await Open();
        try
        {
            var clock = Stopwatch.StartNew();
            rig.Page.ScrollToLine(30, animate: true);
            Assert.False(rig.Page.IsGlidingOnCompositor);
            Assert.True(rig.Page.IsFrameLoopRunning);
            RunUntil(rig, clock, 1300);
            var row = Row(rig, 30);
            var top = row.TranslatePoint(default, rig.Scroll)!.Value.Y;
            var expected = rig.Scroll.Viewport.Height * LyricsPage.AnchorRatio - row.Bounds.Height / 2;
            Assert.InRange(top, expected - 2, expected + 2);
            Assert.Equal(30, LineAt(rig, LaidOutCentre(rig, 30)));
        }
        finally
        {
            rig.Window.Close();
        }
    }

    /// <summary>The render thread's scale of a line's button (what is on screen).</summary>
    private static double ShownScale(Rig rig, int index)
    {
        var button = Row(rig, index).GetVisualDescendants().OfType<Button>().First(b => b.Classes.Contains("lyric-line"));
        var visual = Avalonia.Rendering.Composition.ElementComposition.GetElementVisual(button)!;
        var server = typeof(Avalonia.Rendering.Composition.CompositionVisual)
            .GetProperty("Server", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly)!
            .GetValue(visual)!;
        var serverVisual = typeof(Avalonia.Rendering.Composition.CompositionVisual).Assembly
            .GetType("Avalonia.Rendering.Composition.Server.ServerCompositionVisual")!;
        return ((Vector3D)serverVisual.GetProperty("Scale")!.GetValue(server)!).X;
    }

    /// <summary>The sung line grows to full size and the line it leaves shrinks back to 0.96 on
    /// the line curve over the glide's second, on the compositor (LineScale); a row handed
    /// another line shows that line's size at once.</summary>
    [AvaloniaFact]
    public async Task TheSungLine_GrowsOnTheCurve_OnTheCompositor()
    {
        var rig = await Open();
        try
        {
            var lines = rig.Shell.Lyrics.Lines;
            lines[11].IsActive = true;
            Frames(rig, 3);
            var clock = Stopwatch.StartNew();
            RunUntil(rig, clock, 1100);
            Assert.Equal(1, ShownScale(rig, 11), 3);
            Assert.Equal(0.96, ShownScale(rig, 12), 3);

            clock.Restart();
            lines[11].IsActive = false;
            lines[12].IsActive = true;
            var set = LyricsPageViewModel.NowMs();
            Frames(rig, 1);
            RunUntil(rig, clock, 100);
            var t = clock.Elapsed.TotalMilliseconds;
            var (lo, hi) = ShownAt(set);
            var grow = ShownScale(rig, 12);
            var shrink = ShownScale(rig, 11);
            _o.WriteLine($"at {t:0} ms: growing {grow:0.0000}, shrinking {shrink:0.0000}");
            Assert.InRange(grow, 0.9605, 0.9995);
            Assert.InRange(shrink, 0.9605, 0.9995);
            // On the curve at the frame's moment (the render thread's clock starts with its next
            // frame: a frame of slack).
            Assert.InRange(grow, 0.96 + 0.04 * LineMotion.Ease((lo - 40) / LineMotion.DurationMs) - 0.002,
                0.96 + 0.04 * LineMotion.Ease(hi / LineMotion.DurationMs) + 0.002);
            RunUntil(rig, clock, 1100);
            Assert.Equal(1, ShownScale(rig, 12), 3);
            Assert.Equal(0.96, ShownScale(rig, 11), 3);

            // Far away and back: the rows realised for other lines show their own size at once.
            rig.Page.ScrollToLine(45, animate: false);
            Frames(rig, 3);
            rig.Page.ScrollToLine(10, animate: false);
            Frames(rig, 2);
            Assert.Equal(1, ShownScale(rig, 12), 3);
            Assert.Equal(0.96, ShownScale(rig, 13), 3);
        }
        finally
        {
            rig.Window.Close();
        }
    }

    /// <summary>
    /// Three line-to-line glides, each followed by 170 frames at 120 Hz (the glide and its
    /// cascade, as on the S23), counted with the render: frame by frame, then on the compositor.
    /// The UI thread's part of a frame-by-frame glide (the offset, a layout pass, the scroller's
    /// events, a property change per cascade line, every frame) is gone on the compositor; what
    /// is left is the render thread redrawing the moving lines and, once a glide, its key frames.
    /// </summary>
    [AvaloniaFact]
    public async Task AGlide_OnTheCompositor_AllocatesFarLess()
    {
        long Glides(Rig rig)
        {
            var total = 0L;
            for (var line = 11; line <= 13; line++)
            {
                var clock = Stopwatch.StartNew();
                var before = GC.GetAllocatedBytesForCurrentThread();
                rig.Page.ScrollToLine(line, animate: true);
                for (var frame = 1; frame <= 170; frame++)
                {
                    Frames(rig, 1);
                    while (clock.Elapsed.TotalMilliseconds < frame * 1000.0 / 120) Thread.SpinWait(100);
                }
                total += GC.GetAllocatedBytesForCurrentThread() - before;
            }
            return total / 3;
        }

        long frameByFrame, compositor;
        LyricsPage.CompositorGlide = false;
        var rig = await Open();
        try
        {
            Glides(rig);   // warm-up: first glides realise rows and JIT
            rig.Page.ScrollToLine(10, animate: false);
            Frames(rig, 5);
            frameByFrame = Glides(rig);
        }
        finally
        {
            LyricsPage.CompositorGlide = true;
            rig.Window.Close();
        }
        rig = await Open();
        try
        {
            Glides(rig);
            rig.Page.ScrollToLine(10, animate: false);
            Frames(rig, 5);
            compositor = Glides(rig);
        }
        finally
        {
            rig.Window.Close();
        }
        // 11-23: 1254 KB frame by frame, 192 KB on the compositor (drawing stubbed); with real
        // Skia 2946 KB and 1440 KB.
        _o.WriteLine($"a glide (170 frames with the render): frame by frame {frameByFrame / 1024} KB, on the compositor {compositor / 1024} KB");
        // With real Skia (NOCTIS_TEST_SKIA=1) both carry the render thread's drawing of each
        // frame, which is the same either way: printed only.
        if (!HeadlessTestApp.RealRendering) Assert.InRange(compositor, 0, frameByFrame / 3);
    }

    /// <summary>The glide is played back as straight runs between key frames: every point of the
    /// real motion (the desktop's LineGlide: the list's displacement and 8 lines below it, the
    /// line arriving and each below it 50 ms later, free to spread, closing by at most 16 px a
    /// line) stays within 0.4 px of them, forward and backward, short and long, on
    /// either spring, with few key frames.</summary>
    [Theory]
    [InlineData(60, false)]
    [InlineData(150, false)]
    [InlineData(300, false)]
    [InlineData(-150, false)]
    [InlineData(150, true)]
    public void TheGlideKeyFrames_FollowTheMotion(double delta, bool soft)
    {
        const int lines = 8;
        const int stride = lines + 1;
        const double stepMs = 2;
        var glide = LineGlide.Begin(null, 0, 0, delta, soft ? LineMotion.BaseSpring : LineMotion.QuickSpring,
            lines, 0, LineMotion.CascadeDelayPerLineMs, 8, _ => 0);
        var total = glide.EndMs;
        double[] At(double ms)
        {
            var values = new double[stride];
            values[0] = delta - glide.Offset(ms);
            var prev = 0.0;
            for (var i = 0; i < lines; i++)
                prev = values[i + 1] = LineMotion.CascadeStepOpen(glide.LineLag(i, ms), prev, 16);
            return values;
        }
        var steps = (int)Math.Ceiling(total / stepMs);
        var curve = new double[(steps + 1) * stride];
        for (var k = 0; k <= steps; k++) Array.Copy(At(Math.Min(k * stepMs, total)), 0, curve, k * stride, stride);

        var keys = new List<int>();
        var count = 0;
        var worst = 0.0;
        for (var column = 0; column < stride; column++)
        {
            LyricsPage.LagKeyFrames(curve, steps, stride, column, LyricsPage.LagTolerancePx, keys);
            Assert.Equal(0, keys[0]);
            Assert.Equal(steps, keys[^1]);
            count += keys.Count;
            // Against the real motion every 0.25 ms, not just the samples.
            for (var j = 0; j + 1 < keys.Count; j++)
            {
                double a = keys[j] * stepMs, b = Math.Min(keys[j + 1] * stepMs, total);
                double va = curve[keys[j] * stride + column], vb = curve[keys[j + 1] * stride + column];
                for (var ms = a; ms <= b; ms += 0.25)
                    worst = Math.Max(worst, Math.Abs(va + (vb - va) * (ms - a) / Math.Max(1e-9, b - a) - At(ms)[column]));
            }
        }
        _o.WriteLine($"travel {delta} px ({(soft ? "soft" : "quick")} spring, {total:0} ms): {count} key frames for the list and {lines} lines, worst {worst:0.000} px off");
        // Under 0.4 px: a backward glide's closing clamp bends a line's lag between two samples.
        Assert.InRange(worst, 0, 0.4);
        Assert.InRange(count, stride * 2, 500);
    }
}
