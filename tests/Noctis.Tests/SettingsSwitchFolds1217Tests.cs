using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Localization;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17: rows that only work under a switch are HIDDEN while it is off, not shown greyed
/// out, the same fold as Song Transitions' style picker (SongTransitionsFoldTests). ReplayGain's
/// Mode and Pre-amp first; then every other row that was greyed under an off switch: Start
/// Minimized under Open at login, Save Analysis under Analyze Tempo &amp; Key, Save Grouping under
/// Album Grouping, and the Equalizer card's body under its master switch. Folded, the switch's
/// panel is exactly as tall as its header (no gap left behind); open, the rows show and work.
/// </summary>
public class SettingsSwitchFolds1217Tests
{
    private static async Task PumpAsync(int frames)
    {
        for (var i = 0; i < frames; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(16);
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Layout B (12-19): the Audio folds sit in sub-tabs; the test opens on the one that holds the fold.</summary>
    private static readonly Dictionary<string, string> SubTabOfFold = new()
    {
        ["ReplayGainOptions"] = SettingsViewModel.SubAudioVolume,
        ["SaveAnalysisFold"] = SettingsViewModel.SubAudioTransitions,
        ["EqualizerOptions"] = SettingsViewModel.SubAudioEqualizer,
        ["AlbumGroupingWriteTagsFold"] = SettingsViewModel.SubLibraryGrouping,
    };

    private static (SettingsViewModel vm, SettingsView view, Window window) Open(string tab, Action<SettingsViewModel> setup, string? fold = null)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var vm = new SettingsViewModel(new TestPersistenceService(), new FakeLibraryService(), new FakeHistoryLog());
        setup(vm);
        vm.ShowSettingsTab(tab, fold is not null && SubTabOfFold.TryGetValue(fold, out var sub) ? sub : null);
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 900, Content = view };
        window.Show();
        return (vm, view, window);
    }

    private static LottieToggle Toggle(SettingsView view, string key) =>
        view.GetVisualDescendants().OfType<LottieToggle>().Single(t => AutomationProperties.GetName(t) == Loc.T(key));

    public static TheoryData<string, string, string> Folds => new()
    {
        // fold name, tab, switch property
        { "ReplayGainOptions", SettingsViewModel.TabAudio, nameof(SettingsViewModel.ReplayGainEnabled) },
        { "StartMinimizedFold", SettingsViewModel.TabGeneral, nameof(SettingsViewModel.LaunchAtStartup) },
        { "SaveAnalysisFold", SettingsViewModel.TabAudio, nameof(SettingsViewModel.BpmKeyAnalysisEnabled) },
        { "AlbumGroupingWriteTagsFold", SettingsViewModel.TabLibrary, nameof(SettingsViewModel.AlbumGroupingEnabled) },
        { "EqualizerOptions", SettingsViewModel.TabAudio, nameof(SettingsViewModel.EqualizerEnabled) },
        // GitHub #323: Back Up Every shows only while Automatic Backup is on.
        { "BackupIntervalFold", SettingsViewModel.TabAdvanced, nameof(SettingsViewModel.AutoBackupEnabled) },
    };

    private static void Set(SettingsViewModel vm, string property, bool value) =>
        typeof(SettingsViewModel).GetProperty(property)!.SetValue(vm, value);

    /// <summary>The shut fold takes no space: what follows it (ReplayGain's Scan row) sits right
    /// under the header, or the panel ends where the header ends.</summary>
    private static void AssertNoSpace(StackPanel panel, Control header, CollapsibleContent fold)
    {
        var next = panel.Children.Skip(panel.Children.IndexOf(fold) + 1).FirstOrDefault(c => c.IsVisible);
        if (next != null) Assert.Equal(header.Bounds.Bottom + next.Margin.Top, next.Bounds.Top, 0.5);
        else Assert.Equal(header.Bounds.Bottom, panel.Bounds.Height, 0.5);
    }

