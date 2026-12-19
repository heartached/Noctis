using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Noctis.Localization;

namespace Noctis.ViewModels;

/// <summary>
/// Owner 12-17, design A ("Tiles") of Settings › Account &amp; Devices, the sister of Integrations
/// design C: the account is one wide tile; under it six equal tiles (Phone app, Guests, Other
/// computer; Web Remote, Local API, This PC), each with one status line and one grey button. Every
/// form and option opens in the same pop-up over the sheet as Integrations'
/// (<see cref="OpenIntegration"/>, the shared pop-up's open page). Nothing secret goes into a
/// tile's line or a button's name: those show counts, on/off, this PC's or the other computer's
/// name only.
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>The account tile's own pop-up: Create your account.</summary>
    public const string AccountCreate = "account";
    public const string AccountPhone = "phone";
    public const string AccountGuests = "guests";
    public const string AccountComputer = "computer";
    public const string AccountWebRemote = "webremote";
    public const string AccountLocalApi = "localapi";
    public const string AccountThisPc = "thispc";

    /// <summary>The six tiles in reading order.</summary>
    public static readonly IReadOnlyList<string> AccountTileOrder =
        [AccountPhone, AccountGuests, AccountComputer, AccountWebRemote, AccountLocalApi, AccountThisPc];

    /// <summary>The Settings page a pop-up belongs to; null for an unknown key.</summary>
    internal static string? TabOfPopup(string? key) =>
        key is null ? null
        : IntegrationTileOrder.Contains(key) ? TabIntegrations
        : key == AccountCreate || AccountTileOrder.Contains(key) ? TabAccountDevices
        : null;

    /// <summary>The other computer this one is signed in to (its name, else its address).</summary>
    [ObservableProperty] private string _computerLinkServerName = string.Empty;

    private int SignedInPhoneCount => PhoneDevices.Count(p => p.IsSignedIn);

    // ── Phone app ──
    /// <summary>Switched on and not failed to start (its port taken): what a phone can reach. The
    /// tile reads the running state, as Local API's does; the pop-up says why it failed.</summary>
    private bool IsPhoneServerUp => NoctisServerEnabled && !NoctisServerStartFailed;
    public bool IsPhoneTileOn => IsPhoneServerUp && SignedInPhoneCount > 0 && !IsPairingVisible;
    public string PhoneTileStatus =>
        IsPairingVisible ? T("Account.Tile.WaitingForPhone")
        : !IsPhoneServerUp ? T("Integrations.Tile.Off")
        : SignedInPhoneCount > 0 ? Loc.Plural("Account.Tile.Phones", SignedInPhoneCount)
        : T("Account.Tile.NoPhone");
    public string PhoneTileAction => T(IsPairingVisible ? "Account.Tile.Open"
        : SignedInPhoneCount > 0 ? "Integrations.Tile.Manage" : "Settings.Connect");
    public string PhoneTileButtonName => ButtonName(PhoneTileAction, T("Settings.Section.PhoneApp"));

    // ── Guests ──
    public bool IsGuestsTileOn => GuestAccounts.Count > 0;
    public string GuestsTileStatus => GuestAccounts.Count > 0 ? Loc.Plural("Account.Tile.Guests", GuestAccounts.Count) : T("Account.Tile.NoGuests");
    public string GuestsTileAction => T(GuestAccounts.Count > 0 ? "Integrations.Tile.Manage" : "Account.Tile.Add");
    public string GuestsTileButtonName => ButtonName(GuestsTileAction, T("Settings.Section.Guests"));

    // ── Other computer ──
    public bool IsComputerTileBusy => !IsComputerLinked && (IsComputerLinkBusy || IsComputerLinkConfirming);
    public string ComputerTileStatus =>
        IsComputerLinked ? (string.IsNullOrWhiteSpace(ComputerLinkServerName) ? T("Settings.Server.Connected") : ComputerLinkServerName)
        : IsComputerLinkConfirming ? T("Account.Tile.CheckCode")
        : IsComputerLinkBusy ? T("Settings.Connecting")
        : T("Settings.NotConnected");
    public string ComputerTileAction => T(IsComputerLinked ? "Integrations.Tile.Manage" : IsComputerTileBusy ? "Account.Tile.Open" : "Settings.Connect");
    public string ComputerTileButtonName => ButtonName(ComputerTileAction, T("Account.Tile.OtherComputer"));

    // ── Web Remote ──
    public bool IsWebRemoteTileOn => WebRemoteEnabled && WebRemotePhoneSeen;
    public string WebRemoteTileStatus => !WebRemoteEnabled ? T("Integrations.Tile.Off")
        : WebRemotePhoneSeen ? T("Settings.PhoneConnected") : T("Account.Tile.WaitingForPhone");
    public string WebRemoteTileAction => T(WebRemoteEnabled ? "Integrations.Tile.Options" : "Integrations.Tile.TurnOn");
    public string WebRemoteTileButtonName => ButtonName(WebRemoteTileAction, T("Settings.WebRemote"));

    // ── Local API ──
    public string LocalApiTileStatus => T(LocalApiRunning ? "Integrations.Tile.On" : "Integrations.Tile.Off");
    public string LocalApiTileAction => T(LocalApiEnabled ? "Integrations.Tile.Options" : "Integrations.Tile.TurnOn");
    public string LocalApiTileButtonName => ButtonName(LocalApiTileAction, T("Settings.LocalApi"));

    // ── This PC ──
    public string ThisPcTileStatus => string.IsNullOrWhiteSpace(SyncDeviceName) ? T("Account.Tile.NoName") : SyncDeviceName;
    public string ThisPcTileAction => T("Integrations.Tile.Change");
    public string ThisPcTileButtonName => ButtonName(ThisPcTileAction, T("Account.Tile.ThisPc"));

    // ── The account tile ──
    /// <summary>No account here and no link to another computer's: the tile offers Create account.</summary>
    public string CreateAccountButtonName => T("Account.Tile.CreateAccount");

    private static readonly string[] AccountTileTriggers =
    [
        nameof(NoctisServerEnabled), nameof(NoctisServerStartFailed), nameof(IsPairingVisible), nameof(HasPhoneDevices),
        nameof(HasGuestAccounts),
        nameof(IsComputerLinked), nameof(IsComputerLinkBusy), nameof(IsComputerLinkConfirming), nameof(ComputerLinkServerName),
        nameof(WebRemoteEnabled), nameof(WebRemotePhoneSeen),
        nameof(LocalApiEnabled), nameof(LocalApiRunning),
        nameof(SyncDeviceName),
    ];

    private bool _accountTilesHooked;

    /// <summary>Keeps the tiles in step with what they show (called from the constructor).</summary>
    private void HookAccountTiles()
    {
        if (_accountTilesHooked) return;
        _accountTilesHooked = true;
        PropertyChanged += OnAccountTileSourceChanged;
        PhoneDevices.CollectionChanged += (_, _) => RaiseAccountTiles();
        GuestAccounts.CollectionChanged += (_, _) => RaiseAccountTiles();
    }

    private void OnAccountTileSourceChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null || Array.IndexOf(AccountTileTriggers, e.PropertyName) >= 0) RaiseAccountTiles();
        // A new account closes Create your account's pop-up: the account tile shows it.
        if (e.PropertyName == nameof(HasPrimaryAccount) && HasPrimaryAccount && OpenIntegration == AccountCreate) CloseIntegrationPopup();
    }

    /// <summary>Re-reads every tile's line, button and name (also after a language change).</summary>
    internal void RaiseAccountTiles()
    {
        foreach (var name in new[]
                 {
                     nameof(IsPhoneTileOn), nameof(PhoneTileStatus), nameof(PhoneTileAction), nameof(PhoneTileButtonName),
                     nameof(IsGuestsTileOn), nameof(GuestsTileStatus), nameof(GuestsTileAction), nameof(GuestsTileButtonName),
                     nameof(IsComputerTileBusy), nameof(ComputerTileStatus), nameof(ComputerTileAction), nameof(ComputerTileButtonName),
                     nameof(IsWebRemoteTileOn), nameof(WebRemoteTileStatus), nameof(WebRemoteTileAction), nameof(WebRemoteTileButtonName),
                     nameof(LocalApiTileStatus), nameof(LocalApiTileAction), nameof(LocalApiTileButtonName),
                     nameof(ThisPcTileStatus), nameof(ThisPcTileAction), nameof(ThisPcTileButtonName),
                     nameof(CreateAccountButtonName),
                 })
            OnPropertyChanged(name);
    }
}
