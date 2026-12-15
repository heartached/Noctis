using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The lyrics page's edge fade, carried by the lines standing in it instead of one mask over the
/// whole column (12-14: with the mask on the column, every sung word repainted all of it through
/// an off-screen layer; measured on the owner's GPU, 2.45 ms a frame against 0.87). The look must
/// not change: each line's piece is the column's own gradient, lined up with it.
/// </summary>
public class LyricsEdgeFadePerLineTests
{
    private readonly ITestOutputHelper _o;
    public LyricsEdgeFadePerLineTests(ITestOutputHelper o) => _o = o;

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

    private static (Window Win, LyricsView View, LyricsViewModel Vm) Open(double width, double height, bool video = false)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LyricsViewModel(player, new AppleFlowShotsTestsStubs.Lrc(), new AppleFlowShotsTestsStubs.NetEase(),
            new AppleFlowShotsTestsStubs.Metadata(), new TestPersistenceService(), new FakeLibraryService());
        vm.LyricLines.ReplaceAll(LyricsViewModel.ParseLrcContent(LyricsEdgeShotsTests.MakeLrc(40, 2.6)));
        if (video) player.CurrentMusicVideoPath = Path.Combine(Path.GetTempPath(), "noctis-no-such-clip.mp4");
        var view = new LyricsView { DataContext = vm };
        var win = new Window
        {
            Width = width, Height = height, Content = view,
            Background = new SolidColorBrush(Color.Parse("#22303C")), FontFamily = new FontFamily("fonts:Inter#Inter"),
        };
        win.Show();
        Pump();
        return (win, view, vm);
    }

    private static void PlayTo(LyricsViewModel vm, double second)
    {
        var update = typeof(LyricsViewModel).GetMethod("UpdateActiveLine",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        for (var s = Math.Max(0, second - 4); s < second; s += 1 / 30.0) update.Invoke(vm, [TimeSpan.FromSeconds(s)]);
        update.Invoke(vm, [TimeSpan.FromSeconds(second)]);
        Pump(1500);
    }

    /// <summary>Every block the fade can touch: the lines' containers and the scroll content's other children.</summary>
    private static List<Control> Blocks(LyricsView view)
    {
        var content = view.FindControl<StackPanel>("LyricsScrollContent")!;
        var items = view.FindControl<ItemsControl>("LyricsItemsControl")!;
        var blocks = new List<Control>();
        foreach (var child in content.Children)
        {
            if (ReferenceEquals(child, items)) blocks.AddRange(items.ItemsPanelRoot!.Children);
            else blocks.Add(child);
        }
        return blocks;
    }

    [AvaloniaTheory]
    [InlineData(1400, 900)]   // wide: the 1.1× zoom
    [InlineData(760, 900)]    // narrow
    public void OnlyLinesInAFadeZone_CarryTheFade_LinedUpWithTheColumns(double width, double height)
    {
        var (win, view, vm) = Open(width, height);
        try
        {
            PlayTo(vm, 40);
            var host = view.FindControl<Border>("LyricsContentHost")!;
            var mask = Assert.IsType<LinearGradientBrush>(view.EdgeMask);
            Assert.Null(host.OpacityMask);   // nothing over the whole column

            var h = host.Bounds.Height;
            int masked = 0, clear = 0, outOfView = 0;
            foreach (var block in Blocks(view))
            {
                var top = block.TranslatePoint(default, host)!.Value.Y;
                var bottom = top + block.Bounds.Height;
                var fadeTop = LyricsEdgeMaskTests.AlphaAt(mask.GradientStops, Math.Clamp(top / h, 0, 1));
                var fadeBottom = LyricsEdgeMaskTests.AlphaAt(mask.GradientStops, Math.Clamp(bottom / h, 0, 1));
                if (block.OpacityMask is LinearGradientBrush own)
                {
                    masked++;
                    // The column's gradient, in the line's own coordinates.
                    Assert.Same(mask.GradientStops, own.GradientStops);
                    Assert.Equal(RelativeUnit.Absolute, own.StartPoint.Unit);
                    Assert.Equal(-top, own.StartPoint.Point.Y, 2);
                    Assert.Equal(h - top, own.EndPoint.Point.Y, 2);
                    Assert.True(bottom > -40 && top < h + 40, $"a line out of view ({top:0}..{bottom:0}) carries a mask");
                }
                else
                {
                    Assert.Null(block.OpacityMask);
                    if (bottom <= 0 || top >= h) { outOfView++; continue; }
                    clear++;
                    // In view with no mask: the fade is at full strength over all of it.
                    Assert.True(fadeTop == 1 && fadeBottom == 1,
                        $"a line at {top:0}..{bottom:0} of {h:0} shows unfaded where the fade is {fadeTop:0.00}..{fadeBottom:0.00}");
                }
            }
            _o.WriteLine($"{width}x{height}: {masked} lines carry the fade, {clear} in view carry none, {outOfView} out of view");
            Assert.True(masked >= 2, "a line at the top and one at the bottom stand in the fade");
            Assert.True(clear >= 1, "the sung line carries no mask");
            Assert.True(outOfView >= 10, "lines out of view carry no mask");

            // The sung line: no mask, so a word lighting up repaints the word.
            var sung = Blocks(view).First(b => ReferenceEquals(b.DataContext, vm.LyricLines[vm.ActiveLineIndex]));
            Assert.Null(sung.OpacityMask);
        }
        finally
        {
            win.Close();
        }
    }

    [AvaloniaFact]
    public void TheFade_FollowsTheLinesAsTheyScroll_AndComesOffInTheOtherModes()
    {
        var (win, view, vm) = Open(1400, 900);
        try
        {
            PlayTo(vm, 40);
            var host = view.FindControl<Border>("LyricsContentHost")!;
            var sv = view.FindControl<ScrollViewer>("LyricsScrollViewer")!;

            void EveryMaskLinesUp()
            {
                foreach (var block in Blocks(view))
                    if (block.OpacityMask is LinearGradientBrush own)
                        Assert.Equal(-block.TranslatePoint(default, host)!.Value.Y, own.StartPoint.Point.Y, 2);
            }

            // The reader scrolls: the same lines stand somewhere else in the column.
            vm.IsAutoFollowPaused = true;
            var before = Blocks(view).Where(b => b.OpacityMask != null).ToList();
            sv.Offset = new Vector(0, sv.Offset.Y + 137);
            Pump(200);
            EveryMaskLinesUp();
            var after = Blocks(view).Where(b => b.OpacityMask != null).ToList();
            Assert.NotEmpty(after);
            Assert.False(before.SequenceEqual(after), "other lines stand in the fade after a scroll");

            // The old way, and none: no line keeps a piece.
            view.EdgeFade = LyricsView.EdgeFadeMode.Host;
            Pump(100);
            Assert.Same(view.EdgeMask, host.OpacityMask);
            Assert.DoesNotContain(Blocks(view), b => b.OpacityMask != null);
            view.EdgeFade = LyricsView.EdgeFadeMode.Off;
            Pump(100);
            Assert.Null(host.OpacityMask);
            Assert.DoesNotContain(Blocks(view), b => b.OpacityMask != null);
            view.EdgeFade = LyricsView.EdgeFadeMode.PerLine;
            Pump(100);
            Assert.Null(host.OpacityMask);
            Assert.Equal(after, Blocks(view).Where(b => b.OpacityMask != null).ToList());
        }
        finally
        {
            win.Close();
        }
    }

    /// <summary>
    /// The look, in pixels (real rendering only, NOCTIS_TEST_SKIA=1): the page drawn with the fade
    /// per line against the same page with one mask over the column, at several places in the
    /// song, wide, narrow and with the Audio / Video pill's clear band. NOCTIS_LYRICS_EDGE_SHOTS
    /// (a folder) also saves both pictures.
    /// </summary>
    [AvaloniaTheory]
    [InlineData("wide", 1400, 900, false)]
    [InlineData("wide-short", 1100, 640, false)]
    [InlineData("narrow", 760, 900, false)]
    [InlineData("wide-video", 1400, 900, true)]
    public void ThePageLooksTheSame_AsWithOneMaskOverTheColumn(string name, int width, int height, bool video)
    {
        if (!HeadlessTestApp.RealRendering) return;
        var dir = Environment.GetEnvironmentVariable("NOCTIS_LYRICS_EDGE_SHOTS");
        var (win, view, vm) = Open(width, height, video);
        try
        {
            foreach (var second in new[] { 40.0, 41.3, 60.0, 103.5 })
            {
                PlayTo(vm, second);
                // Hold still: no glide or fade may be under way in either picture.
                vm.IsAutoFollowPaused = true;
                Pump(900);

                view.EdgeFade = LyricsView.EdgeFadeMode.Host;
                Pump(400);
                using var hostShot = win.CaptureRenderedFrame()!;
                view.EdgeFade = LyricsView.EdgeFadeMode.PerLine;
                Pump(400);
                using var lineShot = win.CaptureRenderedFrame()!;
                view.EdgeFade = LyricsView.EdgeFadeMode.Off;
                Pump(400);
                using var offShot = win.CaptureRenderedFrame()!;
                view.EdgeFade = LyricsView.EdgeFadeMode.PerLine;
                vm.IsAutoFollowPaused = false;

                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                    hostShot.Save(Path.Combine(dir, $"fade-{name}-{second:0.0}-host.png"));
                    lineShot.Save(Path.Combine(dir, $"fade-{name}-{second:0.0}-line.png"));
                }

                var (worst, differing, total) = Compare(hostShot, lineShot);
                var (fadeWorst, fadeDiffering, _) = Compare(hostShot, offShot);
                _o.WriteLine($"{name} at {second:0.0} s: per line against one mask: largest channel difference {worst}, " +
                             $"{differing} of {total} pixels differ by more than 2; no fade against one mask: {fadeWorst}, {fadeDiffering} pixels");
                // The comparison means something: taking the fade off does change the picture.
                Assert.True(fadeDiffering > 500, $"{name} at {second}: the fade changes only {fadeDiffering} pixels");
                Assert.True(worst <= 2, $"{name} at {second}: a pixel differs by {worst}");
                Assert.True(differing <= total / 2000, $"{name} at {second}: {differing} of {total} pixels differ by more than 2");
            }
        }
        finally
        {
            win.Close();
        }
    }

    // ── The docked lyrics panel: the same fade, the same way ──

    private static (Window Win, LyricsPanelView Panel, LyricsViewModel Vm) OpenPanel()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LyricsViewModel(player, new AppleFlowShotsTestsStubs.Lrc(), new AppleFlowShotsTestsStubs.NetEase(),
            new AppleFlowShotsTestsStubs.Metadata(), new TestPersistenceService(), new FakeLibraryService());
        vm.LyricLines.ReplaceAll(LyricsViewModel.ParseLrcContent(LyricsEdgeShotsTests.MakeLrc(40, 2.6)));
        var panel = new LyricsPanelView { DataContext = vm };
        var win = new Window
        {
            Width = 420, Height = 760, Content = panel,
            Background = new SolidColorBrush(Color.Parse("#22303C")), FontFamily = new FontFamily("fonts:Inter#Inter"),
        };
        win.Show();
        Pump();
        return (win, panel, vm);
    }

    private static List<Control> PanelBlocks(LyricsPanelView panel)
    {
        var content = panel.FindControl<StackPanel>("PanelScrollContent")!;
        var items = panel.FindControl<ItemsControl>("PanelItemsControl")!;
        var blocks = new List<Control>();
        foreach (var child in content.Children)
        {
            if (ReferenceEquals(child, items)) blocks.AddRange(items.ItemsPanelRoot!.Children);
            else blocks.Add(child);
        }
        return blocks;
    }

    [AvaloniaFact]
    public void ThePanel_CarriesItsFadeOnTheLinesInIt_NotOverTheWholePanel()
    {
        var (win, panel, vm) = OpenPanel();
        try
        {
            PlayTo(vm, 40);
            var host = panel.FindControl<Border>("PanelLyricsHost")!;
            Assert.Null(host.OpacityMask);
            var h = host.Bounds.Height;
            var masked = 0;
            foreach (var block in PanelBlocks(panel))
            {
                var top = block.TranslatePoint(default, host)!.Value.Y;
                var bottom = top + block.Bounds.Height;
                if (block.OpacityMask is LinearGradientBrush own)
                {
                    masked++;
                    Assert.Same(panel.EdgeMask.GradientStops, own.GradientStops);
                    Assert.Equal(-top, own.StartPoint.Point.Y, 2);
                    Assert.Equal(h - top, own.EndPoint.Point.Y, 2);
                }
                else if (bottom > 0 && top < h)
                {
                    // In view with no mask: inside the full-strength middle 70%.
                    Assert.True(top >= h * 0.15 - 0.5 && bottom <= h * 0.85 + 0.5, $"a line at {top:0}..{bottom:0} of {h:0} shows unfaded in a fade zone");
                }
            }
            Assert.True(masked >= 2);
            var sung = PanelBlocks(panel).First(b => ReferenceEquals(b.DataContext, vm.LyricLines[vm.ActiveLineIndex]));
            Assert.Null(sung.OpacityMask);
        }
        finally
        {
            win.Close();
        }
    }

    [AvaloniaFact]
    public void ThePanelLooksTheSame_AsWithOneMaskOverIt()
    {
        if (!HeadlessTestApp.RealRendering) return;
        var (win, panel, vm) = OpenPanel();
        try
        {
            foreach (var second in new[] { 40.0, 41.3, 60.0, 103.5 })
            {
                PlayTo(vm, second);
                vm.IsAutoFollowPaused = true;
                Pump(900);
                panel.EdgeFadeAsOneMask = true;
                Pump(400);
                using var oneMask = win.CaptureRenderedFrame()!;
                panel.EdgeFadeAsOneMask = false;
                Pump(400);
                using var perLine = win.CaptureRenderedFrame()!;
                vm.IsAutoFollowPaused = false;

                var (worst, differing, total) = Compare(oneMask, perLine);
                _o.WriteLine($"panel at {second:0.0} s: per line against one mask: largest channel difference {worst}, {differing} of {total} pixels differ by more than 2");
                Assert.True(worst <= 2, $"panel at {second}: a pixel differs by {worst}");
            }
        }
        finally
        {
            win.Close();
        }
    }

    private static (int Worst, int Differing, int Total) Compare(Avalonia.Media.Imaging.WriteableBitmap a, Avalonia.Media.Imaging.WriteableBitmap b)
    {
        Assert.Equal(a.PixelSize, b.PixelSize);
        using var fa = a.Lock();
        using var fb = b.Lock();
        var bytes = fa.RowBytes * fa.Size.Height;
        var pa = new byte[bytes];
        var pb = new byte[bytes];
        System.Runtime.InteropServices.Marshal.Copy(fa.Address, pa, 0, bytes);
        System.Runtime.InteropServices.Marshal.Copy(fb.Address, pb, 0, bytes);
        int worst = 0, differing = 0;
        for (var i = 0; i + 3 < bytes; i += 4)
        {
            var d = Math.Max(Math.Abs(pa[i] - pb[i]), Math.Max(Math.Abs(pa[i + 1] - pb[i + 1]), Math.Abs(pa[i + 2] - pb[i + 2])));
            if (d > worst) worst = d;
            if (d > 2) differing++;
        }
        return (worst, differing, bytes / 4);
    }
}
