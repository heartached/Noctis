using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-16: "can't click lyrics once I scroll up on the lyrics panel". The docked panel with a
/// synced song (Billie Jean, word-timed): clicking a line seeks to it, until the wheel scrolled the
/// list up; then the click did nothing. Two causes: the panel draws every line at 0.3 at least
/// (OpacityFloor) but kept the view model's IsClickable, false for lines 10+ away from the sung one,
/// as their hit test; and its wheel pause never ran (SmoothScrollBehavior marks the wheel handled on
/// its way down), so the list kept following and a click did not bring it back either.
/// </summary>
[Collection("MetadataServiceStatics")]
public class LyricsPanelClickAfterScroll1216Tests
{
    private readonly ITestOutputHelper _o;
    public LyricsPanelClickAfterScroll1216Tests(ITestOutputHelper o) => _o = o;

    private const int LineCount = 40;
    private const double Step = 3.0;

    private static string MakeLrc(bool wordTimed)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < LineCount; i++)
        {
            var t = TimeSpan.FromSeconds(2 + i * Step);
            sb.Append(CultureInfo.InvariantCulture, $"[{Stamp(t)}]");
            if (wordTimed)
            {
                var words = new[] { $"L{i}", "she", "says", "I", "am", "the", "one" };
                for (var w = 0; w < words.Length; w++)
                    sb.Append(CultureInfo.InvariantCulture, $"<{Stamp(t + TimeSpan.FromSeconds(w * 0.35))}>{words[w]} ");
                sb.Append(CultureInfo.InvariantCulture, $"<{Stamp(t + TimeSpan.FromSeconds(2.6))}>");
            }
            else
            {
                sb.Append(CultureInfo.InvariantCulture, $"L{i} but the kid is not my son");
            }
            sb.Append('\n');
        }
        return sb.ToString();

        static string Stamp(TimeSpan t) => $"{(int)t.TotalMinutes:00}:{t.Seconds:00}.{t.Milliseconds / 10:00}";
    }

    private static async Task Pump(int ms)
    {
        var end = Environment.TickCount64 + ms;
        do
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(8);
        } while (Environment.TickCount64 < end);
        Dispatcher.UIThread.RunJobs();
    }

    private sealed record Rig(Window Win, LyricsPanelView View, LyricsViewModel Vm, PlayerViewModel Player, ScrollViewer Scroll);

    private static async Task<(LyricsViewModel Vm, PlayerViewModel Player)> LoadedLyrics(bool wordTimed)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LyricsViewModel(player, new AppleFlowShotsTestsStubs.Lrc(), new AppleFlowShotsTestsStubs.NetEase(),
            new AppleFlowShotsTestsStubs.Metadata(), new TestPersistenceService(), new FakeLibraryService());
        player.Duration = TimeSpan.FromSeconds(2 + LineCount * Step + 10);
        player.CurrentTrack = new Track
        {
            Title = "Billie Jean", Artist = "Test",
            FilePath = Path.Combine(Path.GetTempPath(), "noctis-lyrics-click-no-such-file.mp3"),
            SyncedLyrics = MakeLrc(wordTimed),
        };
        vm.SetLyricsSurfaceVisible(true);
        vm.EnsureLyricsForCurrentTrack();
        var deadline = Environment.TickCount64 + 5000;
        while (!vm.IsSynced && Environment.TickCount64 < deadline) await Pump(20);
        Assert.True(vm.IsSynced, "synced lyrics loaded");
        Assert.Equal(wordTimed, vm.LyricLines.Any(l => l.HasWords));
        return (vm, player);
    }

    private static async Task<Rig> Open(bool wordTimed, double height = 900)
    {
        var (vm, player) = await LoadedLyrics(wordTimed);
        var view = new LyricsPanelView { DataContext = vm };
        var win = new Window
        {
            Width = 340, Height = height, Content = view,
            Background = new SolidColorBrush(Color.Parse("#22303C")), FontFamily = new FontFamily("fonts:Inter#Inter"),
        };
        win.Show();
        view.FollowPanelWidth();
        player.Position = LineTime(20) + TimeSpan.FromSeconds(0.5);   // line 20 sung
        await Pump(1500);
        Assert.Equal(20, vm.ActiveLineIndex);
        return new Rig(win, view, vm, player, view.FindControl<ScrollViewer>("PanelScrollViewer")!);
    }

    private static Button LineButton(Rig r, int index) =>
        r.View.GetVisualDescendants().OfType<Button>()
            .Single(b => b.Classes.Contains("panel-lyric-line-btn") && ReferenceEquals(b.DataContext, r.Vm.LyricLines[index]));

    /// <summary>The window point at the middle of a line's first row, or null when it is out of view.</summary>
    private static Point? LinePoint(Rig r, int index)
    {
        var b = LineButton(r, index);
        var p = b.TranslatePoint(new Point(Math.Min(60, b.Bounds.Width / 2), 16), r.Win);
        if (p is not { } q) return null;
        var host = r.View.FindControl<Border>("PanelLyricsHost")!;
        var top = host.TranslatePoint(default, r.Win)!.Value.Y;
        return q.Y > top + 20 && q.Y < top + host.Bounds.Height - 20 ? q : null;
    }

    private static TimeSpan LineTime(int index) => TimeSpan.FromSeconds(2 + index * Step);

    private static void Click(Window win, Point p)
    {
        win.MouseMove(p);
        win.MouseDown(p, MouseButton.Left);
        win.MouseUp(p, MouseButton.Left);
    }

    private static async Task Wheel(Window win, Point at, double notches)
    {
        win.MouseMove(at);
        var n = (int)Math.Abs(notches);
        for (var i = 0; i < n; i++)
        {
            win.MouseWheel(at, new Vector(0, Math.Sign(notches)));
            await Pump(60);
        }
        await Pump(600);
    }

    private static Task Wheel(Rig r, double notches) => Wheel(r.Win, new Point(170, r.Win.Height / 2), notches);

    private void Log(Rig r, string when)
    {
        var lines = string.Join(" ", InView(r).Select(i => $"{i}{(r.Vm.LyricLines[i].IsClickable ? "" : "x")}"));
        _o.WriteLine($"{when}: offset={r.Scroll.Offset.Y:0} active={r.Vm.ActiveLineIndex} in view: {lines}");
    }

    /// <summary>The offset that puts a line at the panel's anchor (the view's own math).</summary>
    private static double Anchor(Rig r, int index) =>
        (double)typeof(LyricsPanelView).GetMethod("ComputeTargetOffset", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(r.View, [index])!;

    private static List<int> InView(Rig r) => Enumerable.Range(0, LineCount).Where(i => LinePoint(r, i) != null).ToList();

    /// <summary>Clicks a line where it is drawn; the click must land on that line and seek to it.</summary>
    private async Task ClickAndAssertSeek(Rig r, int index)
    {
        var p = LinePoint(r, index) ?? throw new InvalidOperationException($"line {index} is out of view");
        var hit = r.Win.InputHitTest(p) as Visual;
        _o.WriteLine($"click line {index} (opacity {r.Vm.LyricLines[index].LineOpacity:0.00}) at {p.Y:0}: hit {hit?.GetType().Name}");
        Assert.True(hit != null && (ReferenceEquals(hit, LineButton(r, index)) || LineButton(r, index).IsVisualAncestorOf(hit)),
            $"the click at line {index} hits {hit?.GetType().Name} ({(hit as Control)?.DataContext?.GetType().Name}), not the line drawn there");
        Click(r.Win, p);
        await Pump(100);
        // Within a millisecond: the seek goes through a fraction of the duration (tick rounding).
        Assert.True(Math.Abs((LineTime(index) - r.Player.Position).TotalMilliseconds) < 1,
            $"clicked line {index} ({LineTime(index)}), position {r.Player.Position} (line {r.Vm.ActiveLineIndex})");
        Assert.Equal(index, r.Vm.ActiveLineIndex);
    }

    /// <summary>After a click the list follows again: well before the 4 s reading pause runs out it
    /// has glided to put the clicked line at the anchor.</summary>
    private async Task AssertFollowsTo(Rig r, int index)
    {
        await Pump(1300);
        Log(r, "1.3 s after the click");
        Assert.Equal(Anchor(r, index), r.Scroll.Offset.Y, 0);
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FarLine_AfterWheelUp_Seeks_AndFollowsAgain(bool wordTimed)
    {
        var r = await Open(wordTimed);
        try
        {
            await Wheel(r, 4);
            Log(r, "after the wheel up");
            AssertDeadLinesDrawNothing(r.Win, r.Vm, "panel-lyric-line-btn");
            var far = InView(r).First();
            Assert.True(20 - far >= 10, $"line {far} is not 10+ lines above the sung one");
            await ClickAndAssertSeek(r, far);
            await AssertFollowsTo(r, far);
        }
        finally { r.Win.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FarLine_AfterWheelDown_Seeks(bool wordTimed)
    {
        var r = await Open(wordTimed);
        try
        {
            await Wheel(r, -4);
            Log(r, "after the wheel down");
            var far = InView(r).Last();
            Assert.True(far - 20 >= 10, $"line {far} is not 10+ lines below the sung one");
            await ClickAndAssertSeek(r, far);
            await AssertFollowsTo(r, far);
        }
        finally { r.Win.Close(); }
    }

    /// <summary>The wheel pauses the follow: the list stays where the reader put it through line
    /// changes, and glides back to the sung line once the 4 s pause runs out.</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WheelUp_HoldsTheList_ThroughLineChanges_ThenFollowsAgain(bool wordTimed)
    {
        var r = await Open(wordTimed);
        try
        {
            await Wheel(r, 4);
            var read = r.Scroll.Offset.Y;
            r.Player.Position = LineTime(21) + TimeSpan.FromSeconds(0.5);
            await Pump(900);
            r.Player.Position = LineTime(22) + TimeSpan.FromSeconds(0.5);
            await Pump(900);
            Log(r, "two line changes after the wheel");
            Assert.Equal(read, r.Scroll.Offset.Y, 0);
            await Pump(3200);
            Log(r, "after the pause ran out");
            Assert.Equal(Anchor(r, 22), r.Scroll.Offset.Y, 0);
        }
        finally { r.Win.Close(); }
    }

    /// <summary>The follow resumed by itself after a wheel; in a tall panel lines 10+ below the
    /// sung one are on screen too.</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FarLine_AfterTheFollowResumed_Seeks(bool wordTimed)
    {
        var r = await Open(wordTimed, height: 1400);
        try
        {
            await Wheel(r, 2);
            await Pump(4600);
            Log(r, "follow resumed");
            Assert.Equal(Anchor(r, 20), r.Scroll.Offset.Y, 0);
            var far = InView(r).Last();
            Assert.True(far - 20 >= 10, $"line {far} is not 10+ lines below the sung one");
            await ClickAndAssertSeek(r, far);
            await AssertFollowsTo(r, far);
        }
        finally { r.Win.Close(); }
    }

    /// <summary>Scrolled by something other than the wheel (the panel has no scrollbar to drag; a
    /// pan or a key lands in the offset directly).</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FarLine_AfterAnOffsetScroll_Seeks(bool wordTimed)
    {
        var r = await Open(wordTimed);
        try
        {
            r.Scroll.Offset = new Vector(0, r.Scroll.Offset.Y - 900);
            await Pump(300);
            var far = InView(r).First();
            Assert.True(20 - far >= 10, $"line {far} is not 10+ lines above the sung one");
            await ClickAndAssertSeek(r, far);
            await AssertFollowsTo(r, far);
        }
        finally { r.Win.Close(); }
    }

    /// <summary>A click while the follow glide runs (lines shifted by the cascade) seeks the line the
    /// press finds under the pointer, also a far one.</summary>
    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Line_ClickedMidGlide_SeeksTheLineUnderThePointer(bool wordTimed)
    {
        var r = await Open(wordTimed, height: 1400);
        try
        {
            var before = r.Scroll.Offset.Y;
            r.Player.Position = LineTime(21) + TimeSpan.FromSeconds(0.5);
            await Pump(120);
            Assert.True(Math.Abs(r.Scroll.Offset.Y - before) > 1 && Math.Abs(r.Scroll.Offset.Y - Anchor(r, 21)) > 1,
                $"no glide in flight: {before:0} -> {r.Scroll.Offset.Y:0}, anchor {Anchor(r, 21):0}");
            // The cascade shifts the lines' containers by a render transform while it runs.
            var containers = r.View.FindControl<ItemsControl>("PanelItemsControl")!.ItemsPanelRoot!.Children;
            Assert.Contains(containers, c => c.RenderTransform is TranslateTransform t && Math.Abs(t.Y) > 0.5);
            var far = InView(r).Last();
            Assert.True(far - 21 >= 10, $"line {far} is not 10+ lines below the sung one");
            // Each headless input call runs a frame first, so the glide moves the lines between
            // here and the press: take the line the press itself found under the pointer.
            LyricLine? pressed = null;
            var sawPress = false;
            r.Win.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
            {
                sawPress = true;
                pressed = ((e.Source as Visual)?.GetSelfAndVisualAncestors().OfType<Button>()
                    .FirstOrDefault(b => b.Classes.Contains("panel-lyric-line-btn")))?.DataContext as LyricLine;
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
            Click(r.Win, LinePoint(r, far)!.Value);
            await Pump(100);
            Assert.True(sawPress);
            Assert.True(pressed != null, "the press mid-glide found no line under the pointer");
            var index = r.Vm.LyricLines.IndexOf(pressed!);
            _o.WriteLine($"aimed at line {far}, the press found line {index}");
            Assert.True(index - 21 >= 9, $"line {index} is not a far line");
            Assert.True(Math.Abs((LineTime(index) - r.Player.Position).TotalMilliseconds) < 1,
                $"pressed line {index} ({LineTime(index)}), position {r.Player.Position} (line {r.Vm.ActiveLineIndex})");
            await AssertFollowsTo(r, index);
        }
        finally { r.Win.Close(); }
    }

    /// <summary>The sung line clicked after a wheel: no line changes, the list still comes back.</summary>
    [AvaloniaFact]
    public async Task SungLine_ClickedAfterWheelUp_FollowsAgain()
    {
        var r = await Open(wordTimed: true);
        try
        {
            await Wheel(r, 1);
            Assert.NotNull(LinePoint(r, 20));
            Assert.True(Math.Abs(r.Scroll.Offset.Y - Anchor(r, 20)) > 50, "the wheel moved the list");
            await ClickAndAssertSeek(r, 20);
            await AssertFollowsTo(r, 20);
        }
        finally { r.Win.Close(); }
    }

    // ── The same scenario on the lyrics page and the mini player's lyrics ──
    // Both draw a line at the view model's LineOpacity with no floor, so a line their
    // IsClickable turns off is drawn at 0: nothing visible is dead. Checked, not changed.

    private static List<(int Index, Button Button, Point Point)> DrawnLines(Window win, LyricsViewModel vm, string buttonClass, ScrollViewer scroller)
    {
        var top = scroller.TranslatePoint(default, win)!.Value.Y;
        var list = new List<(int, Button, Point)>();
        foreach (var b in win.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains(buttonClass)))
        {
            if (b.DataContext is not LyricLine line) continue;
            var index = vm.LyricLines.IndexOf(line);
            if (index < 0 || b.TranslatePoint(new Point(Math.Min(60, b.Bounds.Width / 2), 16), win) is not { } p) continue;
            if (p.Y > top + 20 && p.Y < top + scroller.Viewport.Height - 20) list.Add((index, b, p));
        }
        return list.OrderBy(l => l.Item1).ToList();
    }

    /// <summary>Every line in view that is drawn takes the click at its own place; the topmost one
    /// is clicked and seeks.</summary>
    private async Task AssertDrawnLinesTakeClicks(Window win, LyricsViewModel vm, PlayerViewModel player, string buttonClass, ScrollViewer scroller)
    {
        var drawn = DrawnLines(win, vm, buttonClass, scroller);
        _o.WriteLine($"active {vm.ActiveLineIndex}, in view: " + string.Join(" ", drawn.Select(d =>
            $"{d.Index}({vm.LyricLines[d.Index].LineOpacity:0.00}{(vm.LyricLines[d.Index].IsClickable ? "" : " dead")})")));
        foreach (var (index, button, p) in drawn)
        {
            if (vm.LyricLines[index].LineOpacity <= 0) continue;
            var hit = win.InputHitTest(p) as Visual;
            Assert.True(hit != null && (ReferenceEquals(hit, button) || button.IsVisualAncestorOf(hit)),
                $"line {index} is drawn but the click hits {hit?.GetType().Name}");
        }
        var target = drawn.First(d => vm.LyricLines[d.Index].LineOpacity > 0);
        Click(win, target.Point);
        await Pump(150);
        Assert.True(Math.Abs((LineTime(target.Index) - player.Position).TotalMilliseconds) < 1,
            $"clicked line {target.Index} ({LineTime(target.Index)}), position {player.Position}");
        Assert.Equal(target.Index, vm.ActiveLineIndex);
    }

    /// <summary>A line whose button takes no clicks must draw nothing: every text row, word and dot
    /// under it at opacity 0. Returns how many realized lines are dead.</summary>
    private int AssertDeadLinesDrawNothing(Visual root, LyricsViewModel vm, string buttonClass)
    {
        var dead = 0;
        foreach (var b in root.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains(buttonClass)))
        {
            if (b.IsHitTestVisible || b.DataContext is not LyricLine line) continue;
            dead++;
            foreach (var v in b.GetVisualDescendants().Where(v => v is TextBlock or Avalonia.Controls.Shapes.Shape && v.IsEffectivelyVisible))
            {
                var opacity = 1.0;
                for (Visual? x = v; x != null; x = x.GetVisualParent())
                {
                    opacity *= x.Opacity;
                    if (ReferenceEquals(x, b)) break;
                }
                Assert.True(opacity < 0.005, $"line {vm.LyricLines.IndexOf(line)} takes no clicks but draws its {v.GetType().Name} at {opacity:0.00}");
            }
        }
        _o.WriteLine($"{buttonClass}: {dead} realized lines take no clicks, all drawn at 0");
        return dead;
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LyricsPage_AfterWheelUp_DrawnLinesSeek(bool wordTimed)
    {
        var (vm, player) = await LoadedLyrics(wordTimed);
        var view = new LyricsView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 900, Content = view, FontFamily = new FontFamily("fonts:Inter#Inter") };
        win.Show();
        try
        {
            player.Position = LineTime(20) + TimeSpan.FromSeconds(0.5);
            await Pump(1500);
            var scroller = view.FindControl<ScrollViewer>("LyricsScrollViewer")!;
            var at = scroller.TranslatePoint(new Point(scroller.Bounds.Width / 2, scroller.Bounds.Height / 2), win)!.Value;
            await Wheel(win, at, 3);
            Assert.True(vm.IsAutoFollowPaused, "the wheel pauses the page's follow");
            Assert.True(AssertDeadLinesDrawNothing(win, vm, "lyric-line-btn") > 0, "far lines are dead on the page");
            await AssertDrawnLinesTakeClicks(win, vm, player, "lyric-line-btn", scroller);
            Assert.False(vm.IsAutoFollowPaused, "the click follows again");
        }
        finally { win.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MiniPlayerLyrics_AfterScrollUp_NoLineIsDrawnButDead(bool wordTimed)
    {
        var (vm, player) = await LoadedLyrics(wordTimed);
        var library = new FakeLibraryService();
        var settings = new SettingsViewModel(new TestPersistenceService(), library, new NoOpHistory());
        var mini = new MiniPlayerViewModel(player, vm, settings, library);
        var win = new MiniPlayerWindow { DataContext = mini, Width = 640, Height = 412 };
        win.Show();
        try
        {
            await Pump(500);
            Assert.Equal(MiniPlayerForm.Lyrics, mini.Form);
            player.Position = LineTime(20) + TimeSpan.FromSeconds(0.5);
            await Pump(1500);
            // A hand scroll up (headless pointer input does not reach this window's lyrics; its
            // flow tests drive the scroller the same way). The click path is the page's (both
            // run LyricsScrollDriver and the same line template rules).
            var scroller = win.FindControl<ScrollViewer>("LyricsScroll")!;
            scroller.Offset = new Vector(0, Math.Max(0, scroller.Offset.Y - 600));
            await Pump(400);
            Assert.True(vm.IsAutoFollowPaused, "a hand scroll pauses the mini player's follow");
            AssertDeadLinesDrawNothing(win, vm, "mini-lyric-line");
        }
        finally { win.Close(); }
    }

    private sealed class NoOpHistory : Noctis.Services.IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
