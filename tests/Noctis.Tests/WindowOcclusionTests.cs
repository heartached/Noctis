using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Helpers;
using Xunit;
using static Noctis.Helpers.WindowOcclusion;

namespace Noctis.Tests;

/// <summary>
/// 12-13: a Noctis window fully covered by another window kept decoding its music video unless
/// "Pause while in the background" was on. The region logic on made-up window lists (no real
/// windows), and the backdrop holding and resuming on a stand-in for the Win32 check.
/// </summary>
public class WindowOcclusionTests
{
    private static readonly Box Ours = new(100, 100, 1100, 800);

    private static Above Opaque(int l, int t, int r, int b) => new(new Box(l, t, r, b), true, false, false, true);

    [Fact]
    public void AMaximizedWindowAbove_CoversIt()
    {
        Assert.True(IsFullyCovered(Ours, [Opaque(0, 0, 1920, 1040)]));
    }

    [Fact]
    public void ExactlyTheSameRect_CoversIt()
    {
        Assert.True(IsFullyCovered(Ours, [Opaque(100, 100, 1100, 800)]));
    }

    [Fact]
    public void OnePixelLeftOver_IsVisible()
    {
        Assert.False(IsFullyCovered(Ours, [Opaque(101, 100, 1100, 800)]));
        Assert.False(IsFullyCovered(Ours, [Opaque(100, 100, 1100, 799)]));
    }

    [Fact]
    public void TwoWindowsSideBySide_CoverItTogether_ButNotWithAGap()
    {
        Assert.True(IsFullyCovered(Ours, [Opaque(0, 0, 600, 1040), Opaque(600, 0, 1920, 1040)]));
        Assert.False(IsFullyCovered(Ours, [Opaque(0, 0, 599, 1040), Opaque(600, 0, 1920, 1040)]));
    }

    [Fact]
    public void FourWindowsAroundAHole_LeaveItVisible_AFifthOverTheHoleCoversIt()
    {
        var frame = new List<Above>
        {
            Opaque(0, 0, 1920, 400),     // top band
            Opaque(0, 500, 1920, 1040),  // bottom band
            Opaque(0, 400, 500, 500),    // left of the hole
            Opaque(600, 400, 1920, 500), // right of the hole
        };
        Assert.False(IsFullyCovered(Ours, frame));
        frame.Add(Opaque(450, 350, 650, 550));
        Assert.True(IsFullyCovered(Ours, frame));
    }

    [Fact]
    public void MinimizedCloakedSeeThroughOrHiddenWindows_DoNotCount()
    {
        var all = new Box(0, 0, 1920, 1040);
        Assert.False(IsFullyCovered(Ours, [new Above(all, Visible: true, Minimized: true, Cloaked: false, Opaque: true)]));
        Assert.False(IsFullyCovered(Ours, [new Above(all, Visible: true, Minimized: false, Cloaked: true, Opaque: true)]));
        Assert.False(IsFullyCovered(Ours, [new Above(all, Visible: true, Minimized: false, Cloaked: false, Opaque: false)]));
        Assert.False(IsFullyCovered(Ours, [new Above(all, Visible: false, Minimized: false, Cloaked: false, Opaque: true)]));
    }

    [Fact]
    public void NothingAbove_OrAnEmptyTarget_IsNotCovered()
    {
        Assert.False(IsFullyCovered(Ours, []));
        Assert.False(IsFullyCovered(new Box(10, 10, 10, 50), [Opaque(0, 0, 1920, 1040)]));
    }

    [Fact]
    public void ACutUpLayout_GivesUpAsVisible()
    {
        // A comb of 1 px slivers leaves more pieces than the cap: "visible", never a guess.
        var comb = Enumerable.Range(0, MaxPieces + 10).Select(i => Opaque(100 + i * 3, 0, 101 + i * 3, 1040)).ToList();
        comb.Add(Opaque(0, 0, 1920, 1040));
        Assert.False(IsFullyCovered(Ours, comb));
    }

    [Fact]
    public void Subtract_SplitsIntoTheFourBands()
    {
        var left = Subtract([new Box(0, 0, 10, 10)], new Box(3, 3, 6, 6));
        Assert.Equal(4, left.Count);
        Assert.Equal(100 - 9, left.Sum(b => (b.Right - b.Left) * (b.Bottom - b.Top)));
    }

