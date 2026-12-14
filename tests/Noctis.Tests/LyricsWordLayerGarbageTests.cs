using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Logging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-14 (GitHub #270 / #283, RAM climbing on the lyrics page): what a word-timed lyric costs
/// the garbage collector while it plays. Playback is simulated frame by frame (the word clock's
/// own call, UpdateActiveLine, then a render tick) through many line changes; the harness counts
/// the bytes the UI thread allocated and the binding warnings raised meanwhile.
/// </summary>
public class LyricsWordLayerGarbageTests
{
    private sealed class BindingSink : ILogSink, IDisposable
    {
        private readonly ILogSink? _previous = Logger.Sink;
        public readonly Dictionary<string, int> Messages = new();
        public int Count;
        public BindingSink() => Logger.Sink = this;
        public void Dispose() => Logger.Sink = _previous;
        public LogEventLevel Min = LogEventLevel.Warning;
        public bool IsEnabled(LogEventLevel level, string area) => level >= Min && area == LogArea.Binding;
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) =>
            Log(level, area, source, messageTemplate, []);
        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        {
            if (!IsEnabled(level, area)) return;
            Count++;
            var key = level + " " + AvaloniaLogBridge.Format(messageTemplate, propertyValues);
            if (key.Length > 220) key = key[..220];
            Messages[key] = Messages.GetValueOrDefault(key) + 1;
        }
    }

    /// <summary>The runtime's allocation samples (one event about every 100 KB, with the type that
    /// crossed the mark): which types the bytes go to.</summary>
    internal sealed class AllocationSampler : System.Diagnostics.Tracing.EventListener
    {
        public readonly Dictionary<string, long> ByType = new();
        public volatile bool On;
        protected override void OnEventSourceCreated(System.Diagnostics.Tracing.EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, System.Diagnostics.Tracing.EventLevel.Verbose, (System.Diagnostics.Tracing.EventKeywords)0x1);
        }
        protected override void OnEventWritten(System.Diagnostics.Tracing.EventWrittenEventArgs e)
        {
            if (!On || e.EventName is null || !e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal)) return;
            var i = e.PayloadNames!.IndexOf("TypeName");
            var name = i >= 0 ? e.Payload![i] as string ?? "?" : "?";
            var a = e.PayloadNames.IndexOf("AllocationAmount64");
            var bytes = a >= 0 ? Convert.ToInt64(e.Payload![a]) : 100_000;
            lock (ByType) ByType[name] = ByType.GetValueOrDefault(name) + bytes;
        }
        public string Top(int n)
        {
            lock (ByType)
            {
                var total = ByType.Values.Sum();
                return string.Join("\n    ", ByType.OrderByDescending(p => p.Value).Take(n)
                    .Select(p => $"{p.Value * 100.0 / Math.Max(1, total):F1}% {p.Key}"));
            }
        }
    }

    internal sealed record Run(int Frames, int LineChanges, double SimulatedSeconds, long UiBytes, long AllBytes,
        int Gen0, int Gen1, int Gen2, int BindingWarnings, Dictionary<string, int> Messages)
    {
        public double QuietBytesPerFrame { get; init; }
        public string Phases { get; init; } = "";
        public double VmBytesPerFrame { get; init; }
        public double ExtraBytesPerLineChange { get; init; }
        public double BytesPerSecond => UiBytes / SimulatedSeconds;
        public override string ToString() =>
            $"{Frames} frames, {LineChanges} line changes in {SimulatedSeconds:F0} s: UI thread allocated {UiBytes / 1024.0 / 1024.0:F2} MB " +
            $"({BytesPerSecond / 1024.0:F0} KB per second; a frame without a line change {QuietBytesPerFrame / 1024.0:F1} KB; " +
            $"a line change {ExtraBytesPerLineChange / 1024.0:F0} KB on top; {Phases}), all threads {AllBytes / 1024.0 / 1024.0:F2} MB; " +
            $"GCs gen0 {Gen0} gen1 {Gen1} gen2 {Gen2}; binding warnings {BindingWarnings}" +
            (Messages.Count == 0 ? "" : ":\n    " + string.Join("\n    ", Messages.OrderByDescending(p => p.Value).Take(14).Select(p => $"{p.Value} x {p.Key}")));
    }

    private static readonly FieldInfo SyncTimer =
        typeof(LyricsViewModel).GetField("_lyricsSyncTimer", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly FieldInfo HasSynced =
        typeof(LyricsViewModel).GetField("_hasSyncedLyrics", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo DirtyField = typeof(Avalonia.Rendering.Composition.Compositor).Assembly
        .GetType("Avalonia.Rendering.Composition.CompositingRenderer")!.GetField("_dirty", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly MemberInfo? DirtyFlagsMember = typeof(Avalonia.Visual)
        .GetMembers(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
        .FirstOrDefault(m => m.Name.Contains("DirtyFlags") && m is PropertyInfo or FieldInfo);
    private static object? DirtyFlagsOf(Avalonia.Visual v) => DirtyFlagsMember switch
    {
        PropertyInfo p => p.GetValue(v),
        FieldInfo f => f.GetValue(v),
        _ => "?",
    };

    private static void Frame()
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    internal static AllocationSampler? StillSampler;
    internal static AllocationSampler? VmSampler;
    internal static string StillChanges = "";

    private static string T(double s) => TimeSpan.FromSeconds(s).ToString(@"hh\:mm\:ss\.fff");

    /// <summary>A song-like word-timed TTML: <paramref name="lines"/> lines of 4-10 words, a word
    /// every 0.3 s (a line every 2-3.5 s); every 9th line has a background vocal.</summary>
    internal static string SongTtml(int lines, int seed = 3)
    {
        var rnd = new Random(seed);
        string[] vocab = ["the", "of", "and", "remembered", "quietly", "I", "a", "together,", "everything", "window.",
            "it's", "neighbourhood", "map", "dumbbells", "carry", "you", "night", "light", "falling", "home"];
        var sb = new System.Text.StringBuilder();
        sb.Append("<tt xmlns=\"http://www.w3.org/ns/ttml\" xmlns:ttm=\"http://www.w3.org/ns/ttml#metadata\"><body><div>");
        double t = 1;
        for (int i = 0; i < lines; i++)
        {
            var n = rnd.Next(4, 11);
            var lineStart = t;
            sb.Append($"<p begin=\"{T(t)}\" end=\"{T(t + n * 0.3)}\">");
            for (int w = 0; w < n; w++)
            {
                sb.Append($"<span begin=\"{T(t)}\" end=\"{T(t + 0.28)}\">{vocab[rnd.Next(vocab.Length)]}</span>");
                if (w < n - 1) sb.Append(' ');
                t += 0.3;
            }
            if (i % 9 == 4)
                sb.Append($"<span ttm:role=\"x-bg\"><span begin=\"{T(lineStart + 0.5)}\" end=\"{T(lineStart + 0.9)}\">(oh</span> " +
                          $"<span begin=\"{T(lineStart + 0.9)}\" end=\"{T(lineStart + 1.4)}\">yeah)</span></span>");
            sb.Append("</p>");
            t += 0.2;
        }
        return sb.Append("</div></body></tt>").ToString();
    }

    /// <summary>Plays <paramref name="seconds"/> of a word-timed song (80 lines, windowed word
    /// layers as every song past 150 words) on the lyrics page at 60 frames a second, from
    /// <paramref name="fromLine"/>, after a warm-up pass of half that length.
    /// <paramref name="allLive"/>: attribution only, every word layer kept built (no window).</summary>
    internal static async Task<Run> PlayWordTimed(double seconds, int fromLine = 6, bool verbose = false, bool allLive = false)
    {
        var (lines, _) = TtmlParser.Parse(SongTtml(80));
        var vm = LongLyricsKit.MakeViewModel();
        var view = new LyricsView { DataContext = vm };
        var window = new Window { Width = 1400, Height = 900, Content = view };
        window.Show();
        try
        {
            vm.LyricLines.ReplaceAll(lines!);
            Assert.True(lines!.Sum(l => l.Words?.Count ?? 0) > LyricsViewModel.WordLayerWindowMinWords);
            HasSynced.SetValue(vm, true);
            if (allLive)
            {
                typeof(LyricsViewModel).GetField("_windowWordLayers", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, false);
                foreach (var l in vm.LyricLines) l.IsWordLayerLive = true;
            }
            for (var i = 0; i < 20; i++) Frame();
            ((DispatcherTimer)SyncTimer.GetValue(vm)!).Stop();

            var start = vm.LyricLines[fromLine].Timestamp!.Value;
            const double frameMs = 1000.0 / 60;
            // Warm-up: the first pass builds caches (glyph runs, templates, JIT).
            var t = start;
            var warmEnd = start + TimeSpan.FromSeconds(seconds / 2);
            while (t < warmEnd)
            {
                LongLyricsWindowTests.PlayAt(vm, t);
                Frame();
                t += TimeSpan.FromMilliseconds(frameMs);
            }

            await Task.Yield();
            using var sink = new BindingSink { Min = verbose ? LogEventLevel.Verbose : LogEventLevel.Warning };
            var exceptions = new Dictionary<string, int>();
            void OnFirstChance(object? s, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
            {
                var k = "thrown " + e.Exception.GetType().Name;
                lock (exceptions) exceptions[k] = exceptions.GetValueOrDefault(k) + 1;
            }
            AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
            var renderer = typeof(TopLevel).GetProperty("Renderer", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(window)!;
            var dirtyCensus = verbose ? new Dictionary<string, int>() : null;
            var changes = 0;
            var last = vm.ActiveLineIndex;
            var frames = 0;
            long changeBytes = 0, quietBytes = 0, vmBytes = 0, tickBytes = 0, jobBytes = 0;
            int changeFrames = 0, quietFrames = 0, sinceChange = 99;
            var end = t + TimeSpan.FromSeconds(seconds);
            var g0 = GC.CollectionCount(0);
            var g1 = GC.CollectionCount(1);
            var g2 = GC.CollectionCount(2);
            var all0 = GC.GetTotalAllocatedBytes(true);
            var ui0 = GC.GetAllocatedBytesForCurrentThread();
            while (t < end)
            {
                var f0 = GC.GetAllocatedBytesForCurrentThread();
                if (VmSampler != null) VmSampler.On = true;
                LongLyricsWindowTests.PlayAt(vm, t);
                if (VmSampler != null) VmSampler.On = false;
                var f1 = GC.GetAllocatedBytesForCurrentThread();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var f2 = GC.GetAllocatedBytesForCurrentThread();
                if (dirtyCensus != null && sinceChange > 3)
                    foreach (var v in (HashSet<Avalonia.Visual>)DirtyField.GetValue(renderer)!)
                    {
                        var k = $"{v.GetType().Name}{(v is Avalonia.StyledElement { Classes.Count: > 0 } se ? "." + string.Join(".", se.Classes) : "")} flags {DirtyFlagsOf(v)}";
                        dirtyCensus[k] = dirtyCensus.GetValueOrDefault(k) + 1;
                    }
                Dispatcher.UIThread.RunJobs();
                var f3 = GC.GetAllocatedBytesForCurrentThread();
                vmBytes += f1 - f0;
                tickBytes += f2 - f1;
                jobBytes += f3 - f2;
                if (vm.ActiveLineIndex != last)
                {
                    changes++;
                    last = vm.ActiveLineIndex;
                    sinceChange = 0;
                }
                var fb = GC.GetAllocatedBytesForCurrentThread() - f0;
                // A change's work lands in its frame and the two after it (layout, posted jobs).
                if (sinceChange++ < 3) { changeBytes += fb; changeFrames++; }
                else { quietBytes += fb; quietFrames++; }
                frames++;
                t += TimeSpan.FromMilliseconds(frameMs);
            }
            var ui = GC.GetAllocatedBytesForCurrentThread() - ui0;
            var all = GC.GetTotalAllocatedBytes(true) - all0;
            // Attribution: frames with nothing moving (the position held), what a frame costs
            // the harness itself (the headless compositor draws the whole scene each tick).
            for (var i = 0; i < 60; i++) Frame();
            var s0 = GC.GetAllocatedBytesForCurrentThread();
            var stillChanges = new Dictionary<string, int>();
            var watched = new List<Avalonia.AvaloniaObject>();
            void OnStillChange(object? o, Avalonia.AvaloniaPropertyChangedEventArgs e)
            {
                var k = $"{o!.GetType().Name}{(o is Avalonia.StyledElement { Classes.Count: > 0 } se ? "." + string.Join(".", se.Classes) : "")}.{e.Property.Name} ({e.Priority})";
                stillChanges[k] = stillChanges.GetValueOrDefault(k) + 1;
            }
            if (StillSampler != null)
            {
                watched.AddRange(Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(window));
                foreach (var w in watched) w.PropertyChanged += OnStillChange;
                StillSampler.On = true;
            }
            for (var i = 0; i < 120; i++) Frame();
            if (StillSampler != null)
            {
                StillSampler.On = false;
                foreach (var w in watched) w.PropertyChanged -= OnStillChange;
                StillChanges = string.Join("\n    ", stillChanges.OrderByDescending(p => p.Value).Take(20).Select(p => $"{p.Value / 120.0:F2} per frame: {p.Key}"));
            }
            var stillPerFrame = (GC.GetAllocatedBytesForCurrentThread() - s0) / 120.0;
            AppDomain.CurrentDomain.FirstChanceException -= OnFirstChance;
            foreach (var p in exceptions) sink.Messages[p.Key] = p.Value;
            if (dirtyCensus != null)
                foreach (var p in dirtyCensus.OrderByDescending(p => p.Value).Take(12))
                    sink.Messages["dirty per quiet frame x1000: " + p.Key] = (int)(p.Value * 1000.0 / Math.Max(1, frames));
            var quietPerFrame = quietFrames == 0 ? 0 : quietBytes / (double)quietFrames;
            return new Run(frames, changes, seconds, ui, all,
                GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2,
                sink.Count, sink.Messages)
            {
                QuietBytesPerFrame = quietPerFrame,
                VmBytesPerFrame = vmBytes / (double)frames,
                Phases = $"a frame with nothing moving {stillPerFrame / 1024:F1} KB; per frame: UpdateActiveLine with its bindings {vmBytes / (double)frames / 1024:F1} KB, render tick {tickBytes / (double)frames / 1024:F1} KB, jobs after it {jobBytes / (double)frames / 1024:F1} KB",
                // The change frames' bytes past what quiet frames cost.
                ExtraBytesPerLineChange = changes == 0 ? 0 : (changeBytes - quietPerFrame * changeFrames) / changes,
            };
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>The bindings under <paramref name="root"/> (itself included) that hold an error
    /// right now: a binding that failed made a BindingChainException and its message, logged or
    /// not (Avalonia logs none while the chain fails at a null DataContext or an unattached
    /// $parent, but makes them all the same).</summary>
    internal static List<string> ErroredBindings(Avalonia.Controls.Control root)
    {
        var found = new List<string>();
        var seen = new HashSet<Avalonia.AvaloniaObject>();
        void Visit(Avalonia.AvaloniaObject o)
        {
            if (!seen.Add(o)) return;
            foreach (var p in Avalonia.AvaloniaPropertyRegistry.Instance.GetRegistered(o)
                         .Concat(Avalonia.AvaloniaPropertyRegistry.Instance.GetRegisteredAttached(o.GetType())))
            {
                if (Avalonia.Data.BindingOperations.GetBindingExpressionBase(o, p) is Avalonia.Data.Core.UntypedBindingExpressionBase e
                    && ErrorOf(e) is { } error)
                    found.Add($"{o.GetType().Name}{(o is Avalonia.StyledElement { Classes.Count: > 0 } se ? "." + string.Join(".", se.Classes) : "")}.{p.Name}: {DescriptionOf(e)} ({error})");
            }
            if (o is Avalonia.Visual v)
                foreach (var c in Avalonia.VisualTree.VisualExtensions.GetVisualChildren(v)) Visit(c);
            if (o is Avalonia.LogicalTree.ILogical l)
                foreach (var c in l.LogicalChildren) if (c is Avalonia.AvaloniaObject ao) Visit(ao);
        }
        Visit(root);
        return found;
    }

    private static readonly FieldInfo ErrorField = typeof(Avalonia.Data.Core.UntypedBindingExpressionBase)
        .GetField("_error", BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static readonly PropertyInfo DescriptionProperty = typeof(Avalonia.Data.Core.UntypedBindingExpressionBase)
        .GetProperty("Description", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;

    /// <summary>The error the binding last published (Avalonia keeps it until a value replaces it), or null.</summary>
    private static string? ErrorOf(Avalonia.Data.Core.UntypedBindingExpressionBase e)
    {
        var error = ErrorField.GetValue(e);
        if (error is null) return null;
        var ex = error.GetType().GetProperty("Exception")?.GetValue(error) as Exception;
        return ex?.Message ?? error.ToString();
    }

    private static string? DescriptionOf(Avalonia.Data.Core.UntypedBindingExpressionBase e) => DescriptionProperty.GetValue(e) as string;

    internal static WordTiming HeldWord() => new()
    {
        Text = "home ", IsEmphasis = true, HeldDurationMs = 1200, IsLastInLine = true, SweepLeadIn = true,
    };

    internal static WordTiming PlainWord() => new() { Text = "quietly ", SweepLeadIn = true };

    /// <summary>A lyrics page's word cell as its word layer builds and drops it: the template
    /// built for the word (not yet in the tree), shown in the page, then taken away. Returns the
    /// bindings in error at each step.</summary>
    internal sealed record LayerCycle(int Lines, int Words, double BuildBytesPerWord, double DropBytesPerWord, double LiveBytesPerWord,
        double GarbageBytesPerWord, string Pool)
    {
        public override string ToString() =>
            $"{Lines} lines, {Words} words: building a line's word layer allocates {BuildBytesPerWord:F0} B a word, " +
            $"dropping it {DropBytesPerWord:F0} B a word; a built layer holds {LiveBytesPerWord:F0} B a word; " +
            $"of that, {GarbageBytesPerWord:F0} B a word is garbage once the line rests again (in the app it lived ~10 s, " +
            $"past gen0 and gen1); {Pool}";
    }

    /// <summary>What the word-layer window does at each line change, line by line on the lyrics
    /// page: a resting line's word layer built (IsWordLayerLive), then dropped again.</summary>
    internal static LayerCycle MeasureLayerCycles(int lines = 24)
    {
        var (parsed, _) = TtmlParser.Parse(SongTtml(80));
        var vm = LongLyricsKit.MakeViewModel();
        var view = new LyricsView { DataContext = vm };
        var window = new Window { Width = 1400, Height = 900, Content = view };
        window.Show();
        try
        {
            vm.LyricLines.ReplaceAll(parsed!);
            for (var i = 0; i < 10; i++) Frame();
            ((DispatcherTimer)SyncTimer.GetValue(vm)!).Stop();
            // Warm-up: one line through the cycle (templates, styles, JIT).
            var targets = vm.LyricLines.Where(l => l.ShowWords && !l.IsWordLayerLive).ToList();
            var template = view.Resources["WordCellTemplate"] as Noctis.Helpers.RecycledCellTemplate;
            void Cycle(LyricLine l, out long built, out long dropped, out long live, out long garbage)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                // What the four frames cost the harness with nothing changed (subtracted below).
                var n0 = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < 4; i++) Frame();
                var noise = GC.GetAllocatedBytesForCurrentThread() - n0;
                var before = GC.GetTotalMemory(true);
                var a0 = GC.GetAllocatedBytesForCurrentThread();
                if (StillSampler != null) StillSampler.On = true;
                l.IsWordLayerLive = true;
                Frame();
                Frame();
                if (StillSampler != null) StillSampler.On = false;
                var a1 = GC.GetAllocatedBytesForCurrentThread();
                live = GC.GetTotalMemory(true) - before;
                var a2 = GC.GetAllocatedBytesForCurrentThread();
                l.IsWordLayerLive = false;
                Frame();
                Frame();
                dropped = GC.GetAllocatedBytesForCurrentThread() - a2 - noise / 2;
                built = a1 - a0 - noise / 2;
                // What the live layer held that is no longer held once the line rests again: the
                // part of a line change's garbage that lived as long as the line stayed in the
                // window (in the app, ~10 s: promoted to gen2 before it dies).
                var held = GC.GetTotalMemory(true) - before;
                garbage = live - held;
            }
            Cycle(targets[0], out _, out _, out _, out _);
            Cycle(targets[1], out _, out _, out _, out _);
            long b = 0, d = 0, h = 0, g = 0;
            int built0 = template?.Built ?? 0, reused0 = template?.Reused ?? 0;
            var words = 0;
            foreach (var l in targets.Skip(2).Take(lines))
            {
                Cycle(l, out var bb, out var dd, out var hh, out var gg);
                b += bb;
                d += dd;
                h += hh;
                g += gg;
                words += l.Words!.Count;
            }
            var pool = template is null ? "no cell pool" :
                $"cells built {template.Built - built0}, taken from the pool {template.Reused - reused0}";
            return new LayerCycle(Math.Min(lines, targets.Count - 2), words, b / (double)words, d / (double)words, h / (double)words,
                g / (double)words, pool);
        }
        finally
        {
            window.Close();
        }
    }

    internal static (List<string> Built, List<string> Shown, List<string> Dropped) CellLifecycle(WordTiming word) =>
        CellLifecycle(word, (Avalonia.Controls.Templates.IDataTemplate)new LyricsView().Resources["WordCellTemplate"]!);

    internal static (List<string> Built, List<string> Shown, List<string> Dropped) CellLifecycle(WordTiming word,
        Avalonia.Controls.Templates.IDataTemplate template)
    {
        var vm = LongLyricsKit.MakeViewModel();
        var presenter = new Avalonia.Controls.Presenters.ContentPresenter { ContentTemplate = template };
        // Hosted as in a word layer: under an ItemsControl.word-layer, under a UserControl whose
        // DataContext is the page's view model (what the cell's $parent bindings look for).
        var host = new UserControl { DataContext = vm, Content = new Panel { Children = { presenter } } };
        var window = new Window { Width = 800, Height = 400, Content = host };
        window.Show();
        try
        {
            Frame();
            var built = template.Build(word)!;
            var atBuild = ErroredBindings(built);
            presenter.Content = word;
            Frame();
            var cell = presenter.Child!;
            var shown = ErroredBindings(cell);
            presenter.Content = null;
            Frame();
            var dropped = ErroredBindings(cell);
            return (atBuild, shown, dropped);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Lines for the look probe: plain lines, a held note (1.6 s), a background vocal and a
    /// Persian (right-to-left) line, all word-timed.</summary>
    internal static string LookTtml()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append("<tt xmlns=\"http://www.w3.org/ns/ttml\" xmlns:ttm=\"http://www.w3.org/ns/ttml#metadata\"><body><div>");
        double t = 1;
        void Line(string[] words, double[] lengths, string? bg = null)
        {
            var start = t;
            sb.Append($"<p begin=\"{T(t)}\" end=\"{T(t + lengths.Sum())}\">");
            for (var i = 0; i < words.Length; i++)
            {
                sb.Append($"<span begin=\"{T(t)}\" end=\"{T(t + lengths[i] - 0.02)}\">{words[i]}</span>");
                if (i < words.Length - 1) sb.Append(' ');
                t += lengths[i];
            }
            if (bg != null)
                sb.Append($"<span ttm:role=\"x-bg\"><span begin=\"{T(start + 0.3)}\" end=\"{T(start + 0.9)}\">{bg}</span></span>");
            sb.Append("</p>");
            t += 0.3;
        }
        for (var n = 0; n < 3; n++)
            Line(["walking", "down", "the", "neighbourhood", "map"], [0.3, 0.3, 0.3, 0.5, 0.4]);
        Line(["I", "will", "carry", "you", "home"], [0.3, 0.3, 0.4, 0.3, 1.6]);
        Line(["falling", "light", "together,", "quietly"], [0.4, 0.3, 0.5, 0.5], "(ooh)");
        Line(["دوستت", "دارم", "تا", "ابد"], [0.4, 0.4, 0.3, 0.6]);
        for (var n = 0; n < 4; n++)
            Line(["everything", "remembered", "in", "the", "window."], [0.5, 0.5, 0.2, 0.2, 0.5]);
        return sb.Append("</div></body></tt>").ToString();
    }

    /// <summary>Opt-in, real Skia (NOCTIS_TEST_SKIA=1, NOCTIS_WORDGC_SHOTS = a folder): the lyrics page
    /// at fixed playback positions (mid-sweep, a word rising, a held note at three points of its hold,
    /// a background vocal, a right-to-left line), each settled and saved. With NOCTIS_WORDGC_SHOTS_REF
    /// set to the folder an earlier build saved, each picture is compared with it (largest channel
    /// difference and pixels that differ) and the result appended to report.txt.</summary>
    [AvaloniaFact]
    public async Task LookProbe()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_WORDGC_SHOTS");
        if (string.IsNullOrEmpty(dir) || !HeadlessTestApp.RealRendering) return;
        Directory.CreateDirectory(dir);
        var reference = Environment.GetEnvironmentVariable("NOCTIS_WORDGC_SHOTS_REF");
        var (lines, _) = TtmlParser.Parse(LookTtml());
        var vm = LongLyricsKit.MakeViewModel();
        var view = new LyricsView { DataContext = vm };
        var window = new Window { Width = 1200, Height = 860, Content = view };
        window.Show();
        var report = new List<string> { $"── look probe {DateTime.Now:HH:mm:ss}, reference {reference ?? "none"}" };
        try
        {
            vm.LyricLines.ReplaceAll(lines!);
            HasSynced.SetValue(vm, true);
            for (var i = 0; i < 10; i++) Frame();
            ((DispatcherTimer)SyncTimer.GetValue(vm)!).Stop();
            var held = vm.LyricLines.First(l => l.Words?.Any(w => w.IsEmphasis) == true);
            var heldWord = held.Words!.First(w => w.IsEmphasis);
            var bgLine = vm.LyricLines.First(l => l.HasBackgroundWords);
            var rtl = vm.LyricLines.First(l => l.IsRightToLeft);
            var plain = vm.LyricLines.First(l => l.HasWords);
            var shots = new (string Name, TimeSpan At)[]
            {
                ("plain-mid-sweep", plain.Words![3].Start + TimeSpan.FromMilliseconds(200)),
                ("plain-word-rising", plain.Words![1].Start + TimeSpan.FromMilliseconds(330)),
                ("held-start", heldWord.Start + TimeSpan.FromMilliseconds(120)),
                ("held-middle", heldWord.Start + TimeSpan.FromMilliseconds(800)),
                ("held-end", heldWord.Start + TimeSpan.FromMilliseconds(1500)),
                ("background-vocal", bgLine.Timestamp!.Value + TimeSpan.FromMilliseconds(600)),
                ("right-to-left", rtl.Words![1].Start + TimeSpan.FromMilliseconds(200)),
            };
            foreach (var (name, at) in shots)
            {
                // Settle at the position: the glide, fades and blur run on the wall clock.
                var end = Environment.TickCount64 + 1600;
                while (Environment.TickCount64 < end)
                {
                    LongLyricsWindowTests.PlayAt(vm, at);
                    Frame();
                    await Task.Delay(16);
                }
                LongLyricsWindowTests.PlayAt(vm, at);
                Frame();
                Frame();
                var glows = window.GetVisualDescendants().OfType<Noctis.Controls.KaraokeWordText>()
                    .Where(k => k.Classes.Contains("word-glow") && k.IsEffectivelyVisible && k.Opacity > 0).ToList();
                report.Add($"{name}: held-note glows showing {glows.Count}" +
                           (glows.Count > 0 ? $" (opacity {string.Join(", ", glows.Select(g => g.Opacity.ToString("0.000")))})" : ""));
                var path = Path.Combine(dir, name + ".png");
                using (var shot = window.CaptureRenderedFrame()!) shot.Save(path);
                if (string.IsNullOrEmpty(reference)) continue;
                using var a = SkiaSharp.SKBitmap.Decode(path);
                using var b = SkiaSharp.SKBitmap.Decode(Path.Combine(reference, name + ".png"));
                int worst = 0, differing = 0;
                for (var y = 0; y < a.Height; y++)
                    for (var x = 0; x < a.Width; x++)
                    {
                        SkiaSharp.SKColor p = a.GetPixel(x, y), q = b.GetPixel(x, y);
                        var d = Math.Max(Math.Abs(p.Red - q.Red), Math.Max(Math.Abs(p.Green - q.Green), Math.Abs(p.Blue - q.Blue)));
                        if (d > 0) differing++;
                        worst = Math.Max(worst, d);
                    }
                report.Add($"{name}: largest channel difference {worst}, pixels that differ {differing} of {a.Width * a.Height}");
            }
        }
        finally
        {
            window.Close();
        }
        File.AppendAllLines(Path.Combine(dir, "report.txt"), report);
    }

    /// <summary>Opt-in (NOCTIS_WORDGC_DUMPDIR = a folder): holds the page still for an outside heap
    /// dump (dotnet-gcdump) with 20 resting lines, then with those 20 lines' word layers built, then
    /// after they rest again. Writes pid.txt and waits for go1/go2/go3 files between the steps.</summary>
    [AvaloniaFact]
    public void DumpProbe()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_WORDGC_DUMPDIR");
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var (parsed, _) = TtmlParser.Parse(SongTtml(80));
        var vm = LongLyricsKit.MakeViewModel();
        var view = new LyricsView { DataContext = vm };
        var window = new Window { Width = 1400, Height = 900, Content = view };
        window.Show();
        void Wait(string step)
        {
            for (var i = 0; i < 6; i++) Frame();
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            File.WriteAllText(Path.Combine(dir, "ready.txt"), step);
            var go = Path.Combine(dir, "go" + step);
            var end = Environment.TickCount64 + 180_000;
            while (!File.Exists(go) && Environment.TickCount64 < end) Thread.Sleep(200);
        }
        try
        {
            File.WriteAllText(Path.Combine(dir, "pid.txt"), Environment.ProcessId.ToString());
            vm.LyricLines.ReplaceAll(parsed!);
            for (var i = 0; i < 10; i++) Frame();
            ((DispatcherTimer)SyncTimer.GetValue(vm)!).Stop();
            var targets = vm.LyricLines.Where(l => l.ShowWords && !l.IsWordLayerLive).Take(22).ToList();
            // Warm the pool and the caches with two lines, as a page that has played a while.
            foreach (var l in targets.Take(2)) { l.IsWordLayerLive = true; Frame(); Frame(); l.IsWordLayerLive = false; Frame(); }
            Wait("1");
            foreach (var l in targets.Skip(2)) l.IsWordLayerLive = true;
            Wait("2");
            foreach (var l in targets.Skip(2)) l.IsWordLayerLive = false;
            Wait("3");
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Opt-in report (NOCTIS_WORDGC_PROBE = output file): the numbers behind the bounds below.</summary>
    [AvaloniaFact]
    public async Task Probe()
    {
        var outFile = Environment.GetEnvironmentVariable("NOCTIS_WORDGC_PROBE");
        if (string.IsNullOrEmpty(outFile)) return;
        StillSampler = new AllocationSampler();
        File.AppendAllLines(outFile, ["── word layer cycles (a line built and dropped): " + MeasureLayerCycles(),
            "  building, allocation samples:\n    " + StillSampler.Top(30)]);
        StillSampler.Dispose();
        StillSampler = null;
        foreach (var (name, word) in new[] { ("held-note word", HeldWord()), ("plain word", PlainWord()) })
        {
            var (b, s, d) = CellLifecycle(word);
            File.AppendAllLines(outFile, [$"── word cell lifecycle, {name}: bindings in error built {b.Count}, shown {s.Count}, dropped {d.Count}",
                "  built: " + string.Join("\n         ", b), "  shown: " + string.Join("\n         ", s), "  dropped: " + string.Join("\n         ", d)]);
        }
        using var sampler = new AllocationSampler();
        VmSampler = new AllocationSampler();
        var run = await PlayWordTimed(60, verbose: true);
        File.AppendAllLines(outFile, ["  UpdateActiveLine (the word clock's call), allocation samples:\n    " + VmSampler.Top(25)]);
        VmSampler.Dispose();
        VmSampler = null;
        var top = sampler.Top(40);
        StillSampler = new AllocationSampler();
        var live = await PlayWordTimed(60, allLive: true);
        File.AppendAllLines(outFile, ["  still frames, allocation samples (all-live run):\n    " + StillSampler.Top(25),
            "  still frames, property changes:\n    " + StillChanges]);
        StillSampler.Dispose();
        StillSampler = null;
        File.AppendAllLines(outFile, [$"── word-timed song, 60 s at 60 fps ({DateTime.Now:HH:mm:ss}) ──",
            "windowed word layers (as the app): " + run, "  allocation samples by type (warm-up included):\n    " + top,
            "attribution, every word layer kept built: " + live]);
    }
}
