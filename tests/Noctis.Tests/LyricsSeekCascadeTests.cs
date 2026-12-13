using System.Reflection;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// A seek (or anything else that stops the glide) while the lines below the sung line still
/// trail the list: those lines eased back in place only at the glide's end, so a seek's chase
/// (and <see cref="LyricsScrollDriver.Cancel"/>) set their translates to 0 in one frame and
/// they popped into place. Frames run on a fake clock, 16 ms each.
/// </summary>
public class LyricsSeekCascadeTests
{
    private readonly ITestOutputHelper _out;
    public LyricsSeekCascadeTests(ITestOutputHelper output) => _out = output;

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

    private sealed record Rig(LyricsViewModel Vm, Window Win, LyricsView View, LyricsScrollDriver Engine) : IDisposable
    {
        public void Activate(int index)
        {
            foreach (var l in Vm.LyricLines) l.IsActive = false;
            Vm.LyricLines[index].IsActive = true;
            Vm.ActiveLineIndex = index;
        }

        public IReadOnlyList<Control> Lines =>
            View.FindControl<ItemsControl>("LyricsItemsControl")!.GetVisualDescendants().OfType<ItemsPresenter>()
                .First().GetVisualChildren().OfType<Panel>().First().Children;

        public double[] Translates() =>
            Lines.Select(c => c.RenderTransform is TranslateTransform tt ? tt.Y : 0).ToArray();

        public void Dispose()
        {
            Win.Close();
            Vm.Dispose();
        }
    }

    private static async Task<Rig> Mount()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var (vm, _) = LyricsPageGenreLinkTests.MakeLyrics();
        vm.LyricLines.ReplaceAll(Enumerable.Range(0, 60)
            .Select(i => new LyricLine { Timestamp = TimeSpan.FromSeconds(i * 3), Text = $"Line {i} lyric" })
            .ToList());
        var view = new LyricsView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 800, Content = view };
        win.Show();
        await Pump(200);
        var engine = (LyricsScrollDriver)typeof(LyricsView)
            .GetField("_scroll", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(view)!;
        return new Rig(vm, win, view, engine);
    }

    /// <summary>A glide to line 21 run <paramref name="frames"/> frames on the fake clock: the
    /// lines below it trail. Returns the clock.</summary>
    private static async Task<Func<double>> GlideMidway(Rig rig, int frames, Action<double> setClock, Func<double> getClock)
    {
        rig.Activate(20);
        await Pump(1600);
        rig.Engine.Clock = getClock;
        rig.Activate(21);
        Assert.Equal(LyricsScrollDriver.Route.Glide, rig.Engine.LastRoute);
        for (var f = 0; f < frames; f++)
        {
            setClock(getClock() + 16);
            Tick();
        }
        return getClock;
    }

    /// <summary>Runs frames until the lines rest, checking every line's translate only ever
    /// shrinks toward 0 (never grows, never changes side). Returns the frames it took.</summary>
    private int AssertEasesToRest(Rig rig, double[] before, Action advance)
    {
        var prev = before;
        for (var frame = 1; frame <= 120; frame++)
        {
            advance();
            Tick();
            var now = rig.Translates();
            if (frame <= 3 || frame % 5 == 0)
                _out.WriteLine($"frame {frame}: max |translate| {now.Max(Math.Abs):0.00}");
            for (var i = 0; i < now.Length; i++)
            {
                Assert.True(Math.Abs(now[i]) <= Math.Abs(prev[i]) + 1e-9,
                    $"line {i} grew at frame {frame}: {prev[i]:0.00} → {now[i]:0.00}");
                Assert.True(now[i] == 0 || Math.Sign(now[i]) == Math.Sign(prev[i]),
                    $"line {i} crossed its place at frame {frame}: {prev[i]:0.00} → {now[i]:0.00}");
            }
            if (frame == 1)
                Assert.True(now.Max(Math.Abs) >= 0.5 * before.Max(Math.Abs),
                    $"the lines jumped toward their places in one frame: {before.Max(Math.Abs):0.00} → {now.Max(Math.Abs):0.00} px");
            if (now.All(y => y == 0)) return frame;
            prev = now;
        }
        Assert.Fail("the lines never came to rest");
        return -1;
    }

    [AvaloniaFact]
    public async Task A_seek_during_a_glide_lets_the_lines_below_ease_back_instead_of_popping()
    {
        using var rig = await Mount();
        double clock = 0;
        await GlideMidway(rig, 5, v => clock = v, () => clock);
        var before = rig.Translates();
        _out.WriteLine($"mid-glide: max |translate| {before.Max(Math.Abs):0.00} px on {before.Count(y => y != 0)} lines");
        Assert.True(before.Max(Math.Abs) > 4, "precondition: the lines below the sung line trail the list");

        // A seek: the line change right after it chases, which supersedes the glide.
        rig.Engine.NoteSeekCommitted();
        rig.Activate(40);
        Assert.Equal(LyricsScrollDriver.Route.Chase, rig.Engine.LastRoute);
        var frames = AssertEasesToRest(rig, before, () => clock += 16);
        _out.WriteLine($"at rest after {frames} frames");
        Assert.True(frames > 3, $"the lines were back in place after {frames} frame(s)");
    }

    [AvaloniaFact]
    public async Task Cancelling_a_glide_lets_the_lines_below_ease_back_instead_of_popping()
    {
        using var rig = await Mount();
        double clock = 0;
        await GlideMidway(rig, 5, v => clock = v, () => clock);
        var before = rig.Translates();
        Assert.True(before.Max(Math.Abs) > 4, "precondition: the lines below the sung line trail the list");

        rig.Engine.Cancel();
        var frames = AssertEasesToRest(rig, before, () => clock += 16);
        _out.WriteLine($"at rest after {frames} frames");
        Assert.True(frames > 3, $"the lines were back in place after {frames} frame(s)");
    }

    [AvaloniaFact]
    public async Task A_glide_starting_while_the_lines_ease_back_takes_them_from_where_they_are()
    {
        using var rig = await Mount();
        double clock = 0;
        await GlideMidway(rig, 5, v => clock = v, () => clock);
        rig.Engine.Cancel();
        clock += 16;
        Tick();
        var easing = rig.Translates();
        Assert.True(easing.Max(Math.Abs) > 2, "precondition: the lines are still easing back");

        // Past the scrub window, so the next line change glides.
        await Task.Delay((int)LyricsScrollDriver.ScrubWindowMs + 20);
        rig.Activate(22);
        Assert.Equal(LyricsScrollDriver.Route.Glide, rig.Engine.LastRoute);
        clock += 16;
        Tick();
        var glide = rig.Translates();
        var jump = easing.Zip(glide, (a, b) => Math.Abs(a - b)).Max();
        _out.WriteLine($"largest change on the glide's first frame: {jump:0.00} px");
        Assert.True(jump < 8, $"a line jumped {jump:0.00} px as the glide took over");

        for (var f = 0; f < 200 && rig.Engine.IsAnimating; f++)
        {
            clock += 16;
            Tick();
        }
        Assert.False(rig.Engine.IsAnimating);
        Assert.All(rig.Translates(), y => Assert.Equal(0, y));
    }
}
