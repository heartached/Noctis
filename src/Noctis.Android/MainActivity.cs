using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Content.Res;
using Android.OS;
using Android.Views;
using Avalonia.Android;
using Noctis.Android.Services;
using Noctis.Mobile.Services;
using Noctis.Services;

namespace Noctis.Android;

[Activity(
    Label = "Noctis",
    Theme = "@style/NoctisTheme.NoActionBar",
    Icon = "@mipmap/ic_launcher",
    RoundIcon = "@mipmap/ic_launcher_round",
    MainLauncher = true,
    LaunchMode = LaunchMode.SingleTask,
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.SmallestScreenSize | ConfigChanges.UiMode | ConfigChanges.FontScale)]
// A music app to the system (Duckyvictus 11-25): what Intent.makeMainSelectorActivity(ACTION_MAIN,
// CATEGORY_APP_MUSIC) and "default music app" pickers look for. Its own filter, beside the launcher one
// MainLauncher makes, so the app drawer still shows one icon.
[IntentFilter(new[] { Intent.ActionMain }, Categories = new[] { Intent.CategoryAppMusic, Intent.CategoryDefault })]
public class MainActivity : AvaloniaMainActivity
{
    private const int PickFolderRequest = 4242;
    private const int PostNotificationsRequest = 4243;
    private const int CreateDocumentRequest = 4244;
    private const int OpenDocumentsRequest = 4245;
    private const int AudioPermissionRequest = 4246;

    /// <summary>The live activity, for services that need to start system UI (the SAF picker).</summary>
    public static MainActivity? Current { get; private set; }

    private TaskCompletionSource<string?>? _pickFolder;
    private TaskCompletionSource<string?>? _createDocument;
    private TaskCompletionSource<IReadOnlyList<global::Android.Net.Uri>>? _openDocuments;
    private TaskCompletionSource<bool>? _permission;

    /// <summary>The notification dialog's pending answer, and when it was asked. Static: an activity
    /// recreated while Android's dialog is up gets the answer, and resolves the same task.</summary>
    private static TaskCompletionSource<NotificationAnswer>? _notificationAnswer;
    private static long _notificationAskedAt;
    private static bool _notificationExplainBefore;

    /// <summary>Notifications were refused before: how an answer without a dialog is told from a
    /// refusal in it (<see cref="NotificationAnswers"/>).</summary>
    private const string NotificationsRefusedKey = "notifications_refused";

