using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Opt-in cost probe (12-13): the Settings sheet open over the lyrics page while a song plays.
/// Runs only with NOCTIS_SETTINGS_LYRICS_PROBE set to an output file (NOCTIS_TEST_SKIA=1 for real
/// Skia rendering). MainWindow's shape (the page alone in its host, the scrim, an opaque sheet),
/// the player's position moving on every frame; for 5 s per mode it counts the frames the
/// compositor drew, the dirty area, the frame time, the line changes and the scrim's retakes:
/// the page uncovered (reference), the sheet over the stand-in (the app's normal case: a still,
/// blurred copy, the page hidden) and over the live blur (the fallback: no host to hide).
/// After each close it checks the sung line is the one the position says.
/// </summary>
public class SettingsOverLyricsCostProbe
{
    private const int LineCount = 300;
    private static readonly TimeSpan Span = TimeSpan.FromSeconds(5);

    // A line a second, so a few change while the sheet is up.
    private static string Lrc() => string.Join("\n", Enumerable.Range(0, LineCount)
        .Select(i => $"[{i / 60:00}:{i % 60:00}.00]Line {i} of the song, a few words long"));

    private const BindingFlags All = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private static void InstallRenderHook(Window w)
    {
        var renderer = typeof(TopLevel).GetProperty("Renderer", All)!.GetValue(w)!;
        var target = renderer.GetType().GetProperty("CompositionTarget", All)!.GetValue(renderer)!;
        var server = typeof(Avalonia.Rendering.Composition.CompositionObject).GetProperty("Server", All)!.GetValue(target)!;
        var prop = server.GetType().GetProperty("DebugEvents", All)!;
        prop.SetValue(server, DispatchProxy.Create(prop.PropertyType, typeof(LyricsLineChangeCostProbe.DebugEventsProxy)));
    }

