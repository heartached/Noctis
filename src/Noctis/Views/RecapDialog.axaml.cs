using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Automation;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Services;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// The listening recap as a story (its name lives in one string, Recap.Name): the story drawn by
/// <see cref="RecapPainter"/> beside the mockup's panel, in the app's pill pop-up. Keys: Right /
/// Left step, Space pauses, M mutes, R replays, Esc closes; the X, Esc and a click on the
/// backdrop close.
/// </summary>
public partial class RecapDialog : Window
{
    private const double PanelWidth = 262, Gap = 24, CardPadding = 20, WindowMargin = 32;
    private const double StoryMaxHeight = 860, StoryMinHeight = 420;

    private bool _busy;

    public RecapDialog()
    {
        InitializeComponent();
        FitToWindow(ClientSize);
        AddHandler(PointerPressedEvent, OnBackdropPointerPressed, RoutingStrategies.Tunnel);
        AddHandler(KeyDownEvent, OnKeyDownTunnel, RoutingStrategies.Tunnel);
    }

    public RecapDialog(RecapViewModel vm) : this()
    {
        DataContext = vm;
    }

    private RecapViewModel? Vm => DataContext as RecapViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        StoryView.Player = Vm;
        if (Vm != null)
        {
            // The app has no motion setting of its own beside TransportGlyph.ReduceMotion (not set
            // anywhere today); the system's "animation effects" switch counts too.
            Vm.ReducedMotion = Controls.TransportGlyph.GetReduceMotion(this) || SystemReducesMotion();
            Vm.PropertyChanged += OnVmPropertyChanged;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (Vm != null) Vm.PropertyChanged -= OnVmPropertyChanged;
        StoryView.Player = null;
        base.OnClosed(e);
    }

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RecapViewModel.IsPaused) or nameof(RecapViewModel.IsMuted))
            UpdateHitTips();
    }

    private void UpdateHitTips()
    {
        if (Vm == null) return;
        var pause = Loc.T(Vm.IsPaused ? "Recap.PlayTip" : "Recap.PauseTip");
        ToolTip.SetTip(PlayPauseHit, pause);
        AutomationProperties.SetName(PlayPauseHit, pause);
        var mute = Loc.T(Vm.IsMuted ? "Recap.UnmuteTip" : "Recap.MuteTip");
        ToolTip.SetTip(MuteHit, mute);
        AutomationProperties.SetName(MuteHit, mute);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == ClientSizeProperty || change.Property == UiScale.AppliedProperty)
            FitToWindow(UiScale.ContentSize(this));
    }

    /// <summary>The story at 9:16 as tall as the window allows (up to 860), the panel beside it;
    /// the hit areas over the painted buttons follow the story's scale.</summary>
    internal void FitToWindow(Size client)
    {
        if (StoryBox is null || HitLayer is null || client.Width <= 0 || client.Height <= 0) return;
        var byHeight = client.Height - 2 * WindowMargin - 2 * CardPadding;
        var byWidth = (client.Width - 2 * WindowMargin - 2 * CardPadding - Gap - PanelWidth) * 16 / 9;
        var height = Math.Clamp(Math.Min(byHeight, byWidth), Math.Min(StoryMinHeight, byHeight), StoryMaxHeight);
        var width = height * 9 / 16;
        StoryBox.Width = width;
        StoryBox.Height = height;
        var k = width / RecapPainter.LogicalWidth;
        Place(CloseHit, RecapPainter.ControlButtonRect(0), k);
        Place(ReplayHit, RecapPainter.ControlButtonRect(1), k);
        Place(MuteHit, RecapPainter.ControlButtonRect(2), k);
        Place(PlayPauseHit, RecapPainter.ControlButtonRect(3), k);
        Place(EndSaveHit, RecapPainter.EndButtonRect(0), k);
        Place(EndVideoHit, RecapPainter.EndButtonRect(1), k);
        Place(EndCopyHit, RecapPainter.EndButtonRect(2), k);
        Place(EndReplayHit, RecapPainter.EndButtonRect(3), k);
    }

    private static void Place(Control c, SkiaSharp.SKRect r, double k)
    {
        Canvas.SetLeft(c, r.Left * k);
        Canvas.SetTop(c, r.Top * k);
        c.Width = r.Width * k;
        c.Height = r.Height * k;
    }

    // ── Keys ──

    private void OnKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        if (Vm == null || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)) return;
        // A period list open, or focus in it, keeps its own keys.
        if (KindBox.IsDropDownOpen || PeriodBox.IsDropDownOpen) return;
        var rtl = Vm.Assets?.Texts.RightToLeft == true;
        var inPicker = e.Source is Visual v && (KindBox.IsVisualAncestorOf(v) || PeriodBox.IsVisualAncestorOf(v) || ReferenceEquals(v, KindBox) || ReferenceEquals(v, PeriodBox));
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                Close();
                return;
            // Forward is the reading direction: left in a right-to-left language, as the clicks.
            case Key.Right when !inPicker:
                (rtl ? Vm.PreviousCommand : Vm.NextCommand).Execute(null);
                break;
            case Key.Left when !inPicker:
                (rtl ? Vm.NextCommand : Vm.PreviousCommand).Execute(null);
                break;
            case Key.Space when !inPicker:
                Vm.TogglePauseCommand.Execute(null);
                break;
            case Key.M when !inPicker:
                Vm.ToggleMuteCommand.Execute(null);
                break;
            case Key.R when !inPicker:
                Vm.ReplayCommand.Execute(null);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void OnBackdropPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (KindBox.IsDropDownOpen || PeriodBox.IsDropDownOpen) return;
        if (new Rect(RecapCard.Bounds.Size).Contains(e.GetPosition(RecapCard))) return;
        e.Handled = true;
        Close();
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnSlideRowClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: RecapSlideRow row }) Vm?.JumpToCommand.Execute(row);
    }

    // ── Saving: the slide on screen, every slide, or the clipboard ──

    private async void OnSaveImageClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || Vm is not { CanExport: true } vm) return;
        _busy = true;
        try
        {
            var index = vm.CurrentIndex;
            var png = Task.Run(() => vm.RenderPng(index));
            var status = await PngExportHelper.SavePngAsync(this, png, vm.FileNameFor(index));
            if (status != null) vm.ReportStatus(status);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RecapDialog] Save failed: {ex.Message}");
            vm.ReportStatus(PngExportHelper.SaveFailedStatus());
        }
        finally { _busy = false; }
    }

    private async void OnSaveAllClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || Vm is not { CanExport: true } vm) return;
        _busy = true;
        try
        {
            var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = Loc.T("Recap.SaveAllImages"),
                AllowMultiple = false,
            });
            if (folders.Count == 0 || folders[0].TryGetLocalPath() is not { Length: > 0 } folder) return;
            var written = await vm.SaveAllAsync(folder);
            vm.ReportStatus(Loc.Plural("Recap.SavedImages", written.Count));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RecapDialog] Save all failed: {ex.Message}");
            vm.ReportStatus(PngExportHelper.SaveFailedStatus(ex.Message));
        }
        finally { _busy = false; }
    }

    private async void OnCopyClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || Vm is not { CanExport: true } vm) return;
        _busy = true;
        try
        {
            var index = vm.CurrentIndex;
            var png = await Task.Run(() => vm.RenderPng(index));
            if (png == null) return;
            var status = await PngExportHelper.CopyPngAsync(this, png, vm.FileNameFor(index));
            if (status != null) vm.ReportStatus(status);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[RecapDialog] Copy failed: {ex.Message}");
            vm.ReportStatus(PngExportHelper.CopyFailedStatus(ex.Message));
        }
        finally { _busy = false; }
    }

    // ── System reduce motion (Windows: "Animation effects" off) ──

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint action, uint param, out bool value, uint winIni);

    private const uint SpiGetClientAreaAnimation = 0x1042;

    internal static bool SystemReducesMotion()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return SystemParametersInfo(SpiGetClientAreaAnimation, 0, out var on, 0) && !on; }
        catch { return false; }
    }

    /// <summary>Opens the story over <paramref name="owner"/> (default: the main window); the view-model
    /// is disposed when it closes.</summary>
    public static async Task ShowAsync(RecapViewModel vm, Window? owner = null)
    {
        var dialog = new RecapDialog(vm);
        dialog.Closed += (_, _) => vm.Dispose();
        var mainWindow = Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: Window main } ? main : null;
        owner ??= mainWindow;
        if (mainWindow != null)
        {
            // The main window minimised or gone to the tray: the story (and its music) closes.
            void OnMainChanged(object? s, AvaloniaPropertyChangedEventArgs e)
            {
                if ((e.Property == WindowStateProperty && mainWindow.WindowState == WindowState.Minimized)
                    || (e.Property == IsVisibleProperty && !mainWindow.IsVisible))
                    dialog.Close();
            }
            mainWindow.PropertyChanged += OnMainChanged;
            dialog.Closed += (_, _) => mainWindow.PropertyChanged -= OnMainChanged;
        }
        if (owner != null)
        {
            DialogHelper.SizeToOwner(dialog, owner);
            await dialog.ShowDialog(owner);
        }
        else
        {
            dialog.Show();
        }
    }
}
