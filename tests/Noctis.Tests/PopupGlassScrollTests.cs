using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 11-14: scrolling inside a pop-up "sometimes 60 fps, sometimes 30, sometimes 10". With
/// Liquid Glass on, every scroll step inside a frosted card (the pop-up cards, the Settings sheet)
/// cost a second frame that repainted and re-blurred the whole card, its blur ring and its shadow
/// (PopupScrollCostTests' harness: 1.34 Mpx and two frames per wheel notch instead of 0.47 Mpx and
/// one), and on the GPU backend so did every frame in which anything moved in the page hidden
/// under the Settings scrim (a full Settings card, ~1 Mpx, every frame, for as long as it moved).
/// Two causes, both pinned here on a raster surface replaying the compositor:
///  - the compositor's dirty rect runs a pixel or two past what changed (Avalonia 12 inflates it
///    by 1 px and rounds out), so a list scrolling edge to edge inside the card read as "something
///    beside the panel changed";
///  - the GPU surface copy cannot be read back, so a partial frame could never rule out a change
///    beneath the frost. A host whose layers beneath only change as a whole now says so: the
///    pop-up card always, the Settings sheet while its scrim's opaque snapshot hides the app.
/// </summary>
public class PopupGlassScrollTests
{
    private const int W = 240, H = 140;
    private static readonly SKRect Panel = new(40, 30, 200, 110);
    private static readonly SKRectI PanelI = new(40, 30, 200, 110);
    private const float Sigma = 8;
    private static readonly SKRectI Whole = new(0, 0, W, H);

    private static void Beneath(SKCanvas c)
    {
        c.Clear(SKColors.Black);
        using var white = new SKPaint { Color = SKColors.White };
        c.DrawRect(new SKRect(W / 2f, 0, W, H), white);
        using var red = new SKPaint { Color = new SKColor(220, 40, 40) };
        c.DrawRect(new SKRect(60, 50, 90, 80), red);
    }

    private static SKPath PanelPath()
    {
        var path = new SKPath();
        path.AddRoundRect(new SKRoundRect(Panel, 18));
        return path;
    }

    /// <summary>One compositor frame: only <paramref name="dirty"/> is repainted; beneath is the
    /// same every frame (only the card's own content, drawn above the frost, changed).</summary>
    private static void Frame(SKSurface s, SKRectI dirty, Action<SKCanvas> op)
    {
        var c = s.Canvas;
        c.Save();
        c.ClipRect(SKRect.Create(dirty.Left, dirty.Top, dirty.Width, dirty.Height));
        Beneath(c);
        op(c);
        using var tint = new SKPaint { Color = new SKColor(37, 37, 37, 140), IsAntialias = true };
        c.DrawRoundRect(new SKRoundRect(Panel, 18), tint);
        c.Restore();
    }

    private static SKSurface NewSurface() => SKSurface.Create(new SKImageInfo(W, H, SKColorType.Bgra8888, SKAlphaType.Premul));

