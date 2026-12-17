using System.Net;
using System.Net.Sockets;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Server;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17: pictures of Settings › Account &amp; Devices design A on the real renderer: signed
/// out with nothing connected, and signed in with a phone and a guest; every pop-up in both,
/// Connect a phone by QR and by hand, Dark and Light, and the smallest window. NOCTIS_TEST_SKIA=1
/// and NOCTIS_ACCOUNT_SHOTS_DIR set; NOCTIS_ACCOUNT_SHOTS_ONLY narrows to names containing it.
/// Starts the real phone server on loopback (a free port) for the signed-in state.
/// </summary>
public class AccountTiles1217ShotsTests
{
    private readonly ITestOutputHelper _o;
    public AccountTiles1217ShotsTests(ITestOutputHelper o) => _o = o;

    internal static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    /// <summary>A Settings view model signed in (account, server on, one phone signed in, one guest) or fresh.</summary>
    internal static async Task<(SettingsViewModel Vm, string Root)> NewAccountSettings(bool signedIn, string? language = null)
    {
        var root = Path.Combine(Path.GetTempPath(), "NoctisTests", "acc1217-" + Guid.NewGuid().ToString("N")[..8]);
        var persistence = new PersistenceService(root);
        var settings = new AppSettings { Language = language ?? "" };
        if (signedIn)
        {
            var users = new ServerUserStore(Path.Combine(persistence.DataDirectory, "server", "users.db"));
            users.Create("nightowl@example.com", "correct horse", isAdmin: true);
            users.IssueDeviceKey("nightowl@example.com", "phone-0001", "Pixel 8");
            settings.NoctisServerEnabled = true;
            settings.NoctisServerPort = FreePort();
            settings.SyncEnabled = true;
            settings.SyncDeviceName = "Desk PC";
        }
        await persistence.SaveSettingsAsync(settings);
        var vm = new SettingsViewModel(persistence, new FakeLibraryService(), new IntegrationTiles1217Tests.NoPlays());
        await vm.LoadAsync();
        if (signedIn)
        {
            for (var i = 0; i < 200 && !vm.IsPhoneCardOpen; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(50); }
            vm.ProfileName = "nightowl";
            vm.NewGuestName = "sam";
            vm.NewGuestPassword = "guest pass 1";
            vm.AddGuestCommand.Execute(null);
        }
        vm.SelectedSettingsTab = SettingsViewModel.TabAccountDevices;
        return (vm, root);
    }

    internal static async Task Cleanup(SettingsViewModel vm, string root)
    {
        await vm.StopNoctisServerAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(root, true); } catch { }
    }

    [AvaloniaFact]
    public async Task AccountDevices_SavePngs()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_ACCOUNT_SHOTS_DIR");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        var only = Environment.GetEnvironmentVariable("NOCTIS_ACCOUNT_SHOTS_ONLY");
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        AddToPlaylistDialogTests.EnsureAppStyles();
        UiScale.Install();

        var scenes = new List<(string Name, bool In, bool Light, string? Popup, string? Step, double W, double H, string Lang)>();
        foreach (var light in new[] { false, true })
        foreach (var signedIn in new[] { false, true })
        {
            var tag = (light ? "light" : "dark") + "-" + (signedIn ? "in" : "out");
            scenes.Add((tag, signedIn, light, null, null, 1000, 720, ""));
            if (!signedIn) scenes.Add(($"{tag}-account", false, light, SettingsViewModel.AccountCreate, null, 1000, 720, ""));
            foreach (var key in SettingsViewModel.AccountTileOrder)
                scenes.Add(($"{tag}-{key}", signedIn, light, key, null, 1000, 720, ""));
            if (signedIn)
            {
                scenes.Add(($"{tag}-phone-qr", true, light, SettingsViewModel.AccountPhone, "qr", 1000, 720, ""));
                scenes.Add(($"{tag}-phone-manual", true, light, SettingsViewModel.AccountPhone, "manual", 1000, 720, ""));
                scenes.Add(($"{tag}-guests-add", true, light, SettingsViewModel.AccountGuests, "add", 1000, 720, ""));
                scenes.Add(($"{tag}-thispc-key", true, light, SettingsViewModel.AccountThisPc, "key", 1000, 720, ""));
            }
        }
        scenes.Add(("small-dark-in", true, false, null, null, 732, 452, ""));
        scenes.Add(("small-dark-in-phone-qr", true, false, SettingsViewModel.AccountPhone, "qr", 732, 452, ""));
        scenes.Add(("de-dark-in", true, false, null, null, 1000, 720, "de"));
        scenes.Add(("ru-dark-out", false, false, null, null, 1000, 720, "ru"));
        scenes.Add(("black-in-thispc", true, false, SettingsViewModel.AccountThisPc, null, 1000, 720, ""));

        foreach (var s in scenes)
        {
            if (!string.IsNullOrEmpty(only) && !s.Name.Contains(only, StringComparison.Ordinal)) continue;
            var (vm, root) = await NewAccountSettings(s.In, s.Lang);
            try
            {
                var variant = s.Light ? ThemeVariant.Light : ThemeVariant.Dark;
                AccentTestHarness.WithAccent("#E74856", variant, () =>
                {
                    var view = new SettingsView { DataContext = vm };
                    var window = new Window
                    {
                        Width = s.W, Height = s.H, Content = view, RequestedThemeVariant = variant,
                        Background = new SolidColorBrush(Color.Parse(s.Light ? "#FFFFFF" : s.Name.StartsWith("black") ? "#000000" : "#252525")),
                    };
                    if (s.Name.StartsWith("black", StringComparison.Ordinal))
                        window.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/"))
                            { Source = new Uri("avares://Noctis.UI/Assets/Themes/Dark.axaml") });
                    try
                    {
                        window.Show();
                        ArtistOverviewShotsTests.Pump(600);
                        if (s.Popup != null)
                        {
                            vm.OpenIntegrationPopupCommand.Execute(s.Popup);
                            switch (s.Step)
                            {
                                case "qr": vm.TogglePairingCommand.Execute(null); break;
                                case "manual": vm.TogglePairingCommand.Execute(null); vm.ShowManualPairingCommand.Execute(null); break;
                                case "add": vm.ToggleAddGuestCommand.Execute(null); break;
                                case "key": vm.RegenerateServerApiKeyCommand.Execute(vm.PrimaryAccount); break;
                            }
                            ArtistOverviewShotsTests.Pump(1000);
                        }
                        var path = Path.Combine(dir, $"{s.Name}.png");
                        window.CaptureRenderedFrame()!.Save(path);
                        _o.WriteLine(path);
                    }
                    finally { window.Close(); }
                });
            }
            finally { await Cleanup(vm, root); }
        }
    }
}
