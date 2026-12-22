using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;

namespace Noctis.ViewModels;

/// <summary>
/// Owner 12-17, design C ("Tiles") of Settings › Integrations: six equal tiles (Discord, Last.fm,
/// ListenBrainz; TIDAL, Scrobble settings, Music servers), each with one status line and one grey
/// button in the same spot. Sign-in forms and options open in a small pop-up over the Settings
/// sheet (<see cref="OpenIntegration"/>); the page itself never shows an empty field.
/// </summary>
public partial class SettingsViewModel
{
    public const string IntegrationDiscord = "discord";
    public const string IntegrationLastFm = "lastfm";
    public const string IntegrationListenBrainz = "listenbrainz";
    public const string IntegrationTidal = "tidal";
    public const string IntegrationScrobble = "scrobble";
    public const string IntegrationServers = "servers";

    /// <summary>The tiles in reading order (owner 12-17: TIDAL before Scrobble settings).</summary>
    public static readonly IReadOnlyList<string> IntegrationTileOrder =
        [IntegrationDiscord, IntegrationLastFm, IntegrationListenBrainz, IntegrationTidal, IntegrationScrobble, IntegrationServers];

    /// <summary>The service whose pop-up is open over the Settings sheet; null = none.</summary>
    [ObservableProperty] private string? _openIntegration;

    public bool IsIntegrationPopupOpen => OpenIntegration != null;

    partial void OnOpenIntegrationChanged(string? value) => OnPropertyChanged(nameof(IsIntegrationPopupOpen));

    [RelayCommand]
    private void PressTile(string? key)
    {
        // A button that reads "Turn on" does it; the pop-up then shows the options that go with it.
        // A click elsewhere on the tile only opens the pop-up.
        switch (key)
        {
            case IntegrationDiscord: DiscordRichPresenceEnabled = true; break;
            case AccountWebRemote: WebRemoteEnabled = true; break;
            case AccountLocalApi: LocalApiEnabled = true; break;
        }
        OpenIntegrationPopup(key);
    }

    [RelayCommand]
    private void OpenIntegrationPopup(string? key)
    {
        // Integrations' services and, since Account & Devices design A (owner 12-17), that page's
        // account and devices: one pop-up over the sheet for both pages.
        if (TabOfPopup(key) is null) return;
        if (key == IntegrationTidal && !IsTidalAvailable) return;
        // A server list opens on the list; an empty one on the form (IsMediaServerFormOpen).
        if (key == IntegrationServers && IsMediaServerConnected && IsAddingMediaServer) CancelAddMediaServer();
        OpenIntegration = key;
    }

    /// <summary>The round X, Esc, the dim around the card, and leaving the tab or Settings (owner
    /// 12-17 evening: the pop-ups have no Done; a page of options applies each change at once).
    /// A form left half done keeps what was typed (as the page did), except a server password;
    /// an error tied to the last Connect goes with the pop-up.</summary>
    [RelayCommand]
    private void CloseIntegrationPopup()
    {
        if (OpenIntegration is null) return;
        if (IsAddingMediaServer) CancelAddMediaServer();
        // Connect a phone's code lives only while its pop-up is open, as it did while its panel
        // was open on the page: closing it kills the code at once (PairingCodes).
        if (OpenIntegration == AccountPhone) IsPairingVisible = false;
        ListenBrainzError = "";
        LastFmError = "";
        ClearTransientServerError();
        OpenIntegration = null;
    }

    /// <summary>The footer's Cancel beside Connect, shown only when it does what the X does not:
    /// while Noctis waits for the browser (Last.fm, TIDAL) it stops that sign-in and the pop-up
    /// stays; a server form opened by Add server goes back to the list. Otherwise it closes.</summary>
    [RelayCommand]
    private void CancelIntegrationForm()
    {
        if (OpenIntegration == IntegrationLastFm && IsLastFmAuthWaiting)
        {
            CancelLastFmLogin();
            return;
        }
        if (OpenIntegration == IntegrationTidal && IsTidalBusy)
        {
            CancelTidalLogin();
            return;
        }
        if (OpenIntegration == IntegrationServers && IsMediaServerConnected && IsAddingMediaServer)
        {
            CancelAddMediaServer();
            return;
        }
        CloseIntegrationPopup();
    }

