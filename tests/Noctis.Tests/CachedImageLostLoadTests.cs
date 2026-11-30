using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// A cover load whose end can no longer arrive must not slow every later test down. The headless
/// test session gives each test a new dispatcher; a load still decoding when its test ended
/// resumes on the old one, which nothing runs any more, so its pending count stayed up for the
/// rest of the run. In a full suite run (11-30) four such loads, left by four tests in the
/// first minutes, made every later cover test wait out its whole budget (60-120 s each).
/// </summary>
[Collection("ArtworkCache")]
public class CachedImageLostLoadTests : IDisposable
{
    private static readonly FieldInfo Pending =
        typeof(CachedImage).GetField("_pendingLoads", BindingFlags.NonPublic | BindingFlags.Static)!;

    public CachedImageLostLoadTests()
    {
        ArtworkCache.DisposeGrace = TimeSpan.Zero;
        ArtworkCache.ClearForTests();
    }

    public void Dispose()
    {
        ArtworkCache.DecoderOverride = null;
        ArtworkCache.ClearForTests();
        ArtworkCache.DisposeGrace = TimeSpan.FromSeconds(2);
    }

    [Fact]
    public void LoadsThatCanNoLongerEnd_AreWaitedForOnce_NotByEveryLaterCaller()
    {
        Assert.Equal(0, CachedImage.PendingLoads);
        Pending.SetValue(null, 3); // three loads lost with their test's dispatcher

        var first = Stopwatch.StartNew();
        CachedImage.WaitForLoadsForTests(TimeSpan.FromMilliseconds(300));
        Assert.True(first.ElapsedMilliseconds >= 250, $"the first caller waits its budget ({first.ElapsedMilliseconds} ms)");
        Assert.Equal(0, CachedImage.PendingLoads);

        var second = Stopwatch.StartNew();
        CachedImage.WaitForLoadsForTests(TimeSpan.FromSeconds(30));
        Assert.True(second.ElapsedMilliseconds < 2000, $"the next caller waited again ({second.ElapsedMilliseconds} ms)");
    }

    [AvaloniaFact]
    public void ALoadGivenUpOn_ThatEndsAfterAll_DoesNotCountBelowZero()
    {
        using var hold = new ManualResetEventSlim(false);
        using var entered = new ManualResetEventSlim(false);
        ArtworkCache.DecoderOverride = (_, width) =>
        {
            entered.Set();
            hold.Wait(TimeSpan.FromSeconds(30));
            return new WriteableBitmap(new PixelSize(width, width), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        };

        var image = new CachedImage { Width = 64, Height = 64, SourcePath = System.IO.Path.Combine("C:\\", "lost", "a.jpg") };
        var window = new Window { Width = 200, Height = 200, Content = image };
        window.Show();
        try
        {
            var until = Environment.TickCount64 + 30_000;
            while (!entered.IsSet && Environment.TickCount64 < until)
            {
                Dispatcher.UIThread.RunJobs();
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Thread.Sleep(5);
            }
            Assert.True(entered.IsSet, "the decode started");
            Assert.Equal(1, CachedImage.PendingLoads);

            // The decode is held: the wait runs out and gives up on the load.
            CachedImage.WaitForLoadsForTests(TimeSpan.FromMilliseconds(200));
            Assert.Equal(0, CachedImage.PendingLoads);

            // It ends after all: its count is gone already, so nothing is taken off again.
            hold.Set();
            until = Environment.TickCount64 + 30_000;
            while (image.Source is null && Environment.TickCount64 < until)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }
            Assert.NotNull(image.Source);
            Assert.Equal(0, CachedImage.PendingLoads);

            // A load started after that counts normally.
            hold.Reset();
            entered.Reset();
            image.SourcePath = System.IO.Path.Combine("C:\\", "lost", "b.jpg");
            until = Environment.TickCount64 + 30_000;
            while (!entered.IsSet && Environment.TickCount64 < until)
            {
                Dispatcher.UIThread.RunJobs();
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Thread.Sleep(5);
            }
            Assert.Equal(1, CachedImage.PendingLoads);
            hold.Set();
            CachedImage.WaitForLoadsForTests(TimeSpan.FromSeconds(30));
            Assert.Equal(0, CachedImage.PendingLoads);
        }
        finally
        {
            hold.Set();
            window.Close();
        }
    }
}
