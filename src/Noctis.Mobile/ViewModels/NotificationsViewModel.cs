using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Noctis.Localization;
using Noctis.Mobile.Services;
using Noctis.Models;
using Noctis.Services;

namespace Noctis.Mobile.ViewModels;

/// <summary>
/// Notifications on Android 13 and later (GitHub #316: "explain in on-boarding what the permissions
/// are used for"). Android's own "Allow notifications?" used to come out of the blue at every start
/// until it stopped asking. Now the app says first, on the prompt sheet, what they are for (the
/// download notification) and that music plays without them, with Allow Notifications (Android's
/// dialog, or the app's notification settings once Android no longer shows it) and Not Now. The
/// answer is remembered (<see cref="AppSettings.MobileNotificationsAnswered"/>): shown once, at a
/// start with nothing else on screen and music in the library (the first-run card's own buttons
/// come first). Settings › Library › Downloads › Notifications is the way back.
/// </summary>
public sealed partial class NotificationsViewModel : ObservableObject
{
    private readonly ShellViewModel _shell;
    private bool _answered;
    /// <summary>The start wanted to show the note while the app was not in front (a process the
    /// download job started): it shows when the app comes to the front.</summary>
    private bool _offerWhenInFront;
    private PromptViewModel? _note;

    public NotificationsViewModel(ShellViewModel shell)
    {
        _shell = shell;
        _isAllowed = Permission?.IsAllowed ?? true;
    }

    private INotificationPermission? Permission => _shell.NotificationPermission;

    /// <summary>The Settings row: only where Android asks at run time.</summary>
    public bool ShowsRow => Permission is { AsksAtRuntime: true };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Value), nameof(RowName))]
    private bool _isAllowed;

    public string Value => IsAllowed ? Loc.T("Mobile.Notifications.On") : Loc.T("Mobile.Off");

    public string RowName => $"{Loc.T("Mobile.Notifications.Row")}, {Value}";

    /// <summary>The note on screen now (tests).</summary>
    internal PromptViewModel? Note => _note;

    /// <summary>The app's start, once the library and the queue are back (ShellViewModel.InitializeAsync).</summary>
    internal void Start(AppSettings? settings)
    {
        // Settings that could not be read: the answer cannot be known, nor kept. Not shown.
        _answered = settings?.MobileNotificationsAnswered ?? true;
        Refresh();
        if (!Wanted) return;
        if (_shell.IsSuspended) _offerWhenInFront = true;
        else Offer();
    }

    /// <summary>Back in front (perhaps from Android's settings): allowed or taken away there shows,
    /// and a note left waiting by a start in the background shows now.</summary>
    internal void OnForegrounded()
    {
        Refresh();
        if (IsAllowed && _note is { } note) _shell.ClosePrompt(note);
        if (_offerWhenInFront)
        {
            _offerWhenInFront = false;
            if (Wanted) Offer();
        }
    }

    internal void Relabel()
    {
        OnPropertyChanged(nameof(Value));
        OnPropertyChanged(nameof(RowName));
    }

    private bool Wanted => Permission is { AsksAtRuntime: true } && !IsAllowed && !_answered;

    private void Refresh() => IsAllowed = Permission?.IsAllowed ?? true;

    /// <summary>Only over a quiet screen: another question, menu or sheet already up, or the
    /// first-run card waiting for its Choose Folder / Find All Music (whose own permission dialog
    /// must not meet this one), and it waits for a later start.</summary>
    private void Offer()
    {
        if (_shell.IsPromptOpen || _shell.IsSheetOpen || _shell.IsMenuOpen || _shell.IsAlbumNoteOpen) return;
        if (_shell.Library.ShowConnectCard || !_shell.Library.IsLoaded) return;
        var note = new PromptViewModel(_shell, Loc.T("Mobile.Notifications.Row"), Loc.T("Mobile.Notifications.Explain"),
            new[] { new PromptAction(Loc.T("Mobile.Notifications.Allow"), _ => AllowFromNoteAsync()) },
            cancelled: () => { _note = null; _ = RememberAsync(); })
        {
            CancelLabel = Loc.T("Mobile.Notifications.NotNow"),
        };
        _note = note;
        _shell.ShowPrompt(note);
    }

    /// <summary>Allow Notifications on the note: remembered first (a process ended while Android's
    /// dialog is up does not bring the note back), then Android's dialog.</summary>
    private async Task AllowFromNoteAsync()
    {
        _note = null;
        await RememberAsync();
        await AskAsync();
    }

    /// <summary>Settings › Library › Downloads › Notifications: off, Android's dialog (or the
    /// notification settings once it no longer shows it); on, the notification settings, where it
    /// is turned off.</summary>
    [RelayCommand]
    private async Task ChangeAsync()
    {
        if (Permission is not { } permission) return;
        Refresh();
        if (IsAllowed) permission.OpenSettings();
        else await AskAsync();
    }

    private async Task AskAsync()
    {
        if (Permission is not { } permission) return;
        var answer = NotificationAnswer.Refused;
        try
        {
            answer = await permission.RequestAsync();
        }
        catch (Exception ex)
        {
            DebugLog.Write("Notifications", $"Asking for notifications failed: {ex.Message}");
        }
        DebugLog.Write("Notifications", $"Notifications: {answer}");
        if (answer == NotificationAnswer.NotShown) permission.OpenSettings();
        Refresh();
    }

    private async Task RememberAsync()
    {
        if (_answered) return;
        _answered = true;
        try
        {
            await _shell.Library.Persistence.UpdateSettingsAsync(s => s.MobileNotificationsAnswered = true);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Notifications", $"Saving the notifications answer failed: {ex.Message}");
        }
    }
}
