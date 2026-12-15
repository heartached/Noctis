using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Helpers;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 11-14/15: Settings over the live blur (Liquid Glass off) was choppy, scrolling or at
/// rest. Any change under a BlurEffect makes Avalonia repaint the whole effect visual, so with
/// anything moving behind the sheet the whole window was re-rendered and re-blurred every frame
/// (harness: 2.52 Mpx every frame). Once the scrim is fully up a stand-in takes over: the app's
/// host is skipped, and the blur is drawn around the sheet from a low-resolution render of the
/// app, retaken only when something behind changes, at most ~30 times a second.
/// </summary>
public class BlurredBackdropStandInTests : IDisposable
{
    public void Dispose()
    {
        BackdropSnapshot.BlurRadius = BackdropSnapshot.DefaultBlurRadius;
        AppGlass.Clear();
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

    internal sealed record Scene(Window Win, Panel Host, Panel Layer, BlurredBackdrop Scrim, Border Sheet, ScrollViewer Scroll, TranslateTransform Lyric);

    /// <summary>MainWindow's shape: the app layer (stripes and a moving "lyric line") alone in its
    /// host, the scrim over it, and an opaque sheet with a scrollable list over both.</summary>
    internal static Scene Build(bool live = true, double interfaceSize = 1, bool withHost = true, bool withHole = true)
    {
        var lyric = new TranslateTransform();
        var layer = new Panel
        {
            Background = new SolidColorBrush(Color.FromRgb(20, 18, 30)),
            Children =
            {
                new StackPanel
                {
                    Children =
                    {
                        new Border { Height = 120, Background = Brushes.OrangeRed },
                        new Border { Height = 120, Background = Brushes.SteelBlue },
                        new Border { Height = 120, Background = Brushes.Gold },
                    },
                },
                new Border
                {
                    Width = 160, Height = 40, Background = Brushes.White, RenderTransform = lyric,
                    HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                    Margin = new Thickness(60, 400, 0, 0),
                },
            },
        };
        var host = new Panel { Children = { layer } };
        var rows = new StackPanel();
        for (var i = 0; i < 60; i++) rows.Children.Add(new Border { Height = 40, Margin = new Thickness(0, 0, 0, 4), Background = Brushes.DimGray });
        var scroll = new ScrollViewer { Content = rows };
        var sheet = new Border { Width = 400, Height = 300, Background = Brushes.Black, CornerRadius = new CornerRadius(20), Child = scroll };
        var scrim = new BlurredBackdrop
        {
            IsVisible = false, Opacity = 0, Target = layer, LiveBlur = live,
            TargetHost = withHost ? host : null, Hole = withHole ? sheet : null,
        };
        var root = new Panel { Children = { host, scrim, sheet } };
        var win = new Window
        {
            Width = 800, Height = 600, RequestedThemeVariant = ThemeVariant.Dark, Background = Brushes.Black,
            Content = interfaceSize == 1
                ? root
                : new LayoutTransformControl { LayoutTransform = new ScaleTransform(interfaceSize, interfaceSize), Child = root },
        };
        win.Show();
        PumpUntil(() => false, 80);
        return new Scene(win, host, layer, scrim, sheet, scroll, lyric);
    }

    internal static void Open(BlurredBackdrop scrim)
    {
        scrim.IsVisible = true;
        var prepare = scrim.PrepareAsync();
        Assert.True(PumpUntil(() => prepare.IsCompleted, 3000), "PrepareAsync never finished");
        scrim.Opacity = 1;
        PumpUntil(() => false, 60);
    }

    internal static void Close(BlurredBackdrop scrim)
    {
        scrim.Opacity = 0;
        scrim.IsVisible = false;
        scrim.Release();
    }

    private static double RadiusOn(Visual target) => Assert.IsAssignableFrom<IBlurEffect>(target.Effect).Radius;

    [AvaloniaFact]
    public void FullyUp_TheStandInTakesOver_AroundTheSheet()
    {
        var s = Build();
        try
        {
            Open(s.Scrim);
            var dim = s.Scrim.DimLayer.Opacity;
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000), "no stand-in");
            // The app is skipped (its host at 0) but itself untouched, without the effect.
            Assert.Null(s.Layer.Effect);
            Assert.Equal(1, s.Layer.Opacity);
            Assert.Equal(0, s.Host.Opacity);
            Assert.True(s.Scrim.IsTargetHostHidden);
            Assert.Equal(dim, s.Scrim.DimLayer.Opacity);
            // Four bands around the opaque sheet, none over its inside.
            var bands = s.Scrim.Bands.Where(b => b.IsVisible).ToList();
            Assert.Equal(4, bands.Count);
            var sheet = s.Sheet.Bounds;
            var inner = sheet.Deflate(s.Sheet.CornerRadius.TopLeft + 1);
            foreach (var band in bands)
            {
                Assert.NotNull(band.Source);
                Assert.False(band.Bounds.Intersects(inner.Deflate(1)), $"a band {band.Bounds} covers the sheet's inside {inner}");
            }
            Assert.Equal(1, s.Scrim.StandInEntries);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    [AvaloniaFact]
    public void NothingMovingBehind_NoRetakes()
    {
        var s = Build();
        try
        {
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
            PumpUntil(() => false, 600);
            Assert.Equal(0, s.Scrim.RetakeCount);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    [AvaloniaFact]
    public void SomethingMovingBehind_IsRetaken_AtMostThirtyTimesASecond_AndStopsWhenItStops()
    {
        var s = Build();
        try
        {
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 1000)
            {
                s.Lyric.X = (s.Lyric.X + 3) % 300;
                PumpUntil(() => false, 8);
            }
            var during = s.Scrim.RetakeCount;
            Assert.InRange(during, 4, 34);
            // It stops: one trailing retake at most, then nothing. The line's last steps can leave
            // only a sliver of it beside the sheet, a small change, whose retake comes up to
            // AmbientRetakeInterval after the last one (measured: x 176..198 of a 160 px line).
            PumpUntil(() => false, (int)(BlurredBackdrop.TrailingRetakeDelay + BlurredBackdrop.AmbientRetakeInterval).TotalMilliseconds + 300);
            var settled = s.Scrim.RetakeCount;
            Assert.InRange(settled - during, 0, 4); // the one in flight, the trailing one (headless: and a scroll bar fading)
            PumpUntil(() => false, 500);
            Assert.Equal(settled, s.Scrim.RetakeCount);
            Assert.True(s.Scrim.IsStandingIn);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    [AvaloniaFact]
    public void ScrollingTheSheet_RetakesNothing()
    {
        if (!HeadlessTestApp.RealRendering)
            Assert.Skip("the change probe reads the frame's dirty rect: needs real Skia rendering (NOCTIS_TEST_SKIA=1)");
        var s = Build();
        try
        {
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
            PumpUntil(() => false, 300);
            var before = s.Scrim.RetakeCount;
            for (var i = 1; i <= 30; i++)
            {
                s.Scroll.Offset = new Vector(0, i * 20);
                PumpUntil(() => false, 10);
            }
            PumpUntil(() => false, 300);
            Assert.Equal(before, s.Scrim.RetakeCount);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    /// <summary>
    /// Owner 11-29 ("scrolling inside of the settings feels like 30fps"): with a song playing, the
    /// island's progress just below the card is a change behind every frame, and each retake (two
    /// renders of the whole app) cost a missed frame in the middle of the scroll, ~21 times a
    /// second. While the sheet scrolls the retakes wait; once it settles the blur catches up.
    /// </summary>
    [AvaloniaFact]
    public void SomethingMovingBehind_WhileTheSheetScrolls_RetakesWaitForTheScrollToSettle()
    {
        var s = Build();
        try
        {
            s.Scrim.HoldRetakesWhileScrolling(s.Sheet);
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
            PumpUntil(() => false, (int)BlurredBackdrop.TrailingRetakeDelay.TotalMilliseconds + 300);
            var before = s.Scrim.RetakeCount;

            // Scrolling, with the lyric line moving behind: nothing is retaken (well under the cap).
            var sw = Stopwatch.StartNew();
            var offset = 0.0;
            while (sw.ElapsedMilliseconds < 700)
            {
                s.Lyric.X = (s.Lyric.X + 3) % 300;
                offset = (offset + 6) % 1500;
                s.Scroll.Offset = new Vector(0, offset);
                PumpUntil(() => false, 8);
            }
            Assert.InRange(s.Scrim.RetakeCount - before, 0, 1); // one already in flight at most

            // The scroll stops, the lyric keeps moving: retakes resume.
            var stopped = s.Scrim.RetakeCount;
            sw.Restart();
            while (sw.ElapsedMilliseconds < 600)
            {
                s.Lyric.X = (s.Lyric.X + 3) % 300;
                PumpUntil(() => false, 8);
            }
            Assert.True(s.Scrim.RetakeCount - stopped >= 3, $"retakes did not resume: {s.Scrim.RetakeCount - stopped}");
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    /// <summary>A scroll that goes on and on still lets a retake through about once a second
    /// (<see cref="BlurredBackdrop.ScrollRetakeMaxHold"/>), so the blur never falls far behind.</summary>
    [AvaloniaFact]
    public void ALongScroll_StillRetakes_AboutOnceASecond()
    {
        var s = Build();
        try
        {
            s.Scrim.HoldRetakesWhileScrolling(s.Sheet);
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
            PumpUntil(() => false, (int)BlurredBackdrop.TrailingRetakeDelay.TotalMilliseconds + 300);
            var before = s.Scrim.RetakeCount;
            var sw = Stopwatch.StartNew();
            var offset = 0.0;
            while (sw.ElapsedMilliseconds < 2600)
            {
                s.Lyric.X = (s.Lyric.X + 3) % 300;
                offset = (offset + 6) % 1500;
                s.Scroll.Offset = new Vector(0, offset);
                PumpUntil(() => false, 8);
            }
            // 2.6 s of scrolling: the caps at ~1 s and ~2 s (plus one in flight at the start).
            Assert.InRange(s.Scrim.RetakeCount - before, 2, 4);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    /// <summary>
    /// Owner 11-29 (Settings open with a song playing: 20-44 % of a core and hundreds of MB, as long
    /// as the sheet stays open): the island's seek bar below the card repainted a ~34x9 px sliver
    /// about ten times a second and each one was a full retake. A change that small behind the
    /// sheet is retaken about once a second; a big one still at once.
    /// </summary>
    [AvaloniaFact]
    public void ASmallChangeBehind_IsRetaken_AboutOnceASecond()
    {
        if (!HeadlessTestApp.RealRendering)
            Assert.Skip("the change probe reads the frame's dirty rect: needs real Skia rendering (NOCTIS_TEST_SKIA=1)");
        var s = Build();
        try
        {
            var tick = new TranslateTransform();
            s.Layer.Children.Add(new Border
            {
                Width = 6, Height = 4, Background = Brushes.White, RenderTransform = tick,
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(300, 520, 0, 0), // below the sheet (150..450)
            });
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
            PumpUntil(() => false, (int)BlurredBackdrop.TrailingRetakeDelay.TotalMilliseconds + 300);
            var before = s.Scrim.RetakeCount;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 2500)
            {
                tick.X = (tick.X + 1) % 20;
                PumpUntil(() => false, 30);
            }
            // ~80 small changes in 2.5 s: one retake a second (plus one in flight at the start).
            Assert.InRange(s.Scrim.RetakeCount - before, 1, 4);

            // A big change meanwhile (the lyric line, wide of the sheet) is retaken at once.
            PumpUntil(() => false, 200);
            var beforeBig = s.Scrim.RetakeCount;
            s.Lyric.X += 40;
            Assert.True(PumpUntil(() => s.Scrim.RetakeCount > beforeBig, 300), "a big change waited for the small-change interval");
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    /// <summary>The rule itself: what counts as small, and the union of the sheet's own repaint with
    /// a small change seen before it (one dirty rect a frame).</summary>
    [AvaloniaFact]
    public void ChangeProbe_SmallAndBigChanges()
    {
        var probe = new ChangeProbe(_ => { }) { SmallArea = 1000 };
        var hole = new SkiaSharp.SKRect(100, 100, 500, 400);
        var t = Stopwatch.GetTimestamp();
        // A seek-bar sliver just below the sheet: small, and it is remembered.
        Assert.True(probe.IsSmall(new SkiaSharp.SKRect(200, 398, 240, 407), hole, t));
        // A hover on the sheet repainted in the same frame: the bounds span the gap, still small.
        Assert.True(probe.IsSmall(new SkiaSharp.SKRect(150, 200, 480, 407), hole, t));
        // The page behind changing beside the sheet: big.
        Assert.False(probe.IsSmall(new SkiaSharp.SKRect(0, 150, 300, 200), hole, t));
        // A wide strip crossing the sheet (a visualizer behind it): big.
        Assert.False(probe.IsSmall(new SkiaSharp.SKRect(20, 300, 580, 313), hole, t));
        // Without a hole (a see-through sheet) only the area counts.
        Assert.True(probe.IsSmall(new SkiaSharp.SKRect(10, 10, 30, 30), SkiaSharp.SKRect.Empty, t));
        Assert.False(probe.IsSmall(new SkiaSharp.SKRect(10, 10, 60, 60), SkiaSharp.SKRect.Empty, t));
        // Once the small change has not been seen for a while, the sheet + gap union is big again.
        var later = t + (long)((ChangeProbe.AmbientZoneLife.TotalSeconds + 1) * Stopwatch.Frequency);
        Assert.False(probe.IsSmall(new SkiaSharp.SKRect(150, 200, 480, 460), hole, later));
        // No size known yet: every change is big.
        Assert.False(new ChangeProbe(_ => { }).IsSmall(new SkiaSharp.SKRect(0, 0, 1, 1), SkiaSharp.SKRect.Empty, t));
    }

    // ── SheetCover (owner 11-30: what lies under the still copy may stop its frame-driven work) ──

    /// <summary>The app under the stand-in is covered exactly while the copy hides it; every way
    /// the copy comes down uncovers it, and each change is announced.</summary>
    [AvaloniaFact]
    public void TheStillCopy_CoversTheApp_AndEveryWayDownUncoversIt()
    {
        var changes = 0;
        void Count(object? sender, EventArgs e) => changes++;
        SheetCover.Changed += Count;
        try
        {
            // Opened, then the close fade starts (Escape, a click outside, the X: all end the
            // sheet the same way, by fading the scrim out).
            var s = Build();
            try
            {
                Assert.False(SheetCover.IsCovered(s.Layer));
                Open(s.Scrim);
                Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
                Assert.True(SheetCover.IsCovered(s.Layer));
                Assert.False(SheetCover.IsCovered(s.Sheet)); // the sheet itself is not under it
                var seen = changes;
                s.Scrim.Opacity = 0.9;
                Assert.False(SheetCover.IsCovered(s.Layer));
                Assert.True(changes > seen);
            }
            finally { Close(s.Scrim); s.Win.Close(); }

            // Background Blur switched off from the sheet: the plain dim shows the app.
            s = Build();
            try
            {
                Open(s.Scrim);
                Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
                BackdropSnapshot.BlurRadius = 0;
                PumpUntil(() => false, 50);
                Assert.False(SheetCover.IsCovered(s.Layer));
            }
            finally { Close(s.Scrim); s.Win.Close(); BackdropSnapshot.BlurRadius = BackdropSnapshot.DefaultBlurRadius; }

            // The window closed (the scrim leaves the tree) while covered.
            s = Build();
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
            Assert.True(SheetCover.IsCovered(s.Layer));
            s.Win.Close();
            Assert.False(SheetCover.IsCovered(s.Layer));
        }
        finally { SheetCover.Changed -= Count; }
    }

    /// <summary>Liquid Glass switched from the open sheet keeps the app covered (the opaque
    /// snapshot hides it as the stand-in did), and closing the sheet uncovers it.</summary>
    [AvaloniaFact]
    public void LiquidGlassToggledUnderTheSheet_StaysCovered_UntilItCloses()
    {
        var s = Build();
        try
        {
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
            AppGlass.Set(true, Colors.Black, Colors.Black);
            Assert.True(PumpUntil(() => s.Scrim.IsOpaqueCover, 3000));
            Assert.True(SheetCover.IsCovered(s.Layer));
            AppGlass.Clear();
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 3000));
            Assert.True(SheetCover.IsCovered(s.Layer));
            Close(s.Scrim);
            Assert.False(SheetCover.IsCovered(s.Layer));
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    /// <summary>Coverage is read from the ancestors when asked: a visual taken out from under the
    /// hidden host (a page navigated away, PageDeck keeping it) is not covered, and comes back
    /// covered only while it is under it again.</summary>
    [AvaloniaFact]
    public void AVisualMovedOutFromUnderTheCopy_IsNotCovered()
    {
        var s = Build();
        try
        {
            var page = new Border { Width = 50, Height = 50 };
            s.Layer.Children.Add(page);
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
            Assert.True(SheetCover.IsCovered(page));
            s.Layer.Children.Remove(page);
            Assert.False(SheetCover.IsCovered(page));
            s.Layer.Children.Add(page);
            Assert.True(SheetCover.IsCovered(page));
            Close(s.Scrim);
            Assert.False(SheetCover.IsCovered(page));
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    /// <summary>An animated layer under the copy asks for no frames and holds its pose; once the
    /// copy comes down it runs again from that pose.</summary>
    [AvaloniaFact]
    public void AFlowingBackgroundUnderTheCopy_ParksAndResumes()
    {
        var s = Build();
        try
        {
            var host = new Panel { Width = 200, Height = 120 };
            var backdrop = new Panel();
            var l1 = new Border();
            var l2 = new Border();
            var glow = new Border();
            backdrop.Children.Add(l1);
            backdrop.Children.Add(l2);
            host.Children.Add(backdrop);
            host.Children.Add(glow);
            s.Layer.Children.Add(host);
            PumpUntil(() => false, 30);
            using var flow = new FlowingArtworkAnimator(host, backdrop, l1, l2, glow, () => default) { Enabled = true };
            Assert.True(PumpUntil(() => flow.IsRunning, 1000), "the animator never started");

            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
            Assert.True(PumpUntil(() => !flow.IsRunning, 500), "the animator kept running under the copy");
            var pose = (l1.RenderTransform as TransformGroup)?.Value;
            PumpUntil(() => false, 200);
            Assert.Equal(pose, (l1.RenderTransform as TransformGroup)?.Value);

            Close(s.Scrim);
            Assert.True(PumpUntil(() => flow.IsRunning, 1000), "the animator did not resume");
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    [AvaloniaFact]
    public void AVisualizerUnderTheCopy_ParksAndResumes()
    {
        var s = Build();
        try
        {
            var bars = new SpectrumVisualizer { Width = 200, Height = 60, IsActive = true };
            s.Layer.Children.Add(bars);
            Assert.True(PumpUntil(() => bars.IsRunning, 1000), "the visualizer never started");
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
            Assert.True(PumpUntil(() => !bars.IsRunning, 500), "the visualizer kept running under the copy");
            Close(s.Scrim);
            Assert.True(PumpUntil(() => bars.IsRunning, 1000), "the visualizer did not resume");
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    [AvaloniaFact]
    public void ANewBlurStrength_IsRetaken_InPlace()
    {
        var s = Build();
        try
        {
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
            var before = s.Scrim.RetakeCount;
            BackdropSnapshot.BlurRadius = 4;
            Assert.True(PumpUntil(() => s.Scrim.RetakeCount > before, 1000), "no retake for the new strength");
            Assert.True(s.Scrim.IsStandingIn);
            Assert.Null(s.Layer.Effect);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    [AvaloniaFact]
    public void TheCloseFade_RunsOnTheLiveBlur_AndClosingLeavesTheAppAsItWas()
    {
        var s = Build();
        try
        {
            Open(s.Scrim);
            var full = BlurredBackdrop.LiveRadiusFor(BackdropSnapshot.BlurRadius);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));

            s.Scrim.Opacity = 0.6;
            Assert.False(s.Scrim.IsStandingIn);
            Assert.False(s.Host.IsSet(Visual.OpacityProperty));
            Assert.Equal(full * 0.6, RadiusOn(s.Layer), 3);
            Assert.False(s.Scrim.Bands.Any(b => b.IsVisible && s.Scrim.IsStandingIn));

            Close(s.Scrim);
            Assert.Null(s.Layer.Effect);
            Assert.False(s.Layer.IsSet(Visual.ClipToBoundsProperty));
            Assert.False(s.Layer.IsSet(Visual.OpacityProperty));
            Assert.False(s.Host.IsSet(Visual.OpacityProperty));
            PumpUntil(() => false, 400);
            Assert.False(s.Scrim.IsStandingIn);
            Assert.Null(s.Layer.Effect);
            Assert.Equal(1, s.Host.Opacity);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    [AvaloniaFact]
    public void ClosingBeforeTheFirstFrameLands_StaysClosed()
    {
        var s = Build();
        try
        {
            s.Scrim.IsVisible = true;
            var prepare = s.Scrim.PrepareAsync();
            Assert.True(PumpUntil(() => prepare.IsCompleted, 3000));
            s.Scrim.Opacity = 1; // the stand-in's first render is on its way
            Close(s.Scrim);
            PumpUntil(() => false, 300);
            Assert.False(s.Scrim.IsStandingIn);
            Assert.Equal(0, s.Scrim.StandInEntries);
            Assert.Null(s.Layer.Effect);
            Assert.Equal(1, s.Host.Opacity);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    [AvaloniaFact]
    public void DuringTheOpenFade_ItStaysLive()
    {
        var s = Build();
        try
        {
            s.Scrim.Transitions = null;
            s.Scrim.IsVisible = true;
            var prepare = s.Scrim.PrepareAsync();
            Assert.True(PumpUntil(() => prepare.IsCompleted, 3000));
            s.Scrim.Opacity = 0.5;
            PumpUntil(() => false, 200);
            Assert.False(s.Scrim.IsStandingIn);
            Assert.NotNull(s.Layer.Effect);
            Assert.Equal(1, s.Host.Opacity);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    [AvaloniaFact]
    public void BackgroundBlurOff_StaysThePlainDim()
    {
        BackdropSnapshot.BlurRadius = 0;
        var s = Build();
        try
        {
            Open(s.Scrim);
            PumpUntil(() => false, 300);
            Assert.True(s.Scrim.IsLive);
            Assert.False(s.Scrim.IsStandingIn);
            Assert.Null(s.Layer.Effect);
            Assert.Equal(1, s.Host.Opacity);
            Assert.Equal(1, s.Scrim.DimLayer.Opacity, 3);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    [AvaloniaFact]
    public void WithoutAHost_TheLiveBlurStaysAsItWas()
    {
        var s = Build(withHost: false);
        try
        {
            Open(s.Scrim);
            PumpUntil(() => false, 300);
            Assert.False(s.Scrim.IsStandingIn);
            Assert.Equal(BlurredBackdrop.LiveRadiusFor(BackdropSnapshot.BlurRadius), RadiusOn(s.Layer), 3);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    [AvaloniaFact]
    public void WithoutAnOpaqueSheet_OneBandCoversItAll()
    {
        var s = Build(withHole: false);
        try
        {
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000));
            var band = Assert.Single(s.Scrim.Bands, b => b.IsVisible);
            Assert.Equal(s.Layer.Bounds.Size, band.Bounds.Size);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    [AvaloniaFact]
    public void LiquidGlassOn_TheOpaqueSnapshotHidesTheApp_AndRetakesStillWork()
    {
        AppGlass.Set(true, Colors.Black, Colors.Black);
        var s = Build();
        try
        {
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsOpaqueCover, 3000));
            Assert.False(s.Scrim.IsLive);
            Assert.False(s.Scrim.IsStandingIn);
            Assert.Equal(0, s.Host.Opacity);
            Assert.Equal(1, s.Layer.Opacity);

            // A retake (a theme switch from the sheet) renders the app itself, host hidden or not.
            var captures = s.Scrim.CaptureCount;
            s.Scrim.RefreshSoon();
            Assert.True(PumpUntil(() => s.Scrim.CaptureCount > captures, 3000), "no retake");

            Close(s.Scrim);
            Assert.False(s.Host.IsSet(Visual.OpacityProperty));
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    /// <summary>Owner 11-26: switching Liquid Glass on from the open sheet flickered: the blur
    /// dropped to the sharp app under the full dim until the snapshot landed. Now the stand-in
    /// keeps the blur up (the app never shown) until the snapshot replaces it in one pass.</summary>
    [AvaloniaFact]
    public void LiquidGlassOnFromTheSheet_TheBlurStaysUp_UntilTheSnapshotTakesOver()
    {
        var s = Build();
        try
        {
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000), "no stand-in");
            var dim = s.Scrim.BlurDimOpacity;

            AppGlass.Set(true, Colors.Black, Colors.Black);
            var sw = Stopwatch.StartNew();
            while (!s.Scrim.IsOpaqueCover && sw.ElapsedMilliseconds < 3000)
            {
                Assert.True(s.Scrim.IsTargetHostHidden, "the app showed through during the switch");
                Assert.Null(s.Layer.Effect);
                Assert.Equal(dim, s.Scrim.DimLayer.Opacity, 3);
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Thread.Sleep(5);
            }
            Assert.True(s.Scrim.IsOpaqueCover, "the snapshot never took over");
            Assert.False(s.Scrim.IsLive);
            Assert.False(s.Scrim.IsStandingIn);
            Assert.Equal(1, s.Scrim.SnapshotImage.Opacity, 3);
            Assert.Equal(dim, s.Scrim.DimLayer.Opacity, 3);
            Assert.Equal(1, s.Scrim.CaptureCount);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    /// <summary>Owner 11-26, the other way: the dim jumped to full and faded back down. Now the
    /// glass-look snapshot fades out over the live blur with the dim left alone, and the stand-in
    /// takes over only once that fade is done.</summary>
    [AvaloniaFact]
    public void LiquidGlassOffFromTheSheet_TheSnapshotFadesOut_OverTheLiveBlur_NoDimPulse()
    {
        AppGlass.Set(true, Colors.Black, Colors.Black);
        var s = Build();
        try
        {
            Open(s.Scrim);
            Assert.True(PumpUntil(() => s.Scrim.IsOpaqueCover, 3000));
            var dim = s.Scrim.BlurDimOpacity;

            AppGlass.Clear();
            Assert.True(s.Scrim.IsLive);
            Assert.False(s.Scrim.HasSnapshot);
            Assert.NotNull(s.Layer.Effect);
            Assert.NotNull(s.Scrim.SnapshotImage.Source); // still on screen, fading out
            Assert.False(s.Scrim.IsTargetHostHidden);

            var sw = Stopwatch.StartNew();
            var sawFadeStep = false;
            while (s.Scrim.SnapshotImage.Source != null && sw.ElapsedMilliseconds < 2000)
            {
                Assert.Equal(dim, s.Scrim.DimLayer.Opacity, 3);
                Assert.False(s.Scrim.IsStandingIn, "the stand-in covered the fade");
                var o = s.Scrim.SnapshotImage.Opacity;
                if (o > 0.05 && o < 0.95) sawFadeStep = true;
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Thread.Sleep(5);
            }
            Assert.True(sawFadeStep, "the snapshot snapped away instead of fading");
            Assert.Null(s.Scrim.SnapshotImage.Source);
            Assert.True(PumpUntil(() => s.Scrim.IsStandingIn, 1000), "no stand-in after the fade");
            Assert.Equal(dim, s.Scrim.DimLayer.Opacity, 3);
        }
        finally { Close(s.Scrim); s.Win.Close(); }
    }

    /// <summary>The stand-in must look like the live blur: same brightness and tint, no seams at
    /// the bands, no edge change, at the default and the strongest blur, at 100/125/150%.</summary>
    [AvaloniaTheory]
    [InlineData(1.0, 1.0)]
    [InlineData(1.25, 1.0)]
    [InlineData(1.5, 1.0)]
    [InlineData(1.0, 10.0)]
    [InlineData(1.5, 10.0)]
    public void TheStandIn_LooksLikeTheLiveBlur(double interfaceSize, double blur)
    {
        if (!HeadlessTestApp.RealRendering)
            Assert.Skip("needs real Skia rendering (NOCTIS_TEST_SKIA=1)");
        BackdropSnapshot.BlurRadius = blur;
        var s = Build(interfaceSize: interfaceSize, withHost: false); // no host: stays live
        Bitmap? live = null;
        try
        {
            Open(s.Scrim);
            PumpUntil(() => false, 300);
            live = s.Win.CaptureRenderedFrame()!;
        }
        finally { Close(s.Scrim); s.Win.Close(); }

        var t = Build(interfaceSize: interfaceSize);
        try
        {
            Open(t.Scrim);
            Assert.True(PumpUntil(() => t.Scrim.IsStandingIn, 1000));
            // A retake too (the first frame is rendered with the effect, retakes blur separately).
            t.Scrim.RequestRetake();
            Assert.True(PumpUntil(() => t.Scrim.RetakeCount > 0, 1000));
            PumpUntil(() => false, 100);
            using var standIn = t.Win.CaptureRenderedFrame()!;
            if (Environment.GetEnvironmentVariable("NOCTIS_STANDIN_DUMP") is { } dump)
            {
                live!.Save(System.IO.Path.Combine(dump, $"live-{interfaceSize}-{blur}.png"));
                standIn.Save(System.IO.Path.Combine(dump, $"standin-{interfaceSize}-{blur}.png"));
            }
            var (max, mean, psnr, at) = Compare(live!, standIn);
            if (Environment.GetEnvironmentVariable("NOCTIS_STANDIN_DUMP") is { } log)
                System.IO.File.AppendAllText(System.IO.Path.Combine(log, "compare.txt"),
                    $"size {interfaceSize} blur {blur}: PSNR {psnr:0.0} dB, mean {mean:0.00}, max {max} at {at}" + Environment.NewLine);
            Assert.True(psnr >= 45 && max <= 12,
                $"stand-in vs live: PSNR {psnr:0.0} dB, mean {mean:0.00}, max {max} at {at} (Interface Size {interfaceSize}, blur {blur})");
        }
        finally { live?.Dispose(); Close(t.Scrim); t.Win.Close(); }
    }

    internal static (int Max, double Mean, double Psnr, PixelPoint At) Compare(Bitmap a, Bitmap b)
    {
        var w = a.PixelSize.Width;
        var h = a.PixelSize.Height;
        Assert.Equal(a.PixelSize, b.PixelSize);
        var pa = Pixels(a);
        var pb = Pixels(b);
        var max = 0;
        var at = default(PixelPoint);
        double sum = 0, sq = 0;
        var n = 0;
        for (var i = 0; i < pa.Length; i++)
        {
            if (i % 4 == 3) continue;
            var d = Math.Abs(pa[i] - pb[i]);
            sum += d;
            sq += d * d;
            n++;
            if (d > max) { max = d; at = new PixelPoint(i / 4 % w, i / 4 / w); }
        }
        var mse = sq / n;
        return (max, sum / n, mse == 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse), at);
    }

    private static byte[] Pixels(Bitmap bitmap)
    {
        var w = bitmap.PixelSize.Width;
        var h = bitmap.PixelSize.Height;
        var px = new byte[w * h * 4];
        var handle = System.Runtime.InteropServices.GCHandle.Alloc(px, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { bitmap.CopyPixels(new PixelRect(0, 0, w, h), handle.AddrOfPinnedObject(), px.Length, w * 4); }
        finally { handle.Free(); }
        return px;
    }
}