    // ── Last.fm: the browser sign-in can be waited on and cancelled ──

    /// <summary>Connect opened (or is opening) Last.fm in the browser and Noctis is waiting for the
    /// approval (LoginLastFm's poll); Cancel stops it.</summary>
    [ObservableProperty] private bool _isLastFmAuthWaiting;

    private void CancelLastFmLogin()
    {
        _lastFmAuthCts?.Cancel();
        IsLastFmAuthWaiting = false;
    }

    // ── ListenBrainz: checking the token, and the optional own server ──

    /// <summary>Connect is checking the token with the server.</summary>
    [ObservableProperty] private bool _isListenBrainzChecking;

    /// <summary>The own-server address field: shown once asked for, or while an address is set.</summary>
    [ObservableProperty] private bool _isListenBrainzServerFieldShown;

    [RelayCommand]
    private void UseOwnListenBrainzServer() => IsListenBrainzServerFieldShown = true;

    // ── TIDAL: the browser sign-in can be cancelled ──

    private CancellationTokenSource? _tidalLoginCts;

    private void CancelTidalLogin() => _tidalLoginCts?.Cancel();

    /// <summary>TIDAL is signed in from Import Playlist too (the same service), and a refresh token
    /// TIDAL refuses is forgotten there: the tile reads the service when its tab or Settings opens.</summary>
    private void RefreshTidalConnected()
    {
        if (_tidal is not null && !IsTidalBusy) IsTidalConnected = _tidal.IsConnected;
    }

    // ── The tiles: one status line and one button each ──

    private static string T(string key) => Loc.T(key);

    public string DiscordTileStatus => T(DiscordRichPresenceEnabled ? "Integrations.Tile.On" : "Integrations.Tile.Off");
    public string DiscordTileAction => T(DiscordRichPresenceEnabled ? "Integrations.Tile.Options" : "Integrations.Tile.TurnOn");
    public string DiscordTileButtonName => ButtonName(DiscordTileAction, T("Settings.Section.Discord"));

    public bool IsLastFmTileBusy => !IsLastFmConnected && IsLastFmAuthWaiting;
    public string LastFmTileStatus => IsLastFmConnected
        ? (string.IsNullOrWhiteSpace(LastFmUsername) ? T("Integrations.Tile.SignedIn") : LastFmUsername)
        : T(IsLastFmTileBusy ? "Settings.Connecting" : "Settings.NotConnected");
    public string LastFmTileAction => T(IsLastFmConnected ? "Integrations.Tile.Manage" : "Settings.Connect");
    public string LastFmTileButtonName => ButtonName(LastFmTileAction, T("Integrations.Tile.LastFm"));

    public bool IsListenBrainzTileBusy => !IsListenBrainzConnected && IsListenBrainzChecking;
    public string ListenBrainzTileStatus => IsListenBrainzConnected
        ? (string.IsNullOrWhiteSpace(ListenBrainzUsername) ? T("Integrations.Tile.SignedIn") : ListenBrainzUsername)
        : T(IsListenBrainzTileBusy ? "Settings.Connecting" : "Settings.NotConnected");
    public string ListenBrainzTileAction => T(IsListenBrainzConnected ? "Integrations.Tile.Manage" : "Settings.Connect");
    public string ListenBrainzTileButtonName => ButtonName(ListenBrainzTileAction, T("Integrations.Tile.ListenBrainz"));

    public bool IsTidalTileBusy => !IsTidalConnected && IsTidalBusy;
    public string TidalTileStatus => IsTidalConnected
        ? T("Integrations.Tile.SignedIn")
        : T(IsTidalTileBusy ? "Settings.Connecting" : "Settings.NotConnected");
    public string TidalTileAction => T(IsTidalConnected ? "Integrations.Tile.Manage" : "Settings.Connect");
    public string TidalTileButtonName => ButtonName(TidalTileAction, T("Settings.TidalTitle"));

    public string ScrobbleTileStatus => SelectedScrobbleThresholdOption?.Label ?? string.Empty;
    public string ScrobbleTileAction => T("Integrations.Tile.Change");
    public string ScrobbleTileButtonName => ButtonName(ScrobbleTileAction, T("Integrations.Tile.ScrobbleSettings"));

