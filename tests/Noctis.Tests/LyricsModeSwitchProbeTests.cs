using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Opt-in probe (NOCTIS_LYRICS_SWITCH_PROBE = output file; NOCTIS_TEST_SKIA=1 adds the first render):
/// where the lyrics page's Display switch (Synced ⇄ Plain) spends its time, and what keeping the
/// other list built would cost in memory. Headless numbers, for comparing phases, not a real screen.
/// </summary>
public class LyricsModeSwitchProbeTests
{
    private static double Ms(long from) => (Stopwatch.GetTimestamp() - from) * 1000.0 / Stopwatch.Frequency;

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task Probe_lyrics_display_switch()
    {
        var output = Environment.GetEnvironmentVariable("NOCTIS_LYRICS_SWITCH_PROBE");
        if (string.IsNullOrEmpty(output)) return;
        var log = new System.Text.StringBuilder();
        foreach (var (name, text, ext) in new[]
                 {
                     ("82 word-timed lines (TTML)", LyricsRestingWordsTests.BookTtml(82), ".ttml"),
                     ("300 line-synced lines (LRC)", LongLyricsWindowTests.BookLrc(300), ".lrc"),
                 })
        {
            using var l = await LongLyricsWindowTests.LoadSidecar(text, ext);
            var vm = l.Vm;
            var view = new LyricsView { DataContext = vm };
            var win = new Window { Width = 1280, Height = 800, Content = view };
            win.Show();
            try
            {
                vm.SelectSyncedLyricsCommand.Execute(null);
                for (var i = 0; i < 6; i++) Pump();
                log.AppendLine($"{name}: synced {vm.LyricLines.Count} lines, plain {vm.UnsyncedLines.Count} lines");
                var items = view.FindControl<ItemsControl>("LyricsItemsControl")!;

                for (var rep = 0; rep < 4; rep++)
                foreach (var toPlain in new[] { true, false })
                {
                    var t0 = Stopwatch.GetTimestamp();
                    if (toPlain) vm.SelectPlainLyricsCommand.Execute(null);
                    else vm.SelectSyncedLyricsCommand.Execute(null);
                    var tCommand = Ms(t0);
                    var t1 = Stopwatch.GetTimestamp();
                    win.UpdateLayout();
                    var tLayout = Ms(t1);
                    var t2 = Stopwatch.GetTimestamp();
                    double tRender = 0;
                    if (HeadlessTestApp.RealRendering)
                    {
                        using var frame = win.CaptureRenderedFrame();
                        tRender = Ms(t2);
                    }
                    var t3 = Stopwatch.GetTimestamp();
                    Pump();
                    var tJobs = Ms(t3);
                    log.AppendLine($"  {(toPlain ? "-> Plain " : "-> Synced")} rep {rep}: command+bindings {tCommand:F1} ms, layout (containers + measure + arrange) {tLayout:F1} ms, first render {tRender:F1} ms, queued jobs {tJobs:F1} ms, rows {items.GetRealizedContainers().Count()}, visuals {view.GetVisualDescendants().Count()}");
                }

                // Keeping the plain list built: a second list of the same rows beside the first,
                // laid out once; its memory and what showing it then costs.
                vm.SelectSyncedLyricsCommand.Execute(null);
                for (var i = 0; i < 4; i++) Pump();
                var content = view.FindControl<StackPanel>("LyricsScrollContent")!;
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                var before = GC.GetTotalMemory(true);
                var visualsBefore = view.GetVisualDescendants().Count();
                var t4 = Stopwatch.GetTimestamp();
                var other = new ItemsControl
                {
                    ItemsSource = vm.UnsyncedLines, ItemTemplate = items.ItemTemplate, MaxWidth = items.MaxWidth,
                    FontSize = items.FontSize, ClipToBounds = false, HorizontalAlignment = items.HorizontalAlignment,
                };
                content.Children.Add(other);
                win.UpdateLayout();
                var tBuild = Ms(t4);
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                var after = GC.GetTotalMemory(true);
                log.AppendLine($"  second list (plain, {vm.UnsyncedLines.Count} rows) built + laid out: {tBuild:F1} ms, managed heap +{(after - before) / 1024.0:F0} KB, visuals +{view.GetVisualDescendants().Count() - visualsBefore}");

                for (var rep = 0; rep < 3; rep++)
                foreach (var showOther in new[] { true, false })
                {
                    var t5 = Stopwatch.GetTimestamp();
                    items.IsVisible = !showOther;
                    other.IsVisible = showOther;
                    win.UpdateLayout();
                    var tShow = Ms(t5);
                    double tRender = 0;
                    if (HeadlessTestApp.RealRendering)
                    {
                        var t6 = Stopwatch.GetTimestamp();
                        using var frame = win.CaptureRenderedFrame();
                        tRender = Ms(t6);
                    }
                    log.AppendLine($"  pre-built swap {(showOther ? "-> Plain " : "-> Synced")} rep {rep}: layout {tShow:F1} ms, render {tRender:F1} ms");
                }
                content.Children.Remove(other);
            }
            finally
            {
                win.Close();
            }
        }
        File.AppendAllText(output, log.ToString());
    }
}
