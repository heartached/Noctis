using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Settings › Statistics lines up on one grid (layout B since 12-20: Library's two rows of four,
/// Top played's three lists). The format pills this probe used to check
/// (one top edge, centred text) were replaced on 11-30 by the Library block's tiles and quality
/// legend; the same promise now covers the tiles, the legend and the two top lists, whose rows
/// used to differ in height (one line beside two) so the columns ended apart.
/// </summary>
public class StatPillProbeTests
{
    private readonly ITestOutputHelper _output;
    public StatPillProbeTests(ITestOutputHelper output) => _output = output;

    [AvaloniaFact]
    public async Task StatisticsTab_TilesLegendAndTopLists_LineUp()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            var seed = StatisticsRevampShotsTests.OwnerLike();
            var vm = new SettingsViewModel(new PersistenceService(root), seed.Library, new StatisticsNumbersTests.History(seed.Events));
            await vm.LoadAsync();
            vm.SelectedSettingsTab = SettingsViewModel.TabStatistics;
            var view = new SettingsView { DataContext = vm };
            var window = new Window { Width = 1100, Height = 2000, Content = view };
            window.Show();
            var task = vm.RefreshLibraryStatsAsync();
            for (var i = 0; i < 500 && !task.IsCompleted; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(2); }
            await task;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();

            // Layout B (owner 12-20): the Library sub-tab draws two rows of four figures over the
            // shared block's quality bar; the top lists are three columns in Top played.
            vm.SelectSubTab(SettingsViewModel.TabStatistics, SettingsViewModel.SubStatisticsLibrary);
            for (var i = 0; i < 20; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(5); }
            window.UpdateLayout();
            var tab = view.StatisticsTabPanel;
            foreach (var name in new[] { "StatsLibraryFigures", "StatsLibraryFacts" })
            {
                var grid = tab.GetVisualDescendants().OfType<UniformGrid>().Single(g => g.Name == name);
                var tiles = grid.Children.OfType<StackPanel>().ToList();
                Assert.Equal(4, tiles.Count);
                // Values on one top edge, labels on one top edge.
                var valueTops = tiles.Select(t => t.Children[0].TranslatePoint(new Point(0, 0), grid)!.Value.Y).ToList();
                var labelTops = tiles.Select(t => t.Children[1].TranslatePoint(new Point(0, 0), grid)!.Value.Y).ToList();
                _output.WriteLine($"{name}: values {string.Join(", ", valueTops)} labels {string.Join(", ", labelTops)}");
                Assert.True(valueTops.Max() - valueTops.Min() < 0.51);
                Assert.True(labelTops.Max() - labelTops.Min() < 0.51);
            }

            // The legend: one entry per tier the library has, on one top edge.
            // (A Grid since 12-19, so a narrow sheet trims the tier's name instead of overflowing.)
            var panel = view.GetVisualDescendants().OfType<StatsLibraryPanel>().Single(p => p.IsEffectivelyVisible);
            var legend = panel.GetVisualDescendants().OfType<Panel>().Where(s => s.Classes.Contains("legend-item") && s.IsEffectivelyVisible).ToList();
            Assert.Equal(3, legend.Count);
            var legendTops = legend.Select(l => l.TranslatePoint(new Point(0, 0), panel)!.Value.Y).ToList();
            Assert.True(legendTops.Max() - legendTops.Min() < 0.51);

            // The three top lists: every row one height, the lists ending together.
            vm.SelectSubTab(SettingsViewModel.TabStatistics, SettingsViewModel.SubStatisticsTop);
            for (var i = 0; i < 20; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(5); }
            window.UpdateLayout();
            var lists = tab.GetVisualDescendants().OfType<ItemsControl>().Where(l => l.Classes.Contains("stats-rows") && l.IsEffectivelyVisible).ToList();
            Assert.Equal(3, lists.Count);
            var rows = lists.Select(l => l.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("stats-row")).ToList()).ToList();
            Assert.All(rows, r => Assert.Equal(SettingsViewModel.TopPlayedCount, r.Count));
            Assert.Single(rows.SelectMany(r => r).Select(b => Math.Round(b.Bounds.Height, 1)).Distinct());
            var ends = rows.Select(r => r[^1].TranslatePoint(new Point(0, r[^1].Bounds.Height), window)!.Value.Y).ToList();
            _output.WriteLine($"list ends {string.Join(", ", ends)}");
            Assert.True(ends.Max() - ends.Min() < 0.51, $"lists end {string.Join(", ", ends)}");
        }
        finally { try { Directory.Delete(root, true); } catch { } }
    }
}
