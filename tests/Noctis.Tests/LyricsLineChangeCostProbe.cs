using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Layout;
using Avalonia.Media;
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
/// NOCTIS_LYRIC_STEP_PASSES picks passes (glide, paused, paused-noblur, paused-nomask, glide-nomask, paused-hostmask, glide-hostmask;
/// a .cmd file splits arguments at commas, so set it in the environment there). Each pass also
/// reports the renders the compositor made and the rects it invalidated for them (its debug hook):
/// headless frames often draw nothing, so frame medians alone undercount what a frame that does
/// draw costs.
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
        FrameStats.Install(window);
        try
        {
            LongLyricsWindowTests.PlayAt(vm, At(10));
            await Pump(1500);
            // The line engine's 100 ms timer reads the fake player (0:00, a clock running from
            // it): left on, it moved the lines back to the start between the probe's changes.
            var timer = (DispatcherTimer)typeof(LyricsViewModel)
                .GetField("_lyricsSyncTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;
            timer.Stop();
            // NOCTIS_LYRIC_STEP_PASSES: a comma list of the passes below to run (default: all).
            var wanted = Environment.GetEnvironmentVariable("NOCTIS_LYRIC_STEP_PASSES")?.Split(',') ?? [];
            var maskHost = view.FindControl<Border>("LyricsContentHost")!;
            var first = 11;
            async Task Pass(string key, string label, bool follow, Action? setUp = null, Action? tearDown = null)
            {
                if (wanted.Length > 0 && !wanted.Contains(key)) return;
                vm.IsAutoFollowPaused = !follow;
                setUp?.Invoke();
                await Pump(300);
                timer.Stop();
                await RunPage(label, first);
                first += Steps;
                tearDown?.Invoke();
            }
            // What under the masked host draws (a background, even Transparent) as wide as it.
            var wide = maskHost.GetVisualDescendants().OfType<Control>()
                .Where(c => c.Bounds.Width >= maskHost.Bounds.Width * 0.9 && c.IsEffectivelyVisible)
                .Select(c => c switch
                {
                    Panel p => (c, p.Background),
                    Border b => (c, b.Background),
                    Avalonia.Controls.Presenters.ContentPresenter cp => (c, cp.Background),
                    Avalonia.Controls.Primitives.TemplatedControl t => (c, t.Background),
                    _ => (c, (IBrush?)null),
                })
                .Select(x => $"{x.c.GetType().Name}#{x.c.Name} w={x.c.Bounds.Width:F0} h={x.c.Bounds.Height:F0} bg={(x.Item2 is null ? "none" : x.Item2.ToString())}");
            report.Add($"Host {maskHost.Bounds}; wide visuals under it: {string.Join("; ", wide)}");
            await Pass("glide", "following (glide)", true);
            await Pass("paused", "following paused (no scroll)", false);
            // Attribution only (not the app): the same with every line's blur held at 0.
            await Pass("paused-noblur", "following paused, blur held at 0 (attribution)", false,
                () => { noBlur = true; foreach (var line in vm.LyricLines) line.BlurRadius = 0; }, () => noBlur = false);
            // Attribution only: the page's edge fade (LyricsContentHost.OpacityMask) taken off.
            await Pass("paused-nomask", "following paused, edge fade off (attribution)", false,
                () => view.EdgeFade = LyricsView.EdgeFadeMode.Off, () => view.EdgeFade = LyricsView.EdgeFadeMode.PerLine);
            await Pass("glide-nomask", "following (glide), edge fade off (attribution)", true,
                () => view.EdgeFade = LyricsView.EdgeFadeMode.Off, () => view.EdgeFade = LyricsView.EdgeFadeMode.PerLine);
            // How it was drawn until 12-14: one mask over the whole column.
            await Pass("paused-hostmask", "following paused, one mask over the column (as before 12-14)", false,
                () => view.EdgeFade = LyricsView.EdgeFadeMode.Host, () => view.EdgeFade = LyricsView.EdgeFadeMode.PerLine);
            await Pass("glide-hostmask", "following (glide), one mask over the column (as before 12-14)", true,
                () => view.EdgeFade = LyricsView.EdgeFadeMode.Host, () => view.EdgeFade = LyricsView.EdgeFadeMode.PerLine);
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
            var firstStats = new FrameStats();
            var sv = view.FindControl<ScrollViewer>("LyricsScrollViewer")!;
            int offsetMoves = 0, opacityMoves = 0, laterCount = 0;
            DebugEventsProxy.Seen.Clear();
            var laterStats = new FrameStats();
            var oneRender = new Phase();
            var noRender = new Phase();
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
                FrameStats.Reset();
                tick.Add(Time(() => AvaloniaHeadlessPlatform.ForceRenderTimerTick()));
                firstStats.Add();
                afterTick.Add(Time(() => Dispatcher.UIThread.RunJobs()));
                firstStats.Add();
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
                    FrameStats.Reset();
                    var off0 = sv.Offset.Y;
                    var tb = window.GetVisualDescendants().OfType<Noctis.Controls.LyricTextBlock>()
                        .FirstOrDefault(t => t.DataContext == vm.LyricLines[active] && t.Classes.Contains("lyric-line"));
                    var op0 = tb?.Opacity ?? -1;
                    var frameMs = Time(() =>
                    {
                        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        Dispatcher.UIThread.RunJobs();
                    });
                    laterFrames.Add(frameMs);
                    if (DebugEventsProxy.Renders == 1) oneRender.Add(frameMs);
                    else if (DebugEventsProxy.Renders == 0) noRender.Add(frameMs);
                    laterStats.Add();
                    laterCount++;
                    if (sv.Offset.Y != off0) offsetMoves++;
                    if ((tb?.Opacity ?? -1) != op0) opacityMoves++;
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
            report.Add($"  renders in the first frame (tick + jobs after it), per change: {firstStats}");
            report.Add($"  renders in the later frames: {laterStats}");
            report.Add($"  later frames with exactly one render: {oneRender}; with none: {noRender}");
            report.Add($"  rects invalidated (most frequent): {string.Join("; ", DebugEventsProxy.Seen.OrderByDescending(p => p.Value).Take(6).Select(p => $"{p.Key} x{p.Value}"))}");
            DebugEventsProxy.Seen.Clear();
            report.Add($"  later frames {laterCount}: scroll offset moved in {offsetMoves}, the sung line's opacity moved in {opacityMoves}");
            report.Add($"  laid-out controls the change left needing measure: {invalidMeasure / (double)Steps:F1}, arrange {invalidArrange / (double)Steps:F1} " +
                       $"({string.Join(", ", invalidTypes.OrderByDescending(p => p.Value).Take(8).Select(p => $"{p.Key} {p.Value / (double)Steps:F1}"))})");
            report.Add($"  layout passes per change: {layoutPasses / (double)Steps:F1}");
            report.Add($"  LyricLine notifications per line change (with its motion): {notifications / (double)Steps:F1} " +
                       $"({string.Join(", ", byName.OrderByDescending(p => p.Value).Take(8).Select(p => $"{p.Key} {p.Value / (double)Steps:F1}"))})");
        }
        File.AppendAllLines(outFile, report);
    }

    /// <summary>What the compositor drew, from its debug hooks (ServerCompositionTarget.DebugEvents,
    /// an internal interface proxied here): renders, and the area of the rects invalidated for them.</summary>
    public class DebugEventsProxy : DispatchProxy
    {
        public static int Renders, Rects;
        public static readonly Dictionary<string, int> Seen = new();
        public static double Area;
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            switch (method?.Name)
            {
                case "RectInvalidated":
                    var r = args![0]!;
                    double F(string n) => (double)r.GetType().GetField(n)!.GetValue(r)!;
                    Rects++;
                    var key = $"({F("Left"):F0},{F("Top"):F0})-({F("Right"):F0},{F("Bottom"):F0})";
                    Seen[key] = Seen.GetValueOrDefault(key) + 1;
                    Area += Math.Max(0, F("Right") - F("Left")) * Math.Max(0, F("Bottom") - F("Top"));
                    return null;
                case "set_RenderedVisuals":
                    Renders++;
                    return null;
                default:
                    return method?.ReturnType == typeof(int) ? 0 : null;
            }
        }
    }

    private sealed class FrameStats
    {
        private const BindingFlags All = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        private int _calls, _renders, _rects;
        private double _area;

        public static void Install(Window w)
        {
            var renderer = typeof(TopLevel).GetProperty("Renderer", All)!.GetValue(w)!;
            var target = renderer.GetType().GetProperty("CompositionTarget", All)!.GetValue(renderer)!;
            var server = typeof(Avalonia.Rendering.Composition.CompositionObject).GetProperty("Server", All)!.GetValue(target)!;
            var prop = server.GetType().GetProperty("DebugEvents", All)!;
            prop.SetValue(server, DispatchProxy.Create(prop.PropertyType, typeof(DebugEventsProxy)));
        }

        /// <summary>Before a frame: zeroes the counts.</summary>
        public static void Reset()
        {
            DebugEventsProxy.Renders = DebugEventsProxy.Rects = 0;
            DebugEventsProxy.Area = 0;
        }

        /// <summary>After a frame: adds what it drew.</summary>
        public void Add()
        {
            _calls++;
            _renders += DebugEventsProxy.Renders;
            _rects += DebugEventsProxy.Rects;
            _area += DebugEventsProxy.Area;
            Reset();
        }

        public override string ToString() =>
            $"{_renders} renders in {_calls} reads; rects invalidated {_rects}, {_area / 1e6:F2} Mpx in all ({(_renders > 0 ? _area / _renders / 1e6 : 0):F3} per render)";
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
