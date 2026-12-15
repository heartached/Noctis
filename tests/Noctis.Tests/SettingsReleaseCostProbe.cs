using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Opt-in probe (12-13): what blocks the UI thread when the closed Settings view is let go
/// (MainWindow.ReleaseSettingsView) and when the next one is built ahead. Runs only with
/// NOCTIS_SETTINGS_RELEASE_PROBE set to an output file. Every page is visited first, as a long
/// session does; then the release timer (its waits shortened, the moment made quiet) lets it go,
/// every dispatcher pass and render tick timed until the view has left the sheet.
/// </summary>
[Collection("MemoryTrim global state")]
public class SettingsReleaseCostProbe
{
    [AvaloniaFact]
    public void Probe()
    {
        var outFile = Environment.GetEnvironmentVariable("NOCTIS_SETTINGS_RELEASE_PROBE");
        if (string.IsNullOrEmpty(outFile)) return;
        var quiet = Noctis.Services.MemoryTrim.Quiet;
        Noctis.Services.MemoryTrim.Quiet = TimeSpan.FromHours(1);
        var report = new List<string> { "── Settings view release (Debug, headless) ──" };
        try
        {
            using var boot = ArtistAboutSheetTests.Start();
            var host = boot.Window.FindControl<ContentControl>("SettingsViewHost")!;
            boot.Window.QuietStateForTests = () => new QuietMoment.State(false, TimeSpan.FromMinutes(1),
                true, false, false, false, false, false);
            var keep = (SettingsView.ReleaseAfterClosed, SettingsView.ReleaseRetry);
            SettingsView.ReleaseAfterClosed = TimeSpan.FromMilliseconds(50);
            SettingsView.ReleaseRetry = TimeSpan.FromMilliseconds(50);
            try
            {
                for (var round = 0; round < 3; round++)
                {
                    var view = OpenVisitAllClose(boot, host);
                    var visuals = view.GetVisualDescendants().Count();
                    // The release timer runs it (closed-time and retry shortened); every dispatcher
                    // pass and render tick until the view has left the sheet is timed.
                    var slices = new List<double>();
                    var gcs = GC.CollectionCount(1);
                    var total = Stopwatch.StartNew();
                    while (host.Content is not null && total.ElapsedMilliseconds < 10000)
                    {
                        // Timers fire only in the main loop: run it 10 ms at a time; how far a run
                        // overshoots is the longest job inside it.
                        var s = Stopwatch.StartNew();
                        using (var cts = new CancellationTokenSource(10))
                            Avalonia.Threading.Dispatcher.UIThread.MainLoop(cts.Token);
                        slices.Add(Math.Max(0, s.Elapsed.TotalMilliseconds - 10));
                        s.Restart();
                        Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                        slices.Add(s.Elapsed.TotalMilliseconds);
                    }
                    var sorted = slices.OrderByDescending(x => x).ToList();
                    report.Add($"round {round + 1}: view had {visuals} visuals; released: {host.Content is null} after {total.ElapsedMilliseconds} ms; " +
                               $"longest UI-thread slices {string.Join(", ", sorted.Take(4).Select(x => x.ToString("F1")))} ms; " +
                               $"slices over 16 ms: {slices.Count(x => x > 16)}; sum of overshoots and ticks {slices.Sum():F0} ms; gen-1+ collections {GC.CollectionCount(1) - gcs}");
                    ArtistAboutSheetTests.PumpFor(300);
                }
            }
            finally
            {
                (SettingsView.ReleaseAfterClosed, SettingsView.ReleaseRetry) = keep;
            }
        }
        finally
        {
            Noctis.Services.MemoryTrim.Quiet = quiet;
        }
        File.AppendAllLines(outFile, report);
    }

    private static SettingsView OpenVisitAllClose(ArtistAboutSheetTests.Boot boot, ContentControl host)
    {
        var vm = boot.Vm;
        vm.OpenSettingsCommand.Execute(null);
        ArtistAboutSheetTests.PumpFor(400);
        foreach (var (tab, _) in SettingsView.TabPanels)
        {
            vm.Settings.SelectedSettingsTab = tab;
            ArtistAboutSheetTests.PumpFor(120);
        }
        vm.Settings.SelectedSettingsTab = SettingsViewModel.TabAudio;
        ArtistAboutSheetTests.PumpFor(120);
        var view = Assert.IsType<SettingsView>(host.Content);
        vm.CloseSettingsCommand.Execute(null);
        return view;
    }
}
