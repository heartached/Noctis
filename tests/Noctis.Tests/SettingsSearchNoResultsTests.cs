using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// A Settings search that matches nothing on any tab hid every card and left the page blank
/// (ApplySearch only jumps to a tab with hits). The page now says "No results", as the other
/// searchable pages do, and the line goes again with a query that matches or an empty box.
/// </summary>
public class SettingsSearchNoResultsTests
{
    private static bool ShowsNoResults(SettingsView view) =>
        view.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text == Loc.T("LibraryPlaylists.NoResults") && t.IsEffectivelyVisible);

    [AvaloniaFact]
    public async Task ASearchWithNoMatch_SaysNoResults()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new FakeHistoryLog());
            await vm.LoadAsync();
            var view = new SettingsView { DataContext = vm };
            var window = new Window { Width = 920, Height = 720, Content = view };
            window.Show();
            try
            {
                var box = view.FindControl<TextBox>("SettingsSearchBox")!;
                Assert.False(ShowsNoResults(view));

                box.Text = "qzxvjw nothing like this";
                window.UpdateLayout();
                Assert.All(vm.Sections, s => Assert.Equal(0, s.MatchCount));
                Assert.True(ShowsNoResults(view));

                box.Text = "Keyboard shortcuts";
                window.UpdateLayout();
                Assert.False(ShowsNoResults(view));

                box.Text = "qzxvjw";
                box.Text = "";
                window.UpdateLayout();
                Assert.False(ShowsNoResults(view));
            }
            finally { window.Close(); }
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
