using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Plugins;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-19 Settings sweep, the "Connect" group (Account &amp; Devices, Integrations, Plugins): what
/// a tile, a pop-up or a card showed that was not so.
/// </summary>
[Collection("Localization")]
public class ConnectSettingsSweep1219Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "con1219-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { }
    }

    /// <summary>A Last.fm that never hands out a sign-in page (Connect's "couldn't get the page").</summary>
    private sealed class NoSignInPageLastFm : ILastFmService
    {
        public bool IsAuthenticated => false;
        public string? Username => null;
        public void Configure(string? sessionKey) { }
        public Task<string> GetAuthUrlAsync() => Task.FromResult(string.Empty);
        public Task<bool> CompleteAuthAsync() => Task.FromResult(false);
        public string? GetSessionKey() => null;
        public void Logout() { }
        public Task ScrobbleAsync(Track track, DateTime startedAt) => Task.CompletedTask;
        public Task UpdateNowPlayingAsync(Track track) => Task.CompletedTask;
        public Task<string?> GetAlbumDescriptionAsync(string artistName, string albumName, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> GetAlbumDescriptionFullAsync(string artistName, string albumName, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetAlbumDescriptionOverrideAsync(string artistName, string albumName, string? description, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearAlbumDescriptionOverrideAsync(string artistName, string albumName, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>The TIDAL sign-in both Settings and Import Playlist use (one service in the app).</summary>
    private sealed class FakeTidal : ITidalAuthService
    {
        public bool IsConnected { get; set; }
        public Task<string?> GetAccessTokenAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<bool> LoginAsync(CancellationToken ct = default) => Task.FromResult(IsConnected = true);
        public void Disconnect() => IsConnected = false;
    }

    /// <summary>
    /// "Couldn't get the Last.fm sign-in page" belongs to the Connect that failed, like
    /// ListenBrainz's errors (CloseIntegrationPopup: "an error tied to the last Connect goes with
    /// the pop-up"). It stayed: the pop-up opened again days later still read it in red, and so
    /// did leaving the tab and coming back.
    /// </summary>
    [AvaloniaFact]
    public async Task LastFmConnectError_LeavesWithThePopup_AndWithTheTab()
    {
        var vm = await IntegrationTiles1217Tests.NewSettings(_root);
        vm.SetLastFm(new NoSignInPageLastFm());

        vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.IntegrationLastFm);
        await vm.LoginLastFmCommand.ExecuteAsync(null);
        Assert.Equal(Loc.T("Settings.LastFmAuthUrlFailed"), vm.LastFmError);
        vm.CloseIntegrationPopupCommand.Execute(null);
        Assert.Equal("", vm.LastFmError);

        vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.IntegrationLastFm);
        await vm.LoginLastFmCommand.ExecuteAsync(null);
        Assert.NotEqual("", vm.LastFmError);
        vm.SelectedSettingsTab = SettingsViewModel.TabAbout;
        vm.SelectedSettingsTab = SettingsViewModel.TabIntegrations;
        Assert.Equal("", vm.LastFmError);
    }

    /// <summary>
    /// TIDAL is signed in from Import Playlist too (a TIDAL link offers "Sign in", the same
    /// service), and a refresh token TIDAL refuses is forgotten by the service. The tile read
    /// IsTidalConnected, set once at start and by its own buttons only: it said "Not connected"
    /// with Connect while TIDAL was signed in, or "Signed in" after the service had let go.
    /// </summary>
    [AvaloniaFact]
    public async Task TidalTile_FollowsTheService_WhenTheTabOrSettingsOpens()
    {
        var tidal = new FakeTidal();
        var vm = await IntegrationTiles1217Tests.NewSettings(_root);
        vm.IsTidalAvailable = true;
        vm.SetTidal(tidal);
        Assert.Equal(Loc.T("Settings.NotConnected"), vm.TidalTileStatus);

        tidal.IsConnected = true; // signed in from Import Playlist
        vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
        vm.SelectedSettingsTab = SettingsViewModel.TabIntegrations;
        Assert.True(vm.IsTidalConnected);
        Assert.Equal(Loc.T("Integrations.Tile.SignedIn"), vm.TidalTileStatus);
        Assert.Equal(Loc.T("Integrations.Tile.Manage"), vm.TidalTileAction);

        tidal.IsConnected = false; // the refresh was refused: the service forgot the sign-in
        vm.RefreshShownTabData(); // Settings opened again, on Integrations (MainWindowViewModel.OpenSettings)
        Assert.False(vm.IsTidalConnected);
        Assert.Equal(Loc.T("Settings.NotConnected"), vm.TidalTileStatus);
    }

    /// <summary>
    /// Guests' "Guests can connect while Phone app is on" is built with Loc.T and was never raised:
    /// after a language switch it stayed in the old language for the rest of the session (the
    /// tab's other built lines re-read on the way in, OnFeatureTabOpened).
    /// </summary>
    [AvaloniaFact]
    public async Task GuestsNeedServerNote_FollowsALanguageSwitch()
    {
        var (vm, root) = await AccountTiles1217ShotsTests.NewAccountSettings(signedIn: true);
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            vm.NoctisServerEnabled = false;
            vm.OpenIntegrationPopupCommand.Execute(SettingsViewModel.AccountGuests);
            ArtistOverviewShotsTests.Pump(300);
            Assert.True(vm.ShowsGuestsNeedServer);
            var note = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "GuestsNeedServerText");
            var english = note.Text;
            Assert.Equal(vm.GuestsNeedServerText, english);

            // The language is picked on General; then back to Account & Devices.
            vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
            vm.LanguageChoice = vm.LanguageOptions.Single(o => o.Code == "de");
            vm.SelectedSettingsTab = SettingsViewModel.TabAccountDevices;
            ArtistOverviewShotsTests.Pump(300);

            Assert.Equal(Loc.T("Guests.NeedsServer", Loc.T("Phone.Title")), vm.GuestsNeedServerText);
            Assert.NotEqual(english, vm.GuestsNeedServerText);
            Assert.Equal(vm.GuestsNeedServerText, note.Text);
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            window.Close();
            await AccountTiles1217ShotsTests.Cleanup(vm, root);
        }
    }

    /// <summary>
    /// The phone server's switch is on but the server could not start (its port taken: a second
    /// Noctis on this PC holds 4747). The pop-up said so in red, but the Phone app tile kept "1
    /// phone" with its green dot, as if the phone could connect. It reads the running state now,
    /// as the Local API tile does: Off, no dot.
    /// </summary>
    [AvaloniaFact]
    public async Task PhoneTile_ServerCouldNotStart_ReadsOff_NotConnectedPhones()
    {
        var (vm, root) = await AccountTiles1217ShotsTests.NewAccountSettings(signedIn: true);
        var taken = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, 0) { ExclusiveAddressUse = true };
        try
        {
            Assert.Equal(Loc.Plural("Account.Tile.Phones", 1), vm.PhoneTileStatus);
            Assert.True(vm.IsPhoneTileOn);

            taken.Start();
            vm.NoctisServerPort = ((System.Net.IPEndPoint)taken.LocalEndpoint).Port; // restarts on it
            for (var i = 0; i < 200 && !vm.NoctisServerStartFailed; i++) { Avalonia.Threading.Dispatcher.UIThread.RunJobs(); await Task.Delay(50); }
            Assert.True(vm.NoctisServerStartFailed, "the server started on a taken port");
            Assert.True(vm.NoctisServerEnabled);

            Assert.False(vm.IsPhoneTileOn);
            Assert.Equal(Loc.T("Integrations.Tile.Off"), vm.PhoneTileStatus);
        }
        finally
        {
            taken.Stop();
            await AccountTiles1217ShotsTests.Cleanup(vm, root);
        }
    }

    /// <summary>
    /// The plugin cards' corner pill (On, Off, Not installed, Update), their "by" line and the
    /// Get plugins button text are built with Loc.T and were raised only when the plugin or the
    /// list changed: after a language switch the Plugins page kept the old language on every card
    /// (the list is fetched once a session, so nothing rebuilt them).
    /// </summary>
    [AvaloniaFact]
    public async Task PluginCards_FollowALanguageSwitch()
    {
        using var box = new PluginSandbox();
        var persistence = new TestPersistenceService();
        var vm = new SettingsViewModel(persistence, new FakeLibraryService(), new IntegrationTiles1217Tests.NoPlays());
        await vm.LoadAsync();
        var host = box.NewHost(appVersion: "99.0.0");
        host.LoadAll();
        vm.Plugins = host;
        vm.SelectedSettingsTab = SettingsViewModel.TabPlugins; // the built-in list
        var (view, window) = IntegrationTiles1217Tests.Mount(vm);
        try
        {
            var card = vm.OfficialCards.First(c => !c.IsInstalled);
            var item = card.Listing!;
            Assert.Equal(Loc.T("Plugins.Card.NotInstalled"), card.ChipText);
            var englishChip = card.ChipText;
            var englishButton = item.ButtonText;
            var englishBy = card.ByLine;
            TextBlock Chip() => view.GetVisualDescendants().OfType<TextBlock>()
                .First(t => ReferenceEquals(t.DataContext, card) && t.Text == card.ChipText);
            Assert.NotNull(Chip());

            vm.SelectedSettingsTab = SettingsViewModel.TabGeneral;
            vm.LanguageChoice = vm.LanguageOptions.Single(o => o.Code == "de");
            vm.SelectedSettingsTab = SettingsViewModel.TabPlugins;
            ArtistOverviewShotsTests.Pump(300);

            Assert.NotEqual(englishChip, card.ChipText);
            Assert.NotNull(Chip()); // the card on screen reads the German pill
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<TextBlock>(),
                t => ReferenceEquals(t.DataContext, card) && t.Text == englishChip);
            var raised = new List<string>();
            card.PropertyChanged += (_, e) => raised.Add(e.PropertyName!);
            item.PropertyChanged += (_, e) => raised.Add("item." + e.PropertyName);
            vm.LanguageChoice = vm.LanguageOptions.Single(o => o.Code == "fr");
            Assert.Contains(nameof(PluginCardItem.ByLine), raised);
            Assert.Contains("item." + nameof(OfficialPluginItem.ButtonText), raised);
            Assert.NotEqual(englishButton, item.ButtonText);
            Assert.NotEqual(englishBy, card.ByLine);
        }
        finally
        {
            Loc.Instance.SetCulture("en");
            window.Close();
            persistence.Dispose();
        }
    }
}
