using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Mobile.ViewModels;
using Noctis.Mobile.Views;
using Noctis.Models;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Beta testers (#mobile-beta 12-01, the Kendrick Lamar artist page: "it would be so much better
/// if it was smooth"): what one vertical scroll step of the artist and album pages costs, the way
/// a fling moves them (16 dp a frame), with every cover a real 1000 px JPEG. Counted per step: the
/// controls whose measure the step invalidated (a scroll should only move the page, not lay it
/// out again), the UI thread's time and allocation, and with real Skia (NOCTIS_TEST_SKIA=1) the
/// time to draw the frame.
/// </summary>
public class MobileDetailScrollCostTests
{
    private readonly ITestOutputHelper _o;
    public MobileDetailScrollCostTests(ITestOutputHelper o) => _o = o;

    private static bool RealRendering => Environment.GetEnvironmentVariable("NOCTIS_TEST_SKIA") == "1";

    /// <summary>A 1000 px cover with some detail in it (a flat colour compresses to nothing).</summary>
    private static string Cover(string dir, int i)
    {
        var path = Path.Combine(dir, $"cover{i}.jpg");
        using var bitmap = new SKBitmap(1000, 1000);
        using (var canvas = new SKCanvas(bitmap))
        {
            using var paint = new SKPaint
            {
                Shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(1000, 1000),
                    new[] { new SKColor((byte)(i * 37), 40, 90), new SKColor(200, (byte)(i * 53), 30) }, SKShaderTileMode.Clamp),
            };
            canvas.DrawRect(0, 0, 1000, 1000, paint);
            using var dots = new SKPaint { Color = SKColors.White.WithAlpha(90) };
            var random = new Random(i);
            for (var d = 0; d < 400; d++) canvas.DrawCircle(random.Next(1000), random.Next(1000), random.Next(2, 30), dots);
        }
        using var data = bitmap.Encode(SKEncodedImageFormat.Jpeg, 88);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    /// <summary>Kendrick's page: 12 albums of 12 songs and 18 singles, every release with its own cover.</summary>
    private static (MobileFixtures.Rig Rig, string Covers) Prolific()
    {
        var covers = Path.Combine(Path.GetTempPath(), "NoctisTests", "covers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(covers);
        var tracks = new List<Track>();
        var albums = new List<Album>();
        for (var a = 0; a < 30; a++)
        {
            var count = a < 12 ? 12 : 1;
            var art = Cover(covers, a);
            var own = Enumerable.Range(1, count).Select(n =>
            {
                var t = MobileFixtures.Song($"Song {a}-{n}", "Kendrick", plays: (a * 7 + n) % 40);
                t.TrackNumber = n;
                t.AlbumArtworkPath = art;
                return t;
            }).ToArray();
            tracks.AddRange(own);
            var album = MobileFixtures.MakeAlbum($"Release {a}", "Kendrick", own);
            album.Year = 2010 + a % 15;
            album.ArtworkPath = art;
            albums.Add(album);
        }
        var rig = MobileFixtures.MakeRig(tracks.ToArray(), albums.ToArray(),
            tint: () => new PageTint(_ => Color.FromRgb(120, 30, 40), work => Task.FromResult(work())));
        rig.Library.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = "Kendrick", TrackCount = tracks.Count });
        return (rig, covers);
    }

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Lets the covers decode (CachedImage loads off the UI thread).</summary>
    private static async Task Settle(Window window)
    {
        for (var i = 0; i < 30; i++)
        {
            await Task.Delay(20);
            window.UpdateLayout();
            Pump();
        }
    }

    internal sealed record Cost(double LayoutMs, double DrawMs, int Invalidated, long Bytes, int Steps, double WorstLayoutMs, double WorstDrawMs);

    /// <summary>Scrolls <paramref name="scroll"/> from top to bottom and back in 16 dp steps
    /// (after one warm-up pass), drawing each frame.</summary>
    private static Cost Fling(Window window, ScrollViewer scroll, Visual root)
    {
        void Step(double y)
        {
            scroll.Offset = new Vector(0, y);
            window.UpdateLayout();
            Pump();
            if (RealRendering) window.CaptureRenderedFrame()?.Dispose();
        }
        var end = Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        for (var y = 0.0; y <= end; y += 16) Step(y);
        Step(0);
        double layout = 0, draw = 0, worstLayout = 0, worstDraw = 0;
        var invalid = 0;
        long bytes = 0;
        var steps = 0;
        var path = Enumerable.Range(0, (int)(end / 16) + 1).Select(i => i * 16.0).ToList();
        path.AddRange(path.AsEnumerable().Reverse());
        foreach (var y in path)
        {
            // Controls left unmeasured for good (inside a hidden parent) are not this step's work.
            var before = new HashSet<Layoutable>(root.GetVisualDescendants().OfType<Layoutable>().Where(l => !l.IsMeasureValid),
                ReferenceEqualityComparer.Instance);
            var b0 = GC.GetAllocatedBytesForCurrentThread();
            var t0 = Stopwatch.GetTimestamp();
            scroll.Offset = new Vector(0, y);
            Dispatcher.UIThread.RunJobs();
            var t0a = Stopwatch.GetTimestamp();
            var b0a = GC.GetAllocatedBytesForCurrentThread();
            // What the offset change invalidated, before the layout pass that settles it.
            invalid += root.GetVisualDescendants().OfType<Layoutable>().Count(l => !l.IsMeasureValid && !before.Contains(l));
            var b0b = GC.GetAllocatedBytesForCurrentThread();
            var t0b = Stopwatch.GetTimestamp();
            window.UpdateLayout();
            Pump();
            var t1 = Stopwatch.GetTimestamp();
            if (RealRendering) window.CaptureRenderedFrame()?.Dispose();
            var t2 = Stopwatch.GetTimestamp();
            bytes += GC.GetAllocatedBytesForCurrentThread() - b0 - (b0b - b0a);
            var l = Stopwatch.GetElapsedTime(t0, t0a).TotalMilliseconds + Stopwatch.GetElapsedTime(t0b, t1).TotalMilliseconds;
            var d = Stopwatch.GetElapsedTime(t1, t2).TotalMilliseconds;
            layout += l;
            draw += d;
            worstLayout = Math.Max(worstLayout, l);
            worstDraw = Math.Max(worstDraw, d);
            steps++;
        }
        return new Cost(layout / steps, draw / steps, invalid, bytes / steps, steps, worstLayout, worstDraw);
    }

    private void Report(string what, Cost c) =>
        _o.WriteLine($"{what}: {c.Steps} steps of 16 dp, UI {c.LayoutMs:F2} ms a step (worst {c.WorstLayoutMs:F1}), " +
                     $"draw {c.DrawMs:F2} ms (worst {c.WorstDrawMs:F1}), {c.Bytes / 1024.0:F1} KB a step, " +
                     $"{c.Invalidated} measures invalidated in all");

    [AvaloniaFact]
    public async Task ArtistPage_VerticalFling_Cost()
    {
        var (rig, covers) = Prolific();
        using var _ = rig;
        try
        {
            var window = MobileFixtures.Mount(rig.Shell, out var view);
            rig.Shell.OpenArtistCommand.Execute("Kendrick");
            MobileFixtures.Land(window);
            await Settle(window);
            var page = MobileFixtures.Find<ArtistPage>(view);
            var scroll = MobileFixtures.Named<ScrollViewer>(page, "ArtistScroll");
            var cost = Fling(window, scroll, page);
            Report("artist page", cost);
            // Measured 12-14: 0 over 62 steps, 2-5 ms and ~31 KB a step on the UI thread (headless,
            // desktop CPU). The page only moves: nothing in it is laid out again.
            Assert.Equal(0, cost.Invalidated);
            window.Close();
        }
        finally
        {
            try { Directory.Delete(covers, true); } catch (IOException) { }
        }
    }

    [AvaloniaFact]
    public async Task AlbumPage_VerticalFling_Cost()
    {
        var (rig, covers) = Prolific();
        using var _ = rig;
        try
        {
            var window = MobileFixtures.Mount(rig.Shell, out var view);
            rig.Shell.OpenAlbumCommand.Execute(rig.Library.Albums[0]);
            MobileFixtures.Land(window);
            await Settle(window);
            var page = MobileFixtures.Find<AlbumPage>(view);
            var scroll = MobileFixtures.Named<ScrollViewer>(page, "AlbumScroll");
            var cost = Fling(window, scroll, page);
            Report("album page", cost);
            // Measured 12-14: 3 over 48 steps (a reused row's explicit badge), ~2 ms and ~35 KB a step.
            Assert.InRange(cost.Invalidated, 0, cost.Steps);
            window.Close();
        }
        finally
        {
            try { Directory.Delete(covers, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// Duckyvictus (#mobile-beta 11-26): "the next and previous buttons kind of lag and stutter
    /// when switching between songs but they do not do that when restarting a song". What a Next
    /// costs the UI thread on a 6,072-song library played from Songs (the queue holds all of it),
    /// with Now Playing open: the command, the layout pass and the frame after it.
    /// </summary>
    [AvaloniaFact]
    public void Next_OnASixThousandSongQueue_MovesUpNextAlong_AndLeavesTheShellChromeAlone()
    {
        using var rig = MobileSearchPerfTests.BigLibrary(6_072, 500);
        var window = MobileFixtures.Mount(rig.Shell, out _);
        rig.Shell.Player.PlayTracks(rig.Library.TrackList, 0);
        rig.Shell.OpenNowPlayingCommand.Execute(null);
        MobileFixtures.Land(window);
        Pump();
        for (var i = 0; i < 5; i++) { rig.Shell.Player.NextCommand.Execute(null); window.UpdateLayout(); Pump(); }   // warm-up
        var chrome = 0;
        rig.Shell.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(ShellViewModel.IsMiniBarVisible)) chrome++; };
        var resets = 0;
        var removed = 0;
        rig.Shell.Player.UpNext.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Remove) removed += e.OldItems!.Count;
        };
        var times = new List<double>();
        var commandTimes = new List<double>();
        long bytes = 0;
        for (var i = 0; i < 30; i++)
        {
            var b0 = GC.GetAllocatedBytesForCurrentThread();
            var t0 = Stopwatch.GetTimestamp();
            rig.Shell.Player.NextCommand.Execute(null);
            var t1 = Stopwatch.GetTimestamp();
            window.UpdateLayout();
            Pump();
            times.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
            commandTimes.Add(Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds);
            bytes += GC.GetAllocatedBytesForCurrentThread() - b0;
        }
        times.Sort();
        commandTimes.Sort();
        // Before (12-14, headless): 15.6 ms a skip in the command, of which 4.9 ms re-ran the shell's
        // chrome layout for a mini bar that did not change and ~3 ms rebuilt Up Next with a Reset.
        Assert.Equal(0, chrome);
        Assert.Equal(0, resets);
        Assert.Equal(30, removed);
        Assert.Equal(rig.Library.TrackList.Skip(36), rig.Shell.Player.UpNext);
        _o.WriteLine($"Next on a 6,072-song queue, Now Playing open: {times[15]:F2} ms median (worst {times[^1]:F1}), " +
                     $"of which the command {commandTimes[15]:F2} ms, {bytes / 30 / 1024} KB a skip");
        window.Close();
    }
}
