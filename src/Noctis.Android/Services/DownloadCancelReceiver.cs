using Android.Content;

namespace Noctis.Android.Services;

/// <summary>
/// The download notification's Cancel button (AndroidDownloadNotifier): hands the tap to the app,
/// which stops every download and leaves none asked for (DownloadActivity.CancelAsync). Not
/// exported: only this app's own PendingIntent reaches it. A tap on a card an ended process left
/// behind starts the app as any broadcast does; the card was cleared by then (the notifier clears
/// it at start), and the start's resume of unfinished songs runs as usual.
/// </summary>
[BroadcastReceiver(Name = "com.heartached.noctis.DownloadCancelReceiver", Exported = false)]
public sealed class DownloadCancelReceiver : BroadcastReceiver
{
    internal const string CancelAction = "com.heartached.noctis.action.CANCEL_DOWNLOADS";

    public override void OnReceive(Context? context, Intent? intent)
    {
        if (intent?.Action != CancelAction) return;
        AndroidApp.Current?.CancelDownloads();
    }
}