    internal static (int X, int Y) Where;
    private static int MaxDiff(SKSurface a, SKSurface b)
    {
        using var ia = a.Snapshot();
        using var ib = b.Snapshot();
        using var pa = SKBitmap.FromImage(ia);
        using var pb = SKBitmap.FromImage(ib);
        var max = 0;
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                var p = pa.GetPixel(x, y);
                var q = pb.GetPixel(x, y);
                var d = Math.Max(Math.Abs(p.Red - q.Red), Math.Max(Math.Abs(p.Green - q.Green), Math.Abs(p.Blue - q.Blue)));
                if (d > max) { max = d; Where = (x, y); }
            }
        return max;
    }

    private static SKRectI Inflated(SKRectI r, int left, int top, int right, int bottom) =>
        new(r.Left - left, r.Top - top, r.Right + right, r.Bottom + bottom);

    /// <summary>Repaints asked for by one partial frame of a list scrolling inside the panel, its
    /// dirty rect being <paramref name="dirty"/>; the frost must still match a full frame.</summary>
    private static int RepaintsAfterOneScrollStep(SKRectI dirty, bool gpu, bool beneathRepaintsWhole)
    {
        var repaints = 0;
        var cache = new GlassBackdropCache(() => repaints++);
        GlassBackdropCache.UnreadableForTests = gpu;
        try
        {
            using var s = NewSurface();
            using var path = PanelPath();
            Frame(s, Whole, c => cache.Draw(c, s, path, Sigma, 1, wholePanelRepainted: true, beneathRepaintsWhole: beneathRepaintsWhole));
            Frame(s, dirty, c => cache.Draw(c, s, path, Sigma, 1, wholePanelRepainted: false, beneathRepaintsWhole: beneathRepaintsWhole));

            using var reference = NewSurface();
            Frame(reference, Whole, c => GlassBlur.Draw(c, reference, Panel, path, Sigma));
            Assert.True(MaxDiff(s, reference) <= 1, $"the partial frame drifted by {MaxDiff(s, reference)} at {Where} dirty {dirty}");
            return repaints;
        }
        finally
        {
            GlassBackdropCache.UnreadableForTests = false;
            cache.Release();
        }
    }

    [Fact]
    public void AListScrollingEdgeToEdge_InsideTheCard_AsksForNoSecondFullFrame()
    {
        // The list's viewport is the panel's width; the compositor's 1 px inflation (and 1 px
        // round-out at a fractional position) puts the dirty rect just past both sides. (Rows
        // clear of the rounded corners: a partial frame across a corner's antialiased rim is off
        // by a few levels there with or without a follow-up, a separate matter.)
        Assert.Equal(0, RepaintsAfterOneScrollStep(Inflated(new SKRectI(40, 50, 200, 90), 1, 0, 1, 0), gpu: false, beneathRepaintsWhole: false));
        Assert.Equal(0, RepaintsAfterOneScrollStep(Inflated(new SKRectI(40, 50, 200, 90), 2, 1, 2, 1), gpu: false, beneathRepaintsWhole: false));
    }

    [Fact]
    public void AChangeReachingFurtherPastTheCard_StillAsksForOne()
    {
        // 3 px past the panel is more than the compositor's slack: something beside it changed.
        Assert.Equal(1, RepaintsAfterOneScrollStep(Inflated(new SKRectI(40, 50, 200, 90), 0, 0, 3, 0), gpu: false, beneathRepaintsWhole: false));
    }

    [Fact]
    public void TheBlurRing_IgnoresTheCompositorsSlack_ButNotARealChangeBesideThePanel()
    {
        Assert.False(GlassReachOp.ShouldRepaint(Inflated(new SKRectI(40, 50, 200, 90), 1, 0, 1, 0), PanelI, IntPtr.Zero, null));
        Assert.False(GlassReachOp.ShouldRepaint(Inflated(new SKRectI(40, 50, 200, 90), 2, 2, 2, 2), PanelI, IntPtr.Zero, null));
        Assert.True(GlassReachOp.ShouldRepaint(Inflated(new SKRectI(40, 50, 200, 90), 0, 0, 3, 0), PanelI, IntPtr.Zero, null));
        Assert.True(GlassReachOp.ShouldRepaint(new SKRectI(205, 80, 230, 95), PanelI, IntPtr.Zero, null));
    }

    [Fact]
    public void OnTheGpu_EveryPartialFrameAskedForAFullRepaint_UnlessBeneathRepaintsWhole()
    {
        var inside = new SKRectI(60, 50, 180, 90);
        // Raster: the copy is compared, nothing beneath changed, nothing more to do.
        Assert.Equal(0, RepaintsAfterOneScrollStep(inside, gpu: false, beneathRepaintsWhole: false));
        // GPU: the copy cannot be read, so a change beneath could never be ruled out...
        Assert.Equal(1, RepaintsAfterOneScrollStep(inside, gpu: true, beneathRepaintsWhole: false));
        // ...unless the host knows nothing beneath changes without repainting the whole panel.
        Assert.Equal(0, RepaintsAfterOneScrollStep(inside, gpu: true, beneathRepaintsWhole: true));
        // A change beside the panel is still news either way.
        Assert.Equal(1, RepaintsAfterOneScrollStep(new SKRectI(60, 50, 220, 90), gpu: true, beneathRepaintsWhole: true));
    }

    /// <summary>
    /// Owner 11-29 (Liquid Glass on while playing: ~10 % of a core more, app-wide): on the GPU every
    /// small partial frame of a panel (the island's seek bar, a playing indicator) was followed by a
    /// repaint of the whole panel, since the copy could not be compared. A small repainted area is
    /// now read back and compared: a child drawn above the frost asks for nothing more, a change
    /// beneath still asks for the full repaint, and a big area is still assumed changed.
    /// </summary>
    [Fact]
    public void OnTheGpu_ASmallPartialFrame_IsComparedByReadingBack()
    {
        var small = new SKRectI(80, 60, 110, 72);        // 30x12: a seek bar's fill
        var big = new SKRectI(60, 50, 180, 90);          // 120x40: more than MaxReadbackPixels
        Assert.True(small.Width * small.Height <= GlassBackdropCache.MaxReadbackPixels);
        Assert.True(big.Width * big.Height > GlassBackdropCache.MaxReadbackPixels);
        GlassBackdropCache.ReadBackForTests = true;
        try
        {
            var compares = GlassBackdropCache.ReadbackCompares;
            Assert.Equal(0, RepaintsAfterOneScrollStep(small, gpu: false, beneathRepaintsWhole: false));
            Assert.True(GlassBackdropCache.ReadbackCompares > compares, "the small frame was not read back");
            Assert.Equal(1, RepaintsAfterOneScrollStep(big, gpu: false, beneathRepaintsWhole: false));
            Assert.Equal(1, RepaintsAfterBeneathChanges(small));
        }
        finally { GlassBackdropCache.ReadBackForTests = false; }
    }

    /// <summary>One partial frame in which the content beneath the panel changed inside
    /// <paramref name="dirty"/>: repaints asked for.</summary>
    private static int RepaintsAfterBeneathChanges(SKRectI dirty)
    {
        var repaints = 0;
        var cache = new GlassBackdropCache(() => repaints++);
        try
        {
            using var s = NewSurface();
            using var path = PanelPath();
            Frame(s, Whole, c => cache.Draw(c, s, path, Sigma, 1, wholePanelRepainted: true));
            var c2 = s.Canvas;
            c2.Save();
            c2.ClipRect(SKRect.Create(dirty.Left, dirty.Top, dirty.Width, dirty.Height));
            Beneath(c2);
            using (var changed = new SKPaint { Color = SKColors.Magenta })
                c2.DrawRect(SKRect.Create(dirty.Left, dirty.Top, dirty.Width, dirty.Height), changed);
            cache.Draw(c2, s, path, Sigma, 1, wholePanelRepainted: false);
            c2.Restore();
            return repaints;
        }
        finally { cache.Release(); }
    }

    private static bool PumpUntil(Func<bool> condition, int budgetMs = 3000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < budgetMs)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (condition()) return true;
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        return condition();
    }

    [AvaloniaFact]
    public void ThePopUpCard_TellsItsFrostThatOnlyWholeLayersLieBeneathIt()
    {
        var host = new PillDialogHost { Content = new Border { Width = 400, Height = 240 } };
        var window = new Window { Width = 800, Height = 600, Background = Brushes.Transparent, Content = host };
        window.Show();
        try
        {
            Assert.True(PumpUntil(() => host.CardGlass != null));
            Assert.True(host.CardGlass!.BeneathRepaintsWhole);
            // Beneath the frost: the backdrop layer only, and it fills the host, so any change
            // in it repaints the whole card.
            var frame = Assert.IsAssignableFrom<Panel>(host.CardGlass.GetVisualParent());
            var root = Assert.IsAssignableFrom<Panel>(frame.GetVisualParent());
            Assert.Equal(new Control[] { host.BackdropLayer!, frame }, root.Children.ToArray());
            Assert.Same(host.CardGlass, frame.Children[0]);
        }
        finally { window.Close(); }
    }

    /// <summary>MainWindow's shape: the app layer and the scrim over it.</summary>
    private static (Window win, BlurredBackdrop scrim) BuildScrim(bool live)
    {
        var layer = new Panel { Background = Brushes.DarkSlateBlue, Children = { new Border { Width = 200, Height = 100, Background = Brushes.Orange } } };
        var scrim = new BlurredBackdrop { IsVisible = false, Opacity = 0, Target = layer, LiveBlur = live };
        var win = new Window { Width = 800, Height = 600, RequestedThemeVariant = ThemeVariant.Dark, Content = new Panel { Children = { layer, scrim } } };
        win.Show();
        PumpUntil(() => false, 60);
        return (win, scrim);
    }

    [AvaloniaFact]
    public void TheScrim_IsAnOpaqueCover_OnlyWhileItsSnapshotShowsAtFullStrength()
    {
        var (win, scrim) = BuildScrim(live: false);
        try
        {
            Assert.False(scrim.IsOpaqueCover);
            scrim.IsVisible = true;
            var prepare = scrim.PrepareAsync();
            Assert.True(PumpUntil(() => prepare.IsCompleted && scrim.HasSnapshot, 3000));
            Assert.False(scrim.IsOpaqueCover); // the layer is still at 0
            scrim.Opacity = 0.5;
            Assert.False(scrim.IsOpaqueCover);
            scrim.Opacity = 1;
            Assert.True(PumpUntil(() => scrim.IsOpaqueCover, 1000));

            // Background Blur to Off: the snapshot fades out under the plain dim, the app shows.
            BackdropSnapshot.BlurRadius = 0;
            Assert.False(scrim.IsOpaqueCover);
            BackdropSnapshot.BlurRadius = BackdropSnapshot.DefaultBlurRadius;
            Assert.True(PumpUntil(() => scrim.IsOpaqueCover, 2000));

            scrim.Opacity = 0;
            Assert.False(scrim.IsOpaqueCover);
            scrim.IsVisible = false;
            scrim.Release();
            scrim.Opacity = 1;
            Assert.False(scrim.IsOpaqueCover); // no snapshot
        }
        finally
        {
            BackdropSnapshot.BlurRadius = BackdropSnapshot.DefaultBlurRadius;
            win.Close();
        }
    }

    [AvaloniaFact]
    public void TheLiveBlur_IsNeverAnOpaqueCover()
    {
        AppGlass.Clear();
        var (win, scrim) = BuildScrim(live: true);
        try
        {
            scrim.IsVisible = true;
            var prepare = scrim.PrepareAsync();
            Assert.True(PumpUntil(() => prepare.IsCompleted, 3000));
            scrim.Opacity = 1;
            PumpUntil(() => false, 200);
            Assert.True(scrim.IsLive);
            Assert.False(scrim.IsOpaqueCover);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void TheSettingsFrost_FollowsTheScrimsOpaqueCover()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        AppGlass.Set(true, Colors.Black, Colors.Black); // the scrim then takes its snapshot
        var w = new Noctis.Views.MainWindow { Width = 1280, Height = 800 };
        try
        {
            w.Show();
            var scrim = w.FindControl<BlurredBackdrop>("SettingsScrim")!;
            var frost = w.FindControl<GlassPanel>("SettingsGlass")!;
            scrim.Target = w.FindControl<Panel>("AppContentLayer");
            Assert.False(frost.BeneathRepaintsWhole);

            PumpUntil(() => false, 300); // rendered once, as the app is before Settings opens
            scrim.IsVisible = true;
            var prepare = scrim.PrepareAsync();
            Assert.True(PumpUntil(() => prepare.IsCompleted && scrim.HasSnapshot, 3000), "no snapshot");
            scrim.Opacity = 1;
            Assert.True(PumpUntil(() => frost.BeneathRepaintsWhole, 2000), "the frost never heard the app is hidden");
            Assert.True(scrim.IsOpaqueCover);

            // The close fades the scrim (a 0.14 s transition): the app shows again from its first step.
            scrim.Opacity = 0;
            Assert.True(PumpUntil(() => !frost.BeneathRepaintsWhole, 1000));
            Assert.True(scrim.Opacity > 0, "the fade had already finished: the test missed its first step");
        }
        finally
        {
            AppGlass.Clear();
            w.Close();
        }
    }
}
