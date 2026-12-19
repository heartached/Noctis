using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Services;
using Noctis.Services.Server;

namespace Noctis.ViewModels;

/// <summary>
/// Guests on the Account &amp; Devices tab (Discord 12-10, Halil: Host/Client): accounts for
/// friends that can browse and play this computer's library and change nothing in it (the
/// server's guest rule, NoctisServer.Guests.cs). The owner adds one with a name and a password,
/// says whether it may download, and removes it; removing signs the friend out at once.
/// </summary>
public partial class SettingsViewModel
{
    /// <summary>One guest in the list. <see cref="CanDownload"/> is the row's switch.</summary>
    public sealed partial class GuestAccountRow : ObservableObject
    {
        private readonly Action<GuestAccountRow> _downloadsChanged;

        public GuestAccountRow(ServerUser user, Action<GuestAccountRow> downloadsChanged)
        {
            Name = user.Name;
            _canDownload = user.CanDownload;
            _downloadsChanged = downloadsChanged;
        }

        public string Name { get; }

        [ObservableProperty] private bool _canDownload;

        partial void OnCanDownloadChanged(bool value) => _downloadsChanged(this);
    }

    public ObservableCollection<GuestAccountRow> GuestAccounts { get; } = new();

    public bool HasGuestAccounts => GuestAccounts.Count > 0;

    /// <summary>The add form is open (a name, a password, Create).</summary>
    [ObservableProperty] private bool _isAddGuestVisible;
    [ObservableProperty] private string _newGuestName = string.Empty;
    [ObservableProperty] private string _newGuestPassword = string.Empty;
    /// <summary>What is wrong with the form; leaves on its own like the tab's other messages.</summary>
    [ObservableProperty] private string _guestError = string.Empty;

    /// <summary>Guests reach the library through Noctis Server: while it is off the card says so.</summary>
    public bool ShowsGuestsNeedServer => HasGuestAccounts && !NoctisServerEnabled;

    public string GuestsNeedServerText => Loc.T("Guests.NeedsServer", Loc.T("Phone.Title"));

    [RelayCommand]
    private void ToggleAddGuest()
    {
        IsAddGuestVisible = !IsAddGuestVisible;
        if (IsAddGuestVisible) return;
        NewGuestName = string.Empty;
        NewGuestPassword = string.Empty;
    }

    [RelayCommand(CanExecute = nameof(AccountFeaturesEnabled))]
    private void AddGuest()
    {
        var name = (NewGuestName ?? string.Empty).Trim();
        var password = NewGuestPassword ?? string.Empty;
        string? problem = null;
        if (name.Length == 0) problem = Loc.T("Guests.NameNeeded");
        else if (password.Length < 8) problem = Loc.T("Guests.PasswordTooShort");
        // The profile name signs in to the owner's account (NoctisServer.ResolveSignInName):
        // a guest of that name would take its place at sign-in.
        else if (ServerUsers.Exists(name) || string.Equals(name, (ProfileName ?? string.Empty).Trim(), StringComparison.OrdinalIgnoreCase))
            problem = Loc.T("Guests.NameTaken");
        if (problem != null)
        {
            ShowGuestError(problem);
            return;
        }
        try
        {
            ServerUsers.CreateGuest(name, password);
            NewGuestName = string.Empty;
            NewGuestPassword = string.Empty;
            IsAddGuestVisible = false;
            GuestError = string.Empty;
            RefreshServerUsers();
        }
        catch (Exception ex) { ShowGuestError(AccountErrorText(ex, guest: true)); }
    }

    /// <summary>Removes the guest: the account and anything signed in to it stop working at once.</summary>
    [RelayCommand]
    private void RemoveGuest(GuestAccountRow? guest)
    {
        if (guest == null) return;
        try
        {
            ServerUsers.Delete(guest.Name);
            RefreshServerUsers();
        }
        catch (Exception ex) { ShowGuestError(AccountErrorText(ex, guest: true)); }
    }

    private void OnGuestDownloadsChanged(GuestAccountRow guest)
    {
        try { ServerUsers.SetGuestDownloads(guest.Name, guest.CanDownload); }
        catch (Exception ex) { ShowGuestError(AccountErrorText(ex, guest: true)); }
    }

    private void ShowGuestError(string message)
        => TransientStatus.Show(nameof(GuestError), v => GuestError = v, message);

    /// <summary>Called whenever the account list is rebuilt (RaiseAccountDerivedProperties).</summary>
    private void RebuildGuestAccounts()
    {
        var guests = ServerUsersList.Where(u => u.IsGuest).ToList();
        // Same guests, same switches: keep the rows (a rebuilt row would restart its switch).
        if (guests.Count != GuestAccounts.Count
            || guests.Where((g, i) => g.Name != GuestAccounts[i].Name || g.CanDownload != GuestAccounts[i].CanDownload).Any())
        {
            GuestAccounts.Clear();
            foreach (var g in guests) GuestAccounts.Add(new GuestAccountRow(g, OnGuestDownloadsChanged));
        }
        OnPropertyChanged(nameof(HasGuestAccounts));
        OnPropertyChanged(nameof(ShowsGuestsNeedServer));
        // Built with Loc.T: re-read with the tab's other lines (a language switch, OnFeatureTabOpened).
        OnPropertyChanged(nameof(GuestsNeedServerText));
    }
}
