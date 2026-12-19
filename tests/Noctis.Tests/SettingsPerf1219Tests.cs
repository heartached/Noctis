using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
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

    private sealed class NullHistory : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events { get; } = new List<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }
}
