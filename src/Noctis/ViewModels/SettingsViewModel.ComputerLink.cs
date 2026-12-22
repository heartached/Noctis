using Noctis.Helpers;
using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Mobile.Services.Account;
using Noctis.Services;
using Noctis.Services.Server;
using Noctis.Services.Sync;

namespace Noctis.ViewModels;

/// <summary>
/// Settings › Account &amp; Devices › Other computers: sync with another computer
/// (<see cref="ComputerLinkService"/>). Signed out it is three boxes and Connect; Connect shows
/// the other computer's security code to compare, then Sign In; signed in it is one line (with
/// whom, when) and Sync Now / Sign Out. Nothing runs until someone signs in.
/// </summary>
public partial class SettingsViewModel
{
    private ComputerLinkService? _computerLink;
    private bool _computerLinkResolved;

    /// <summary>Tests hand in a link; the app resolves it from <see cref="App.Services"/>.</summary>
    internal ComputerLinkService? ComputerLink
    {
        get
        {
            if (!_computerLinkResolved)
            {
                _computerLinkResolved = true;
                _computerLink ??= App.Services?.GetService<ComputerLinkService>();
                if (_computerLink is not null)
                    _computerLink.StateChanged += (_, _) => Dispatcher.UIThread.Post(RefreshComputerLinkState);
            }
            return _computerLink;
        }
        set
        {
            _computerLink = value;
            _computerLinkResolved = false;
        }
    }

    [ObservableProperty] private string _computerLinkAddress = string.Empty;
    [ObservableProperty] private string _computerLinkUser = string.Empty;
    [ObservableProperty] private string _computerLinkPassword = string.Empty;
    /// <summary>The other computer's security code after Connect, grouped as its Settings shows it.</summary>
    [ObservableProperty] private string _computerLinkCode = string.Empty;
    [ObservableProperty] private bool _isComputerLinkConfirming;
    [ObservableProperty] private bool _isComputerLinked;
    [ObservableProperty] private bool _isComputerLinkBusy;
    [ObservableProperty] private string _computerLinkStatus = string.Empty;
    [ObservableProperty] private string _computerLinkError = string.Empty;

    /// <summary>The address and code Connect found, what Sign In uses.</summary>
    private (string Url, string Fingerprint)? _computerLinkProbe;

    public bool IsComputerLinkFormVisible => !IsComputerLinked && !IsComputerLinkConfirming;

    /// <summary>The account card: "Create your account" only while this computer has no account of
    /// its own and no link either. Signed in to another computer, the card shows that account
    /// instead (Discord 12-02: it offered to create one while this computer synced with the other's).</summary>
    public bool IsCreateAccountVisible => !HasPrimaryAccount && !IsComputerLinked;

    /// <summary>The account card shows the other computer's account this one is signed in to.</summary>
    public bool IsLinkedAccountVisible => !HasPrimaryAccount && IsComputerLinked;

    /// <summary>"Signed in as alice" (the account on the other computer).</summary>
    [ObservableProperty] private string _computerLinkAccountTitle = string.Empty;

    /// <summary>"Your account is on Studio PC. …" (the other computer's name).</summary>
    [ObservableProperty] private string _computerLinkAccountHelp = string.Empty;

    /// <summary>Raised by the account list's refresh too (SettingsViewModel.Features).</summary>
    private void RaiseLinkedAccountProperties()
    {
        OnPropertyChanged(nameof(IsCreateAccountVisible));
        OnPropertyChanged(nameof(IsLinkedAccountVisible));
    }

    /// <summary>Where to start on the other computer, naming its switches and buttons exactly as
    /// this language shows them (filled from their own strings). Since Account &amp; Devices design A
    /// (owner 12-17) Connect a phone is in the Phone app tile's pop-up, so the path names the tile
    /// first: "Phone app › Connect a phone › Enter manually".</summary>
    public string ComputerLinkHelp => Localization.Loc.T("PcSync.Help",
        Localization.Loc.T("Phone.Title"), Localization.Loc.T("Sync.Title"),
        Localization.Loc.T("Settings.Section.PhoneApp") + " › " + Localization.Loc.T("AccountSync.PairDevice"), Localization.Loc.T("Pair.ModeManual"));
    partial void OnIsComputerLinkedChanged(bool value)
    {
        OnPropertyChanged(nameof(IsComputerLinkFormVisible));
        RaiseLinkedAccountProperties();
    }
    partial void OnIsComputerLinkConfirmingChanged(bool value) => OnPropertyChanged(nameof(IsComputerLinkFormVisible));

