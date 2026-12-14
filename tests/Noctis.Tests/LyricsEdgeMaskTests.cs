using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 11-29 (Halil, "Lyrics CutOff"): a line leaving the lyrics page at the top showed the
/// lower half of its letters under a straight cut. The page's fade mask started at 63% opacity
/// right at the scroller's hard clip (and, in wide mode, the 1.1× zoom carried the scroller's
/// bottom past the page, where lines met the window edge at ~88%).
/// </summary>
public class LyricsEdgeMaskTests
{
    private static void Pump(int ms = 300)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(2);
        } while (sw.ElapsedMilliseconds < ms);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The mask's alpha (0..1) at a relative offset, as the brush interpolates it.</summary>
    internal static double AlphaAt(GradientStops stops, double offset)
    {
        var sorted = stops.OrderBy(s => s.Offset).ToList();
        if (offset <= sorted[0].Offset) return sorted[0].Color.A / 255.0;
        for (var i = 1; i < sorted.Count; i++)
        {
            if (offset > sorted[i].Offset) continue;
            var a = sorted[i - 1];
            var b = sorted[i];
            var t = b.Offset > a.Offset ? (offset - a.Offset) / (b.Offset - a.Offset) : 1;
            return (a.Color.A + (b.Color.A - a.Color.A) * t) / 255.0;
        }
        return sorted[^1].Color.A / 255.0;
    }

    [Fact]
    public void EdgeMaskStops_FadeToNothingAtBothEdges_AndStayClearUnderThePill()
    {
        var stops = LyricsView.EdgeMaskStops(height: 860, clearTop: 0, visibleBottom: 798);
        Assert.Equal(0, AlphaAt(stops, 0));
        Assert.Equal(1, AlphaAt(stops, 0.15));
        Assert.Equal(1, AlphaAt(stops, 0.5));
        Assert.Equal(1, AlphaAt(stops, 798 / 860.0 - 0.15));
        Assert.Equal(0, AlphaAt(stops, 798 / 860.0));
        Assert.Equal(0, AlphaAt(stops, 1));
        // Rises and falls without a step.
        for (var o = 0.0; o < 0.15; o += 0.005)
            Assert.True(AlphaAt(stops, o + 0.005) >= AlphaAt(stops, o));

        var pill = LyricsView.EdgeMaskStops(height: 860, clearTop: 33, visibleBottom: 860);
        Assert.Equal(0, AlphaAt(pill, 33 / 860.0));
        Assert.True(AlphaAt(pill, 40 / 860.0) < 0.05, "text just under the pill must not read");
        Assert.Equal(1, AlphaAt(pill, 0.15));
    }

    private static (Window Win, LyricsView View, LyricsViewModel Vm) Open(double width, double height)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LyricsViewModel(player, new AppleFlowShotsTestsStubs.Lrc(), new AppleFlowShotsTestsStubs.NetEase(),
            new AppleFlowShotsTestsStubs.Metadata(), new TestPersistenceService(), new FakeLibraryService());
        vm.LyricLines.ReplaceAll(LyricsViewModel.ParseLrcContent(LyricsEdgeShotsTests.MakeLrc(30, 2.6)));
        var view = new LyricsView { DataContext = vm };
        var win = new Window { Width = width, Height = height, Content = view };
        win.Show();
        Pump();
        return (win, view, vm);
    }

    [AvaloniaTheory]
    [InlineData(1400, 900)]   // wide: the 1.1× zoom
    [InlineData(1100, 640)]   // a short wide window
    [InlineData(760, 900)]    // narrow
    public void LyricsFade_ReachesNothing_AtTheScrollersTopAndThePagesVisibleBottom(double width, double height)
    {
        var (win, view, _) = Open(width, height);
        try
        {
            var host = view.FindControl<Border>("LyricsContentHost")!;
            var mask = Assert.IsType<LinearGradientBrush>(view.EdgeMask);
            // Was #A0 (63%) at the clip: the top line's letters were sliced.
            Assert.Equal(0, AlphaAt(mask.GradientStops, 0));
            // Where the page ends inside the host (wide mode: the zoom pushes the host past it).
            var pageBottom = view.TranslatePoint(new Point(0, view.Bounds.Height), host)!.Value.Y;
            var visible = Math.Min(host.Bounds.Height, pageBottom) / host.Bounds.Height;
            Assert.True(AlphaAt(mask.GradientStops, visible) < 0.01,
                $"alpha {AlphaAt(mask.GradientStops, visible):0.00} at the page's bottom edge");
            // The reading zone is untouched.
            Assert.Equal(1, AlphaAt(mask.GradientStops, 0.32));
            Assert.Equal(1, AlphaAt(mask.GradientStops, 0.6));
        }
        finally
        {
            win.Close();
        }
    }

    [AvaloniaFact]
    public void WithAMusicVideo_NoReadableLineRunsIntoTheAudioVideoPill()
    {
        var (win, view, vm) = Open(1400, 900);
        try
        {
            var host = view.FindControl<Border>("LyricsContentHost")!;
            vm.Player.CurrentMusicVideoPath = Path.Combine(Path.GetTempPath(), "noctis-no-such-clip.mp4");
            Pump();
            // The switch (and its band) come with the video's first picture (12-01 b).
            view.FindControl<Noctis.Controls.VideoBackdrop>("MusicVideo")!.PresentForTests(new Avalonia.Media.Imaging.WriteableBitmap(
                new PixelSize(16, 9), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul));
            Pump();
            var pill = view.FindControl<Border>("MusicVideoSwitch")!;
            // In page coordinates, whatever panel holds the switch.
            var pillBottom = pill.Bounds.Height > 0 ? pill.TranslatePoint(new Point(0, pill.Bounds.Height), view)!.Value.Y : 48;
            var mask = Assert.IsType<LinearGradientBrush>(view.EdgeMask);
            // The pill's bottom edge in the host's (zoomed) space.
            var y = view.TranslatePoint(new Point(0, pillBottom), host)!.Value.Y;
            Assert.True(y > 0, "the pill reaches into the lyrics column in wide mode");
            Assert.True(AlphaAt(mask.GradientStops, y / host.Bounds.Height) < 0.01,
                $"alpha {AlphaAt(mask.GradientStops, y / host.Bounds.Height):0.00} at the pill's bottom");

            // No video: the band is not reserved.
            vm.Player.CurrentMusicVideoPath = null;
            Pump();
            mask = Assert.IsType<LinearGradientBrush>(view.EdgeMask);
            Assert.True(AlphaAt(mask.GradientStops, y / host.Bounds.Height) > 0.05);
        }
        finally
        {
            vm.Player.CurrentMusicVideoPath = null;
            win.Close();
        }
    }

    /// <summary>The side lyrics panel had the same 63% stop at its scroller's clip.</summary>
    [AvaloniaFact]
    public void LyricsPanelFade_ReachesNothing_AtBothClipEdges()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LyricsViewModel(player, new AppleFlowShotsTestsStubs.Lrc(), new AppleFlowShotsTestsStubs.NetEase(),
            new AppleFlowShotsTestsStubs.Metadata(), new TestPersistenceService(), new FakeLibraryService());
        var panel = new LyricsPanelView { DataContext = vm };
        var win = new Window { Width = 420, Height = 760, Content = panel };
        try
        {
            win.Show();
            Pump(100);
            var host = panel.FindControl<Border>("PanelLyricsHost")!;
            Assert.Null(host.OpacityMask);   // carried by the lines, not one mask over the panel
            var mask = panel.EdgeMask;
            Assert.Equal(0, AlphaAt(mask.GradientStops, 0));
            Assert.Equal(0, AlphaAt(mask.GradientStops, 1));
            Assert.Equal(1, AlphaAt(mask.GradientStops, 0.5));
        }
        finally
        {
            win.Close();
        }
    }
}
