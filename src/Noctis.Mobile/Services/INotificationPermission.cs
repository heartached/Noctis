namespace Noctis.Mobile.Services;

/// <summary>What Android answered when asked for notifications.</summary>
public enum NotificationAnswer
{
    Allowed,
    /// <summary>Refused in the dialog, or the dialog was swiped away.</summary>
    Refused,
    /// <summary>Android answered without showing its dialog (refused for good before): only the
    /// app's notification settings can allow it now.</summary>
    NotShown,
}

/// <summary>
/// Notifications on the phone (GitHub #316): from Android 13 a permission asked at run time, which
/// the download notification needs (AndroidDownloadNotifier and the keeper's job or service card).
/// The app explains it first (<see cref="ViewModels.NotificationsViewModel"/>); Android implements it.
/// Null in hosts without one (tests unless injected).
/// </summary>
public interface INotificationPermission
{
    /// <summary>Whether this phone asks for it at run time (Android 13 and later). Below, it comes
    /// with the install and there is nothing to ask.</summary>
    bool AsksAtRuntime { get; }

    /// <summary>Whether the app may post notifications right now (allowed, taken away or allowed in
    /// the system settings at any time).</summary>
    bool IsAllowed { get; }

    /// <summary>Shows Android's own dialog and waits for the answer.</summary>
    Task<NotificationAnswer> RequestAsync();

    /// <summary>Opens Noctis's notification settings in Android's settings.</summary>
    void OpenSettings();
}