    /// <summary>At settings load: the link's state, and its automatic sync when signed in.</summary>
    private void InitComputerLink()
    {
        if (!AccountFeatures.Enabled || ComputerLink is not { } link) return;
        link.StartAutoSync();
        RefreshComputerLinkState();
    }

    internal void RefreshComputerLinkState()
    {
        var link = ComputerLink;
        var account = link?.Account;
        IsComputerLinked = account is not null;
        if (link is null || account is null)
        {
            ComputerLinkStatus = string.Empty;
            ComputerLinkAccountTitle = string.Empty;
            ComputerLinkAccountHelp = string.Empty;
            ComputerLinkServerName = string.Empty;
            return;
        }
        var name = string.IsNullOrWhiteSpace(account.ServerName) ? account.ServerUrl : account.ServerName;
        ComputerLinkServerName = name;
        ComputerLinkAccountTitle = Localization.Loc.T("PcSync.AccountTitle", account.UserName);
        ComputerLinkAccountHelp = Localization.Loc.T("PcSync.AccountHelp", name);
        var when = link.IsSyncing ? Localization.Loc.T("PcSync.Syncing")
            // The last sync had nothing to pair (no songs here yet): say why instead of "Not synced yet".
            : link.LastSyncFoundNoSongs ? Localization.Loc.T("PcSync.NoSongs")
            : account.LastSyncUtc is { } at ? Localization.Loc.T("Phone.LastSynced", Ago(at, DateTime.UtcNow))
            : Localization.Loc.T("Phone.NotSyncedYet");
        // "Synced with" only once a sync has worked; before that, "Connected to".
        ComputerLinkStatus = Localization.Loc.T(account.LastSyncUtc is null ? "PcSync.ConnectedTo" : "PcSync.SyncedWith", name) + " · " + when;
        // The last sync's outcome. A failure is said once, like any other message here (it
        // stayed on the card until a sync worked again; owner 12-12: the red text leaves).
        if (link.IsSyncing) return;
        if (link.LastError is not { } error)
        {
            _computerLinkErrorSaid = null;
            ComputerLinkError = string.Empty;
        }
        else if (ComputerLinkErrorText(error) is var text && text != _computerLinkErrorSaid) ShowComputerLinkError(text);
    }

    /// <summary>How long the card's red text stays (owner 12-12: three seconds); tests shorten it.</summary>
    internal TimeSpan ComputerLinkErrorHold { get; set; } = TransientStatus.Duration;

    // The failure last put on the card, so a refresh does not bring the same one back.
    private string? _computerLinkErrorSaid;

    /// <summary>Shows <paramref name="message"/> under the card; it leaves on its own after
    /// <see cref="ComputerLinkErrorHold"/>, and at once when Settings is left
    /// (<see cref="OnSettingsLeft"/>).</summary>
    private void ShowComputerLinkError(string message)
    {
        _computerLinkErrorSaid = message;
        TransientStatus.Show(nameof(ComputerLinkError), v => ComputerLinkError = v, message, ComputerLinkErrorHold);
    }

    [RelayCommand]
    private async Task ConnectComputerLink()
    {
        if (ComputerLink is not { } link || IsComputerLinkBusy) return;
        ComputerLinkError = string.Empty;
        IsComputerLinkBusy = true;
        try
        {
            var probe = await link.ProbeAsync(ComputerLinkAddress);
            _computerLinkProbe = probe;
            // Grouped as the other computer shows it (Connect a phone › Enter manually).
            ComputerLinkCode = SecurityCode.Format(probe.Fingerprint);
            IsComputerLinkConfirming = true;
        }
        catch (Exception ex) { ShowComputerLinkError(ComputerLinkErrorText(ex)); }
        finally { IsComputerLinkBusy = false; }
    }

