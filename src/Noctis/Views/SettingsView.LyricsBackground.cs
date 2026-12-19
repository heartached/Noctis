using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Noctis.Helpers;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// Settings › Lyrics › Lyrics background (Discord 11-29; one row since 12-17): the Lyrics
/// Background pop-up opens from here, and the lyrics page's "Lyrics background settings" lands
/// on the section (SettingsViewModel.RequestLyricsBackgroundSection). The pop-up's options are
/// the card's search text (LyricsBackgroundSearchBody), and Enter on such a search opens it.
/// </summary>
public partial class SettingsView
{
    private void InitLyricsBackground()
        => SettingsSearchIndex.SetSearchBody(LyricsBackgroundCard, LyricsBackgroundSearchBody);

    /// <summary>A search hit on the card that the pop-up's options made (not the card's own
    /// rows, such as Background Behind the Sidebar): Enter opens the pop-up there.</summary>
    internal bool LyricsBackgroundSearchOpensPopup(SettingsSearchIndex.Entry hit, string query)
    {
        if (!ReferenceEquals(hit.Card, LyricsBackgroundCard)) return false;
        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return false;
        var text = string.Join(' ', LyricsBackgroundSearchBody.Children.OfType<TextBlock>().Select(t => t.Text));
        return tokens.All(t => text.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The Lyrics Background pop-up, on the app's lyrics page model, so the page
    /// follows each pick.</summary>
    private async void OnLyricsBackgroundColorClick(object? sender, RoutedEventArgs e) => await OpenLyricsBackgroundPopupAsync();

    private async Task OpenLyricsBackgroundPopupAsync()
    {
        // async void callers: an escaped exception would crash the app.
        try
        {
            if (TopLevel.GetTopLevel(this) is not Window owner || owner.DataContext is not MainWindowViewModel main) return;
            await LyricsBackgroundColorDialog.ShowAsync(owner, main.Lyrics);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsView] Lyrics background pop-up failed: {ex.Message}");
        }
    }

    /// <summary>The Lyrics tab is shown on its Background sub-tab (the view model picked both
    /// first): the sub-tab's title goes to the top of the page, or its card while the strip shows
    /// (layout B hides the title then, and a hidden control has no place on the page).</summary>
    private void ScrollToLyricsBackground()
    {
        Dispatcher.UIThread.Post(() =>
        {
            Visual anchor = LyricsBackgroundSectionTitle.IsEffectivelyVisible ? LyricsBackgroundSectionTitle : LyricsBackgroundCard;
            if (SettingsScrollViewer.Content is not Visual content
                || anchor.TranslatePoint(default, content) is not { } at) return;
            SettingsScrollViewer.Offset = new Vector(SettingsScrollViewer.Offset.X, Math.Max(0, at.Y - 8));
        }, DispatcherPriority.Loaded);
    }
}