    private static void Frame()
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task Probe()
    {
        var outFile = Environment.GetEnvironmentVariable("NOCTIS_SETTINGS_LYRICS_PROBE");
        if (string.IsNullOrEmpty(outFile)) return;
        var report = new List<string> { $"── Settings over the playing lyrics page, {Span.TotalSeconds:F0} s per mode, skia={Environment.GetEnvironmentVariable("NOCTIS_TEST_SKIA") ?? "0"} ──" };

        using var l = await LongLyricsWindowTests.LoadSidecar(Lrc());
        var vm = l.Vm;
        var player = l.Player;
        player.State = PlaybackState.Playing;

        var view = new LyricsView { DataContext = vm };
        // NOCTIS_SETTINGS_LYRICS_COVER: an animated cover (an .mp4 decoded by LibVLC) on the page too.
        var coverFile = Environment.GetEnvironmentVariable("NOCTIS_SETTINGS_LYRICS_COVER");
        var layer = new Panel { Children = { view } };
        if (!string.IsNullOrEmpty(coverFile))
            layer.Children.Add(new AnimatedCoverImage
            {
                Width = 400, Height = 400, Margin = new Thickness(150, 150, 0, 0),
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
                Source = coverFile, IsActive = true,
            });
        var host = new Panel { Children = { layer } };
        var sheet = new Border { Width = 640, Height = 700, Background = Brushes.Black, CornerRadius = new CornerRadius(20) };
        var scrim = new BlurredBackdrop { IsVisible = false, Opacity = 0, Target = layer, LiveBlur = true, Hole = sheet };
        sheet.IsVisible = false;
        var window = new Window
        {
            Width = 1400, Height = 900, RequestedThemeVariant = ThemeVariant.Dark, Background = Brushes.Black,
            Content = new Panel { Children = { host, scrim, sheet } },
        };
        window.Show();
        // LoadSidecar counted a surface of its own, with no cover check (it would keep the lines
        // running under the sheet); the page registered itself on attach, as in the app.
        vm.SetLyricsSurfaceVisible(false);
        InstallRenderHook(window);
        var clock = Stopwatch.StartNew();
        var start = TimeSpan.FromSeconds(30);
        TimeSpan Now() => start + clock.Elapsed;
        try
        {
            await Run("page uncovered (reference)", null);
            await Run("sheet over the stand-in (TargetHost set: a still copy, the page hidden)", host);
            await Run("sheet over the live blur (fallback: no TargetHost)", null, live: true);
        }
        finally
        {
            window.Close();
        }
        File.AppendAllLines(outFile, report);

        async Task Run(string label, Panel? targetHost, bool live = false)
        {
            var covered = targetHost is not null || live;
            scrim.TargetHost = targetHost;
            if (covered)
            {
                scrim.IsVisible = true;
                sheet.IsVisible = true;
                var prepare = scrim.PrepareAsync();
                var until = Environment.TickCount64 + 3000;
                while (!prepare.IsCompleted && Environment.TickCount64 < until) { player.Position = Now(); Frame(); await Task.Delay(8); }
                scrim.Opacity = 1;
            }
            // Settle (the open fade, the stand-in's first frame).
            var settle = Environment.TickCount64 + 600;
            while (Environment.TickCount64 < settle) { player.Position = Now(); Frame(); await Task.Delay(16); }

            var frames = 0;
            var frameMs = new List<double>();
            int renders = 0, lineChanges = 0;
            double area = 0;
            var retakes = scrim.RetakeCount;
            var retakeAt = new List<string>();
            LyricsLineChangeCostProbe.DebugEventsProxy.Seen.Clear();
            var lastLine = vm.ActiveLineIndex;
            var coverFrames = CoverFramesSeen();
            var cpu = Process.GetCurrentProcess().TotalProcessorTime;
            var wall = Stopwatch.StartNew();
            while (wall.Elapsed < Span)
            {
                await Task.Delay(16);
                player.Position = Now();
                LyricsLineChangeCostProbe.DebugEventsProxy.Renders = 0;
                LyricsLineChangeCostProbe.DebugEventsProxy.Area = 0;
                var sw = Stopwatch.StartNew();
                Frame();
                frameMs.Add(sw.Elapsed.TotalMilliseconds);
                frames++;
                renders += LyricsLineChangeCostProbe.DebugEventsProxy.Renders;
                area += LyricsLineChangeCostProbe.DebugEventsProxy.Area;
                if (vm.ActiveLineIndex != lastLine) { lineChanges++; lastLine = vm.ActiveLineIndex; }
                if (scrim.RetakeCount - retakes > retakeAt.Count) retakeAt.Add($"{wall.Elapsed.TotalSeconds:F2}s");
            }
            var cpuMs = (Process.GetCurrentProcess().TotalProcessorTime - cpu).TotalMilliseconds;
            coverFrames = CoverFramesSeen() - coverFrames;
            var standingIn = scrim.IsStandingIn;
            var hostHidden = scrim.IsTargetHostHidden;
            var effectOnPage = layer.Effect is not null;
            retakes = scrim.RetakeCount - retakes;

            // Close, and see where the lines are the moment the page shows again.
            var expected = -1;
            if (covered)
            {
                scrim.Opacity = 0;
                scrim.IsVisible = false;
                sheet.IsVisible = false;
                scrim.Release();
                player.Position = Now();
                Frame();
                var lookahead = (TimeSpan)typeof(Noctis.ViewModels.LyricsViewModel)
                    .GetField("LyricsLookahead", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                expected = ExpectedLine(vm.PlaybackPositionForTests + lookahead);
            }
            var sorted = frameMs.OrderBy(x => x).ToList();
            report.Add($"{label}:");
            report.Add($"  {frames} frames, {renders} drawn by the compositor ({renders * 1000.0 / Span.TotalMilliseconds:F1}/s), " +
                       $"dirty {area / Math.Max(1, renders) / 2e6:F3} Mpx per draw (old + new rect halved)");
            report.Add($"  UI thread per frame: mean {frameMs.Average():F2} ms, median {sorted[sorted.Count / 2]:F2}, p95 {sorted[(int)(sorted.Count * 0.95)]:F2}, sum {frameMs.Sum():F0} ms in {Span.TotalSeconds:F0} s");
            report.Add($"  process CPU {cpuMs:F0} ms in {Span.TotalSeconds:F0} s ({cpuMs / Span.TotalMilliseconds * 100:F0}% of a core)");
            if (!string.IsNullOrEmpty(coverFile)) report.Add($"  animated cover frames decoded and shown: {coverFrames} ({coverFrames / Span.TotalSeconds:F1}/s)");
            report.Add($"  sung line changed {lineChanges} times on the page; scrim retakes {retakes}; standing in {standingIn}, host hidden {hostHidden}, blur effect on the page {effectOnPage}");
            report.Add($"  retakes at: {string.Join(", ", retakeAt)}; rects invalidated (most frequent): " +
                       string.Join("; ", LyricsLineChangeCostProbe.DebugEventsProxy.Seen.OrderByDescending(p => p.Value).Take(5).Select(p => $"{p.Key} x{p.Value}")));
            if (covered)
                report.Add($"  right after the close: sung line {vm.ActiveLineIndex}, the position says {expected} ({(vm.ActiveLineIndex == expected ? "right" : "WRONG")})");
            var rest = Environment.TickCount64 + 400;
            while (Environment.TickCount64 < rest) { player.Position = Now(); Frame(); await Task.Delay(16); }
        }

        int CoverFramesSeen()
        {
            var feeds = (System.Collections.IDictionary)typeof(AnimatedCoverFeed)
                .GetField("s_feeds", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var n = 0;
            foreach (var feed in feeds.Values)
                n += (int)typeof(AnimatedCoverFeed).GetField("_framesSeen", All)!.GetValue(feed)!;
            return n;
        }

        int ExpectedLine(TimeSpan at)
        {
            var idx = -1;
            for (var i = 0; i < vm.LyricLines.Count; i++)
                if (!vm.LyricLines[i].IsIntroPlaceholder && vm.LyricLines[i].Timestamp <= at) idx = i;
            return idx;
        }
    }
}
