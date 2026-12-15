using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Helpers;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #283: "the fans are running quite audible, even when the player is idling, but in the
/// Lyrics screen". The flowing lyrics backgrounds (Drift, Kawarp) asked for a frame on every
/// vsync for as long as the page was open, playing or not: a fullscreen redraw at the monitor's
/// refresh rate with nothing playing. Paused or stopped they now slow to a stop a moment after
/// the pause and the frame loop parks on that pose; play picks the motion up from there. While
/// playing nothing changes.
/// </summary>
public class PausedBackdropRestTests : IDisposable
{
    private readonly double _hold = FlowingArtworkAnimator.PauseHoldMs;
    private readonly double _ease = FlowingArtworkAnimator.PauseEaseMs;
    private readonly double _resume = FlowingArtworkAnimator.ResumeEaseMs;

    public PausedBackdropRestTests()
    {
        FlowingArtworkAnimator.PauseHoldMs = 100;
        FlowingArtworkAnimator.PauseEaseMs = 150;
        FlowingArtworkAnimator.ResumeEaseMs = 100;
    }

    public void Dispose()
    {
        FlowingArtworkAnimator.PauseHoldMs = _hold;
        FlowingArtworkAnimator.PauseEaseMs = _ease;
        FlowingArtworkAnimator.ResumeEaseMs = _resume;
    }

    private static T Field<T>(object o, string name) =>
        (T)o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(o)!;

    private static Window Show(Control content)
    {
        var win = new Window { Width = 320, Height = 160, Content = content };
        win.Show();
        win.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
        return win;
    }

    /// <summary>Frames for <paramref name="ms"/> of real time (the animations run on the clock).</summary>
    private static async Task FramesFor(int ms)
    {
        var until = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < until)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static double Rotation(Border layer) =>
        ((TransformGroup)layer.RenderTransform!).Children.OfType<RotateTransform>().Single().Angle;

    [AvaloniaFact]
    public async Task Drift_Paused_SlowsToAStopAndParks_PlayPicksUpFromThatPose()
    {
        var playing = true;
        var backdrop = new Grid();
        var layer1 = new Border();
        var layer2 = new Border();
        var glow = new Border();
        backdrop.Children.Add(layer1);
        backdrop.Children.Add(layer2);
        backdrop.Children.Add(glow);
        var host = new Grid { Width = 200, Height = 120, Children = { backdrop } };
        var flow = new FlowingArtworkAnimator(host, backdrop, layer1, layer2, glow, () => new BeatContext(0, 0, playing));
        var win = Show(host);
        try
        {
            flow.Enabled = true;
            await FramesFor(300);
            Assert.True(flow.IsRunning);

            // Playing: it never parks.
            await FramesFor(400);
            Assert.True(flow.IsRunning);

            playing = false;
            await FramesFor(150); // the hold: still moving
            Assert.True(flow.IsRunning);
            await FramesFor(600); // the slow-down, then parked
            Assert.False(flow.IsRunning);
            Assert.True(flow.IsRestingPaused);

            var parked = Rotation(layer1);
            await FramesFor(300);
            Assert.Equal(parked, Rotation(layer1));
            Assert.False(flow.IsRunning);

            // Play: the poll sees it and the motion goes on from the parked pose, no jump.
            playing = true;
            await FramesFor(400);
            Assert.True(flow.IsRunning);
            Assert.False(flow.IsRestingPaused);
            var moved = Rotation(layer1);
            Assert.NotEqual(parked, moved);
            Assert.True(Math.Abs(moved - parked) < 5, $"jumped {moved - parked}°");
        }
        finally
        {
            flow.Dispose();
            win.Close();
        }
    }

    [AvaloniaFact]
    public async Task Kawarp_Paused_SlowsToAStopAndParks_PlayResumesFromThatFrame()
    {
        var kawarp = new KawarpBackground { IsActive = true, Width = 200, Height = 80 };
        var win = Show(kawarp);
        try
        {
            await FramesFor(300);
            Assert.True(Field<bool>(kawarp, "_running"));

            kawarp.IsPlaying = false;
            await FramesFor(150);
            Assert.True(Field<bool>(kawarp, "_running"));
            await FramesFor(600);
            Assert.False(Field<bool>(kawarp, "_running"));

            var parked = Field<double>(kawarp, "_motionS");
            await FramesFor(300);
            Assert.Equal(parked, Field<double>(kawarp, "_motionS"));

            kawarp.IsPlaying = true;
            await FramesFor(300);
            Assert.True(Field<bool>(kawarp, "_running"));
            var moved = Field<double>(kawarp, "_motionS");
            Assert.True(moved > parked && moved - parked < 0.5, $"{parked} -> {moved}");
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task Kawarp_Playing_KeepsTheWallClockPace()
    {
        var kawarp = new KawarpBackground { IsActive = true, Width = 200, Height = 80 };
        var win = Show(kawarp);
        try
        {
            await FramesFor(100);
            var start = Field<double>(kawarp, "_motionS");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            await FramesFor(500);
            var advanced = Field<double>(kawarp, "_motionS") - start;
            // Every frame's time counts while playing (frames here come every ~10-20 ms).
            Assert.InRange(advanced, sw.Elapsed.TotalSeconds * 0.8, sw.Elapsed.TotalSeconds * 1.05);
        }
        finally { win.Close(); }
    }
}
