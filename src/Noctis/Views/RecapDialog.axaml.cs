using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Automation;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Services;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// The listening story, "2026 Wrapped" (owner 12-20): a borderless full-screen window on the
/// screen the Noctis window is on, the story painted over all of it by <see cref="RecapPainter"/>
/// and the controls in the corners only (progress along the top, the name, Mute and Close, the
/// song playing, Previous / Play-Pause / Next / Share). It fades in on open and out on close;
/// after <see cref="IdleDelay"/> without the pointer moving the corners fade away and the pointer
/// hides (not while paused or a menu is open). Keys: Right / Left step, Space pauses, M mutes,
/// R plays again, Esc closes; a click on the right half steps on, the left half back.
/// </summary>
public partial class RecapDialog : Window
{
    /// <summary>The corners fade out after this long without the pointer moving.</summary>
    internal static TimeSpan DefaultIdleDelay = TimeSpan.FromSeconds(3);

    /// <summary>How long the close fades (the open's is the Root transition, 250 ms).</summary>
    internal static readonly TimeSpan CloseFade = TimeSpan.FromMilliseconds(200);

    private bool _busy;
    private bool _fadedOut;
    private bool _closing;
    private bool _idle;
    private Point? _lastPointer;
    private readonly DispatcherTimer _idleTimer;
    /// <summary>Real time since the last wake: a timer tick that comes early does not count.</summary>
    private readonly System.Diagnostics.Stopwatch _sinceWake = System.Diagnostics.Stopwatch.StartNew();

