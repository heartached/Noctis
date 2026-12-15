using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Lyrics page scroll audit (12-07): who owns the offset while the list glides to the sung
/// line. A wheel turn mid-glide hands the list to the reader; a Synced/Plain switch and the
/// translation row toggle land on the sung line; a window activation leaves a glide that is
/// already heading there alone; a glide started while a seek's chase is still running ends
/// that chase (one writer).
/// </summary>
public class LyricsScrollHandoverTests
{
    private readonly ITestOutputHelper _out;
    public LyricsScrollHandoverTests(ITestOutputHelper output) => _out = output;

    private static void Tick()
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task Pump(int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            Tick();
            await Task.Delay(8);
        }
    }

    private static async Task Frames(int count)
    {
        for (var i = 0; i < count; i++)
        {
            Tick();
            await Task.Delay(16);
        }
    }

    private static List<LyricLine> MakeLines(int count, bool translations = false) =>
        Enumerable.Range(0, count)
            .Select(i => new LyricLine
            {
                Timestamp = TimeSpan.FromSeconds(i * 3),
                Text = i % 3 == 2 ? $"Line {i} with a longer body that wraps on the page" : $"Line {i} lyric",
                Translation = translations ? $"Translation of line {i}" : null,
            })
            .ToList();

    private sealed record Rig(LyricsViewModel Vm, PlayerViewModel Player, LyricsView View, Window Win,
        ScrollViewer Scroller, LyricsScrollDriver Engine) : IDisposable
    {
        public void Activate(int index)
        {
            foreach (var l in Vm.LyricLines) l.IsActive = false;
            Vm.LyricLines[index].IsActive = true;
            Vm.ActiveLineIndex = index;
        }

        public void Dispose()
        {
            Win.Close();
            // The view model listens to the app-wide accent event (see LyricsKeyboardScrollTests).
            Vm.Dispose();
        }
    }

    /// <summary>The page with the app styles (SmoothScrollBehavior drives the wheel, as in the app).</summary>
    private static async Task<Rig> Mount(List<LyricLine> lines, List<LyricLine>? plain = null)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var (vm, player) = LyricsPageGenreLinkTests.MakeLyrics();
        vm.LyricLines.ReplaceAll(lines);
        if (plain != null) vm.UnsyncedLines.ReplaceAll(plain);
        var view = new LyricsView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 800, Content = view };
        win.Show();
        await Pump(200);
        var scroller = view.FindControl<ScrollViewer>("LyricsScrollViewer")!;
        var engine = (LyricsScrollDriver)typeof(LyricsView)
            .GetField("_scroll", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
        return new Rig(vm, player, view, win, scroller, engine);
    }

    [AvaloniaFact]
    public async Task A_wheel_turn_during_a_glide_takes_the_list_and_pauses_following()
    {
        using var rig = await Mount(MakeLines(60));
        rig.Activate(20);
        await Pump(1600);
        Assert.False(rig.Vm.IsAutoFollowPaused);

        rig.Activate(21);
        await Frames(2);
        Assert.True(rig.Engine.IsAnimating, "the line change did not start a glide");
        Assert.Equal(LyricsScrollDriver.Route.Glide, rig.Engine.LastRoute);
        var target = rig.Engine.LastTarget;

        // The glide runs down; the reader turns the wheel up.
        rig.Win.MouseWheel(rig.Scroller.TranslatePoint(new Point(200, 200), rig.Win)!.Value, new Vector(0, 3));
        await Pump(1500);

        _out.WriteLine($"offset {rig.Scroller.Offset.Y:0.0}, glide target {target:0.0}, paused {rig.Vm.IsAutoFollowPaused}");
        Assert.True(rig.Vm.IsAutoFollowPaused, "the wheel turn did not pause following");
        Assert.True(Math.Abs(rig.Scroller.Offset.Y - target) > 50,
            $"the glide took the list back to its target ({rig.Scroller.Offset.Y:0.0} vs {target:0.0})");
    }

    [AvaloniaFact]
    public async Task A_wheel_turn_that_cannot_scroll_leaves_the_glide_alone()
    {
        using var rig = await Mount(MakeLines(60));
        rig.Activate(0);
        await Pump(1600);
        Assert.Equal(0, rig.Scroller.Offset.Y, 1);

        // A glide sets off from the very top; before its first frame the reader turns the
        // wheel up, past the top: nothing can scroll, so the glide goes on and following stays.
        // Raised on the lines: the headless MouseWheel runs a render frame first.
        rig.Activate(4);
        Assert.True(rig.Engine.IsAnimating, "the line change did not start a glide");
        var target = rig.Engine.LastTarget;
        Assert.True(target > 50);
        Assert.Equal(0, rig.Scroller.Offset.Y);
        var items = rig.View.FindControl<ItemsControl>("LyricsItemsControl")!;
        items.RaiseEvent(new PointerWheelEventArgs(items, new Avalonia.Input.Pointer(0, PointerType.Mouse, true), rig.Win,
            new Point(10, 10), 0, new PointerPointProperties(RawInputModifiers.None, PointerUpdateKind.Other),
            KeyModifiers.None, new Vector(0, 3)) { RoutedEvent = InputElement.PointerWheelChangedEvent });
        await Pump(1600);
        _out.WriteLine($"offset {rig.Scroller.Offset.Y:0.0}, glide target {target:0.0}, paused {rig.Vm.IsAutoFollowPaused}");
        Assert.False(rig.Vm.IsAutoFollowPaused);
        Assert.Equal(target, rig.Scroller.Offset.Y, 1);
    }

    [AvaloniaFact]
    public async Task Switching_Synced_and_Plain_lands_on_the_sung_line()
    {
        // The plain lines wrap differently, so the two lists put line 30 at different heights.
        var plain = Enumerable.Range(0, 60)
            .Select(i => new LyricLine { Text = $"Plain line {i} that is long enough to wrap onto a second row of the page column here", IsActive = true })
            .ToList();
        using var rig = await Mount(MakeLines(60), plain);
        rig.Activate(30);
        await Pump(1600);
        var syncedOffset = rig.Scroller.Offset.Y;

        rig.Vm.IsSyncTabSelected = false;
        rig.Vm.IsUnsyncTabSelected = true;
        await Pump(1600);
        var plainIndex = LyricsView.MapSyncedToUnsyncedIndex(rig.Vm);
        var plainAnchor = rig.Engine.TryComputeAnchorOffset(plainIndex);
        _out.WriteLine($"synced {syncedOffset:0.0}; plain line {plainIndex}: offset {rig.Scroller.Offset.Y:0.0}, anchor {plainAnchor:0.0}");
        Assert.NotNull(plainAnchor);
        Assert.True(plainAnchor > 0);
        Assert.True(Math.Abs(plainAnchor!.Value - rig.Scroller.Offset.Y) <= 2,
            $"Plain did not open on the sung line: offset {rig.Scroller.Offset.Y:0.0}, anchor {plainAnchor:0.0}");

        rig.Vm.IsUnsyncTabSelected = false;
        rig.Vm.IsSyncTabSelected = true;
        await Pump(1600);
        var syncedAnchor = rig.Engine.TryComputeAnchorOffset(rig.Vm.ScrollLineIndex);
        _out.WriteLine($"back to synced line {rig.Vm.ScrollLineIndex}: offset {rig.Scroller.Offset.Y:0.0}, anchor {syncedAnchor:0.0}");
        Assert.NotNull(syncedAnchor);
        Assert.True(Math.Abs(syncedAnchor!.Value - rig.Scroller.Offset.Y) <= 2,
            $"Synced did not open on the sung line: offset {rig.Scroller.Offset.Y:0.0}, anchor {syncedAnchor:0.0}");
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Turning_translations_off_or_on_keeps_the_sung_line_on_its_anchor(bool startOn)
    {
        using var rig = await Mount(MakeLines(60, translations: true));
        rig.Player.LyricsShowTranslations = startOn;
        await Pump(300);
        rig.Activate(20);
        await Pump(1600);
        Assert.True(Math.Abs(rig.Engine.TryComputeAnchorOffset(20)!.Value - rig.Scroller.Offset.Y) <= 2);

        rig.Player.LyricsShowTranslations = !startOn;
        await Pump(400);
        var anchor = rig.Engine.TryComputeAnchorOffset(20);
        _out.WriteLine($"translations {!startOn}: offset {rig.Scroller.Offset.Y:0.0}, anchor {anchor:0.0}");
        Assert.NotNull(anchor);
        Assert.True(Math.Abs(anchor!.Value - rig.Scroller.Offset.Y) <= 2,
            $"the sung line left its anchor: offset {rig.Scroller.Offset.Y:0.0}, anchor {anchor:0.0}");
    }

    [AvaloniaFact]
    public async Task A_window_activation_leaves_a_glide_in_flight_alone()
    {
        using var rig = await Mount(MakeLines(60));
        rig.Activate(20);
        await Pump(1600);
        rig.Activate(21);
        await Frames(2);
        Assert.True(rig.Engine.IsAnimating, "the line change did not start a glide");
        var target = rig.Engine.LastTarget;

        typeof(LyricsView).GetMethod("OnHostWindowActivated", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(rig.View, new object?[] { rig.Win, EventArgs.Empty });
        Dispatcher.UIThread.RunJobs();

        _out.WriteLine($"after activation: animating {rig.Engine.IsAnimating}, offset {rig.Scroller.Offset.Y:0.0}, target {target:0.0}");
        Assert.True(rig.Engine.IsAnimating, "the activation stopped the glide");
        Assert.True(Math.Abs(rig.Scroller.Offset.Y - target) > 2, "the activation jumped the list to the target");

        await Pump(1600);
        Assert.Equal(target, rig.Scroller.Offset.Y, 1);
    }

    [AvaloniaFact]
    public async Task A_glide_started_while_a_seek_chase_runs_is_the_only_writer()
    {
        using var rig = await Mount(MakeLines(60));
        rig.Activate(5);
        await Pump(1600);

        // A far seek: the line change right after it chases.
        rig.Engine.NoteSeekCommitted();
        rig.Activate(50);
        Assert.Equal(LyricsScrollDriver.Route.Chase, rig.Engine.LastRoute);
        // Past the seek window (a glide next), while the long chase is still on its way.
        await Pump((int)LyricsScrollDriver.SeekFollowWindowMs + 30);
        var chaseRunning = typeof(LyricsScrollDriver).GetField("_chaseRunning", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var glideField = typeof(LyricsScrollDriver).GetField("_glide", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.True((bool)chaseRunning.GetValue(rig.Engine)!, "precondition: the chase already landed");

        rig.Activate(51);
        Assert.Equal(LyricsScrollDriver.Route.Glide, rig.Engine.LastRoute);
        var target = rig.Engine.LastTarget;
        var flagDropped = 0;
        var bothRunning = 0;
        for (var frame = 0; frame < 120 && glideField.GetValue(rig.Engine) != null; frame++)
        {
            Tick();
            await Task.Delay(12);
            var gliding = glideField.GetValue(rig.Engine) != null;
            if (gliding && (bool)chaseRunning.GetValue(rig.Engine)!) bothRunning++;
            if (gliding && !rig.Engine.IsProgrammaticScroll) flagDropped++;
        }
        _out.WriteLine($"frames with chase + glide both running: {bothRunning}; glide frames with the programmatic flag down: {flagDropped}");
        Assert.Equal(0, bothRunning);
        Assert.Equal(0, flagDropped);
        await Pump(1600);
        Assert.Equal(target, rig.Scroller.Offset.Y, 1);
    }
}
