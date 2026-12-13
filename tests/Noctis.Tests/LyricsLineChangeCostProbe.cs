using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Opt-in cost probe (12-13): what one line change costs on the lyrics page with a 300-line
/// synced lyric. Runs only with NOCTIS_LYRIC_STEP_PROBE set to an output file (NOCTIS_TEST_SKIA=1
/// for real Skia rendering); appends the per-phase timings of 50 line changes.
/// </summary>
public class LyricsLineChangeCostProbe
{
    private const int LineCount = 300, Steps = 50, FirstLine = 100;

    private static readonly MethodInfo Opacities =
        typeof(LyricsViewModel).GetMethod("UpdateLineOpacities", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static string Lrc() => string.Join("\n", Enumerable.Range(0, LineCount)
        .Select(i => $"[{i * 3 / 60:00}:{i * 3 % 60:00}.00]Line {i} of the song, a few words long"));

    private static TimeSpan At(int line) => TimeSpan.FromSeconds(line * 3 + 0.2);

    private sealed class Phase
    {
        private readonly List<double> _ms = new();
        public void Add(double ms) => _ms.Add(ms);
        public override string ToString()
        {
            if (_ms.Count == 0) return "n/a";
            var sorted = _ms.OrderBy(x => x).ToList();
            return $"mean {_ms.Average():F2} ms, median {sorted[sorted.Count / 2]:F2}, max {sorted[^1]:F2}";
        }
    }

    private static double Time(Action a)
    {
        var sw = Stopwatch.StartNew();
        a();
        return sw.Elapsed.TotalMilliseconds;
    }

    [AvaloniaFact]
    public async Task Probe()
    {
        var outFile = Environment.GetEnvironmentVariable("NOCTIS_LYRIC_STEP_PROBE");
        if (string.IsNullOrEmpty(outFile)) return;
        var report = new List<string> { $"── lyrics line change, {LineCount} lines, {Steps} steps, skia={Environment.GetEnvironmentVariable("NOCTIS_TEST_SKIA") ?? "0"} ──" };

        using var l = await LongLyricsWindowTests.LoadSidecar(Lrc());
        var vm = l.Vm;
        l.Player.State = PlaybackState.Playing;
        Assert.Equal(LineCount, vm.LyricLines.Count(x => !x.IsIntroPlaceholder));

        var notifications = 0;
        var byName = new Dictionary<string, int>();
        void Count(object? s, PropertyChangedEventArgs e)
        {
            notifications++;
            byName[e.PropertyName ?? ""] = byName.GetValueOrDefault(e.PropertyName ?? "") + 1;
        }
        foreach (var line in vm.LyricLines) line.PropertyChanged += Count;

        // ── 1. View model only (no view): timeline, LineOpacity/BlurRadius/IsClickable, word layers.
        var vmStep = new Phase();
        var vmScan = new Phase();
        LongLyricsWindowTests.PlayAt(vm, At(FirstLine - 1));
        notifications = 0;
        byName.Clear();
        for (var k = 0; k < Steps; k++)
        {
            vmStep.Add(Time(() => LongLyricsWindowTests.PlayAt(vm, At(FirstLine + k))));
            // The opacity pass again on the same line: only its walk over every line (nothing changes).
            vmScan.Add(Time(() => Opacities.Invoke(vm, [vm.ActiveLineIndex])));
        }
        report.Add($"VM only, UpdateActiveLine per line change: {vmStep}");
        report.Add($"VM only, UpdateLineOpacities walk with nothing to change: {vmScan}");
        report.Add($"LyricLine notifications per line change: {notifications / (double)Steps:F1} " +
                   $"({string.Join(", ", byName.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value / (double)Steps:F1}"))})");

        var noBlur = false;
        // ── 2. The page: following the sung line (the glide), then with following paused (no scroll).
        var view = new LyricsView { DataContext = vm };
        var window = new Window { Width = 1400, Height = 900, Content = view };
        window.Show();
        try
        {
            LongLyricsWindowTests.PlayAt(vm, At(10));
            await Pump(1500);
            // The line engine's 100 ms timer reads the fake player (0:00, a clock running from
            // it): left on, it moved the lines back to the start between the probe's changes.
            var timer = (DispatcherTimer)typeof(LyricsViewModel)
                .GetField("_lyricsSyncTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
            timer.Stop();
            await RunPage("following (glide)", 11);
            vm.IsAutoFollowPaused = true;
            await Pump(300);
            timer.Stop();
            await RunPage("following paused (no scroll)", 11 + Steps);
            // Attribution only (not the app): the same with every line's blur held at 0.
            noBlur = true;
            foreach (var line in vm.LyricLines) line.BlurRadius = 0;
            await Pump(300);
            timer.Stop();
            await RunPage("following paused, blur held at 0 (attribution)", 11 + 2 * Steps);
            report.Add($"Page, visuals in the window: {window.GetVisualDescendants().Count()}");
        }
        finally
        {
            window.Close();
            foreach (var line in vm.LyricLines) line.PropertyChanged -= Count;
        }

        async Task RunPage(string label, int first)
        {
            var strayed = 0;
            var sync = new Phase();
            var layout = new Phase();
            var tick = new Phase();
            var afterTick = new Phase();
            var secondFrame = new Phase();
            var laterFrames = new Phase();
            var invalidMeasure = 0;
            var invalidArrange = 0;
            var invalidTypes = new Dictionary<string, int>();
            notifications = 0;
            byName.Clear();
            var layoutPasses = 0;
            void OnLayout(object? s, EventArgs e) => layoutPasses++;
            window.LayoutUpdated += OnLayout;
            for (var k = 0; k < Steps; k++)
            {
                var pos = At(first + k);
                // Controls laid out before the change; those it leaves needing layout are its cost
                // (hidden rows are never measured and stay invalid either way).
                var measured = window.GetVisualDescendants().OfType<Layoutable>().Where(c => c.IsMeasureValid).ToList();
                var arranged = window.GetVisualDescendants().OfType<Layoutable>().Where(c => c.IsArrangeValid).ToList();
                sync.Add(Time(() => LongLyricsWindowTests.PlayAt(vm, pos)));
                if (noBlur) foreach (var line in vm.LyricLines) line.BlurRadius = 0;
                var active = vm.ActiveLineIndex;
                foreach (var c in measured.Where(c => !c.IsMeasureValid))
                {
                    invalidMeasure++;
                    var n = c.GetType().Name;
                    invalidTypes[n] = invalidTypes.GetValueOrDefault(n) + 1;
                }
                invalidArrange += arranged.Count(c => !c.IsArrangeValid);
                layout.Add(Time(() => Dispatcher.UIThread.RunJobs()));
                tick.Add(Time(() => AvaloniaHeadlessPlatform.ForceRenderTimerTick()));
                afterTick.Add(Time(() => Dispatcher.UIThread.RunJobs()));
                await Task.Delay(16);
                secondFrame.Add(Time(() =>
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    Dispatcher.UIThread.RunJobs();
                }));
                // The rest of the line's motion (glide, 0.5 s fades), frame by frame.
                var end = Environment.TickCount64 + 700;
                while (Environment.TickCount64 < end)
                {
                    await Task.Delay(16);
                    laterFrames.Add(Time(() =>
                    {
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        Dispatcher.UIThread.RunJobs();
                    }));
                }
                if (vm.ActiveLineIndex != active) strayed++;
            }
            window.LayoutUpdated -= OnLayout;
            report.Add($"Page, {label}:");
            report.Add($"  changes after which another line was active (should be 0): {strayed}");
            report.Add($"  UpdateActiveLine incl. bindings and view handlers (synchronous): {sync}");
            report.Add($"  layout pass and posted jobs after it (RunJobs): {layout}");
            report.Add($"  first frame: render tick (animation callbacks, transitions, render): {tick}");
            report.Add($"  first frame: jobs after the tick: {afterTick}");
            report.Add($"  second frame (16 ms later): {secondFrame}");
            report.Add($"  later frames of the motion: {laterFrames}");
            report.Add($"  laid-out controls the change left needing measure: {invalidMeasure / (double)Steps:F1}, arrange {invalidArrange / (double)Steps:F1} " +
                       $"({string.Join(", ", invalidTypes.OrderByDescending(p => p.Value).Take(8).Select(p => $"{p.Key} {p.Value / (double)Steps:F1}"))})");
            report.Add($"  layout passes per change: {layoutPasses / (double)Steps:F1}");
            report.Add($"  LyricLine notifications per line change (with its motion): {notifications / (double)Steps:F1} " +
                       $"({string.Join(", ", byName.OrderByDescending(p => p.Value).Take(8).Select(p => $"{p.Key} {p.Value / (double)Steps:F1}"))})");
        }
        File.AppendAllLines(outFile, report);
    }

    private static async Task Pump(int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(8);
        }
    }
}
