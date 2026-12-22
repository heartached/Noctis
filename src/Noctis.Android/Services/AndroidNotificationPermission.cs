using Android.Content;
using Android.OS;
using Noctis.Mobile.Services;
using Noctis.Services;

namespace Noctis.Android.Services;

/// <summary>
/// INotificationPermission over POST_NOTIFICATIONS, a runtime permission from Android 13 (API 33);
/// before it, notifications come with the install. What it gates here is the download notification
/// (AndroidDownloadNotifier, and the keeper's job or service card under the same id). Media3's
/// media notification posts without checking it, and Android exempts media-session notifications
/// from the permission (developer.android.com, "Notification runtime permission", Exemptions).
/// The dialog is MainActivity's (<see cref="MainActivity.RequestNotificationPermissionAsync"/>).
/// </summary>
public sealed class AndroidNotificationPermission : INotificationPermission
{
    private readonly Context _context;

    public AndroidNotificationPermission(Context context) => _context = context;

    public bool AsksAtRuntime => Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu;

    public bool IsAllowed
    {
        get
        {
            if (!AsksAtRuntime) return true;
            try
            {
                return _context.CheckSelfPermission(global::Android.Manifest.Permission.PostNotifications)
                    == global::Android.Content.PM.Permission.Granted;
            }
            catch (Exception ex)
            {
                DebugLog.Write("Notifications", $"Notification permission check failed: {ex.Message}");
                return false;
            }
        }
    }

    public Task<NotificationAnswer> RequestAsync() =>
        IsAllowed ? Task.FromResult(NotificationAnswer.Allowed)
        : MainActivity.Current?.RequestNotificationPermissionAsync() ?? Task.FromResult(NotificationAnswer.Refused);

    /// <summary>Noctis's page under Notifications in Android's settings (API 26+, the app's minimum),
    /// else its app page.</summary>
    public void OpenSettings()
    {
        try
        {
            var intent = new Intent(global::Android.Provider.Settings.ActionAppNotificationSettings);
            intent.PutExtra(global::Android.Provider.Settings.ExtraAppPackage, _context.PackageName);
            intent.AddFlags(ActivityFlags.NewTask);
            _context.StartActivity(intent);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Notifications", $"Opening the notification settings failed: {ex.Message}");
            try
            {
                var intent = new Intent(global::Android.Provider.Settings.ActionApplicationDetailsSettings,
                    global::Android.Net.Uri.FromParts("package", _context.PackageName, null));
                intent.AddFlags(ActivityFlags.NewTask);
                _context.StartActivity(intent);
            }
            catch (Exception inner)
            {
                DebugLog.Write("Notifications", $"Opening the app's settings failed: {inner.Message}");
            }
        }
    }
}
