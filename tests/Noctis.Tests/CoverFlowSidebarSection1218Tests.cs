using System;
using System.Linq;
using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-18 (live dev app): Home, View menu, Cover Flow, then Settings from the sidebar and back to
/// Home by the View menu left the sidebar's highlight on Albums over the Home page. Cover Flow
/// is a mode of the section it was opened over (the View menu, 12-17), but it still answered
/// "albums" as its own section from every page: to the Settings click, which re-selects the row
/// of the page underneath, and to the Back / Forward history.
/// </summary>
public class CoverFlowSidebarSection1218Tests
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

    /// <summary>A sidebar row, as a click picks it.</summary>
    private static void PickSection(MainWindowViewModel vm, string key)
    {
        vm.Sidebar.SelectedNavItem = vm.Sidebar.NavItems.First(n => n.Key == key);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>The sidebar's Settings row, as a click raises it.</summary>
    private static void ClickSettings(MainWindowViewModel vm)
    {
        typeof(MainWindowViewModel).GetMethod("OnNavigationRequested", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(vm, [vm.Sidebar, "settings"]);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaTheory]
    [InlineData("home", typeof(HomeViewModel))]
    [InlineData("songs", typeof(LibrarySongsViewModel))]
    [InlineData("albums", typeof(LibraryAlbumsViewModel))]
    public void SettingsOverCoverFlow_KeepsTheSectionItWasOpenedOver(string section, Type page)
    {
        var vm = BuildShell();
        try
        {
            PickSection(vm, section);
            Assert.IsType(page, vm.CurrentView);

            vm.TopBar.SetCoverFlowModeCommand!.Execute(null); // the View menu's Cover Flow tile
            Dispatcher.UIThread.RunJobs();
            Assert.IsType<CoverFlowViewModel>(vm.CurrentView);
            Assert.Equal(section, vm.Sidebar.SelectedNavItem?.Key);

            ClickSettings(vm);
            Assert.Equal(section, vm.Sidebar.SelectedNavItem?.Key);

            vm.TopBar.SetLibraryModeCommand!.Execute(null); // the View menu's tile of the page itself
            Dispatcher.UIThread.RunJobs();
            Assert.IsType(page, vm.CurrentView);
            Assert.Equal(section, vm.Sidebar.SelectedNavItem?.Key);
        }
        finally
        {
            (App.Services as IDisposable)?.Dispose();
            App.Services = null;
        }
    }

    /// <summary>Back to a Cover Flow that was opened over Home is still Home's: the row lit is
    /// Home and leaving Cover Flow shows Home (it showed the Albums page).</summary>
    [AvaloniaFact]
    public void BackToHomesCoverFlow_IsStillHomes()
    {
        var vm = BuildShell();
        try
        {
            PickSection(vm, "home");
            vm.TopBar.SetCoverFlowModeCommand!.Execute(null);
            Dispatcher.UIThread.RunJobs();

            vm.OpenArtistByName("Somebody"); // a link clicked on a cover's caption
            Dispatcher.UIThread.RunJobs();
            Assert.IsType<ArtistDetailViewModel>(vm.CurrentView);

            vm.GoBackInHistoryCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.IsType<CoverFlowViewModel>(vm.CurrentView);
            Assert.Equal("home", vm.Sidebar.SelectedNavItem?.Key);

            vm.TopBar.SetLibraryModeCommand!.Execute(null);
            Dispatcher.UIThread.RunJobs();
            Assert.IsType<HomeViewModel>(vm.CurrentView);
            Assert.Equal("home", vm.Sidebar.SelectedNavItem?.Key);
        }
        finally
        {
            (App.Services as IDisposable)?.Dispose();
            App.Services = null;
        }
    }
}
