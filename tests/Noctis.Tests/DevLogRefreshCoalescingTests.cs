using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Developer Mode keeps a live copy of the session log. Every DebugLog write used to post
/// its own UI-thread rebuild — a join of the whole 500-line ring — so a burst of playback
/// warnings (mirrored into that log in dev mode) queued one full rebuild per line. One
/// pending refresh now absorbs the burst, and the text still ends up current.
/// </summary>
public class DevLogRefreshCoalescingTests
{
    private sealed class NoOpPlayHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private static int Queued(SettingsViewModel vm) =>
        (int)typeof(SettingsViewModel).GetField("_devLogRefreshQueued", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(vm)!;

    [AvaloniaFact]
    public void BurstOfWrites_QueuesOneRefresh_AndTheTextEndsCurrent()
    {
        var loggerOn = DebugLogger.IsEnabled;
        var mirror = DebugLogger.MirrorPlaybackToSessionLog;
        var bridge = DebugLog.VlcBridgeEnabled;
        using var persistence = new TestPersistenceService();
        var vm = new SettingsViewModel(persistence, new FakeLibraryService(), new NoOpPlayHistory());
        // The pane is rebuilt only while it can be seen (12-19): Settings open on Advanced.
        vm.IsSettingsShown = () => true;
        vm.SelectedSettingsTab = SettingsViewModel.TabAdvanced;
        try
        {
            vm.DeveloperMode = true;
            Dispatcher.UIThread.RunJobs();

            var tag = Guid.NewGuid().ToString("N");
            for (var i = 0; i < 50; i++)
                DebugLog.Write("Test", $"{tag} burst line {i}");
            Assert.Equal(1, Queued(vm));

            Dispatcher.UIThread.RunJobs();
            Assert.Contains($"{tag} burst line 49", vm.DevLogText);

            // A later write schedules again.
            DebugLog.Write("Test", $"{tag} after");
            Assert.Equal(1, Queued(vm));
            Dispatcher.UIThread.RunJobs();
            Assert.Contains($"{tag} after", vm.DevLogText);
        }
        finally
        {
            vm.DeveloperMode = false;
            DebugLogger.IsEnabled = loggerOn;
            DebugLogger.MirrorPlaybackToSessionLog = mirror;
            DebugLog.VlcBridgeEnabled = bridge;
        }
    }

    // Owner 12-07: the pane held the whole ring, so every log line re-wrapped up to 500 lines
    // and Settings lagged. It now shows the header and the newest lines only.
    [AvaloniaFact]
    public void Pane_ShowsTheHeaderAndTheNewestLines_NotTheWholeRing()
    {
        var loggerOn = DebugLogger.IsEnabled;
        var mirror = DebugLogger.MirrorPlaybackToSessionLog;
        var bridge = DebugLog.VlcBridgeEnabled;
        using var persistence = new TestPersistenceService();
        var vm = new SettingsViewModel(persistence, new FakeLibraryService(), new NoOpPlayHistory());
        // The pane is rebuilt only while it can be seen (12-19): Settings open on Advanced.
        vm.IsSettingsShown = () => true;
        vm.SelectedSettingsTab = SettingsViewModel.TabAdvanced;
        try
        {
            vm.DeveloperMode = true;
            var tag = Guid.NewGuid().ToString("N");
            var total = SettingsViewModel.DevLogPaneLines + 150;
            for (var i = 0; i < total; i++)
                DebugLog.Write("Test", $"{tag} {i:000}");
            Dispatcher.UIThread.RunJobs();

            Assert.Contains("Install location: ", vm.DevLogText);
            Assert.Contains("not shown here (Copy Logs includes them)", vm.DevLogText);
            Assert.Contains($"{tag} {total - 1:000}", vm.DevLogText);
            Assert.DoesNotContain($"{tag} 000", vm.DevLogText);
            Assert.DoesNotContain($"{tag} 149", vm.DevLogText);
            Assert.True(vm.DevLogText.Split('\n').Length <= SettingsViewModel.DevLogPaneLines + 12,
                $"pane has {vm.DevLogText.Split('\n').Length} lines");
        }
        finally
        {
            vm.DeveloperMode = false;
            DebugLogger.IsEnabled = loggerOn;
            DebugLogger.MirrorPlaybackToSessionLog = mirror;
            DebugLog.VlcBridgeEnabled = bridge;
        }
    }
}
