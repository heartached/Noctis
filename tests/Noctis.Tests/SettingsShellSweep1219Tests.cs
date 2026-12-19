using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 Settings sweep, the shell (rail, search box) and the General / Shortcuts / About tabs.
/// </summary>
[Collection("Localization")]
public class SettingsShellSweep1219Tests
{
    private static Border Card(params string[] texts)
    {
        var stack = new StackPanel();
        foreach (var t in texts) stack.Children.Add(new TextBlock { Text = t });
        var card = new Border { Child = stack };
        card.Classes.Add(SettingsSearchIndex.CardClass);
        return card;
    }

    /// <summary>
    /// The search counts a section's name as its cards' text ("about" finds the About cards), but
    /// it used the English key: in German "Über" (the rail's own word for About) found nothing,
    /// while the English "about" still did.
    /// </summary>
    [AvaloniaFact]
    public void Search_MatchesTheSectionName_InTheUiLanguage()
    {
        try
        {
            Loc.Instance.SetCulture("de");
            var label = Loc.T(SettingsViewModel.TabLabelKey(SettingsViewModel.TabAbout));
            Assert.Equal("Über", label);

            var panel = new StackPanel();
            var card = Card("Noctis");
            panel.Children.Add(card);
            var index = SettingsSearchIndex.Build(new[] { (SettingsViewModel.TabAbout, (Control)panel) });

            Assert.Same(card, Assert.Single(index.Query("über")).Card);
            Assert.Same(card, Assert.Single(index.Query("about")).Card); // the English word still works
        }
        finally
        {
            Loc.Instance.SetCulture("en");
        }
    }

    /// <summary>
    /// A search typed in Settings outlived the sheet: closed with "tray" in the box, Settings
    /// opened from the island's quick playlist button (Player tab) showed the Player page with
    /// every card hidden by the old search. Leaving Settings clears the search.
    /// </summary>
    [AvaloniaFact]
    public async Task LeavingSettings_ClearsTheSearch_SoADeepLinkShowsItsPage()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        Window? window = null;
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            var view = new SettingsView { DataContext = vm };
            window = new Window { Width = 920, Height = 720, Content = view };
            window.Show();

            vm.SearchQuery = "tray";
            Assert.Equal(SettingsViewModel.TabGeneral, vm.SelectedSettingsTab);

            // The sheet closes (MainWindowViewModel.OnIsSettingsModalOpenChanged), then opens on Player.
            vm.OnSettingsLeft();
            vm.SelectedSettingsTab = SettingsViewModel.TabPlayer;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(string.Empty, vm.SearchQuery);
            var playerCards = view.FindControl<Control>("PlayerTabPanel")!.GetLogicalDescendants().OfType<Border>()
                .Where(b => b.Classes.Contains(SettingsSearchIndex.CardClass)).ToList();
            Assert.NotEmpty(playerCards);
            Assert.All(playerCards, c => Assert.DoesNotContain(SettingsSearchIndex.HiddenClass, c.Classes));
            Assert.All(vm.Sections, s => Assert.Equal(0, s.MatchCount));
        }
        finally
        {
            window?.Close();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>
    /// A Shortcuts chip waiting for a chord when the sheet closes (a click on the backdrop takes no
    /// focus, so the chip keeps it): the recording must end with the sheet, or every shortcut stays
    /// off (the window's handler stands down while a row records) and the next key pressed in the
    /// app is bound to that row.
    /// </summary>
    [AvaloniaFact]
    public async Task ClosingTheSheet_WhileAChipRecords_EndsTheRecording()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        Window? window = null;
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            vm.SelectedSettingsTab = SettingsViewModel.TabShortcuts;
            var view = new SettingsView { DataContext = vm };
            // MainWindow's SettingsOverlay: hidden once the sheet has closed.
            var overlay = new Panel { Children = { view } };
            window = new Window { Width = 900, Height = 1400, Content = overlay };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            var chip = view.GetVisualDescendants().OfType<ShortcutKeyChip>().First(c => c.IsEffectivelyVisible);
            var row = (ShortcutRowViewModel)chip.DataContext!;
            var before = vm.ShortcutService.Get(row.Action);
            chip.Focus();
            row.BeginRecordCommand.Execute(null);
            Assert.True(vm.Shortcuts.IsRecording);

            // The sheet closes: the view model leaves Settings, the overlay goes.
            vm.OnSettingsLeft();
            overlay.IsVisible = false;
            Dispatcher.UIThread.RunJobs();
            window.KeyPressQwerty(PhysicalKey.K, RawInputModifiers.None);

            Assert.False(vm.Shortcuts.IsRecording);
            Assert.Equal(before, vm.ShortcutService.Get(row.Action));
        }
        finally
        {
            window?.Close();
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>
    /// About's version line read "Version 1.8.0" in every language (UpdateService built it in
    /// English): Russian showed "Version" under the Russian "О программе" heading.
    /// </summary>
    [AvaloniaFact]
    public async Task About_VersionLine_FollowsTheUiLanguage()
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            Loc.Instance.SetCulture("ru");
            var v = UpdateService.CurrentVersion;
            Assert.Equal($"Версия {v.Major}.{v.Minor}.{v.Build}", vm.AppVersion);

            // Opening About after a language switch re-reads it.
            var raised = false;
            vm.PropertyChanged += (_, e) => raised |= e.PropertyName == nameof(SettingsViewModel.AppVersion);
            vm.SelectedSettingsTab = SettingsViewModel.TabAbout;
            Assert.True(raised);
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            try { Directory.Delete(root, true); } catch { }
        }
    }

    /// <summary>
    /// Real text measuring only (NOCTIS_TEST_SKIA=1; the stubs' glyphs have no real widths): every
    /// rail label fits its row in every language, also with a search badge beside it.
    /// </summary>
    [AvaloniaFact]
    public async Task Rail_Labels_FitTheirRows_InEveryLanguage_WithABadge()
    {
        if (!HeadlessTestApp.RealRendering) return;
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        Window? window = null;
        var problems = new System.Collections.Generic.List<string>();
        var measured = 0;
        try
        {
            var vm = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new NoOpPlayHistory());
            await vm.LoadAsync();
            var view = new SettingsView { DataContext = vm };
            window = new Window { Width = 1100, Height = 800, Content = view };
            window.Show();
            foreach (var s in vm.Sections) s.MatchCount = 12;
            foreach (var culture in new[] { "en", "ar", "de", "es", "fa", "fr", "ja", "ko", "nl", "ru", "tr", "zh-Hans", "zh-Hant" })
            {
                Loc.Instance.SetCulture(culture);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                foreach (var row in view.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("rail-item")))
                {
                    var label = row.GetVisualDescendants().OfType<TextBlock>().First(t => Grid.GetColumn(t) == 1);
                    var probe = new TextBlock { Text = label.Text, FontSize = label.FontSize, FontWeight = label.FontWeight, FontFamily = label.FontFamily };
                    probe.Measure(Avalonia.Size.Infinity);
                    if (probe.DesiredSize.Width > 0) measured++;
                    if (probe.DesiredSize.Width > label.Bounds.Width + 0.5)
                        problems.Add($"{culture} '{label.Text}' needs {probe.DesiredSize.Width:0.0} px, has {label.Bounds.Width:0.0}");
                }
            }
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            window?.Close();
            try { Directory.Delete(root, true); } catch { }
        }
        Assert.Equal(13 * 14, measured); // 13 languages x 14 pages (Pages added by layout B, 12-19)
        Assert.True(problems.Count == 0, string.Join('\n', problems));
    }

    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public System.Collections.Generic.IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
