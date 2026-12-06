using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;
using static Noctis.Tests.MiniPlayerFullArtworkTests;

namespace Noctis.Tests;

/// <summary>
/// GitHub #272: "the mini player comes as an overlay on every app I open; I want it to stay on the
/// desktop". One choice in the "…" menu: always on top (today, the default), a normal window, or
/// on the desktop behind every app (Windows: kept at HWND_BOTTOM; Linux: _NET_WM_STATE_BELOW).
/// The pin only exists on top. What the shell / window manager does is measured outside the test
/// run (see MiniPlayerLayers); these pin the decisions, the window state and the persistence.
/// </summary>
[Collection("MetadataServiceStatics")]
public class MiniPlayerLayerTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    private sealed class NoOpPlayHistoryService : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    private SettingsViewModel CreateSettings() => new(
        new PersistenceService(_root), new FakeLibraryService(), new NoOpPlayHistoryService());

    // ── Pure decisions ──

    [Fact]
    public void FreshInstall_IsAlwaysOnTop()
    {
        Assert.Equal(MiniPlayerLayerSettings.DefaultSetting, new AppSettings().MiniPlayerLayer);
        Assert.Equal(MiniPlayerLayer.OnTop, MiniPlayerLayerSettings.Parse(new AppSettings().MiniPlayerLayer));
    }

    [Theory]
    [InlineData(null, MiniPlayerLayer.OnTop)]
    [InlineData("", MiniPlayerLayer.OnTop)]
    [InlineData("2", MiniPlayerLayer.OnTop)]      // a bare number is not a name
    [InlineData("Behind", MiniPlayerLayer.OnTop)]
    [InlineData("Normal", MiniPlayerLayer.Normal)]
    [InlineData(" desktop ", MiniPlayerLayer.Desktop)]
    public void Parse_ByName_AnythingElseIsOnTop(string? stored, MiniPlayerLayer expected)
        => Assert.Equal(expected, MiniPlayerLayerSettings.Parse(stored));

    [Theory]
    [InlineData(MiniPlayerLayer.OnTop, false, false, true)]
    [InlineData(MiniPlayerLayer.Normal, false, false, true)]
    [InlineData(MiniPlayerLayer.Desktop, true, false, true)]   // Windows
    [InlineData(MiniPlayerLayer.Desktop, false, true, true)]   // Linux (X11 / XWayland)
    [InlineData(MiniPlayerLayer.Desktop, false, false, false)] // macOS: not offered
    public void Desktop_IsOfferedOnlyWhereItWorks(MiniPlayerLayer layer, bool windows, bool linux, bool expected)
        => Assert.Equal(expected, MiniPlayerLayers.IsSupported(layer, windows, linux));

    [Fact]
    public void OnlyOnTop_IsTopmost_AndTheDesktopWidgetHasNoMinimizeBox()
    {
        Assert.True(MiniPlayerLayers.IsTopmost(MiniPlayerLayer.OnTop));
        Assert.False(MiniPlayerLayers.IsTopmost(MiniPlayerLayer.Normal));
        Assert.False(MiniPlayerLayers.IsTopmost(MiniPlayerLayer.Desktop));
        // No minimize box: Show desktop / Minimize all pass it over (MiniPlayerPin's evidence).
        Assert.False(MiniPlayerLayers.CanMinimize(MiniPlayerLayer.Desktop, pinned: false));
        Assert.True(MiniPlayerLayers.CanMinimize(MiniPlayerLayer.Normal, pinned: false));
        // On top: exactly the pin's rule.
        Assert.False(MiniPlayerLayers.CanMinimize(MiniPlayerLayer.OnTop, pinned: true));
        Assert.True(MiniPlayerLayers.CanMinimize(MiniPlayerLayer.OnTop, pinned: false));
    }

    [Theory]
    [InlineData(0x0000u, true)]                 // plain SetWindowPos / activation: reorders
    [InlineData(0x0013u, true)]                 // NOSIZE | NOMOVE | NOACTIVATE: still reorders
    [InlineData(0x0004u, false)]                // NOZORDER: a move or resize, untouched
    [InlineData(0x0017u, false)]
    public void DesktopKeeper_SendsOnlyZOrderChangesToTheBottom(uint flags, bool reorders)
        => Assert.Equal(reorders, DesktopLayerKeeper.ChangesZOrder(flags));

    // ── Persistence ──

    [AvaloniaFact]
    public async Task Layer_SurvivesSaveAndReload_AndAResetKeepsIt()
    {
        var vm = CreateSettings();
        await vm.LoadAsync();
        Assert.Equal(MiniPlayerLayer.OnTop, vm.MiniPlayerLayerMode);

        vm.SetMiniPlayerLayer(MiniPlayerLayer.Normal);
        // Window-owned like the pin: the save's merge must not pull the file's value back.
        await vm.SaveAsync();

        var reloaded = CreateSettings();
        await reloaded.LoadAsync();
        Assert.Equal(MiniPlayerLayer.Normal, reloaded.MiniPlayerLayerMode);
        Assert.Equal("Normal", reloaded.GetSettings().MiniPlayerLayer);
        Assert.Contains(nameof(AppSettings.MiniPlayerLayer), SettingsViewModel.ResetKeptSettings);
    }

    // Settings ▸ Mini Player ▸ Mini Player Window: the same choice as the "…" menu, the platform's
    // layers only; the next mini player opens in the one picked there.
    [AvaloniaFact]
    public async Task SettingsRow_OffersThePlatformsLayers_AndShareTheSettingWithTheMenu()
    {
        var vm = CreateSettings();
        await vm.LoadAsync();
        var desktop = MiniPlayerLayers.IsSupported(MiniPlayerLayer.Desktop);
        Assert.Equal(desktop ? new[] { "OnTop", "Normal", "Desktop" } : new[] { "OnTop", "Normal" },
            vm.MiniPlayerLayerOptions.Select(o => o.Value).ToArray());
        Assert.Equal("OnTop", vm.SelectedMiniPlayerLayerOption!.Value);

        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        vm.SelectedMiniPlayerLayerOption = vm.MiniPlayerLayerOptions.Single(o => o.Value == "Normal");
        Assert.Equal(MiniPlayerLayer.Normal, vm.MiniPlayerLayerMode);
        // A picker's null while its items are rebuilt changes nothing.
        vm.SelectedMiniPlayerLayerOption = null;
        Assert.Equal(MiniPlayerLayer.Normal, vm.MiniPlayerLayerMode);

        // The mini player opened next starts in it, and its menu writes the same setting back.
        var mini = MakeViewModel(vm);
        Assert.Equal(MiniPlayerLayer.Normal, mini.Layer);
        changed.Clear();
        mini.SetLayerCommand.Execute("OnTop");
        Assert.Contains(nameof(SettingsViewModel.SelectedMiniPlayerLayerOption), changed);
        Assert.Equal("OnTop", vm.SelectedMiniPlayerLayerOption!.Value);
        mini.Dispose();

        vm.SelectedMiniPlayerLayerOption = vm.MiniPlayerLayerOptions.Single(o => o.Value == "Normal");
        await vm.SaveAsync();
        var reloaded = CreateSettings();
        await reloaded.LoadAsync();
        Assert.Equal("Normal", reloaded.SelectedMiniPlayerLayerOption!.Value);
    }

    // ── View model ──

    [AvaloniaFact]
    public void ThePin_ExistsOnlyOnTop_AndComesBackWithIt()
    {
        var vm = MakeViewModel();
        vm.Settings.SetMiniPlayerPinned(true);
        vm = MakeViewModel(vm.Settings);
        Assert.Equal(MiniPlayerLayer.OnTop, vm.Layer);
        Assert.Equal(MiniPlayerPin.IsSupported, vm.IsPinActive);

        vm.SetLayerCommand.Execute("Normal");
        Assert.Equal(MiniPlayerLayer.Normal, vm.Layer);
        Assert.Equal(MiniPlayerLayer.Normal, vm.Settings.MiniPlayerLayerMode);
        Assert.False(vm.CanPin);
        Assert.False(vm.IsPinActive);
        // The stored pin is left as it was.
        Assert.True(vm.Settings.MiniPlayerPinned);
        vm.TogglePinCommand.Execute(null);
        Assert.True(vm.Settings.MiniPlayerPinned);

        vm.SetLayerCommand.Execute("OnTop");
        Assert.Equal(MiniPlayerPin.IsSupported, vm.CanPin);
        Assert.Equal(MiniPlayerPin.IsSupported, vm.IsPinActive);
    }

    [AvaloniaFact]
    public void AStoredLayerThePlatformCannotDo_OpensOnTop()
    {
        var settings = MakeViewModel().Settings;
        settings.SetMiniPlayerLayer(MiniPlayerLayer.Desktop);
        var vm = MakeViewModel(settings);
        Assert.Equal(MiniPlayerLayers.IsSupported(MiniPlayerLayer.Desktop) ? MiniPlayerLayer.Desktop : MiniPlayerLayer.OnTop, vm.Layer);
        Assert.Equal(MiniPlayerLayers.IsSupported(MiniPlayerLayer.Desktop), vm.CanUseDesktopLayer);
    }

    // ── Window ──

    [AvaloniaFact]
    public void Window_FollowsTheLayer()
    {
        var vm = MakeViewModel();
        var win = new MiniPlayerWindow { DataContext = vm };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            // Default: exactly today's window.
            Assert.True(win.Topmost);
            Assert.True(win.CanMinimize);

            vm.SetLayerCommand.Execute("Normal");
            Dispatcher.UIThread.RunJobs();
            Assert.False(win.Topmost);
            Assert.True(win.CanMinimize);

            if (vm.CanUseDesktopLayer)
            {
                vm.SetLayerCommand.Execute("Desktop");
                Dispatcher.UIThread.RunJobs();
                Assert.False(win.Topmost);
                Assert.False(win.CanMinimize);
            }

            vm.SetLayerCommand.Execute("OnTop");
            Dispatcher.UIThread.RunJobs();
            Assert.True(win.Topmost);
            Assert.True(win.CanMinimize);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Window_OpensInTheStoredLayer()
    {
        var settings = MakeViewModel().Settings;
        settings.SetMiniPlayerLayer(MiniPlayerLayer.Normal);
        var win = new MiniPlayerWindow { DataContext = MakeViewModel(settings) };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        try { Assert.False(win.Topmost); }
        finally { win.Close(); }
    }

    // The "…" menu: the segment offers what the platform can do, the chosen one is marked, and the
    // pin row is there only on top.
    [AvaloniaFact]
    public async Task Menu_OffersTheLayers_AndThePinOnlyOnTop()
    {
        var vm = MakeViewModel();
        var win = new MiniPlayerWindow { DataContext = vm, Width = 340, Height = 432 };
        win.Show();
        await PumpFor(250);
        try
        {
            var more = win.FindControl<Button>("CardMoreButton")!;
            more.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent, more));
            await PumpFor(400);
            var onTop = win.FindControl<Button>("LayerOnTopSegment")!;
            var normal = win.FindControl<Button>("LayerNormalSegment")!;
            var desktop = win.FindControl<Button>("LayerDesktopSegment")!;
            var pin = win.FindControl<Button>("PinMenuItem")!;
            Assert.Equal(vm.CanUseDesktopLayer, desktop.IsVisible);
            Assert.Contains("active", onTop.Classes);
            Assert.Equal(MiniPlayerPin.IsSupported, pin.IsVisible);

            // The offered segments share the row evenly (a hidden Desktop leaves no gap).
            var panel = win.FindControl<Panel>("LayerSegmentPanel")!;
            var count = vm.CanUseDesktopLayer ? 3 : 2;
            Assert.Equal(panel.Bounds.Width / count, onTop.Bounds.Width, 1.0);
            Assert.Equal(onTop.Bounds.Right, normal.Bounds.Left, 1.0);
            var thumb = win.FindControl<Border>("LayerSegmentThumb")!;
            Assert.Equal(panel.Bounds.Width / count, thumb.Width, 1.0);

            vm.SetLayerCommand.Execute("Normal");
            await PumpFor(100);
            Assert.Contains("active", normal.Classes);
            Assert.DoesNotContain("active", onTop.Classes);
            Assert.False(pin.IsVisible);
        }
        finally { win.Close(); }
    }
}
