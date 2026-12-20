using Avalonia.Interactivity;

namespace Noctis.Views;

// Save video (the Share menu's two items: with the songs' parts and without): ffmpeg first, then
// the save dialog, then the export runs in the view-model while the story stays usable. Closing
// the story disposes the view-model, which cancels it.
public partial class RecapDialog
{
    private void OnSaveVideoClick(object? sender, RoutedEventArgs e) => SaveVideo(withMusic: true);

    private void OnSaveVideoNoMusicClick(object? sender, RoutedEventArgs e) => SaveVideo(withMusic: false);

    private async void SaveVideo(bool withMusic)
    {
        // async void: an escaped exception would crash the app.
        if (_busy || Vm is not { CanExport: true, IsSavingVideo: false } vm) return;
        _busy = true;
        string? path;
        try
        {
            // ffmpeg missing or unable: say so (and where to set it) without a save dialog.
            if (await vm.CheckVideoToolAsync() != null) return;
            path = await PickMp4(this, vm.VideoFileName);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RecapDialog] Save video failed: {ex.Message}");
            return;
        }
        finally { _busy = false; }
        if (path is null) return;

        // The export guards itself (IsSavingVideo); the other buttons stay usable meanwhile.
        try { await vm.SaveVideoAsync(path, withMusic); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RecapDialog] Save video failed: {ex.Message}");
        }
    }
}
