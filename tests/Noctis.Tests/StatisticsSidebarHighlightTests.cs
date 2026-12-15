using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 11-30 (live dev app): on an artist page the sidebar highlights Artists; opening Settings from
/// the sidebar and then "View all stats" left Home highlighted. The Settings click re-selects the
/// row of the page underneath (GetCurrentViewKey), which had no case for the artist page and
/// fell through to "home". The Statistics page has no sidebar row, so it keeps that highlight.
/// </summary>
public class StatisticsSidebarHighlightTests
{
    private static MainWindowViewModel BuildShell()
    {
        var services = new ServiceCollection();
        var program = typeof(App).Assembly.GetType("Noctis.Program")!;
        program.GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [services]);
        services.AddSingleton<IAudioPlayer>(new FakeAudioPlayer());
        var provider = services.BuildServiceProvider();
        App.Services = provider;
        return provider.GetRequiredService<MainWindowViewModel>();
    }

    [AvaloniaFact]
    public void SettingsThenViewAllStats_FromAnArtistPage_KeepsArtistsHighlighted()
    {
        var vm = BuildShell();
        try
        {
            vm.OpenArtistByName("Somebody");
            Dispatcher.UIThread.RunJobs();
            Assert.IsType<ArtistDetailViewModel>(vm.CurrentView);
            Assert.Equal("artists", vm.Sidebar.SelectedNavItem?.Key);

            // The sidebar's Settings row, as a click raises it.
            typeof(MainWindowViewModel).GetMethod("OnNavigationRequested", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(vm, [vm.Sidebar, "settings"]);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal("artists", vm.Sidebar.SelectedNavItem?.Key);

            vm.Settings.OpenStatisticsPageCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.IsType<StatisticsViewModel>(vm.CurrentView);
            Assert.Equal("artists", vm.Sidebar.SelectedNavItem?.Key);
        }
        finally
        {
            (App.Services as IDisposable)?.Dispose();
            App.Services = null;
        }
    }
}
