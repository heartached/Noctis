using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;

namespace Noctis.Helpers;

/// <summary>
/// Puts text on the clipboard the way the app's copy buttons do (Settings' address and key,
/// the tag editor's lyrics): through the main window's clipboard, a failure swallowed.
/// </summary>
internal static class AppClipboard
{
    /// <summary>The main window's clipboard; false when there is none or the copy failed.</summary>
    public static Task<bool> SetTextAsync(string text) =>
        SetTextAsync((Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)
            ?.MainWindow?.Clipboard, text);

    public static async Task<bool> SetTextAsync(IClipboard? clipboard, string text)
    {
        if (clipboard is null || string.IsNullOrEmpty(text)) return false;
        try { await clipboard.SetTextAsync(text); }
        catch { return false; }
        return true;
    }
}
