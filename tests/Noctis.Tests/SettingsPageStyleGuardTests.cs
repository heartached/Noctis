using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Diagnostics;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01 perf: Settings styles used on one page only start with that page's name
/// (<c>StackPanel#AboutTabPanel Button.update-pill</c>), so the other pages' controls carry no
/// instance of them. These pin that the styles still reach their controls when the Settings
/// search filters the cards (the matching cards stay where they are, in their page).
/// </summary>
public class SettingsPageStyleGuardTests
{
    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    /// <summary>Classes whose styles are guarded by the About and Integrations page names.</summary>
    private static readonly string[] Guarded =
        { "update-pill", "brand-tile", "update-status-text", "server-field-label", "server-pill-shell", "scrobble-account", "scrobble-option", "server-pill" };

    private static void Pump()
    {
        for (var i = 0; i < 3; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Every style-set value of the guarded controls under <paramref name="panel"/>, by control.</summary>
    private static Dictionary<Control, string> StyledValues(Control panel)
    {
        var result = new Dictionary<Control, string>();
        foreach (var c in panel.GetVisualDescendants().OfType<Control>().Where(c => c.Classes.Any(Guarded.Contains)))
        {
            var lines = new List<string>();
            foreach (var p in AvaloniaPropertyRegistry.Instance.GetRegistered(c).OrderBy(p => p.Name, StringComparer.Ordinal))
            {
                var d = c.GetDiagnostic(p);
                if (d.Priority is BindingPriority.Style or BindingPriority.StyleTrigger)
                    lines.Add($"{p.Name}={Convert.ToString(d.Value, CultureInfo.InvariantCulture)}");
            }
            result[c] = string.Join(";", lines);
        }
        return result;
    }

    private static bool HiddenBySearch(Control c) =>
        c.GetLogicalAncestors().OfType<Control>().Any(a => a.Classes.Contains(SettingsSearchIndex.HiddenClass));

    [AvaloniaFact]
    public async Task SearchHits_OnTwoPages_KeepTheirPageStyles()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            var view = new SettingsView { DataContext = vm };
            var window = new Window { Width = 920, Height = 720, Content = view };
            window.Show();
            foreach (var tab in new[] { SettingsViewModel.TabAbout, SettingsViewModel.TabIntegrations })
            {
                vm.SelectedSettingsTab = tab;
                Pump();
            }
            var about = view.FindControl<Control>("AboutTabPanel")!;
            var integrations = view.FindControl<Control>("IntegrationsTabPanel")!;
            var before = StyledValues(about).Concat(StyledValues(integrations)).ToDictionary(kv => kv.Key, kv => kv.Value);
            Assert.NotEmpty(StyledValues(about));
            Assert.NotEmpty(StyledValues(integrations));
            // The guarded styles reach their controls at all (a guard that never matched would
            // leave nothing set by style on them).
            Assert.Contains(before.Values, v => v.Length > 0);
            var shell = integrations.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("server-pill-shell"));
            Assert.Equal(new CornerRadius(999), shell.CornerRadius);
            Assert.Equal(new Thickness(1.5), shell.BorderThickness);
            Assert.True(shell.GetDiagnostic(Border.CornerRadiusProperty).Priority is BindingPriority.Style or BindingPriority.StyleTrigger);

            // A query per page that keeps one of its guarded cards on screen; the other cards hide.
            var box = view.FindControl<TextBox>("SettingsSearchBox")!;
            var compared = new Dictionary<string, int>();
            foreach (var (query, tab, panel) in new[]
                     {
                         ("update", SettingsViewModel.TabAbout, about),
                         ("server", SettingsViewModel.TabIntegrations, integrations),
                     })
            {
                box.Text = query;
                Pump();
                Assert.True(vm.Sections.Single(s => s.Key == tab).MatchCount > 0, $"'{query}' hits nothing on {tab}");
                vm.SelectedSettingsTab = tab;
                Pump();
                var after = StyledValues(panel);
                var n = 0;
                foreach (var (control, values) in before)
                {
                    if (!panel.IsLogicalAncestorOf(control) || HiddenBySearch(control)) continue;
                    Assert.True(after.TryGetValue(control, out var now), $"{control.GetType().Name} left {tab} while searching");
                    Assert.Equal(values, now);
                    n++;
                }
                compared[tab] = n;
            }
            Assert.True(compared[SettingsViewModel.TabAbout] > 0, "no guarded About control stayed visible under the search");
            Assert.True(compared[SettingsViewModel.TabIntegrations] > 0, "no guarded Integrations control stayed visible under the search");

            box.Text = "";
            Pump();
            var cleared = StyledValues(about).Concat(StyledValues(integrations)).ToDictionary(kv => kv.Key, kv => kv.Value);
            foreach (var (control, values) in before)
                Assert.Equal(values, cleared[control]);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