    private ISharedPreferences? PermissionPrefs => GetSharedPreferences("noctis_permissions", FileCreationMode.Private);

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        Current = this;
        base.OnCreate(savedInstanceState);
        // After base.OnCreate: AvaloniaActivity registers its OnBackPressedCallback there, and
        // this event is raised from it.
        BackRequested += OnBackRequested;
        // No notification permission asked here any more (GitHub #316): the app explains it first
        // and asks from there (NotificationsViewModel, RequestNotificationPermissionAsync).
    }

    /// <summary>
    /// Now Playing and Queue are full-screen overlays inside the one activity, not activities of
    /// their own, so the system default — finish() — makes Back from either look like the app
    /// quit. Hand the press to the shell first; it consumes one if an overlay is open, and
    /// leaving <see cref="AndroidBackRequestedEventArgs.Handled"/> false falls through to the
    /// platform default unchanged.
    ///
    /// This replaced an <c>OnBackPressed</c> override, which was wrong on Android 16: predictive
    /// back is enabled by default for apps targeting SDK 36 (net10.0-android resolves to 36), and
    /// the system then dispatches Back through OnBackInvokedDispatcher and never calls
    /// <c>onBackPressed()</c> at all — so Back would have closed the app instead of the overlay,
    /// silently, on every Android 16 device. AvaloniaActivity already owns both routes (an
    /// AndroidX OnBackPressedCallback, which ComponentActivity forwards to the system dispatcher
    /// on API 33+) and funnels both into this one event, so subscribing here is correct from
    /// minSdk 26 upwards without a version check of our own.
    /// </summary>
    private void OnBackRequested(object? sender, AndroidBackRequestedEventArgs e)
    {
        if (AndroidApp.Current?.TryHandleSystemBack() == true) e.Handled = true;
    }

    /// <summary>
    /// FontScale is in ConfigurationChanges so a system font-size change arrives here instead
    /// of recreating the activity; the lyrics page resizes from it (Avalonia itself ignores
    /// the system font scale). UiMode likewise: the dark-mode switch re-themes a "System"
    /// appearance in place.
    /// </summary>
    public override void OnConfigurationChanged(Configuration newConfig)
    {
        base.OnConfigurationChanged(newConfig);
        AndroidApp.Current?.ApplyFontScale(newConfig.FontScale);
        AndroidApp.Current?.OnConfigurationChanged();
    }

    /// <summary>
    /// The hardware volume keys change STREAM_MUSIC without telling the app; after the key is
    /// handled, have the Now Playing slider re-read it.
    /// </summary>
    public override bool DispatchKeyEvent(KeyEvent e)
    {
        var handled = base.DispatchKeyEvent(e);
        if (e.Action == KeyEventActions.Up && e.KeyCode is Keycode.VolumeUp or Keycode.VolumeDown or Keycode.VolumeMute)
            AndroidApp.Current?.OnVolumeKey();
        return handled;
    }

    protected override void OnResume()
    {
        base.OnResume();
        // Another app, or the notification shade, may have moved the volume while we were away.
        AndroidApp.Current?.OnVolumeKey();
        AndroidApp.Current?.OnForegrounded();
        // Smooth Motion: the window's display mode and the surface's rate, asked again on every
        // return (another app may have left the display in a different mode).
        AndroidFrameRate.Instance.Attach(this);
    }

    public override void OnWindowFocusChanged(bool hasFocus)
    {
        base.OnWindowFocusChanged(hasFocus);
        // Avalonia puts its theme's status bar icons back when its view becomes visible again;
        // a page that asked for its own (the album cover) gets them back on top.
        if (hasFocus) AndroidApp.Current?.ReassertStatusBarIcons();
        // Avalonia's SurfaceView is in the window by now even on the first launch.
        if (hasFocus) AndroidFrameRate.Instance.Reapply();
    }

    protected override void OnPause()
    {
        base.OnPause();
        AndroidFrameRate.Instance.Detach(this);
        // Screen off / home / task switch: checkpoint the queue and position now, since
        // Android may kill the process without any further callback.
        AndroidApp.Current?.OnBackgrounded();
    }

    protected override void OnDestroy()
    {
        // A config change or low-memory kill while the system picker is foreground (our
        // ConfigurationChanges covers orientation, screen size and layout, UI mode and font scale; a locale or
        // density change still recreates us) recreates the activity before
        // OnActivityResult fires. That callback lands on the new instance, where
        // _pickFolder is null, so the old completion source would otherwise be abandoned
        // unresolved and the caller (LibraryViewModel.AddFolderAsync, an AsyncRelayCommand
        // that disallows concurrent execution) would stay stuck "running" forever.
        // Resolving with null here — before Current is cleared — keeps that button usable.
        _pickFolder?.TrySetResult(null);
        _pickFolder = null;
        // Same for a pending log export: its create-document result would land on the new
        // instance and leave Settings' ExportLogsCommand running forever.
        _createDocument?.TrySetResult(null);
        _createDocument = null;
        // And a pending playlist import (Playlists ⋯ › Import Playlist).
        _openDocuments?.TrySetResult(Array.Empty<global::Android.Net.Uri>());
        _openDocuments = null;
        // And a pending permission dialog: its answer would land on the new instance.
        _permission?.TrySetResult(false);
        _permission = null;
        // The notification dialog's answer reaches an activity recreated for a configuration change
        // (the task is static); one that ends for good leaves no one to answer, so it ends here.
        // The permission itself is read again on the next resume.
        if (!IsChangingConfigurations)
        {
            _notificationAnswer?.TrySetResult(NotificationAnswer.Refused);
            _notificationAnswer = null;
        }
        BackRequested -= OnBackRequested;
        AndroidFrameRate.Instance.Detach(this);
        if (ReferenceEquals(Current, this)) Current = null;
        base.OnDestroy();
    }

    /// <summary>Shows the system document-tree picker; resolves to the persisted tree URI or null.</summary>
    public Task<string?> PickFolderAsync()
    {
        _pickFolder?.TrySetResult(null);
        _pickFolder = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var intent = new Intent(Intent.ActionOpenDocumentTree);
        intent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.GrantPersistableUriPermission);
        StartActivityForResult(intent, PickFolderRequest);
        return _pickFolder.Task;
    }

    /// <summary>Shows the system permission dialog for <paramref name="permission"/> (Find All Music);
    /// resolves true once granted. Android answers at once, refused, when it no longer shows the
    /// dialog (refused twice): the caller then points at the app's settings.</summary>
    public Task<bool> RequestPermissionAsync(string permission)
    {
        _permission?.TrySetResult(false);
        _permission = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            RequestPermissions(new[] { permission }, AudioPermissionRequest);
        }
        catch (Exception ex)
        {
            DebugLog.Write("Android", $"{permission} request failed: {ex.Message}");
            _permission.TrySetResult(false);
        }
        return _permission.Task;
    }

    /// <summary>
    /// Shows Android's dialog for POST_NOTIFICATIONS (API 33+), after the app said what it is for
    /// (NotificationsViewModel). Refused, the dialog was dismissed, or Android answered without a
    /// dialog (refused for good, <see cref="NotificationAnswers"/>),
    /// which the caller turns into the app's notification settings. Refusal costs the download
    /// notification only: playback and its foreground service are unaffected.
    /// </summary>
    public Task<NotificationAnswer> RequestNotificationPermissionAsync()
    {
        if (Build.VERSION.SdkInt < BuildVersionCodes.Tiramisu) return Task.FromResult(NotificationAnswer.Allowed);
        if (_notificationAnswer is { Task.IsCompleted: false } pending) return pending.Task;
        var answer = new TaskCompletionSource<NotificationAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
        _notificationAnswer = answer;
        _notificationAskedAt = global::Android.OS.SystemClock.ElapsedRealtime();
        _notificationExplainBefore = ShouldShowRequestPermissionRationale(global::Android.Manifest.Permission.PostNotifications);
        try
        {
            RequestPermissions(new[] { global::Android.Manifest.Permission.PostNotifications }, PostNotificationsRequest);
        }
        catch (Exception ex)
        {
            // Never take the app down over a notification: a request can throw if the activity is finishing.
            DebugLog.Write("Android", $"POST_NOTIFICATIONS request failed: {ex.Message}");
            _notificationAnswer = null;
            answer.TrySetResult(NotificationAnswer.Refused);
        }
        return answer.Task;
    }

    public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
    {
        base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode == PostNotificationsRequest)
        {
            var pendingAnswer = _notificationAnswer;
            _notificationAnswer = null;
            // No result at all: the request was cut short, nobody answered.
            if (grantResults.Length == 0)
            {
                pendingAnswer?.TrySetResult(NotificationAnswer.Refused);
                return;
            }
            var allowed = grantResults.All(r => r == Permission.Granted);
            var elapsed = global::Android.OS.SystemClock.ElapsedRealtime() - _notificationAskedAt;
            var answer = NotificationAnswers.Read(allowed, _notificationExplainBefore,
                ShouldShowRequestPermissionRationale(global::Android.Manifest.Permission.PostNotifications),
                PermissionPrefs?.GetBoolean(NotificationsRefusedKey, false) ?? false, elapsed);
            PermissionPrefs?.Edit()?.PutBoolean(NotificationsRefusedKey, !allowed)?.Apply();
            DebugLog.Write("Android", $"Notification permission answered in {elapsed} ms: {answer}");
            pendingAnswer?.TrySetResult(answer);
            return;
        }
        if (requestCode != AudioPermissionRequest) return;
        var pending = _permission;
        _permission = null;
        pending?.TrySetResult(grantResults.Length > 0 && grantResults.All(r => r == Permission.Granted));
    }

    /// <summary>Shows the system "save as" picker; resolves to the new document's URI or null.</summary>
    public Task<string?> CreateDocumentAsync(string fileName, string mimeType)
    {
        _createDocument?.TrySetResult(null);
        _createDocument = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var intent = new Intent(Intent.ActionCreateDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType(mimeType);
        intent.PutExtra(Intent.ExtraTitle, fileName);
        StartActivityForResult(intent, CreateDocumentRequest);
        return _createDocument.Task;
    }

    /// <summary>
    /// Shows the system document picker (ACTION_OPEN_DOCUMENT) for one or more files of
    /// <paramref name="mimeTypes"/>; resolves to the picked URIs (empty when backed out of).
    /// The grant is the one-time read the result carries: the caller reads the files at once,
    /// so no persistable permission is taken (the 128/512 cap stays for music folders).
    /// <paramref name="multiple"/> false asks for one file.
    /// </summary>
    public Task<IReadOnlyList<global::Android.Net.Uri>> OpenDocumentsAsync(string[] mimeTypes, bool multiple = true)
    {
        _openDocuments?.TrySetResult(Array.Empty<global::Android.Net.Uri>());
        _openDocuments = new TaskCompletionSource<IReadOnlyList<global::Android.Net.Uri>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraMimeTypes, mimeTypes);
        intent.PutExtra(Intent.ExtraAllowMultiple, multiple);
        intent.AddFlags(ActivityFlags.GrantReadUriPermission);
        StartActivityForResult(intent, OpenDocumentsRequest);
        return _openDocuments.Task;
    }

    protected override void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == OpenDocumentsRequest)
        {
            var pendingOpen = _openDocuments;
            _openDocuments = null;
            if (pendingOpen == null) return;
            var uris = new List<global::Android.Net.Uri>();
            if (resultCode == Result.Ok && data != null)
            {
                // Several picked: ClipData; one: Data (some pickers fill both with the same file).
                if (data.ClipData is { } clip)
                    for (var i = 0; i < clip.ItemCount; i++)
                        if (clip.GetItemAt(i)?.Uri is { } u) uris.Add(u);
                if (uris.Count == 0 && data.Data is { } single) uris.Add(single);
            }
            pendingOpen.TrySetResult(uris);
            return;
        }
        if (requestCode == CreateDocumentRequest)
        {
            var pendingDocument = _createDocument;
            _createDocument = null;
            pendingDocument?.TrySetResult(resultCode == Result.Ok ? data?.Data?.ToString() : null);
            return;
        }
        if (requestCode != PickFolderRequest) return;

        // Take the field before doing anything else: if the activity was recreated mid-pick,
        // OnDestroy already resolved (and nulled) the old completion source, and this result
        // is landing on a fresh instance that never issued the request. In that case there is
        // no one left to hand the URI to, so the grant below must not be taken either.
        var pending = _pickFolder;
        _pickFolder = null;
        if (pending == null) return;

        var uri = resultCode == Result.Ok ? data?.Data : null;
        if (uri != null)
        {
            // Only taken when a URI is actually about to be returned: Android caps persisted
            // grants per app (128 pre-12, 512 on 12+), and taking one for a result that gets
            // discarded (see above) would slowly burn slots with nothing referencing them.
            // Without this the grant dies with the activity and the next launch's scan
            // finds an unreadable root.
            ContentResolver!.TakePersistableUriPermission(uri, ActivityFlags.GrantReadUriPermission);
        }
        pending.TrySetResult(uri?.ToString());
    }
}
