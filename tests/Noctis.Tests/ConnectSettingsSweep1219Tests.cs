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
}
