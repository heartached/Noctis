using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>GitHub #286: what Skia's GPU cache no longer uses is purged while the app runs
/// (<see cref="GpuCacheTrim"/>). The purge itself needs a GPU context (checked on the real
/// screen); here: the marker joins the window, the periodic request runs, and a window without a
/// GPU context (the headless one) is left alone.</summary>
public class GpuCacheTrimTests
{
    [AvaloniaFact]
    public async Task Install_AddsTheMarker_AndAsksPeriodically()
    {
        var keep = GpuCacheTrim.Period;
        GpuCacheTrim.Period = TimeSpan.FromMilliseconds(30);
        try
        {
            var root = new Grid();
            var window = new Window { Width = 300, Height = 200, Content = root };
            var trim = GpuCacheTrim.Install(window);
            Assert.NotNull(trim);
            Assert.Contains(trim!, root.Children);
            Assert.False(trim!.IsHitTestVisible);
            window.Show();
            var deadline = Environment.TickCount64 + 5000;
            while (trim.Requests < 3 && Environment.TickCount64 < deadline)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.True(trim.Requests >= 3, $"only {trim.Requests} periodic request(s)");

            var before = trim.Requests;
            GpuCacheTrim.PurgeAll();
            Assert.Equal(before + 1, trim.Requests);

            window.Close();
            var afterClose = trim.Requests;
            GpuCacheTrim.PurgeAll(); // no window: nothing to ask
            await Task.Delay(120);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(afterClose, trim.Requests);
        }
        finally
        {
            GpuCacheTrim.Period = keep;
        }
    }

    /// <summary>An idle trim's collection is followed by a full purge (asked the instant a view was
    /// let go, the purge came before the view's resources were dropped).</summary>
    [AvaloniaFact]
    public async Task AfterAnIdleTrimsCollection_EverythingUnusedIsFreed()
    {
        var keep = (GpuCacheTrim.Period, GpuCacheTrim.AfterCollection, MemoryTrim.Quiet);
        GpuCacheTrim.Period = TimeSpan.FromHours(1); // no periodic request in this test
        GpuCacheTrim.AfterCollection = TimeSpan.FromMilliseconds(40);
        MemoryTrim.Quiet = TimeSpan.FromMilliseconds(20);
        try
        {
            var window = new Window { Width = 300, Height = 200, Content = new Grid() };
            var trim = GpuCacheTrim.Install(window)!;
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(0, trim.Requests);
            MemoryTrim.RequestAfterIdle("test");
            var deadline = Environment.TickCount64 + 20000;
            while (trim.Requests == 0 && Environment.TickCount64 < deadline)
            {
                await Task.Delay(20);
                Dispatcher.UIThread.RunJobs();
            }
            Assert.Equal(1, trim.Requests);
            window.Close();
        }
        finally
        {
            (GpuCacheTrim.Period, GpuCacheTrim.AfterCollection, MemoryTrim.Quiet) = keep;
        }
    }

    [AvaloniaFact]
    public void Install_WithoutAPanelRoot_DoesNothing()
    {
        var window = new Window { Content = new TextBlock() };
        Assert.Null(GpuCacheTrim.Install(window));
        GpuCacheTrim.PurgeAll();
    }
}
