using System.Reflection;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// One Settings view (RAM pass 11-29). The startup warm-up builds a SettingsView ahead through the
/// cached view locator, but the sheet built a second one of its own on the first open, so after it
/// two Settings trees lived side by side (8.6 MB managed more, Release, measured with the 11-29
/// probe). And Ctrl+K's "Go to Settings" navigated to the Settings page: the warm-up's view shown
/// as a page instead of the sheet everything else opens.
/// </summary>
public class SettingsSingleViewTests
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

    private static void Navigate(MainWindowViewModel vm, string key)
    {
        typeof(MainWindowViewModel).GetMethod("Navigate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [key]);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void NavigatingToSettings_OpensTheSheet_AndLeavesThePageAlone()
    {
        var vm = BuildShell();
        try
        {
            Navigate(vm, "albums");
            var page = vm.CurrentView;

            Navigate(vm, "settings"); // Ctrl+K › Go to Settings

            Assert.True(vm.IsSettingsModalOpen);
            Assert.Same(page, vm.CurrentView);
            Assert.IsNotType<SettingsViewModel>(vm.CurrentView);
        }
        finally
        {
            (App.Services as IDisposable)?.Dispose();
            App.Services = null;
        }
    }

    /// <summary>12-12: closing the sheet is leaving Settings. It was only said for the old
    /// Settings page, so Connect a phone stayed open (its sign-in code live) behind the closed
    /// sheet and the Account &amp; Devices tab's red texts were still there on the way back.</summary>
    [AvaloniaFact]
    public void ClosingTheSheet_LeavesSettings_PairingFolds_AndRedTextsGo()
    {
        var vm = BuildShell();
        try
        {
            Navigate(vm, "settings");
            Assert.True(vm.IsSettingsModalOpen);
            vm.Settings.IsPairingVisible = true;
            vm.Settings.ComputerLinkError = "That address doesn't lead to Noctis on the other computer.";
            vm.Settings.GuestError = "That name is already in use.";

            vm.CloseSettingsCommand.Execute(null);

            Assert.False(vm.Settings.IsPairingVisible);
            Assert.Equal(string.Empty, vm.Settings.ComputerLinkError);
            Assert.Equal(string.Empty, vm.Settings.GuestError);
        }
        finally
        {
            (App.Services as IDisposable)?.Dispose();
            App.Services = null;
        }
    }

    [AvaloniaFact]
    public void PalettesGoToSettings_OpensTheSheet()
    {
        var vm = BuildShell();
        try
        {
            Navigate(vm, "songs");
            var page = vm.CurrentView;
            var palette = new CommandPaletteViewModel(vm, App.Services!.GetRequiredService<ILibraryService>());
            var items = (List<PaletteItem>)typeof(CommandPaletteViewModel)
                .GetField("_staticItems", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(palette)!;
            var title = Noctis.Localization.Loc.T("Palette.GoTo", Noctis.Localization.Loc.T("Nav.Settings"));
            var goToSettings = Assert.Single(items, i => i.Title == title);

            palette.ExecuteItemCommand.Execute(goToSettings);
            palette.RunChosen();
            Dispatcher.UIThread.RunJobs();

            Assert.True(vm.IsSettingsModalOpen);
            Assert.Same(page, vm.CurrentView);

            // Again while the sheet is up: still the sheet, never a page holding the sheet's view.
            Navigate(vm, "settings");
            Assert.True(vm.IsSettingsModalOpen);
            Assert.Same(page, vm.CurrentView);
        }
        finally
        {
            (App.Services as IDisposable)?.Dispose();
            App.Services = null;
        }
    }

    [AvaloniaFact]
    public void TheSheet_TakesTheViewBuiltAhead_WhenItIsFree()
    {
        var prebuilt = new SettingsView();
        Assert.Same(prebuilt, MainWindow.SettingsViewForSheet(prebuilt));
    }

    [AvaloniaFact]
    public void TheSheet_BuildsItsOwn_WhenTheViewBuiltAheadIsInUse_OrMissing()
    {
        var prebuilt = new SettingsView();
        var host = new ContentControl { Content = prebuilt };
        Assert.Same(host, prebuilt.Parent);

        var view = MainWindow.SettingsViewForSheet(prebuilt);
        Assert.NotSame(prebuilt, view);
        Assert.Null(view.Parent);

        Assert.IsType<SettingsView>(MainWindow.SettingsViewForSheet(null));
        Assert.IsType<SettingsView>(MainWindow.SettingsViewForSheet(new TextBlock()));
    }
}
