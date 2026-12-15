using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Opt-in probe (12-13): what opening a 2,000-song playlist page costs, phase by phase (view
/// model, view, first layout, first render) and how many rows it builds. Runs only with
/// NOCTIS_PLAYLIST_OPEN_PROBE set to an output file (NOCTIS_TEST_SKIA=1 for real rendering).
/// </summary>
public class PlaylistOpenCostProbe
{
    [AvaloniaFact]
    public void Probe()
    {
        var outFile = Environment.GetEnvironmentVariable("NOCTIS_PLAYLIST_OPEN_PROBE");
        if (string.IsNullOrEmpty(outFile)) return;
        var report = new List<string> { $"── playlist page open, 2,000 songs, skia={Environment.GetEnvironmentVariable("NOCTIS_TEST_SKIA") ?? "0"} ──" };
        PlaylistScrollLayoutCycleTests.EnsureAppStyles();
        var tracks = PlaylistScrollLayoutCycleTests.AlbumRunTracks(2000);
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(tracks);
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var sidebar = new SidebarViewModel(persistence, lib);
        var pl = new Playlist { Id = Guid.NewGuid(), Name = "Big", TrackIds = tracks.Select(t => t.Id).ToList() };
        sidebar.Playlists.Add(pl);
        var win = new Window { Width = 1600, Height = 1000 };
        win.Show();
        for (var round = 1; round <= 4; round++)
        {
            var alloc = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            var vm = new PlaylistViewModel(pl, player, lib, persistence, sidebar);
            var vmMs = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            var view = new PlaylistView { DataContext = vm };
            var viewMs = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            win.Content = view;
            win.UpdateLayout();
            var layoutMs = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            Dispatcher.UIThread.RunJobs();
            var jobsMs = sw.Elapsed.TotalMilliseconds;
            sw.Restart();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            var renderMs = sw.Elapsed.TotalMilliseconds;
            // Whatever the view still posts (rows filled in later, a second layout).
            sw.Restart();
            for (var i = 0; i < 10; i++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }
            var settleMs = sw.Elapsed.TotalMilliseconds;
            var list = view.FindControl<ListBox>("TrackList");
            var rows = list?.GetRealizedContainers().Count() ?? -1;
            var items = list?.ItemCount ?? -1;
            var visuals = view.GetVisualDescendants().Count();
            report.Add($"round {round}: view model {vmMs:F1} ms, view {viewMs:F1} ms, first layout {layoutMs:F1} ms, jobs {jobsMs:F1} ms, " +
                       $"first render {renderMs:F1} ms, next 10 frames {settleMs:F1} ms; total {vmMs + viewMs + layoutMs + jobsMs + renderMs:F0} ms; " +
                       $"rows built {rows} of {items} items, {visuals} visuals; UI-thread allocations {(GC.GetAllocatedBytesForCurrentThread() - alloc) / 1048576.0:F1} MB");
            win.Content = null;
            Dispatcher.UIThread.RunJobs();
        }
        win.Close();
        File.AppendAllLines(outFile, report);
    }
}
