using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Noctis.Localization;

namespace Noctis.Views;

/// <summary>
/// Shown while the audio engine is still starting (see <see cref="Helpers.AudioWarmupGate"/>),
/// so a slow first start after an update shows a window instead of nothing. Closed by the app
/// once the main window is up; the user cannot close it, as there is nothing to cancel yet.
/// </summary>
internal sealed class StartingWindow : Window
{
    private bool _allowClose;

    public StartingWindow()
    {
        Title = Loc.T("Main.Noctis");
        try { Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Noctis.UI/Assets/Icons/Noctis.ico"))); }
        catch { /* the title bar keeps the default icon */ }
        Width = 320;
        Height = 150;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Bind(BackgroundProperty, this.GetResourceObservable("AppWindowBackgroundBrush"));

        Content = new StackPanel
        {
            Spacing = 16,
            Margin = new Thickness(32, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = Loc.T("Main.Noctis"),
                    FontSize = 22,
                    FontWeight = FontWeight.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                },
                new ProgressBar { IsIndeterminate = true },
            },
        };
    }

    /// <summary>
    /// Opens on the monitor the main window was last closed on (it is centred on the screen
    /// its position is on), so the two do not show on different monitors. Nothing saved, or
    /// that monitor is gone: the main monitor, as before.
    /// </summary>
    public void OpenOnSavedMonitor(string dataDirectory)
    {
        var x = Services.PersistenceService.ReadDoubleSettingAtLaunch(dataDirectory, nameof(Models.AppSettings.WindowX), double.NaN);
        var y = Services.PersistenceService.ReadDoubleSettingAtLaunch(dataDirectory, nameof(Models.AppSettings.WindowY), double.NaN);
        if (!double.IsFinite(x) || !double.IsFinite(y)) return;
        try
        {
            // A little inside the saved corner: a maximized window's corner sits just off its screen.
            var point = new PixelPoint((int)Math.Round(x) + 40, (int)Math.Round(y) + 40);
            if (Screens.ScreenFromPoint(point) != null)
                Position = point;
        }
        catch { /* no screen information: the main monitor */ }
    }

    /// <summary>Closes the window for good (the main window is showing, or the app quits).</summary>
    public void CloseForMainWindow()
    {
        _allowClose = true;
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // The title bar's close button and Alt+F4 only; app shutdown and the OS still close it.
        if (!_allowClose && !e.IsProgrammatic && e.CloseReason == WindowCloseReason.WindowClosing)
            e.Cancel = true;
        base.OnClosing(e);
    }
}