    [RelayCommand]
    private async Task ConfirmComputerLink()
    {
        if (ComputerLink is not { } link || IsComputerLinkBusy || _computerLinkProbe is not { } probe) return;
        ComputerLinkError = string.Empty;
        IsComputerLinkBusy = true;
        try
        {
            await link.SignInAsync(probe.Url, ComputerLinkUser, ComputerLinkPassword, probe.Fingerprint);
            ComputerLinkPassword = string.Empty;
            IsComputerLinkConfirming = false;
            _computerLinkProbe = null;
            RefreshComputerLinkState();
            await link.SyncNowAsync();
        }
        catch (Exception ex) { ShowComputerLinkError(ComputerLinkErrorText(ex)); }
        finally
        {
            IsComputerLinkBusy = false;
            RefreshComputerLinkState();
        }
    }

    [RelayCommand]
    private void CancelComputerLink()
    {
        IsComputerLinkConfirming = false;
        _computerLinkProbe = null;
        ComputerLinkCode = string.Empty;
        ComputerLinkError = string.Empty;
    }

    [RelayCommand]
    private async Task SyncComputerLinkNow()
    {
        if (ComputerLink is not { IsLinked: true } link || IsComputerLinkBusy) return;
        ComputerLinkError = string.Empty;
        IsComputerLinkBusy = true;
        try { await link.SyncNowAsync(byHand: true); }
        catch (Exception ex) { ShowComputerLinkError(ComputerLinkErrorText(ex)); }
        finally
        {
            IsComputerLinkBusy = false;
            RefreshComputerLinkState();
        }
    }

    [RelayCommand]
    private async Task SignOutComputerLink()
    {
        if (ComputerLink is not { } link || IsComputerLinkBusy) return;
        IsComputerLinkBusy = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await link.SignOutAsync(timeout.Token);
            ComputerLinkError = string.Empty;
        }
        catch (Exception ex) { ShowComputerLinkError(ComputerLinkErrorText(ex)); }
        finally
        {
            IsComputerLinkBusy = false;
            RefreshComputerLinkState();
        }
    }

    internal static string ComputerLinkErrorText(Exception ex) => ex switch
    {
        NoctisServerException { Kind: NoctisErrorKind.Unreachable }
            => Localization.Loc.T("PcSync.ErrorUnreachable", Localization.Loc.T("Phone.Title")),
        // A name that does not resolve, something else at the address, or no address at all: the
        // address is wrong ("didn't answer" sent people to check a computer that was fine), and the
        // client's own English text ("the desktop's Settings") fell through to ErrorOther.
        NoctisServerException { Kind: NoctisErrorKind.UnknownHost or NoctisErrorKind.NotNoctis or NoctisErrorKind.InvalidAddress }
            => Localization.Loc.T("PcSync.ErrorAddress", Localization.Loc.T("Settings.Section.PhoneApp") + " › " + Localization.Loc.T("AccountSync.PairDevice"), Localization.Loc.T("Pair.ModeManual")),
        NoctisServerException { Kind: NoctisErrorKind.CertificateChanged } => Localization.Loc.T("PcSync.ErrorCertificate"),
        NoctisServerException { Kind: NoctisErrorKind.SyncDisabled } => Localization.Loc.T("PcSync.ErrorSyncOff", Localization.Loc.T("Sync.Title")),
        NoctisServerException { Kind: NoctisErrorKind.BadCredentials } => Localization.Loc.T("PcSync.ErrorSignIn"),
        NoctisServerException { Kind: NoctisErrorKind.SignedOut } => Localization.Loc.T("PcSync.SignedOutThere"),
        // The server's own text ("Try again in 5 min.") is English: it fell through to ErrorOther
        // below. The phone's translated sentence says the same (11-30).
        NoctisServerException { Kind: NoctisErrorKind.LockedOut } => Localization.Loc.T("Mobile.Account.Error.LockedOut"),
        _ => Localization.Loc.T("PcSync.ErrorOther", ex.Message),
    };
}
