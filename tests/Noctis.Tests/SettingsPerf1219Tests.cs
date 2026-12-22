using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>Guards for the 12-19 Settings performance sweep (each one a fix measured before and after).</summary>
public class SettingsPerf1219Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private async Task<SettingsViewModel> NewVmAsync()
    {
        var vm = new SettingsViewModel(new PersistenceService(_root), new FakeLibraryService(), new NullHistory());
        await vm.LoadAsync();
        return vm;
    }

    /// <summary>
    /// Closing Settings on Account &amp; Devices left the devices' minute ticker running for the rest
    /// of the session: once a minute, the device keys and the sync ledger (SQLite) read on the UI
    /// thread for a page nobody could see.
    /// </summary>
    [AvaloniaFact]
    public async Task PhoneDevicesTicker_StopsWhenSettingsCloses_AndComesBackWithItsTab()
    {
        var vm = await NewVmAsync();
        vm.SelectedSettingsTab = SettingsViewModel.TabAccountDevices;
        Assert.True(vm.PhoneDevicesTickerRunningForTests);

        vm.OnSettingsLeft(); // the sheet closed
        Assert.False(vm.PhoneDevicesTickerRunningForTests);

        vm.RefreshShownTabData(); // opened again, on the same tab
        Assert.True(vm.PhoneDevicesTickerRunningForTests);

        vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
        Assert.False(vm.PhoneDevicesTickerRunningForTests);
        vm.RefreshShownTabData(); // opened on another tab: stays off
        Assert.False(vm.PhoneDevicesTickerRunningForTests);
    }

    /// <summary>
    /// A keystroke in "Search settings" walked every page's whole tree three times over to find the
    /// section titles and the cards under each (measured 12-19, Debug headless: 1,021 KB a key,
    /// 504 KB to clear; 238 KB and 30 KB with the titles found once). Allocation, not time: the
    /// byte count is the same run to run, the time is not.
    /// </summary>
    [AvaloniaFact]
    public async Task SearchKeystroke_DoesNotWalkEveryPageAgain()
    {
        var keep = SettingsView.WarmUpEnabled;
        SettingsView.WarmUpEnabled = false;
        try
        {
            EnsureAppStyles();
            var vm = await NewVmAsync();
            var view = new SettingsView { DataContext = vm };
            var window = new Window { Width = 1200, Height = 800, Content = view, RequestedThemeVariant = ThemeVariant.Dark };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            view.SettingsSearchBox.Text = "b"; // the first key builds the index (every page joins)
            view.SettingsSearchBox.Text = "";
            Dispatcher.UIThread.RunJobs();

            const string query = "background colour";
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var n = 1; n <= query.Length; n++)
                view.SettingsSearchBox.Text = query[..n];
            view.SettingsSearchBox.Text = "";
            var perKey = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)(query.Length + 1);

            Assert.True(perKey < 600 * 1024, $"{perKey / 1024:F0} KB a keystroke");
            window.Close();
        }
        finally { SettingsView.WarmUpEnabled = keep; }
    }

    /// <summary>
    /// Developer Mode's log pane (Advanced) was rebuilt after every burst of log lines for the whole
    /// session, Settings open or not: the newest 100 lines joined into a new string and set on the
    /// pane. It is now rebuilt only while the pane can be seen, and made current when its tab shows.
    /// </summary>
    [AvaloniaFact]
    public void DevLogPane_IsNotRebuiltWhileItCannotBeSeen()
    {
        var loggerOn = DebugLogger.IsEnabled;
        var mirror = DebugLogger.MirrorPlaybackToSessionLog;
        var bridge = DebugLog.VlcBridgeEnabled;
        using var persistence = new TestPersistenceService();
        var vm = new SettingsViewModel(persistence, new FakeLibraryService(), new NullHistory());
        var shown = false;
        vm.IsSettingsShown = () => shown;
        try
        {
            vm.DeveloperMode = true;
            Dispatcher.UIThread.RunJobs();
            var tag = Guid.NewGuid().ToString("N");

            // Settings closed: 200 log lines, each its own burst.
            var bytes = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 200; i++)
            {
                DebugLog.Write("Test", $"{tag} closed {i}");
                Dispatcher.UIThread.RunJobs();
            }
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            if (Environment.GetEnvironmentVariable("NOCTIS_SETTINGS_PERF_PROBE") is { } outFile)
                File.AppendAllLines(outFile, new[] { $"dev log: 200 lines while closed allocated {bytes / 1024} KB on the UI thread" });
            Assert.DoesNotContain(tag, vm.DevLogText);

            // Opened on Advanced: the pane is current at once, then live.
            shown = true;
            vm.SelectedSettingsTab = SettingsViewModel.TabAdvanced;
            Assert.Contains($"{tag} closed 199", vm.DevLogText);
            DebugLog.Write("Test", $"{tag} open");
            Dispatcher.UIThread.RunJobs();
            Assert.Contains($"{tag} open", vm.DevLogText);

            // Another tab: not rebuilt.
            vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
            DebugLog.Write("Test", $"{tag} general");
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain($"{tag} general", vm.DevLogText);
        }
        finally
        {
            vm.DeveloperMode = false;
            DebugLogger.IsEnabled = loggerOn;
            DebugLogger.MirrorPlaybackToSessionLog = mirror;
            DebugLog.VlcBridgeEnabled = bridge;
        }
    }

    private static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private sealed class NullHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events { get; } = new List<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