    [Fact]
    public void IsCovered_WithoutAHandle_CannotTell()
    {
        Assert.Null(WindowOcclusion.IsCovered(IntPtr.Zero));
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern IntPtr FindWindow(string? className, string? windowName);

    /// <summary>
    /// The cost of one real check, worst case: from the desktop window (Progman, the bottom of the
    /// Z-order) every top-level window is walked. Read-only (no window is made or touched).
    /// Explicit only: NOCTIS_OCCLUSION_PROBE=1.
    /// </summary>
    [Fact]
    public void Probe_CostOfOneCheck_FromTheBottomOfTheZOrder()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("NOCTIS_OCCLUSION_PROBE") == "1" && OperatingSystem.IsWindows(), "set NOCTIS_OCCLUSION_PROBE=1");
        var desktop = FindWindow("Progman", null);
        Assert.NotEqual(IntPtr.Zero, desktop);
        var answer = WindowOcclusion.IsCovered(desktop);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        const int n = 200;
        for (var i = 0; i < n; i++) WindowOcclusion.IsCovered(desktop);
        var ms = sw.Elapsed.TotalMilliseconds / n;
        var line = $"occlusion check from the bottom of the Z-order: {ms:0.000} ms per check (answer {answer?.ToString() ?? "unknown"})";
        var path = Environment.GetEnvironmentVariable("NOCTIS_MEMORY_OUT");
        if (!string.IsNullOrEmpty(path)) File.AppendAllText(path, line + Environment.NewLine);
        Assert.True(ms < 50, line);
    }

    // ── the backdrop ──

    private static (Window Win, VideoBackdrop Video) Page()
    {
        var video = new VideoBackdrop { SyncPosition = TimeSpan.FromSeconds(5) };
        var win = new Window { Width = 320, Height = 180, Content = video };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        return (win, video);
    }

    [AvaloniaFact]
    public void ACoveredWindow_HoldsTheVideo_AndUncoveredItPlaysAgain()
    {
        var saved = VideoBackdrop.OcclusionCheck;
        var covered = false;
        var checks = 0;
        VideoBackdrop.OcclusionCheck = _ => { checks++; return covered; };
        VideoBackdrop.SkipDecoderForTests = true;
        var (win, video) = Page();
        try
        {
            Assert.False(video.IsPollingOcclusion); // no video yet: nothing polled
            video.Source = Path.GetTempFileName();
            Assert.True(video.IsPollingOcclusion);
            Dispatcher.UIThread.RunJobs();
            Assert.False(video.IsHeld);

            covered = true;
            video.PollOcclusionForTests();
            Assert.True(video.IsOutOfView);
            Assert.True(video.IsHeld);

            covered = false;
            video.PollOcclusionForTests();
            Assert.False(video.IsOutOfView);
            Assert.False(video.IsHeld);
            Assert.True(checks >= 2);

            video.Source = null; // no video: the poll stops
            Assert.False(video.IsPollingOcclusion);
        }
        finally
        {
            win.Close();
            VideoBackdrop.SkipDecoderForTests = false;
            VideoBackdrop.OcclusionCheck = saved;
        }
    }

    [AvaloniaFact]
    public void ATrackChangeWhileCovered_WaitsParked_AndStartsOnceUncovered()
    {
        var saved = VideoBackdrop.OcclusionCheck;
        var covered = true;
        VideoBackdrop.OcclusionCheck = _ => covered;
        VideoBackdrop.SkipDecoderForTests = true;
        var (win, video) = Page();
        try
        {
            video.Source = Path.GetTempFileName();
            video.PollOcclusionForTests();
            Assert.True(video.IsOutOfView);
            var before = VideoBackdrop.ActiveCount;
            video.Source = Path.GetTempFileName(); // the next song, still covered
            Assert.True(video.IsParked);
            Assert.Equal(before - 1, VideoBackdrop.ActiveCount);
            Assert.True(video.IsPollingOcclusion); // parked: still watched

            covered = false;
            video.PollOcclusionForTests();
            Assert.False(video.IsParked);
            Assert.Equal(before, VideoBackdrop.ActiveCount);
        }
        finally
        {
            win.Close();
            VideoBackdrop.SkipDecoderForTests = false;
            VideoBackdrop.OcclusionCheck = saved;
        }
    }

    [AvaloniaFact]
    public void CannotTell_CountsAsVisible()
    {
        var saved = VideoBackdrop.OcclusionCheck;
        VideoBackdrop.OcclusionCheck = _ => null;
        VideoBackdrop.SkipDecoderForTests = true;
        var (win, video) = Page();
        try
        {
            video.Source = Path.GetTempFileName();
            video.PollOcclusionForTests();
            Assert.False(video.IsOutOfView);
        }
        finally
        {
            win.Close();
            VideoBackdrop.SkipDecoderForTests = false;
            VideoBackdrop.OcclusionCheck = saved;
        }
    }
}
