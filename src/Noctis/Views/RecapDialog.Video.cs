using Avalonia.Interactivity;
using Noctis.Helpers;

namespace Noctis.Views;

// Save video (the side panel's button and the end card's): ffmpeg first, then the save dialog,
// then the export runs in the view-model while the pop-up stays usable. Closing the pop-up
// disposes the view-model, which cancels it.
public partial class RecapDialog
{
    private async void OnSaveVideoClick(object? sender, RoutedEventArgs e)
    {
        // async void: an escaped exception would crash the app.
        if (_busy || Vm is not { CanExport: true, IsSavingVideo: false } vm) return;
        _busy = true;
        string? path;
        try
        {
            // ffmpeg missing or unable: say so (and where to set it) without a save dialog.
            if (await vm.CheckVideoToolAsync() != null) return;
            path = await MediaExportHelper.PickMp4PathAsync(this, vm.VideoFileName);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RecapDialog] Save video failed: {ex.Message}");
            return;
        }
        finally { _busy = false; }
        if (path is null) return;

        // The export guards itself (IsSavingVideo); the other buttons stay usable meanwhile.
        try { await vm.SaveVideoAsync(path); }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RecapDialog] Save video failed: {ex.Message}");
        }
    }
}
