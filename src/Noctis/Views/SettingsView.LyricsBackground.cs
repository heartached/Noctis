using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// Settings › Lyrics › Lyrics background (Discord 11-29): the colour pop-up and the background
/// video picker open from here, and the lyrics page's "Lyrics background settings" lands on the
/// section (SettingsViewModel.RequestLyricsBackgroundSection).
/// </summary>
public partial class SettingsView
{
    /// <summary>Artwork / Solid / Gradient and the colours: the island's Background Color pop-up,
    /// on the app's lyrics page model, so the page follows each pick.</summary>
    private async void OnLyricsBackgroundColorClick(object? sender, RoutedEventArgs e)
    {
        // async void: an escaped exception would crash the app.
        try
        {
            if (TopLevel.GetTopLevel(this) is not Window owner || owner.DataContext is not MainWindowViewModel main) return;
            var dialog = new LyricsBackgroundColorDialog { DataContext = main.Lyrics };
            DialogHelper.SizeToOwner(dialog, owner);
            await dialog.ShowDialog(owner);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsView] Background colour pop-up failed: {ex.Message}");
        }
    }

    /// <summary>The default background video and the songs / albums with their own.</summary>
    private async void OnLyricsBackgroundVideoClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (TopLevel.GetTopLevel(this) is Window owner) await LyricsBackgroundOverrides.OpenPickerAsync(owner);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsView] Lyrics background picker failed: {ex.Message}");
        }
    }

    /// <summary>The Lyrics tab is shown (the view model switched to it first): its Lyrics
    /// background section title goes to the top of the page.</summary>
    private void ScrollToLyricsBackground()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (SettingsScrollViewer.Content is not Visual content
                || LyricsBackgroundSectionTitle.TranslatePoint(default, content) is not { } at) return;
            SettingsScrollViewer.Offset = new Vector(SettingsScrollViewer.Offset.X, Math.Max(0, at.Y - 8));
        }, DispatcherPriority.Loaded);
    }
}
