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

/// <summary>
/// Reads Android's answer to a notification request. Android does not say whether its dialog was on
/// screen; it answers "refused" either way, and the caller needs to know (the way on is then the
/// notification settings). Its "explain first" flag is up only between the first refusal and the
/// second, so a refusal with it down both before and after is either a dialog closed without an
/// answer or no dialog at all: a refusal kept from before tells them apart, at any speed.
/// </summary>
public static class NotificationAnswers
{
    /// <summary>For a refusal from before the app kept them (beta 7 and earlier): an answer this soon
    /// came without a dialog. The answer alone took 385 to 920 ms on a slow emulator.</summary>
    internal const long NoDialogMs = 1000;

    public static NotificationAnswer Read(bool allowed, bool explainBefore, bool explainAfter,
        bool refusedBefore, long elapsedMs) =>
        allowed ? NotificationAnswer.Allowed
        : !explainBefore && !explainAfter && (refusedBefore || elapsedMs < NoDialogMs) ? NotificationAnswer.NotShown
        : NotificationAnswer.Refused;
}