    public bool IsServersTileBusy => IsMediaServerBusy;
    public string ServersTileStatus => IsMediaServerBusy
        ? T("Settings.Connecting")
        : MediaServers.Count > 0 ? Loc.Plural("Integrations.Tile.Servers", MediaServers.Count) : T("Settings.NotConnected");
    public string ServersTileAction => T(IsMediaServerConnected ? "Integrations.Tile.Manage" : "Settings.Connect");
    public string ServersTileButtonName => ButtonName(ServersTileAction, T("Integrations.Tile.MusicServers"));

    /// <summary>"Connect Last.fm": six buttons would otherwise all read "Connect" or "Manage".</summary>
    private static string ButtonName(string action, string service) => Loc.T("Integrations.Tile.ButtonName", action, service);

    /// <summary>Signed-in line in a connected service's pop-up.</summary>
    public string LastFmSignedInLine => Loc.T("Integrations.Popup.SignedInAs", LastFmUsername);
    public string ListenBrainzSignedInLine => Loc.T("Integrations.Popup.SignedInAs", ListenBrainzUsername);

    private static readonly string[] TileTriggers =
    [
        nameof(DiscordRichPresenceEnabled),
        nameof(IsLastFmConnected), nameof(LastFmUsername), nameof(IsLastFmAuthWaiting),
        nameof(IsListenBrainzConnected), nameof(ListenBrainzUsername), nameof(IsListenBrainzChecking),
        nameof(IsTidalConnected), nameof(IsTidalBusy),
        nameof(SelectedScrobbleThresholdOption),
        nameof(IsMediaServerConnected), nameof(IsMediaServerBusy),
    ];

    private bool _integrationTilesHooked;

    /// <summary>Keeps the tiles in step with what they show (called from the constructor).</summary>
    private void HookIntegrationTiles()
    {
        if (_integrationTilesHooked) return;
        _integrationTilesHooked = true;
        PropertyChanged += OnIntegrationTileSourceChanged;
        MediaServers.CollectionChanged += (_, _) => RaiseIntegrationTiles();
    }

    private void OnIntegrationTileSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null || Array.IndexOf(TileTriggers, e.PropertyName) >= 0) RaiseIntegrationTiles();
        if (e.PropertyName == nameof(ListenBrainzApiUrl) && !string.IsNullOrWhiteSpace(ListenBrainzApiUrl))
            IsListenBrainzServerFieldShown = true;
        // The pop-up belongs to this tab: another tab (the rail, a search) closes it.
        if (e.PropertyName == nameof(SelectedSettingsTab) && OpenIntegration is { } open && TabOfPopup(open) != SelectedSettingsTab) CloseIntegrationPopup();
        if (e.PropertyName == nameof(IsTidalAvailable) && !IsTidalAvailable && OpenIntegration == IntegrationTidal) CloseIntegrationPopup();
    }

    /// <summary>Re-reads every tile's line, button and name (also after a language change).</summary>
    internal void RaiseIntegrationTiles()
    {
        foreach (var name in new[]
                 {
                     nameof(DiscordTileStatus), nameof(DiscordTileAction), nameof(DiscordTileButtonName),
                     nameof(IsLastFmTileBusy), nameof(LastFmTileStatus), nameof(LastFmTileAction), nameof(LastFmTileButtonName),
                     nameof(IsListenBrainzTileBusy), nameof(ListenBrainzTileStatus), nameof(ListenBrainzTileAction), nameof(ListenBrainzTileButtonName),
                     nameof(IsTidalTileBusy), nameof(TidalTileStatus), nameof(TidalTileAction), nameof(TidalTileButtonName),
                     nameof(ScrobbleTileStatus), nameof(ScrobbleTileAction), nameof(ScrobbleTileButtonName),
                     nameof(IsServersTileBusy), nameof(ServersTileStatus), nameof(ServersTileAction), nameof(ServersTileButtonName),
                     nameof(LastFmSignedInLine), nameof(ListenBrainzSignedInLine),
                 })
            OnPropertyChanged(name);
    }
}