    public RecapDialog()
    {
        InitializeComponent();
        _idleTimer = new DispatcherTimer { Interval = DefaultIdleDelay };
        _idleTimer.Tick += (_, _) => GoIdle();
        AddHandler(KeyDownEvent, OnKeyDownTunnel, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnPointerMovedTunnel, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(PointerPressedEvent, (_, _) => Wake(), RoutingStrategies.Tunnel, handledEventsToo: true);
        StoryView.Framed += OnStoryFramed;
        YearMenu.Opening += OnYearMenuOpening;
        foreach (var flyout in new[] { YearMenu, ShareMenu })
        {
            flyout.Opened += (_, _) => SyncIdle();
            flyout.Closed += (_, _) => SyncIdle();
        }
    }

    public RecapDialog(RecapViewModel vm) : this()
    {
        DataContext = vm;
    }

    private RecapViewModel? Vm => DataContext as RecapViewModel;

    internal MenuFlyout YearMenu => (MenuFlyout)YearButton.Flyout!;
    internal MenuFlyout ShareMenu => (MenuFlyout)ShareButton.Flyout!;

    /// <summary>How long the pointer may rest before the corners fade (tests shorten it).</summary>
    internal TimeSpan IdleDelay
    {
        get => _idleTimer.Interval;
        set => _idleTimer.Interval = value;
    }

    /// <summary>The corners are faded away and the pointer hidden.</summary>
    internal bool IsIdle => _idle;

    // ── Test seams: the pickers and the clipboard ──
    internal Func<TopLevel, Task<byte[]?>, string, Task<string?>> SavePng { get; set; } = PngExportHelper.SavePngAsync;
    internal Func<TopLevel, byte[], string, Task<string?>> CopyPng { get; set; } = PngExportHelper.CopyPngAsync;
    internal Func<TopLevel, string, Task<string?>> PickMp4 { get; set; } = MediaExportHelper.PickMp4PathAsync;
    internal Func<TopLevel, Task<string?>> PickFolder { get; set; } = async top =>
    {
        var folders = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Loc.T("Recap.SaveAllImages"),
            AllowMultiple = false,
        });
        return folders.Count == 0 ? null : folders[0].TryGetLocalPath();
    };

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        StoryView.Player = Vm;
        ProgressStrip.Player = Vm;
        if (Vm != null)
        {
            // The app has no motion setting of its own beside TransportGlyph.ReduceMotion (not set
            // anywhere today); the system's "animation effects" switch counts too.
            Vm.ReducedMotion = Controls.TransportGlyph.GetReduceMotion(this) || SystemReducesMotion();
            Vm.PropertyChanged += OnVmPropertyChanged;
            Vm.Changed += OnVmChanged;
            UpdateButtons();
        }
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // The fade starts once the window has drawn its first frame: started at once, a slow first
        // frame (the story's first paint) used up most of it unseen.
        // (And a little later in any case: a window the compositor does not draw has no frame.)
        void FadeIn()
        {
            if (!_closing) Root.Opacity = 1;
        }
        RequestAnimationFrame(_ => Dispatcher.UIThread.Post(FadeIn));
        DispatcherTimer.RunOnce(FadeIn, TimeSpan.FromMilliseconds(400));
        Wake();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _fadedOut) return;
        // The app or its main window closing: at once, no fade.
        if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown or WindowCloseReason.OwnerWindowClosing)
            return;
        e.Cancel = true;
        if (_closing) return;
        _closing = true;
        _idleTimer.Stop();
        Root.Transitions = new Avalonia.Animation.Transitions
        {
            new Avalonia.Animation.DoubleTransition
            {
                Property = OpacityProperty, Duration = CloseFade, Easing = new Avalonia.Animation.Easings.CubicEaseIn(),
            },
        };
        Root.Opacity = 0;
        // Closed when the fade has run (the transition reaching 0), or a little after its time
        // if no frame comes (a window the compositor does not draw).
        Root.PropertyChanged += OnRootFading;
        DispatcherTimer.RunOnce(FinishClose, CloseFade + TimeSpan.FromMilliseconds(150));
    }

    private void OnRootFading(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == OpacityProperty && Root.Opacity <= 0.001) FinishClose();
    }

    private void FinishClose()
    {
        if (_fadedOut) return;
        _fadedOut = true;
        Root.PropertyChanged -= OnRootFading;
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        _idleTimer.Stop();
        StoryView.Framed -= OnStoryFramed;
        if (Vm != null)
        {
            Vm.PropertyChanged -= OnVmPropertyChanged;
            Vm.Changed -= OnVmChanged;
        }
        StoryView.Player = null;
        ProgressStrip.Player = null;
        base.OnClosed(e);
    }

    private void OnVmChanged(object? sender, EventArgs e) => ProgressStrip.InvalidateVisual();

    private void OnStoryFramed(object? sender, EventArgs e) => ProgressStrip.InvalidateVisual();

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(RecapViewModel.IsPaused):
            case nameof(RecapViewModel.IsMuted):
            case nameof(RecapViewModel.IsFinished):
            case nameof(RecapViewModel.NowPlaying):
                UpdateButtons();
                if (e.PropertyName == nameof(RecapViewModel.IsPaused)) SyncIdle();
                break;
            case nameof(RecapViewModel.Assets):
                ProgressStrip.InvalidateVisual();
                break;
        }
    }

    /// <summary>Play / Pause's glyph and words, Mute's words, the song's bars.</summary>
    private void UpdateButtons()
    {
        if (Vm is not { } vm) return;
        PlayGlyph.IsVisible = vm.IsPaused && !vm.IsFinished;
        PauseGlyph.IsVisible = !vm.IsPaused && !vm.IsFinished;
        ReplayGlyph.IsVisible = vm.IsFinished;
        var play = Loc.T(vm.IsFinished ? "Recap.ReplayTip" : vm.IsPaused ? "Recap.PlayTip" : "Recap.PauseTip");
        ToolTip.SetTip(PlayPauseButton, play);
        AutomationProperties.SetName(PlayPauseButton, play);
        var mute = Loc.T(vm.IsMuted ? "Recap.UnmuteTip" : "Recap.MuteTip");
        ToolTip.SetTip(MuteButton, mute);
        AutomationProperties.SetName(MuteButton, mute);
        NowPlayingBars.Classes.Set("live", !vm.IsPaused && !vm.ReducedMotion);
    }

    // ── The name's menu: the years with enough listening, newest first ──

    private void OnYearMenuOpening(object? sender, EventArgs e)
    {
        if (Vm is not { } vm) return;
        // Index 0 is the hidden placeholder from the XAML; see there.
        for (var i = YearMenu.Items.Count - 1; i >= 1; i--) YearMenu.Items.RemoveAt(i);
        foreach (var option in vm.YearOptions)
        {
            var item = new MenuItem { Header = option.Name, Tag = option.Year };
            if (option.IsCurrent) item.Classes.Add("current");
            item.Click += (_, _) => vm.ShowYearCommand.Execute(option.Year);
            YearMenu.Items.Add(item);
        }
    }

    // ── Idle: the corners fade and the pointer hides ──

    private bool AnyMenuOpen => YearMenu.IsOpen || ShareMenu.IsOpen;

    private void OnPointerMovedTunnel(object? sender, PointerEventArgs e)
    {
        var at = e.GetPosition(this);
        // Windows repeats a move at the same place (a window appearing under a still pointer).
        if (_lastPointer == at) return;
        _lastPointer = at;
        Wake();
    }

    /// <summary>The corners back and the pointer shown; the wait starts again.</summary>
    internal void Wake()
    {
        if (_idle)
        {
            _idle = false;
            Corners.Opacity = 1;
            Corners.IsHitTestVisible = true;
            ClearValue(CursorProperty);
            StoryView.Cursor = new Cursor(StandardCursorType.Hand);
        }
        SyncIdle();
    }

    /// <summary>The wait runs only while the story plays and no menu is open.</summary>
    private void SyncIdle()
    {
        _idleTimer.Stop();
        if (_closing || Vm is not { } vm) return;
        if (vm.IsPaused || AnyMenuOpen)
        {
            if (_idle) Wake();
            return;
        }
        if (!_idle)
        {
            _sinceWake.Restart();
            _idleTimer.Start();
        }
    }

    private void GoIdle()
    {
        _idleTimer.Stop();
        if (_idle || _closing || Vm is not { } vm || vm.IsPaused || AnyMenuOpen) return;
        if (_sinceWake.Elapsed < IdleDelay)
        {
            _idleTimer.Start();
            return;
        }
        _idle = true;
        Corners.Opacity = 0;
        Corners.IsHitTestVisible = false;
        Cursor = FullScreenPointerIdle.HiddenCursor;
        StoryView.Cursor = FullScreenPointerIdle.HiddenCursor;
    }

    // ── Keys ──

    private void OnKeyDownTunnel(object? sender, KeyEventArgs e)
    {
        Wake();
        if (Vm == null || e.KeyModifiers is not (KeyModifiers.None or KeyModifiers.Shift)) return;
        var rtl = Vm.Assets?.Texts.RightToLeft == true;
        switch (e.Key)
        {
            case Key.Escape:
                e.Handled = true;
                Close();
                return;
            // Forward is the reading direction: left in a right-to-left language, as the clicks.
            case Key.Right:
                (rtl ? Vm.PreviousCommand : Vm.NextCommand).Execute(null);
                break;
            case Key.Left:
                (rtl ? Vm.NextCommand : Vm.PreviousCommand).Execute(null);
                break;
            case Key.Space:
                Vm.TogglePauseCommand.Execute(null);
                break;
            case Key.M:
                Vm.ToggleMuteCommand.Execute(null);
                break;
            case Key.R:
                Vm.ReplayCommand.Execute(null);
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    // ── Share: the slide on screen, every slide, or the clipboard ──

    private async void OnSaveImageClick(object? sender, RoutedEventArgs e)
    {
        if (_busy || Vm is not { CanExport: true } vm) return;
        _busy = true;
        try
        {
            var index = vm.CurrentIndex;
            var png = Task.Run(() => vm.RenderPng(index));
            var status = await SavePng(this, png, vm.FileNameFor(index));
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
            if (await PickFolder(this) is not { Length: > 0 } folder) return;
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
            var status = await CopyPng(this, png, vm.FileNameFor(index));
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

    /// <summary>
    /// The story full screen on the screen <paramref name="host"/> is on (the main window when
    /// null): placed on that screen, then full screen, borderless, black behind.
    /// </summary>
    internal static RecapDialog Create(RecapViewModel vm, Window? host)
    {
        var dialog = new RecapDialog(vm);
        if ((host?.Screens.ScreenFromWindow(host) ?? host?.Screens.Primary) is { } screen)
        {
            dialog.Position = screen.Bounds.Position;
            dialog.Width = screen.Bounds.Width / screen.Scaling;
            dialog.Height = screen.Bounds.Height / screen.Scaling;
        }
        dialog.WindowState = WindowState.FullScreen;
        return dialog;
    }

    /// <summary>Opens the story over <paramref name="owner"/> (default: the main window); the view-model
    /// is disposed when it closes.</summary>
    public static async Task ShowAsync(RecapViewModel vm, Window? owner = null)
    {
        var mainWindow = Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: Window main } ? main : null;
        owner ??= mainWindow;
        var dialog = Create(vm, owner);
        dialog.Closed += (_, _) => vm.Dispose();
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
        if (owner != null) await dialog.ShowDialog(owner);
        else dialog.Show();
    }
}