    [AvaloniaTheory]
    [MemberData(nameof(Folds))]
    public async Task SwitchOff_HidesTheRowsWithNoGapLeft_SwitchOn_ShowsThem(string foldName, string tab, string property)
    {
        var (vm, view, window) = Open(tab, v => Set(v, property, true), foldName);
        try
        {
            await PumpAsync(20);
            var fold = view.FindControl<CollapsibleContent>(foldName)!;
            Assert.NotNull(fold);
            Assert.True(fold.Classes.Contains("search-while-folded"));
            // The switch that opens it sits in the same panel, above it (its header row).
            var panel = (StackPanel)fold.GetLogicalParent()!;
            var header = (Control)panel.Children[0];
            Assert.NotSame(fold, header);

            Assert.True(fold.IsOpen);
            Assert.True(fold.IsVisible);
            Assert.Equal(1, fold.Reveal, 3);
            Assert.True(fold.Bounds.Height > 20, $"{foldName} open only {fold.Bounds.Height} tall");
            // Its gap lives inside it (a margin within the animated height), so it starts flush.
            Assert.Equal(header.Bounds.Bottom, fold.Bounds.Top, 0.5);
            var rows = fold.GetVisualDescendants().OfType<Control>()
                .Where(c => c is LottieToggle or ComboBox or Slider).ToList();
            Assert.NotEmpty(rows);
            Assert.All(rows, c => Assert.True(c.IsEffectivelyVisible && c.IsEffectivelyEnabled, $"{foldName}: {c.GetType().Name} not usable while open"));

            Set(vm, property, false);
            await PumpAsync(40);
            Assert.False(fold.IsOpen);
            Assert.Equal(0, fold.Reveal, 3);
            Assert.False(fold.IsVisible);
            Assert.All(rows, c => Assert.False(c.IsEffectivelyVisible));
            AssertNoSpace(panel, header, fold);

            Set(vm, property, true);
            await PumpAsync(40);
            Assert.True(fold.IsVisible);
            Assert.Equal(1, fold.Reveal, 3);
            Assert.Equal(header.Bounds.Bottom, fold.Bounds.Top, 0.5);
            Assert.True(panel.Bounds.Height > header.Bounds.Bottom + 20);
        }
        finally { window.Close(); }
    }

    /// <summary>Settings opened with the switch already off: shut from the first frame, no fold
    /// playing on open.</summary>
    [AvaloniaTheory]
    [MemberData(nameof(Folds))]
    public async Task AlreadyOff_OpensShut(string foldName, string tab, string property)
    {
        var (_, view, window) = Open(tab, v => Set(v, property, false), foldName);
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            var fold = view.FindControl<CollapsibleContent>(foldName)!;
            Assert.False(fold.IsOpen);
            Assert.Equal(0, fold.Reveal, 3);
            await PumpAsync(3);
            Assert.Equal(0, fold.Reveal, 3);
            Assert.False(fold.IsVisible);
            var panel = (StackPanel)fold.GetLogicalParent()!;
            AssertNoSpace(panel, (Control)panel.Children[0], fold);
        }
        finally { window.Close(); }
    }

    /// <summary>"Scan new files automatically" tags new files whether or not playback applies
    /// ReplayGain (ReplayGainAutoScanService reads only AutoReplayGainScanEnabled), so it stays
    /// shown and usable with ReplayGain off, 10 px under the ReplayGain header.</summary>
    [AvaloniaFact]
    public async Task ReplayGainOff_ScanNewFilesStaysShown_RightUnderTheHeader()
    {
        var (_, view, window) = Open(SettingsViewModel.TabAudio, v => v.ReplayGainEnabled = false, "ReplayGainOptions");
        try
        {
            await PumpAsync(5);
            var fold = view.FindControl<CollapsibleContent>("ReplayGainOptions")!;
            Assert.False(fold.IsVisible);
            var scan = Toggle(view, "Settings.ScanNewFilesReplayGain");
            Assert.True(scan.IsEffectivelyVisible && scan.IsEffectivelyEnabled);
            var scanRow = scan.GetVisualAncestors().OfType<Grid>().First(g => g.Classes.Contains("sub-setting"));
            var header = Toggle(view, "Settings.ReplayGain").GetVisualAncestors().OfType<Grid>().First();
            Assert.Same(header.GetVisualParent(), scanRow.GetVisualParent());
            Assert.Equal(header.Bounds.Bottom + 10, scanRow.Bounds.Top, 0.5);
        }
        finally { window.Close(); }
    }
}
