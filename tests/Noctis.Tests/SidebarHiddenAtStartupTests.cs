using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord (Mapletic 12-05, v1.7.4) "Sidebar gap": with "Hide sidebar until hover" on, the
/// sidebar was there after a restart, and once the pointer had been over it and left, it hid
/// and the page kept the rail's left margin: an empty strip beside the page.
/// Cause: a window state restored during start-up (a window closed maximized) runs
/// MainWindow.UpdateImmersiveLyricsState before the shell listens to IsSidebarHidden, so the
/// flag was already set and nothing laid the hidden sidebar out. The edge strip then peeked
/// and tucked the visible rail away (SidebarEdgePeek), which never moves the page.
/// </summary>
public class SidebarHiddenAtStartupTests
{
    private sealed class StoredSettings(string windowState) : TestPersistenceService
    {
        public override Task<AppSettings> LoadSettingsAsync() =>
            Task.FromResult(new AppSettings { SidebarAutoHide = true, MainWindowState = windowState });
    }

    [AvaloniaTheory]
    [InlineData("Normal")]
    [InlineData("Maximized")] // restored after the settings load when it was not read at launch
    public void HideSidebarUntilHover_HidesTheSidebar_AndGivesThePageItsWidth_AtStartup(string windowState)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var services = new ServiceCollection();
        typeof(App).Assembly.GetType("Noctis.Program")!
            .GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [services]);
        services.AddSingleton<IAudioPlayer>(new FakeAudioPlayer());
        services.AddSingleton<ILibraryService>(new FakeLibraryService());
        services.AddSingleton<IPersistenceService>(new StoredSettings(windowState));
        var provider = services.BuildServiceProvider();
        var previous = App.Services;
        App.Services = provider;
        var vm = provider.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow(vm) { Width = 1400, Height = 900 };
        window.DataTemplates.Insert(0, new CachedViewLocator(new Dictionary<Type, Func<Control>>
        {
            [typeof(HomeViewModel)] = () => new HomeView(),
        }));
        try
        {
            window.Show();
            var edge = window.FindControl<Border>("SidebarRevealEdge")!;
            // The edge strip turns on where the shell wires the sidebar, at the end of start-up.
            ArtistAboutSheetTests.PumpUntil(() => edge.IsVisible, budgetMs: 15000);
            Assert.True(edge.IsVisible, "start-up did not get to the sidebar wiring");
            Assert.True(vm.Settings.SidebarAutoHide);
            Assert.True(vm.IsSidebarHidden);

            var rail = window.FindControl<Border>("SidebarWrapper")!;
            var page = window.FindControl<DockPanel>("RootPanel")!;
            Assert.False(rail.IsVisible, "the sidebar must be hidden after a restart");
            Assert.Equal(0, page.Margin.Left); // no strip left empty for a rail that is not there
        }
        finally
        {
            window.Close();
            ArtistAboutSheetTests.Pump();
            App.Services = previous!;
            provider.Dispose();
        }
    }
}
