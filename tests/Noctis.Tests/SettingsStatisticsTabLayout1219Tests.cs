using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 Settings sweep: the Settings › Statistics tab at 125% and in a narrow window. Every
/// figure, label and top-list row stays inside the tab (nothing runs past its right edge) with
/// a big library and history (owner-like: 480 songs, 3,400 plays).
/// </summary>
public class SettingsStatisticsTabLayout1219Tests
{
    private static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaTheory]
    [InlineData(1060, 1.0)]
    [InlineData(1060, 1.25)]
    [InlineData(700, 1.25)]
    [InlineData(560, 1.0)]
    public void Tab_FitsItsWidth(double width, double scaling)
    {
        var seed = StatisticsRevampShotsTests.OwnerLike();
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        var vm = new SettingsViewModel(new PersistenceService(root), seed.Library, new StatisticsNumbersTests.History(seed.Events));
        var window = new Window { Width = width, Height = 1400, Content = new SettingsView { DataContext = vm } };
        if (Math.Abs(scaling - 1) > 1e-9) window.SetRenderScaling(scaling);
        try
        {
            window.Show();
            vm.SelectedSettingsTab = SettingsViewModel.TabStatistics;
            var refresh = vm.RefreshLibraryStatsAsync();
            var sw = Stopwatch.StartNew();
            while (!refresh.IsCompleted && sw.ElapsedMilliseconds < 10_000) Pump(20);
            Pump(600);

            var panel = window.GetVisualDescendants().OfType<Control>().First(c => c.Name == "StatisticsTabPanel");
            Assert.True(panel.IsEffectivelyVisible);
            Assert.True(vm.HasPlays);
            Assert.NotEmpty(vm.TopArtists);
            // Layout B (owner 12-20): the tab's four sub-tabs, each in turn.
            foreach (var sub in vm.SubTabsOf(SettingsViewModel.TabStatistics).Select(x => x.Key))
            {
                vm.SelectSubTab(SettingsViewModel.TabStatistics, sub);
                Pump(300);
                var right = panel.Bounds.Width + 0.5;
                var overflow = panel.GetVisualDescendants().OfType<TextBlock>()
                    .Where(t => t.IsEffectivelyVisible && !string.IsNullOrEmpty(t.Text) && t.Bounds.Width > 0)
                    .Select(t => (t.Text, Right: t.TranslatePoint(new Point(t.Bounds.Width, 0), panel)?.X ?? 0))
                    .Where(x => x.Right > right)
                    .ToList();
                Assert.True(overflow.Count == 0,
                    $"{sub}: panel {panel.Bounds.Width:0} wide; past its edge: " + string.Join(", ", overflow.Select(o => $"\"{o.Text}\" to {o.Right:0}")));
            }
            vm.SelectSubTab(SettingsViewModel.TabStatistics, SettingsViewModel.SubStatisticsLibrary);
            Pump(300);

            // Wide: the quality tiers stay as wide as their text, side by side (on HEAD: two on
            // the first line, 296 and 248 wide, the third under them, at a 760-wide tab).
            if (width >= 1000)
            {
                var legend = panel.GetVisualDescendants().OfType<Control>().Where(c => c.Classes.Contains("legend-item") && c is Panel && c.IsEffectivelyVisible).ToList();
                Assert.Equal(3, legend.Count);
                Assert.All(legend, c => Assert.True(c.Bounds.Width < panel.Bounds.Width / 2, $"legend item {c.Bounds}"));
                Assert.Equal(legend[0].Bounds.Y, legend[1].Bounds.Y);
            }
        }
        finally
        {
            window.Close();
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
