using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Platform.Storage;
using Avalonia.Controls.ApplicationLifetimes;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;

namespace Noctis.Views;

public partial class MainWindow : Window, IPageKeyOverlayHost
{

    private TaskbarIntegrationService? _taskbar;
    private Helpers.VolumeChangeHook? _volumeHook;
    private SmtcService? _smtc;
    private MprisService? _mpris;
    private LinuxResumeWatcher? _resumeWatcher;
    private LinuxTrayHost? _trayHost;

    private static readonly WindowTransparencyLevel[] GlassTransparencyLevels =
    {
        WindowTransparencyLevel.AcrylicBlur,
        WindowTransparencyLevel.Mica,
        WindowTransparencyLevel.Blur,
        WindowTransparencyLevel.None,
    };

    /// <summary>
    /// Linux, XWayland on NVIDIA: after a suspend the window came back see-through until the
    /// app was restarted (Mistery, Discord 2026-09-22; see <see cref="LinuxResumeWatcher"/>).
    /// Each visible window gets a real size change and is put back: a size change gives a
    /// redirected window a new backing pixmap in the X server, XWayland drops its window
    /// buffers with it, and Avalonia rebuilds its render layer and redraws everything (an
    /// expose only redraws what it thinks is dirty). Normal windows grow 1px; maximized
    /// ones are restored and re-maximized, because KWin refuses client resizes of maximized
    /// windows. See <see cref="LinuxResumeWatcher.ChooseWindowRefresh"/> for what is skipped.
    /// The 1.5.3 Hide() + Show() remap is gone: Window.Hide() hides the owner's dialogs and
    /// completes their ShowDialog as if cancelled, and the loop then skipped them, hidden.
    /// </summary>
    private void RefreshWindowsAfterResume(int pass)
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            return;
        foreach (var window in new List<Window>(desktop.Windows))
        {
            var name = window.GetType().Name;
            var refresh = LinuxResumeWatcher.ChooseWindowRefresh(window.IsVisible, window.WindowState, window.SizeToContent);
            try
            {
                switch (refresh)
                {
                    case LinuxResumeWatcher.WindowRefresh.NudgeSize:
                        NudgeWindowSizeAfterResume(window, name, pass);
                        break;
                    case LinuxResumeWatcher.WindowRefresh.Remaximize:
                        window.WindowState = WindowState.Normal;
                        DispatcherTimer.RunOnce(() =>
                        {
                            try
                            {
                                if (window.WindowState == WindowState.Normal)
                                    window.WindowState = WindowState.Maximized;
                                LinuxResumeWatcher.Log("ResumeWatch.Refreshed", $"pass {pass}: {name} restored and re-maximized");
                            }
                            catch (Exception ex)
                            {
                                LinuxResumeWatcher.Warn("ResumeWatch.Refresh", $"pass {pass}: {name}: {ex.Message}");
                            }
                        }, LinuxResumeWatcher.RefreshHold);
                        break;
                    default:
                        LinuxResumeWatcher.Log("ResumeWatch.Skipped", $"pass {pass}: {name} ({refresh})");
                        break;
                }
            }
            catch (Exception ex)
            {
                LinuxResumeWatcher.Warn("ResumeWatch.Refresh", $"pass {pass}: {name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Grows the window by 1px and puts it back after <see cref="LinuxResumeWatcher.RefreshHold"/>.
    /// The put-back waits for the window manager's answer: X11Window.Resize drops a request
    /// equal to the size it last heard back, so an immediate restore would be lost.
    /// </summary>
    private static void NudgeWindowSizeAfterResume(Window window, string name, int pass)
    {
        var before = window.ClientSize;
        var height = window.Height;
        window.Height = before.Height + 1;
        DispatcherTimer.RunOnce(() =>
        {
            try
            {
                var grew = window.ClientSize.Height > before.Height;
                window.Height = double.IsNaN(height) ? before.Height : height;
                LinuxResumeWatcher.Log("ResumeWatch.Refreshed",
                    $"pass {pass}: {name} {before.Width:0}x{before.Height:0} " +
                    (grew ? "grew 1px and was put back" : "did not grow (window manager kept its size, e.g. tiled)"));
            }
            catch (Exception ex)
            {
                LinuxResumeWatcher.Warn("ResumeWatch.Refresh", $"pass {pass}: {name}: {ex.Message}");
            }
        }, LinuxResumeWatcher.RefreshHold);
    }
    private MacNowPlayingService? _macNowPlaying;
    private TrayIcon? _trayIcon;
    private bool _exitRequestedFromTray;
    private EventHandler<string>? _themeChangedHandler;
    private System.ComponentModel.PropertyChangedEventHandler? _artworkAccentPlayerHandler;
    private System.ComponentModel.PropertyChangedEventHandler? _artworkAccentSettingsHandler;
    private string? _artworkAccentPath;

    /// <summary>GitHub #125: with the setting off, the window's plain-track-links class turns
    /// the accent-link names in song lists (Styles.axaml) to the plain text colour.</summary>
    private void ApplyTrackLinkAccent(bool accent) => Classes.Set("plain-track-links", !accent);

    /// <summary>Discord 12-19: Settings › Highlight Clicked Song off (quiet-click-select: a row picked
    /// by a plain click shows no mark) and Playing Song Highlight "Title Only" (playing-title-only:
    /// no fill on the playing row, its title in the accent). Styles.axaml and each list's styles.</summary>
    internal static void ApplySongRowMarks(StyledElement window, SettingsViewModel settings)
    {
        window.Classes.Set("quiet-click-select", !settings.HighlightClickedSong);
        window.Classes.Set("playing-title-only", settings.PlayingSongHighlight == SettingsViewModel.PlayingHighlightTitleOnly);
    }

    private EventHandler? _accentWindowTintGlassHandler;
    private EventHandler? _themeResourcesApplyingHandler;

    /// <summary>A theme switch has its new surfaces in place but has not told the tree yet: the
    /// glass overlay follows them inside that one notification (the switch's own refresh after it
    /// then finds nothing to do), instead of a second walk of the whole window.</summary>
    private void FollowThemeWithLiquidGlass()
    {
        if (!_liquidGlassActive || _liquidGlassLayer == null) return;
        _liquidGlassLayer.BeginUpdate();
        try
        {
            ApplyLiquidGlass(true);
        }
        finally
        {
            _liquidGlassLayer.EndUpdateCovered();
        }
    }

    /// <summary>GitHub #240: "Tint window with accent colour" on or off. App re-applies the
    /// accent with (or without) the shaded backgrounds; Liquid Glass then re-reads them.</summary>
    private void ApplyAccentWindowTint(bool on)
    {
        if (Avalonia.Application.Current is not App app || app.TintWindowWithAccent == on) return;
        app.SetTintWindowWithAccent(on);
        // On: the accent re-apply already refreshed the glass (RefreshLiquidGlassForAccentTint).
        if (!on && _liquidGlassActive) ApplyLiquidGlass(true);
    }

    /// <summary>With the accent window tint on, every accent change (picker, "Accent follows
    /// album art", a theme switch) reshades the backgrounds; Liquid Glass tints its backdrop and
    /// translucent surfaces from them, so it re-reads them. Nothing to do with the tint off.</summary>
    private void RefreshLiquidGlassForAccentTint()
    {
        if (_liquidGlassActive && Avalonia.Application.Current is App { TintWindowWithAccent: true })
            ApplyLiquidGlass(true);
    }

    /// <summary>
    /// "Accent follows album art": recolours the accent from the playing cover's vibrant
    /// colour (path-cached; first decode runs off the UI thread), and restores the user's
    /// own accent when the toggle is off, nothing is playing, or the cover is too grey.
    /// </summary>
    private void ApplyArtworkAccent()
    {
        if (DataContext is not MainWindowViewModel vm || Avalonia.Application.Current is not App app) return;
        var path = vm.Settings.AccentFollowsArtwork ? vm.Player.CurrentArtPath : null;
        _artworkAccentPath = path;
        if (path == null)
        {
            app.SetAccent(vm.Settings.ActiveAccentHex);
            return;
        }
        // The cover's colour (ArtworkVibrantColor, shared with the phone): null for an
        // unreadable cover, which keeps the user's own accent. A black-and-white cover gives
        // the neutral accent (GitHub #255); it used to fall back to the user's accent too.
        Task.Run(() => ArtworkVibrantColor.GetAccentSourceHex(path)).ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully) return;
            var source = t.Result;
            Dispatcher.UIThread.Post(() =>
            {
                // A later track may have won the race; only the newest path paints.
                if (!ReferenceEquals(_artworkAccentPath, path) || !vm.Settings.AccentFollowsArtwork) return;
                // Read here, on the UI thread: a grey cover's accent depends on the theme.
                var lightTheme = app.RequestedThemeVariant == Avalonia.Styling.ThemeVariant.Light;
                var hex = ArtworkAccent.ForCover(source, lightTheme);
                app.SetAccent(hex ?? vm.Settings.ActiveAccentHex);
            });
        });
    }

    private EventHandler<string>? _accentChangedHandler;
    private EventHandler<bool>? _liquidGlassChangedHandler;
    private System.ComponentModel.PropertyChangedEventHandler? _settingsBackdropRefreshHandler;
    private EventHandler<bool>? _sidebarAlwaysExpandedHandler;
    private System.ComponentModel.PropertyChangedEventHandler? _sidebarAutoHideHandler;
    private ResourceDictionary? _liquidGlassOverlay;
    private ResourceLayer? _liquidGlassLayer;
    private (Color Main, Color Sidebar)? _liquidGlassTints;
    private bool _liquidGlassActive;
    private System.ComponentModel.PropertyChangedEventHandler? _playerPropertyChangedHandler;
    private System.ComponentModel.PropertyChangedEventHandler? _queuePopupStateHandler;
    private System.ComponentModel.PropertyChangedEventHandler? _mainVmPropertyChangedHandler;
    private System.ComponentModel.PropertyChangedEventHandler? _currentTrackPropertyChangedHandler;
    private Track? _trackedFavoriteTrack;
    private Border? _sidebarWrapper;
    private SidebarEdgePeek? _sidebarPeek;
    private SidebarResizeGrip? _sidebarGrip;
    private SidebarMotion? _sidebarMotion;
    private int _sidebarHoverEpoch;
    /// <summary>Set while the saved sidebar state is applied at start-up: it lands at once.</summary>
    private bool _sidebarRestoring;
    private Border? _lyricsPanelWrapper;
    private DockPanel? _contentDockPanel;
    private DockPanel? _rootPanel;
    private Border? _settingsOverlay;
    private Controls.BlurredBackdrop? _settingsScrim;

    /// <summary>
    /// Whether a Settings property change repaints the app under the open sheet, so the
    /// scrim's blurred snapshot of it is retaken. Progress streams (scan, downloads) change
    /// nothing visible under the blur. Background Blur changes only the blur itself: the scrim
    /// re-blurs the snapshot it holds (BackdropSnapshot.BlurRadiusChanged), and a full retake
    /// per drag step on top of that made the slider stutter (owner 10-18).
    /// </summary>
    internal static bool SettingChangeRepaintsUnderSheet(string? propertyName) =>
        RepaintsAppUnderSettings(propertyName)
        && propertyName is not (nameof(SettingsViewModel.BackgroundBlurAmount) or nameof(SettingsViewModel.BackgroundBlurLabel));
    /// <summary>Bumped on every Settings open/close, so a reveal still waiting for the
    /// backdrop snapshot knows when it has been overtaken.</summary>
    private int _settingsSheetEpoch;
    private Controls.GlassPanel? _settingsGlass;
    private Border? _settingsCard;
    // Artist About pop-up (owner 11-30): a second sheet on the Settings scrim.
    private Border? _aboutOverlay;
    private Panel? _aboutSheet;
    private Border? _aboutCard;
    private Controls.GlassPanel? _aboutGlass;
    private ArtistAboutSheetView? _aboutView;
    private int _aboutSheetEpoch;
    /// <summary>What had the keyboard before the About pop-up opened; it gets it back on close.</summary>
    private IInputElement? _aboutFocusReturn;
    private Border? _queuePopupPanel;
    private Controls.GlassPanel? _queueGlass;
    private MiniPlayerWindow? _miniPlayer;

    /// <summary>How long the window stays minimized or hidden before the trim runs. Internal for tests.</summary>
    internal static TimeSpan BackgroundTrimDelay { get; set; } = TimeSpan.FromSeconds(60);
    private int _backgroundTrimGeneration;
    private bool IsInBackground => !IsVisible || WindowState == WindowState.Minimized;

    /// <summary>
    /// A music player spends hours minimized or in the tray. Meanwhile the artwork cache stays at
    /// its byte budget (128 MB of decoded covers, native memory) with covers of pages that are not
    /// even shown. Once the window has been in the background for <see cref="BackgroundTrimDelay"/>,
    /// the covers no control holds are dropped (<see cref="ArtworkCache.TrimUnheld"/>; what is on
    /// screen stays) and the managed heap is trimmed after it (<see cref="MemoryTrim"/>: a
    /// background collection, then the working set once playback has been idle a while, #139).
    /// Coming back and quick minimize/restore cycles cancel it.
    /// </summary>
    private void ScheduleBackgroundTrim()
    {
        // Behind the mini player the app is still in use (its play button is right there),
        // so only a hidden or minimized window with no mini player lets the working set go.
        MemoryTrim.SetAppInBackground(IsInBackground && _miniPlayer == null);
        var generation = ++_backgroundTrimGeneration;
        if (!IsInBackground) return;
        DispatcherTimer.RunOnce(() =>
        {
            if (generation != _backgroundTrimGeneration || !IsInBackground) return;
            var (count, bytes) = ArtworkCache.TrimUnheld();
            DebugLog.Write("Memory", $"window in the background: dropped {count} covers not on screen ({bytes / 1048576} MB)");
            MemoryTrim.RequestAfterIdle("window in the background");
        }, BackgroundTrimDelay);
    }

    private Action<IReadOnlyList<string>>? _singleInstanceActivationHandler;
    private Action? _detachFileActivation;
    private Action? _detachReopenActivation;

    /// <summary>
    /// A click on the player island's artwork (GitHub #183): the mini player (default, the
    /// behaviour before), the lyrics page (the lyrics button's command) or the lyrics page in
    /// full screen, as Settings → Player → Clicking the artwork picked.
    /// </summary>
    public void HandleIslandArtworkClick(IslandArtworkClick action)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        IslandArtworkClickRouter.Route(action,
            ToggleMiniPlayer,
            () => vm.ToggleLyricsCommand.Execute(null),
            () =>
            {
                // The F11 full screen with the lyrics page up is the immersive lyrics view
                // (UpdateImmersiveLyricsState hides the sidebar); Esc / F11 leaves it.
                vm.ShowLyricsPage();
                if (WindowState != WindowState.FullScreen)
                    ToggleFullScreen();
            });
    }

    /// <summary>
    /// Opens the compact always-on-top mini player (hiding the main window), or closes
    /// it if it's already open. Closing the mini player restores the main window.
    /// Triggered by clicking the album art in the bottom player bar (the default of
    /// Settings → Player → Clicking the artwork) or the island's mini player button.
    /// </summary>
    public void ToggleMiniPlayer()
    {
        if (_miniPlayer != null)
        {
            _miniPlayer.Close(); // Closed handler below restores the main window
            return;
        }

        if (DataContext is not MainWindowViewModel vm) return;
        // Mini Player switched off (Settings › Plugins › Built-in Features): the album-art click
        // and the shortcut open nothing. It can only be switched off from the main window, so
        // there is never an open one to close here.
        if (!vm.Settings.MiniPlayerEnabled) return;

        // macOS: Hide() below on a native-fullscreen window leaves its Space up and empty — a
        // black screen with no menu bar or Dock, only the mini player floating on it. Leave
        // fullscreen first and come back here once the exit transition is over; the main
        // window re-enters fullscreen when the mini player closes (OnMiniPlayerClosed).
        if (OperatingSystem.IsMacOS() && WindowState == WindowState.FullScreen)
        {
            _restoreFullScreenAfterMini = true;
            LeaveMacFullScreenThen(() =>
            {
                if (_miniPlayer == null) ToggleMiniPlayer();
            });
            return;
        }
        if (_leavingMacFullScreen) return; // a second press during the exit transition

        var miniVm = vm.CreateMiniPlayerViewModel();
        _miniPlayer = new MiniPlayerWindow { DataContext = miniVm };
        _miniPlayer.Closed += OnMiniPlayerClosed;

        RestoreMiniPlayerPlacement(_miniPlayer, miniVm, vm.Settings.GetSettings());

        _miniPlayer.Show();
        // Avalonia's Win32 Show() re-shows in the state code last SET, not the current one: a
        // maximize done by Windows (snap, caption double-click, Win+Up) arrives through WM_SIZE
        // and never updates it, so closing the mini player brought the window back un-maximized
        // (Discord, Andre 10-07). Setting the current state records it before Hide().
        WindowState = WindowState;
        Hide();
    }

    /// <summary>
    /// Restores the mini player's last size and position. Falls back to the compact bar
    /// at the top-right of the screen the main window is on — for a first open, and for a
    /// stored position that no longer lands on a connected screen (the mini player has no
    /// title bar and cannot be dragged back from off-screen).
    /// </summary>
    private void RestoreMiniPlayerPlacement(
        MiniPlayerWindow mini, MiniPlayerViewModel miniVm, AppSettings settings)
    {
        var (width, height) = MiniPlayerViewModel.CanonicalSize(MiniPlayerForm.Bar);

        // The form follows the size, so a restored size also restores the layout the user
        // left it in (card, tall, lyrics split, …), not just the dimensions.
        if (settings.MiniPlayerWidth is { } savedW && settings.MiniPlayerHeight is { } savedH
            && double.IsFinite(savedW) && double.IsFinite(savedH))
        {
            width = Math.Clamp(savedW, mini.MinWidth, mini.MaxWidth);
            height = Math.Clamp(savedH, mini.MinHeight, mini.MaxHeight);
        }

        mini.Width = width;
        mini.Height = height;
        miniVm.UpdateFromSize(width, height);

        var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        var scale = screen?.Scaling ?? 1.0;

        // Placement is judged at the size the window will actually show at: a fixed design
        // swaps to its own size on Opened (GitHub #251, see OpeningSize).
        var (openW, openH) = MiniPlayerPlacement.OpeningSize(
            miniVm.IsStyleLocked ? miniVm.Form : null, width, height);

        if (settings.MiniPlayerX is { } savedX && settings.MiniPlayerY is { } savedY
            && double.IsFinite(savedX) && double.IsFinite(savedY))
        {
            var restored = new PixelPoint((int)Math.Round(savedX), (int)Math.Round(savedY));
            if (IsPositionOnAScreen(restored, openW * scale, openH * scale))
            {
                // Pull it fully inside the work area of the screen it lands on (#75): a
                // placement saved half off an edge (or under a taskbar) opens whole.
                var size = MiniPlayerPlacement.ToPixels(openW, openH, scale);
                if (Screens.ScreenFromBounds(new PixelRect(restored, size)) is { } landed)
                    restored = MiniPlayerPlacement.Clamp(restored,
                        MiniPlayerPlacement.ToPixels(openW, openH, landed.Scaling), landed.WorkingArea);
                mini.Position = restored;
                return;
            }
        }

        if (screen == null) return;

        var area = screen.WorkingArea;
        mini.Position = new PixelPoint(
            area.X + area.Width - (int)(openW * scale) - (int)(24 * scale),
            area.Y + (int)(24 * scale));
    }

    private void OnMiniPlayerClosed(object? sender, System.EventArgs e)
    {
        if (sender is MiniPlayerWindow mini)
        {
            mini.Closed -= OnMiniPlayerClosed;
            // One VM per open: release its handlers on the shared player/settings/lyrics.
            (mini.DataContext as MiniPlayerViewModel)?.Dispose();
        }
        _miniPlayer = null;

        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = _stateBeforeMinimized;
        Activate();

        // Opened from fullscreen on macOS (see ToggleMiniPlayer): go back to it, as the
        // Windows build does when Show() restores a hidden fullscreen window.
        if (_restoreFullScreenAfterMini)
        {
            _restoreFullScreenAfterMini = false;
            Dispatcher.UIThread.Post(() =>
            {
                if (_miniPlayer == null && IsVisible && WindowState != WindowState.FullScreen)
                    ToggleFullScreen();
            }, DispatcherPriority.Background);
        }
    }

    /// <summary>Set when the mini player was opened from macOS fullscreen.</summary>
    private bool _restoreFullScreenAfterMini;

    /// <summary>True while <see cref="LeaveMacFullScreenThen"/> waits out the exit transition.</summary>
    private bool _leavingMacFullScreen;

    /// <summary>Long enough for AppKit's exit-fullscreen transition (measured: an orderOut
    /// 300 ms after the request was dropped, 700 ms landed, on an M-series MacBook).</summary>
    private const int MacFullScreenExitMs = 1000;

    /// <summary>
    /// macOS only: a native-fullscreen window has its own Space, and hiding it leaves that
    /// Space on screen, empty and black, with no menu bar or Dock. This leaves fullscreen and
    /// runs <paramref name="then"/> after the transition. An orderOut sent DURING the transition
    /// is dropped: the window stays on screen while Avalonia reports it hidden. Anywhere else,
    /// or when not fullscreen, <paramref name="then"/> runs right away.
    /// </summary>
    private void LeaveMacFullScreenThen(Action then)
    {
        if (!OperatingSystem.IsMacOS() || WindowState != WindowState.FullScreen)
        {
            then();
            return;
        }
        if (_leavingMacFullScreen) return;
        _leavingMacFullScreen = true;
        ToggleFullScreen();
        DispatcherTimer.RunOnce(() =>
        {
            _leavingMacFullScreen = false;
            then();
        }, TimeSpan.FromMilliseconds(MacFullScreenExitMs));
    }

    /// <summary>
    /// macOS only: leaving native fullscreen sometimes leaves the window's render surface at
    /// the fullscreen size. Avalonia lays the page out at the new window size, but the frame
    /// is drawn into the old, larger surface and AppKit scales that down into the window, so
    /// the whole UI sits shrunk (to about 78% on a 1100-wide window) in the top-left corner,
    /// the rest of the window empty, and clicks land on whatever is under the full-size
    /// layout instead of what the user sees (GitHub #248 on Linux reads the same: nothing
    /// responds after F11). It stays that way until the window is resized, so once the exit
    /// transition is over, resize it by one DIP and back: the native resize brings the surface
    /// to the window's size. Seen in about one exit in four from ⌃⌘F on an M-series MacBook.
    /// </summary>
    private void ResyncMacSurfaceAfterFullScreen()
    {
        DispatcherTimer.RunOnce(() =>
        {
            // Only a plain window: a zoomed (Maximized) frame would come out of zoom.
            if (WindowState != WindowState.Normal || !IsVisible) return;
            var width = double.IsFinite(Width) ? Width : ClientSize.Width;
            Width = width + 1;
            Dispatcher.UIThread.Post(() =>
            {
                if (WindowState == WindowState.Normal) Width = width;
            }, DispatcherPriority.Background);
        }, TimeSpan.FromMilliseconds(MacFullScreenExitMs));
    }

    // Parameterless overload kept for the XAML previewer/designer; the app always
    // passes the view model.
    public MainWindow() : this(null) { }

    public MainWindow(MainWindowViewModel? viewModel)
    {
        // Must land before InitializeComponent: bindings that walk
        // $parent[Window].DataContext then resolve on their first evaluation instead
        // of erroring against null (a logged warning per binding, every startup) and
        // re-resolving when the DataContext arrives afterwards.
        if (viewModel is not null)
            DataContext = viewModel;

        InitializeComponent();
        Services.StartupTrace.Mark("mainwindow-xaml-initialized");
        WireTopBarTitleInset();
        // Menus, submenus and tooltips frost in this window's overlay layer while Liquid Glass
        // is on (GitHub #169); other windows' frost in their own popups.
        GlassMenus.SetHost(this, true);
        // Pick Up on Computer: the window coming to the front is when a newer phone queue is offered.
        Activated += (_, _) => (DataContext as MainWindowViewModel)?.HandoffPrompt.Check();

        // Windows 10: Avalonia leaves the native caption white under the dark theme.
        // The handle exists from construction, so this lands before the first paint.
        Win10DarkTitleBar.Apply(this);
        ActualThemeVariantChanged += (_, _) => Win10DarkTitleBar.Apply(this);

        // Initialize the application once the window is fully loaded.
        //
        // The whole body is guarded. This is an async void handler running *inside*
        // StartWithClassicDesktopLifetime, so Program.Main's try never sees anything it
        // throws: a failure here (e.g. a corrupt or locked library.db surfacing as
        // SqliteException out of LoadAsync) went straight to AppDomain.UnhandledException
        // and killed the process behind an already-visible empty window, with no dialog
        // and no recovery. A half-initialized window the user can still quit and report
        // beats a silent death.
        Loaded += async (_, _) =>
        {
            try
            {
                await InitializeOnLoadedAsync();
            }
            catch (Exception ex)
            {
                DebugLog.Write("Startup", ex);
                await ShowStartupFailureAsync(ex);
            }
        };

        WireWindowLevelHandlers();
        // Settings › Appearance › Title Bar: the system bar or the page up to the top edge.
        InitializeTitleBar();
    }

    /// <summary>Shows a non-fatal "couldn't finish starting" notice. Never throws.</summary>
    private static async Task ShowStartupFailureAsync(Exception ex)
    {
        try
        {
            await ConfirmationDialog.ShowAsync(
                Noctis.Localization.Loc.T("Main.StartupFailed") + "\n\n" + ex.Message);
        }
        catch { /* the dialog itself is best effort */ }
    }

    /// <summary>
    /// Applies or removes the Liquid Glass appearance (Settings → Appearance).
    ///
    /// On: the window asks the OS for blur-behind (AcrylicBlur, falling back to
    /// Mica/Blur where unavailable), shows the ExperimentalAcrylicBorder backdrop
    /// tinted with the active theme's surface color, and merges a window-scoped
    /// resource overlay that swaps the structural surface brushes (window/content
    /// background, sidebar) to translucent variants so the blur shows through.
    /// The overlay lives in <b>this window's</b> resources, never the Application's,
    /// so dialog windows and the mini player keep their opaque surfaces.
    ///
    /// Off: the overlay is removed (DynamicResource consumers snap back to the
    /// theme's opaque brushes), the transparency hint is cleared back to its
    /// default, and the backdrop is hidden — restoring the stock rendering.
    ///
    /// Fallback: if the platform grants no transparency (Linux without a
    /// compositor, headless), the material's FallbackColor paints an opaque
    /// theme-colored backdrop, so the translucent surfaces above it stay readable.
    /// </summary>
    private void ApplyLiquidGlass(bool on)
    {
        // Never applies on Linux: AcrylicBlur/Mica don't exist there, Blur is
        // KDE-only, and Avalonia's X11 backend doesn't track compositor changes
        // (AvaloniaUI/Avalonia#3300; #5333 "Transparency effect does not work on
        // Fedora GNOME") — the hint list would degrade to a plain see-through
        // window on most WMs, the exact "window turns transparent" artifact from
        // issue #26. The toggle is hidden in Settings on Linux
        // (IsLiquidGlassSupported); this gate also covers a settings file that
        // already carries LiquidGlassEnabled=true.
        if (OperatingSystem.IsLinux()) on = false;

        // Resolve the active theme's surface colors from Application-level resources
        // (the window-scoped glass overlay never shadows those), so every theme —
        // built-in or custom — keeps its own tint behind the glass.
        var main = on ? ResolveThemeColor("AppMainBackground", Color.Parse("#252525")) : default;
        var sidebar = on ? ResolveThemeColor("AppSidebarBackground", Color.Parse("#141414")) : default;

        // Already on with these colours: a theme switch that kept them, or the switch's own
        // refresh after the accent tint's (11-27: each one swapped the window's overlay out and
        // in, two walks of the whole window, and re-tinted every glass surface for nothing).
        if (on && _liquidGlassActive && _liquidGlassOverlay != null && _liquidGlassTints == (main, sidebar))
        {
            QueueDrawerGlass.Apply(_queuePopupPanel, _queueGlass, glassActive: true);
            return;
        }

        _liquidGlassActive = on;
        _liquidGlassOverlay = null;
        _liquidGlassTints = null;
        // One merged entry of this window's resources; swapping its part is one notification.
        if (_liquidGlassLayer == null)
        {
            _liquidGlassLayer = new ResourceLayer(1);
            Resources.MergedDictionaries.Add(_liquidGlassLayer);
        }

        var acrylic = this.FindControl<ExperimentalAcrylicBorder>("LiquidGlassAcrylic");

        if (!on)
        {
            _liquidGlassLayer[0] = null;
            ClearValue(TransparencyLevelHintProperty);
            if (acrylic != null) acrylic.IsVisible = false;
            // Every GlassPanel (sidebar, Settings sheet, island) drops back to its plain fill.
            AppGlass.Clear();
            QueueDrawerGlass.Apply(_queuePopupPanel, _queueGlass, glassActive: false);
            return;
        }

        // One shared array: a new, equal array on every glass refresh is re-applied by
        // Avalonia, and macOS drops a repeated level to Opaque (see MiniPlayerWindow).
        TransparencyLevelHint = GlassTransparencyLevels;

        if (acrylic != null)
        {
            // Fresh material instance: assigning the Material property is guaranteed
            // to invalidate, and the tint follows the active theme's surface color.
            acrylic.Material = new ExperimentalAcrylicMaterial
            {
                BackgroundSource = AcrylicBackgroundSource.Digger,
                TintColor = main,
                TintOpacity = 0.65,
                MaterialOpacity = 0.35,
                FallbackColor = main,
            };
            acrylic.IsVisible = true;
        }

        // Translucent surface variants. The acrylic tint underneath carries most of
        // the readability: in the content area the window, content-grid and page
        // layers stack (≈73% net) — text always sits on a solid-enough frosted surface.
        // AppSidebarBackground stays the theme's own brush: every right-click menu,
        // flyout and tooltip paints with it, and at 55% they were see-through with no
        // blur behind them (GitHub #81). The sidebar pill frosts via AppGlass instead.
        _liquidGlassOverlay = new ResourceDictionary
        {
            ["AppMainBackground"] = new SolidColorBrush(main, 0.35),
            // The window root paints AppWindowBackgroundBrush (a gradient on some themes);
            // while glass is on it goes translucent with the content surface.
            ["AppWindowBackgroundBrush"] = new SolidColorBrush(main, 0.35),
            // Accent action buttons deliberately keep their solid accent fill: frosting
            // them (2026-08-06) read as washed-out, muddy buttons and was reverted 09-07.
        };
        _liquidGlassLayer[0] = _liquidGlassOverlay;
        _liquidGlassTints = (main, sidebar);

        // In-app frost: GlassPanel hosts (sidebar, Settings sheet, playback island) blur the
        // app content beneath them. Dialog windows are left alone: an AcrylicBlur hint on a
        // borderless transparent window painted the whole owner black on Win32 (09-07).
        AppGlass.Set(true, main, sidebar);
        QueueDrawerGlass.Apply(_queuePopupPanel, _queueGlass, glassActive: true);
    }

    /// <summary>Glass menus and tooltips (GlassMenus) tint their frost at the island's Glass
    /// Opacity, as the island menus did since #104. An application resource: the mini player's,
    /// the dialogs' and plugin windows' menus frost too (GitHub #169), and a window resource only
    /// reached this window's.</summary>
    private static void ApplyGlassMenuTint(double opacity)
    {
        if (Application.Current is { } app)
            app.Resources["GlassMenuTintOpacity"] = Math.Clamp(opacity, 0, 1);
    }

    /// <summary>Card fade/scale plus the glass underlay's own Fade/scale, always together so the
    /// frost and the content it carries are never out of step (see SettingsOverlay in the XAML).</summary>
    private void SetSettingsSheet(bool shown)
    {
        var scale = Avalonia.Media.Transformation.TransformOperations.Parse(shown ? "scale(1)" : "scale(0.96)");
        if (_settingsCard != null)
        {
            _settingsCard.Opacity = shown ? 1 : 0;
            _settingsCard.RenderTransform = scale;
        }
        if (_settingsGlass != null)
        {
            _settingsGlass.Fade = shown ? 1 : 0;
            _settingsGlass.RenderTransform = scale;
        }
    }

    /// <summary>
    /// Settings open, after the overlay went visible (card, frost and scrim still at 0): waits
    /// for the scrim's blurred snapshot of the app (BlurredBackdrop.PrepareAsync — at most its
    /// budget, normally a frame or two), then fades the scrim (unless it is already up) and
    /// plays the sheet's entrance. The snapshot is of AppContentLayer only, so the sheet being
    /// in the tree meanwhile can't end up in it. A close (or another open) in the meantime
    /// wins: this one then does nothing.
    /// </summary>
    private async void RevealSettingsSheet(bool fadeScrim)
    {
        var epoch = ++_settingsSheetEpoch;
        if (_settingsScrim is { HasSnapshot: false } scrim)
            await scrim.PrepareAsync();
        else
            // Reopened during the close fade, the snapshot still up: one frame at 0 first
            // so the transitions animate the settle (as the open always did).
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Render);
        if (epoch != _settingsSheetEpoch || DataContext is not MainWindowViewModel { IsSettingsModalOpen: true })
            return;
        if (fadeScrim) SetSettingsScrim(visible: null, opacity: 1);
        SetSettingsSheet(shown: true);
    }

    /// <summary>Mirrors the Settings overlay's visibility/opacity onto the sibling scrim
    /// (see SettingsScrim in the XAML for why it is not the overlay's Background).</summary>
    private void SetSettingsScrim(bool? visible, double? opacity)
    {
        if (_settingsScrim == null) return;
        if (visible is { } v) _settingsScrim.IsVisible = v;
        if (opacity is { } o) _settingsScrim.Opacity = o;
    }

    /// <summary>
    /// Whether a Settings property change can repaint the app under the sheet, so the scrim's
    /// snapshot is retaken (RefreshSoon). Not the sheet's own state (owner 10-18): moving
    /// between tabs, typing in its search box, and the status / progress / log lines changed
    /// nothing under it, yet each retook the snapshot, and with lyrics moving under it the
    /// frozen background jumped forward at every click or keystroke.
    /// </summary>
    internal static bool RepaintsAppUnderSettings(string? propertyName) =>
        propertyName is not { Length: > 0 } name // "everything changed" (a reset, a load)
        || !name.EndsWith("Progress", StringComparison.Ordinal)
        && !name.EndsWith("Status", StringComparison.Ordinal)
        && !name.EndsWith("StatusText", StringComparison.Ordinal)
        && !name.EndsWith("StatusIsError", StringComparison.Ordinal)
        && !(name.StartsWith("Is", StringComparison.Ordinal)
             && (name.EndsWith("TabSelected", StringComparison.Ordinal) || name.EndsWith("TabVisible", StringComparison.Ordinal)))
        // Disk Usage: its sizes and loading circles live on the sheet alone (12-16).
        && !name.StartsWith("Storage", StringComparison.Ordinal) && !name.StartsWith("IsStorage", StringComparison.Ordinal)
        // Statistics: its figures live on the sheet alone, and a play logged while the tab is
        // shown refreshes them (owner 12-20).
        && !name.StartsWith("Stats", StringComparison.Ordinal)
        && name is not (nameof(SettingsViewModel.TotalPlays) or nameof(SettingsViewModel.TimeListened)
            or nameof(SettingsViewModel.HasPlays) or nameof(SettingsViewModel.LibrarySummary)
            or nameof(SettingsViewModel.AvgTrackLength))
        && name is not (nameof(SettingsViewModel.SelectedSettingsTab) or nameof(SettingsViewModel.SelectedTabTitle)
            or nameof(SettingsViewModel.SelectedTabDescription) or nameof(SettingsViewModel.SearchQuery)
            or nameof(SettingsViewModel.SelectedTabSubTabs) or nameof(SettingsViewModel.SelectedSubTabKey)
            or nameof(SettingsViewModel.IsSubTabStripVisible) or nameof(SettingsViewModel.IsSearchActive)
            or nameof(SettingsViewModel.DevLogText) or nameof(SettingsViewModel.DevLogsCopied));

    /// <summary>Reads a theme surface color from Application resources for the active
    /// theme variant; theme overlays (built-in and custom) win over the base palette.</summary>
    private static Color ResolveThemeColor(string key, Color fallback)
    {
        if (Avalonia.Application.Current is { } app
            && app.TryGetResource(key, app.ActualThemeVariant, out var value)
            && value is ISolidColorBrush brush)
            return brush.Color;
        return fallback;
    }

    private async Task InitializeOnLoadedAsync()
    {
        {
            if (DataContext is MainWindowViewModel vm)
            {
                // Wire up theme switching
                _themeChangedHandler = (_, themeKey) =>
                {
                    if (Avalonia.Application.Current is App app)
                        app.SetTheme(themeKey);
                    // Liquid Glass derives its tints from the theme's surface colors,
                    // so a theme switch while glass is on re-resolves them.
                    if (_liquidGlassActive)
                        ApplyLiquidGlass(true);
                    // A black-and-white cover's accent is white on a dark theme, near black on a light one.
                    if (vm.Settings.AccentFollowsArtwork)
                        ApplyArtworkAccent();
                };
                vm.Settings.ThemeChanged += _themeChangedHandler;

                _accentChangedHandler = (_, hex) =>
                {
                    // While the accent follows the cover, a picker change is stored but the
                    // cover keeps the screen; it shows once playback stops or the toggle goes off.
                    if (vm.Settings.AccentFollowsArtwork && vm.Player.CurrentArtPath != null)
                        return;
                    if (Avalonia.Application.Current is App app)
                        app.SetAccent(hex);
                };
                vm.Settings.AccentChanged += _accentChangedHandler;

                _artworkAccentPlayerHandler = (_, e) =>
                {
                    if (e.PropertyName == nameof(PlayerViewModel.CurrentArtPath))
                        ApplyArtworkAccent();
                    else if (e.PropertyName == nameof(PlayerViewModel.IslandBackgroundOpacity))
                        ApplyGlassMenuTint(vm.Player.IslandBackgroundOpacity);
                };
                vm.Player.PropertyChanged += _artworkAccentPlayerHandler;
                ApplyGlassMenuTint(vm.Player.IslandBackgroundOpacity);
                _artworkAccentSettingsHandler = (_, e) =>
                {
                    if (e.PropertyName == nameof(SettingsViewModel.AccentFollowsArtwork))
                        ApplyArtworkAccent();
                    else if (e.PropertyName == nameof(SettingsViewModel.AccentTrackLinks))
                        ApplyTrackLinkAccent(vm.Settings.AccentTrackLinks);
                    else if (e.PropertyName is nameof(SettingsViewModel.HighlightClickedSong) or nameof(SettingsViewModel.PlayingSongHighlight))
                        ApplySongRowMarks(this, vm.Settings);
                    else if (e.PropertyName == nameof(SettingsViewModel.TintWindowWithAccent))
                        ApplyAccentWindowTint(vm.Settings.TintWindowWithAccent);
                    else if (e.PropertyName == nameof(SettingsViewModel.Borders))
                        (Avalonia.Application.Current as App)?.SetBorders(vm.Settings.Borders);
                };
                vm.Settings.PropertyChanged += _artworkAccentSettingsHandler;
                ApplyTrackLinkAccent(vm.Settings.AccentTrackLinks);
                ApplySongRowMarks(this, vm.Settings);
                ApplyAccentWindowTint(vm.Settings.TintWindowWithAccent);
                (Avalonia.Application.Current as App)?.SetBorders(vm.Settings.Borders);
                _accentWindowTintGlassHandler = (_, _) => RefreshLiquidGlassForAccentTint();
                App.AccentApplied += _accentWindowTintGlassHandler;
                _themeResourcesApplyingHandler = (_, _) => FollowThemeWithLiquidGlass();
                App.ThemeResourcesApplying += _themeResourcesApplyingHandler;

                _liquidGlassChangedHandler = (_, on) => ApplyLiquidGlass(on);
                vm.Settings.LiquidGlassChanged += _liquidGlassChangedHandler;

                // A setting changed from the open sheet (theme, Liquid Glass, accent,
                // language…) repaints the app under it: retake the blurred backdrop right
                // after that renders, so it keeps up with the sheet (owner 10-09). No-op while
                // Settings is closed (no snapshot up), and with the live blur (Liquid Glass
                // off) there is no snapshot to retake. Only for what can repaint the app:
                // see RepaintsAppUnderSettings.
                _settingsBackdropRefreshHandler = (_, e) =>
                {
                    if (SettingChangeRepaintsUnderSheet(e.PropertyName))
                        _settingsScrim?.RefreshSoon();
                };
                vm.Settings.PropertyChanged += _settingsBackdropRefreshHandler;

                // Load settings first so window placement is restored before the
                // rest of init runs (avoids a visible resize jump on startup).
                Services.StartupTrace.Mark("window-loaded-handler");
                await vm.Settings.LoadAsync();
                Services.StartupTrace.Mark("settings-loaded");
                RestoreWindowPlacement(vm.Settings.GetSettings());

                // Control-surface wiring runs BEFORE the library load. None of it needs
                // the library — only vm.Player and the window handle — and it used to sit
                // after InitializeAsync(), so for the whole of a large library's load
                // there was no tray icon, no Windows media-flyout entry, and dead
                // hardware media keys (on Linux the MPRIS bus name wasn't even claimed,
                // so playerctl reported no player at all). With queue-restore on, the
                // user could see a track sitting in the playbar while the media keys
                // did nothing.
                _sidebarWrapper = this.FindControl<Border>("SidebarWrapper");
                _lyricsPanelWrapper = this.FindControl<Border>("LyricsPanelWrapper");
                _contentDockPanel = this.FindControl<DockPanel>("ContentDockPanel");
                _rootPanel = this.FindControl<DockPanel>("RootPanel");
                _settingsOverlay = this.FindControl<Border>("SettingsOverlay");
                _settingsScrim = this.FindControl<Controls.BlurredBackdrop>("SettingsScrim");
                if (_settingsScrim != null)
                {
                    _settingsScrim.Target = this.FindControl<Panel>("AppContentLayer");
                    // Owner 11-14/15 (choppy Settings over the live blur): the scrim stands in for
                    // the live blur once the sheet is up, drawn around the card only, and hides
                    // the app under it; see BlurredBackdrop.TargetHost / Hole.
                    _settingsScrim.TargetHost = this.FindControl<Panel>("AppContentHost");
                    _settingsScrim.Hole = this.FindControl<Controls.GlassPanel>("SettingsGlass");
                    // Owner 11-29: scrolling Settings with a song playing retook the blur ~21 times
                    // a second, a missed frame each; retakes now wait for the scroll to settle.
                    if (this.FindControl<Border>("SettingsCard") is { } card)
                        _settingsScrim.HoldRetakesWhileScrolling(card);
                }
                _settingsGlass = this.FindControl<Controls.GlassPanel>("SettingsGlass");
                _settingsCard = this.FindControl<Border>("SettingsCard");
                InitializeArtistAboutSheet();
                _queuePopupPanel = this.FindControl<Border>("QueuePopupPanel");
                _queueGlass = this.FindControl<Controls.GlassPanel>("QueueGlass");
                QueueDrawerGlass.Apply(_queuePopupPanel, _queueGlass, AppGlass.IsActive);

                InitializeQueuePopupBinding(vm);
                InitializeTaskbarButtons(vm);
                // Discord (jfoifs): a card or drive arriving / leaving, for the drive check.
                if (Helpers.PlatformHelper.IsWindows)
                    _volumeHook = new Helpers.VolumeChangeHook(TryGetPlatformHandle()?.Handle ?? IntPtr.Zero, vm.NotifyVolumesChanged);
                InitializeTrayIcon(vm);
                _trayHost = LinuxTrayHost.TryStart();
                _smtc = new SmtcService(vm.Player, TryGetPlatformHandle()?.Handle ?? IntPtr.Zero);
                _mpris = MprisService.TryStart(vm.Player);
                _resumeWatcher = LinuxResumeWatcher.TryStart(pass => Dispatcher.UIThread.Post(() => RefreshWindowsAfterResume(pass)));
                _macNowPlaying = MacNowPlayingService.TryStart(vm.Player);
                InitializeMacMenuBar(vm);
                Services.StartupTrace.Mark("tray-smtc-mpris-ready");

                // Launched at login with "start minimized to tray" on (encoded in the
                // autostart args, so it needs no async settings load). App already
                // minimized the window and took it off the taskbar before it was
                // realized; settle it into the tray, or back onto the taskbar when there
                // is no tray to get it back from.
                if (App.StartMinimizedAtLogin)
                    _ = SettleStartMinimizedAsync();

                // Owner 12-08: the rail in the player bar's colours, on every theme; the idle
                // "Nothing playing" pill in readable colours too. Before the library load, not
                // after it: both show from the first frame, and the pill (its setting loads first
                // thing in InitializeAsync) read in the theme's uncorrected colours until the
                // load finished (12-13, a test that read its surface early found none).
                InitializeSidebarSurface(vm);

                await vm.InitializeAsync();
                Services.StartupTrace.Mark("initialize-async-done");
                Services.StartupTrace.Flush();

                // View-mode corner icons bind to TopBar.IsCoverFlowMode directly (09-13);
                // nothing to toggle by name any more.

                // Queue row position numbers: rows are virtualized and recycled, so
                // there is no per-item index to bind — stamp the 1-based position (and,
                // GitHub #134, the played / playing state) when a container is prepared
                // and re-stamp the visible rows whenever the rows change.
                var queueList = this.FindControl<ListBox>("QueuePopupListBox");
                if (queueList != null)
                {
                    // GitHub #85: the row selection is keyed by index, so it is re-mapped on
                    // every queue change and re-applied to recycled containers as they prepare.
                    var queueSelection = _queueSelection = new QueueRowSelection<Track>(vm.Player.QueueRows);
                    queueList.ContainerPrepared += (_, e) =>
                    {
                        QueuePanelRows.Stamp(queueList, e.Container, e.Index, vm.Player);
                        e.Container.Classes.Set(QueueSelectedClass, queueSelection.Contains(e.Index));
                    };
                    var queueRowsSyncPending = false;
                    vm.Player.QueueRows.CollectionChanged += (_, e) =>
                    {
                        queueSelection.Apply(e);
                        // One re-stamp per burst: a block remove / move raises an event per row (audit U03).
                        if (queueRowsSyncPending) return;
                        queueRowsSyncPending = true;
                        Dispatcher.UIThread.Post(() =>
                        {
                            queueRowsSyncPending = false;
                            QueuePanelRows.StampRealized(queueList, vm.Player);
                            SyncQueueSelectionVisuals(queueList);
                        }, DispatcherPriority.Loaded);
                    };
                }
                _mainVmPropertyChangedHandler = (s, e) =>
                {
                    var mainVm2 = (MainWindowViewModel)s!;
                    // The lyrics side panel: shown / hidden, width, the page's room (MainWindow.LyricsPanel.cs).
                    OnLyricsPanelPropertyChanged(mainVm2, e);
                    if (e.PropertyName == nameof(MainWindowViewModel.IsLyricsViewActive))
                    {
                        if (_contentDockPanel != null)
                        {
                            var lyricsActive = mainVm2.IsLyricsViewActive;
                            Grid.SetRow(_contentDockPanel, lyricsActive ? 0 : 1);
                            Grid.SetRowSpan(_contentDockPanel, lyricsActive ? 2 : 1);
                        }
                        // Fullscreen lyrics hide the sidebar; leaving the page restores
                        // it even windowed, since nothing else would bring it back.
                        UpdateImmersiveLyricsState();
                    }
                    if (e.PropertyName == nameof(MainWindowViewModel.IsSettingsModalOpen))
                    {
                        if (mainVm2.IsSettingsModalOpen)
                        {
                            EnsureSettingsViewLoaded();
                            // Builds the pages not visited yet in small idle slices while it is open.
                            (this.FindControl<ContentControl>("SettingsViewHost")?.Content as SettingsView)?.OnSheetOpened();
                        }
                        else
                        {
                            // A few minutes closed, the pages its visits built go back to their start-up state.
                            (this.FindControl<ContentControl>("SettingsViewHost")?.Content as SettingsView)?.OnSheetClosed();
                        }

                        if (_settingsOverlay != null && _settingsCard != null)
                        {
                            if (mainVm2.IsSettingsModalOpen)
                            {
                                // The scrim leaves the Settings frost alone (the About pop-up may
                                // have had it last).
                                if (_settingsScrim != null) _settingsScrim.Hole = _settingsGlass;
                                if (mainVm2.SkipNextSettingsOpenAnimation)
                                {
                                    // Stats back-arrow reopen: the page underneath was just
                                    // swapped back, so the dark backdrop must reach full
                                    // strength in the same frame (a backdrop fade would flash
                                    // the restored section undimmed). The card itself still
                                    // plays the normal fade/scale entrance on top of it.
                                    mainVm2.SkipNextSettingsOpenAnimation = false;
                                    var scrimTransitions = _settingsScrim?.Transitions;
                                    if (_settingsScrim != null) _settingsScrim.Transitions = null;
                                    SetSettingsScrim(visible: true, opacity: 1);
                                    _settingsOverlay.IsVisible = true;
                                    Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                                    {
                                        if (_settingsScrim != null) _settingsScrim.Transitions = scrimTransitions;
                                    }, Avalonia.Threading.DispatcherPriority.Render);
                                    // The blur cross-fades in under the dim when it lands.
                                    RevealSettingsSheet(fadeScrim: false);
                                }
                                else
                                {
                                    // Backdrop fades in while the card scales up, once the
                                    // blurred snapshot is ready (see RevealSettingsSheet).
                                    _settingsOverlay.IsVisible = true;
                                    SetSettingsScrim(visible: true, opacity: null);
                                    RevealSettingsSheet(fadeScrim: true);
                                }
                            }
                            else
                            {
                                // Mirror of the open animation, then drop the overlay out
                                // of the tree once the 140ms transitions have played.
                                var closeEpoch = ++_settingsSheetEpoch;
                                SetSettingsScrim(visible: null, opacity: 0);
                                SetSettingsSheet(shown: false);
                                Avalonia.Threading.DispatcherTimer.RunOnce(() =>
                                {
                                    // Not when reopened (and maybe closed again) since: the
                                    // latest close hides it, with its own snapshot still up.
                                    if (_settingsOverlay != null && closeEpoch == _settingsSheetEpoch &&
                                        DataContext is MainWindowViewModel m && !m.IsSettingsModalOpen)
                                    {
                                        _settingsOverlay.IsVisible = false;
                                        // The card's frost holds a GPU copy of the page under it
                                        // until let go; the next open takes a new one.
                                        _settingsGlass?.ReleaseBackdropCopy();
                                        // Not from under an About pop-up opened meanwhile.
                                        if (!m.IsArtistAboutOpen)
                                        {
                                            SetSettingsScrim(visible: false, opacity: null);
                                            _settingsScrim?.Release();
                                        }
                                    }
                                }, TimeSpan.FromMilliseconds(150));
                            }
                        }
                    }
                    if (e.PropertyName == nameof(MainWindowViewModel.ArtistAboutPage))
                        OnArtistAboutPageChanged(mainVm2);
                    if (e.PropertyName == nameof(MainWindowViewModel.IsSidebarHidden))
                    {
                        // Un-hiding restores the pinned layout when "Keep sidebar expanded" is on.
                        var pinned = !mainVm2.IsSidebarHidden && mainVm2.Settings.SidebarAlwaysExpanded;
                        _sidebarPeek?.SyncHidden();
                        _sidebarGrip?.Sync();
                        if (!mainVm2.IsSidebarHidden)
                            mainVm2.Sidebar.IsExpanded = pinned; // a peek may have left it expanded
                        var railWidth = mainVm2.IsSidebarHidden ? 0
                            : pinned ? SidebarOpenWidth(mainVm2) : SidebarEdgePeek.RailWidth;
                        if (_sidebarWrapper != null)
                        {
                            if (_sidebarMotion != null) _sidebarMotion.Snap(railWidth);
                            else _sidebarWrapper.Width = railWidth;
                            _sidebarWrapper.Background = null;
                            _sidebarWrapper.IsVisible = !mainVm2.IsSidebarHidden;
                        }
                        // Drops an in-flight pin slide too.
                        if (_rootPanel != null)
                            SidebarMotion.PlacePage(_rootPanel, mainVm2.IsSidebarHidden ? 0 : railWidth + SidebarPageInset);
                    }
                };
                vm.PropertyChanged += _mainVmPropertyChangedHandler;
                // GitHub #252: the handler above is wired only after InitializeAsync, so a click
                // on Settings while the library was still loading set the flag with nobody
                // listening. The sheet never showed, and since the flag stayed true no later
                // click or Ctrl+, changed it again: Settings was dead until a restart. Catch up.
                if (vm.IsSettingsModalOpen)
                    _mainVmPropertyChangedHandler(vm, new System.ComponentModel.PropertyChangedEventArgs(nameof(MainWindowViewModel.IsSettingsModalOpen)));
                // Discord 12-08: the lyrics panel's place, edge grip and a kept-open panel restored
                // at start (the same catch-up: it may have opened during InitializeAsync).
                InitializeLyricsPanelLayout(vm);

                // 12-13: the "Playing Next" pill rides above a page's selection bar.
                InitializeToastLane(vm);

                // Sidebar hover expand/collapse
                if (_sidebarWrapper != null)
                {
                    _sidebarMotion = new SidebarMotion(_sidebarWrapper, SidebarPane);
                    _sidebarWrapper.PropertyChanged += (_, e) =>
                    {
                        if (e.Property == Border.IsPointerOverProperty && !vm.IsSidebarHidden
                            && !vm.Settings.SidebarAlwaysExpanded)
                        {
                            // Honor the "Hover to expand sidebar" preference: when disabled the
                            // rail stays icon-only and never expands (no slide animation).
                            // While "Keep sidebar expanded" is on the pin handler owns the
                            // layout and hovering must not touch it.
                            // The expanded rail slides OVER the page (it is overlaid, ZIndex 10).
                            // It used to also translate the page 160 px right, which pushed the
                            // page's right edge off-screen while hovering: the Albums grid's last
                            // column and the top-right buttons were cut off (live check 11-23).
                            // Owner 11-26 (choppy): it opened the moment the pointer crossed the
                            // rail and shut the moment it left, so passing over it or jitter on
                            // its edge started and reversed the slide. A short intent delay each
                            // way; the latest pointer state wins.
                            var want = _sidebarWrapper.IsPointerOver && vm.Settings.SidebarHoverExpand;
                            var hoverEpoch = ++_sidebarHoverEpoch;
                            Avalonia.Threading.DispatcherTimer.RunOnce(() =>
                            {
                                if (hoverEpoch != _sidebarHoverEpoch || _sidebarWrapper == null
                                    || vm.IsSidebarHidden || vm.Settings.SidebarAlwaysExpanded) return;
                                MoveSidebar(vm, _sidebarWrapper.IsPointerOver && vm.Settings.SidebarHoverExpand,
                                    overPage: true);
                            }, want ? SidebarMotion.HoverOpenDelay : SidebarMotion.HoverCloseDelay);
                        }
                    };

                    // Pin/unpin immediately when the setting flips (and on startup once the
                    // persisted value lands) — no pointer event will fire to do it for us.
                    // Unlike the transient hover slide (the rail over the page), pinning
                    // reflows the content into the remaining width via a real left margin.
                    // Discord (Luwi 11-25): drag the rail's right edge to pin / unpin it.
                    if (this.FindControl<Border>("SidebarResizeGrip") is { } grip)
                    {
                        // Discord 11-27: and to resize the expanded sidebar, live, saved on release.
                        _sidebarGrip = new SidebarResizeGrip(grip,
                            () => vm.IsSidebarHidden,
                            () => vm.Settings.SidebarAlwaysExpanded,
                            pinned => !vm.IsSidebarHidden && vm.Settings.TrySetSidebarPinned(pinned),
                            () => vm.Settings.SidebarExpandedWidth,
                            width =>
                            {
                                // Follows the pointer directly: no animation to lag behind it.
                                _sidebarMotion?.Snap(width);
                                if (_rootPanel != null) SidebarMotion.PlacePage(_rootPanel, width + SidebarPageInset);
                            },
                            width => vm.Settings.SetSidebarExpandedWidth(width));
                        _sidebarGrip.Sync();
                    }

                    _sidebarAlwaysExpandedHandler = (_, pinned) =>
                    {
                        _sidebarGrip?.Sync();
                        if (_sidebarWrapper == null || vm.IsSidebarHidden) return;
                        var expanded = pinned
                                       || (_sidebarWrapper.IsPointerOver
                                           && vm.Settings.SidebarHoverExpand);
                        ++_sidebarHoverEpoch; // a pending hover move must not undo this
                        var pageLeft = (pinned ? SidebarOpenWidth(vm) : SidebarEdgePeek.RailWidth) + SidebarPageInset;
                        // Owner 12-17: the saved state restored at start-up (the settings load, or
                        // this catch-up call) lands at once; only a toggle afterwards moves.
                        if (_sidebarRestoring || !vm.Settings.IsSettingsLoaded)
                        {
                            RestoreSidebar(vm, expanded, overPage: !pinned);
                            if (_rootPanel != null) SidebarMotion.PlacePage(_rootPanel, pageLeft);
                            return;
                        }
                        MoveSidebar(vm, expanded, overPage: !pinned);
                        // The page takes its new margin in one layout and slides there with
                        // the rail's edge (render transform), instead of jumping at once.
                        if (_rootPanel != null)
                            SidebarMotion.SlidePage(_rootPanel, pageLeft);
                    };
                    vm.Settings.SidebarAlwaysExpandedChanged += _sidebarAlwaysExpandedHandler;

                    // GitHub #171: a hidden sidebar (fullscreen lyrics) peeks in from the left edge.
                    if (this.FindControl<Border>("SidebarRevealEdge") is { } revealEdge)
                    {
                        _sidebarPeek = new SidebarEdgePeek(revealEdge, _sidebarWrapper,
                            () => vm.IsSidebarHidden,
                            () => vm.Settings.SidebarHoverExpand,
                            () => vm.Settings.SidebarAlwaysExpanded,
                            expanded =>
                            {
                                vm.Sidebar.IsExpanded = expanded;
                                // The peeking rail always slides over the page: the same opaque
                                // backing as the hover-expanded rail when it is wide.
                                _sidebarWrapper.Background = expanded ? SidebarOverPageBacking(vm) : null;
                            })
                        {
                            // A short grace before tucking away, so overshooting the rail by a
                            // few pixels does not snap it shut (GitHub #233 auto-hide).
                            CloseDelay = TimeSpan.FromMilliseconds(300),
                            Motion = _sidebarMotion,
                            ExpandedWidthSource = () => SidebarOpenWidth(vm),
                        };
                        _sidebarPeek.SyncHidden();
                    }
                    // GitHub #233: "Hide sidebar until hover" hides the sidebar the way fullscreen
                    // lyrics do (the edge strip above brings it back), on every page.
                    _sidebarAutoHideHandler = (_, e) =>
                    {
                        if (e.PropertyName == nameof(SettingsViewModel.SidebarAutoHide))
                            UpdateImmersiveLyricsState();
                        else if (e.PropertyName == nameof(SettingsViewModel.SidebarExpandedWidth))
                            ApplySidebarWidth(vm);
                    };
                    vm.Settings.PropertyChanged += _sidebarAutoHideHandler;
                    // Discord (Mapletic 12-05) "Sidebar gap": a window state restored during
                    // start-up (a window closed maximized) runs UpdateImmersiveLyricsState from
                    // the WindowState observer, after the settings load and before the handler
                    // above listens. The flag was then already set here, nothing laid the hidden
                    // sidebar out, and the edge strip later tucked the visible rail away while
                    // the page kept the rail's margin. Lay it out now (same catch-up as #252).
                    var hiddenBeforeWiring = vm.IsSidebarHidden;
                    UpdateImmersiveLyricsState();
                    if (hiddenBeforeWiring && vm.IsSidebarHidden)
                        _mainVmPropertyChangedHandler(vm, new System.ComponentModel.PropertyChangedEventArgs(nameof(MainWindowViewModel.IsSidebarHidden)));
                    // The settings load may have finished before this subscription existed,
                    // so apply the current value once now (idempotent, without a motion).
                    _sidebarRestoring = true;
                    try { _sidebarAlwaysExpandedHandler(vm.Settings, vm.Settings.SidebarAlwaysExpanded); }
                    finally { _sidebarRestoring = false; }
                }

            }
        }
    }

    /// <summary>
    /// Expand or collapse the shown rail with <see cref="SidebarMotion"/>. Expanding lays the
    /// labels out first and the growing rail uncovers them; collapsing keeps them (and the
    /// backing under them) until the rail is narrow, so the icons never jump to the middle of
    /// a still-wide rail. <paramref name="overPage"/>: the rail covers the page (not pinned).
    /// </summary>
    private void MoveSidebar(MainWindowViewModel vm, bool expanded, bool overPage)
    {
        if (_sidebarWrapper is not { } rail || _sidebarMotion == null) return;
        if (expanded)
        {
            rail.Background = overPage ? SidebarOverPageBacking(vm) : null;
            vm.Sidebar.IsExpanded = true;
            _sidebarMotion.MoveTo(SidebarOpenWidth(vm));
            return;
        }
        if (vm.Sidebar.IsExpanded) rail.Background = SidebarOverPageBacking(vm);
        _sidebarMotion.MoveTo(SidebarEdgePeek.RailWidth, () =>
        {
            rail.Background = null;
            vm.Sidebar.IsExpanded = false;
        });
    }

    /// <summary>The state <see cref="MoveSidebar"/> ends in, at once (start-up restore).</summary>
    private void RestoreSidebar(MainWindowViewModel vm, bool expanded, bool overPage)
    {
        if (_sidebarWrapper is not { } rail || _sidebarMotion == null) return;
        vm.Sidebar.IsExpanded = expanded;
        rail.Background = expanded && overPage ? SidebarOverPageBacking(vm) : null;
        _sidebarMotion.Snap(expanded ? SidebarOpenWidth(vm) : SidebarEdgePeek.RailWidth);
    }

    /// <summary>The page's left margin past the rail's width: the rail's 8 px margin and the
    /// 8 px gap the resize grip fills.</summary>
    private const double SidebarPageInset = Noctis.Views.SidebarResizeGrip.RailLeft + 8;

    /// <summary>The width the sidebar opens to: a drag's live width, else the saved one
    /// (Discord 11-27), for pin, hover expand and the hidden sidebar's peek alike.</summary>
    private double SidebarOpenWidth(MainWindowViewModel vm) =>
        _sidebarGrip?.ExpandedWidth ?? SidebarWidthMetrics.Clamp(vm.Settings.SidebarExpandedWidth);

    /// <summary>The saved width changed (a drag's release on the sidebar's edge, a
    /// settings reset): an open sidebar moves to it on the sidebar's curve, and a pinned one
    /// takes the page along. The rail keeps its width; it opens at the new one next time.</summary>
    private void ApplySidebarWidth(MainWindowViewModel vm)
    {
        _sidebarGrip?.Sync();
        if (_sidebarWrapper == null || _sidebarMotion == null || vm.IsSidebarHidden
            || _sidebarGrip?.IsDragging == true) return;
        var pinned = vm.Settings.SidebarAlwaysExpanded;
        // Not a rail, nor one closing (its labels stay up until it is narrow).
        if (!pinned && !(vm.Sidebar.IsExpanded && _sidebarMotion.TargetWidth > SidebarEdgePeek.RailWidth)) return;
        var width = SidebarOpenWidth(vm);
        if (!vm.Settings.IsSettingsLoaded)
        {
            RestoreSidebar(vm, expanded: true, overPage: !pinned);
            if (pinned && _rootPanel != null) SidebarMotion.PlacePage(_rootPanel, width + SidebarPageInset);
            return;
        }
        MoveSidebar(vm, expanded: true, overPage: !pinned);
        if (pinned && _rootPanel != null)
            SidebarMotion.SlidePage(_rootPanel, width + SidebarPageInset);
    }

    /// <summary>
    /// The hover-expanded rail covers the page's left edge; nothing of the page may show
    /// through behind the rail's labels. Without Liquid Glass an opaque copy of the rail's
    /// colour goes under it (MainWindow.SidebarSurface.cs); with Liquid Glass the frost is
    /// meant to show the page, so nothing is added.
    /// </summary>
    private IBrush? SidebarOverPageBacking(MainWindowViewModel vm)
    {
        if (vm.Settings.LiquidGlassEnabled) return null;
        if (SidebarSurfaceColor is { } rail) return new SolidColorBrush(rail);
        return this.TryFindResource("IslandBackground", ActualThemeVariant, out var r) && r is ISolidColorBrush b
            ? new SolidColorBrush(Color.FromRgb(b.Color.R, b.Color.G, b.Color.B))
            : null;
    }

    /// <summary>
    /// Builds the Settings page the first time the modal opens. It is ~3,000 lines of
    /// XAML and used to be instantiated inline in MainWindow.axaml, which put all of that
    /// inside MainWindow's InitializeComponent — measured as the largest single block of
    /// the launch path, paid on every start whether or not the user opens Settings.
    /// Idempotent; cheap enough to call on every open.
    /// </summary>
    /// <summary>
    /// Builds the lyrics side panel the first time it opens. Same reasoning as
    /// <see cref="EnsureSettingsViewLoaded"/>: the view was instantiated inline in
    /// MainWindow.axaml, so its whole karaoke layout was templated inside
    /// InitializeComponent on every launch although the panel starts closed.
    /// Idempotent.
    /// </summary>
    internal void EnsureLyricsPanelLoaded(MainWindowViewModel vm)
    {
        var host = this.FindControl<ContentControl>("LyricsPanelHost");
        if (host is null || host.Content is not null) return;

        var view = new LyricsPanelView { DataContext = vm.Lyrics };
        // Discord 12-08: its lines follow the panel's dragged width; the plain background setting.
        view.FollowPanelWidth();
        view.SetPlainBackground(vm.Settings.LyricsPanelPlainBackground);
        host.Content = view;
    }

    private LyricsPanelView? GetLyricsPanelView() =>
        this.FindControl<ContentControl>("LyricsPanelHost")?.Content as LyricsPanelView;

    internal void EnsureSettingsViewLoaded()
    {
        var host = this.FindControl<ContentControl>("SettingsViewHost");
        if (host is null || host.Content is not null) return;

        _settingsBuildAhead?.Stop(); // opened before the next view was built ahead: built now
        var settingsVm = (DataContext as MainWindowViewModel)?.Settings;
        var view = SettingsViewForSheet(settingsVm is null ? null : SettingsLocator?.Build(settingsVm));
        WireSettingsView(view);
        host.Content = view;
    }

    /// <summary>
    /// The Settings view asked to be let go (closed for a few minutes, see SettingsView.Release):
    /// it leaves the sheet, and with it what its page visits built (styles, templates, composition
    /// visuals of every page). The view locator's cache holds the sheet's view too and forgets it,
    /// or it would live on. The next view is built ahead at idle, as at start-up, and joins the
    /// sheet when it next opens (EnsureSettingsViewLoaded). False when the sheet holds no view or
    /// shows it.
    /// </summary>
    internal bool ReleaseSettingsView()
    {
        var host = this.FindControl<ContentControl>("SettingsViewHost");
        if (host?.Content is not SettingsView old || old.IsEffectivelyVisible) return false;
        old.CardSizeRequested -= SizeSettingsCard;
        old.ReleaseRequested -= OnSettingsViewReleaseRequested;
        old.IsQuietMoment = null;
        old.StopReleaseTimer();
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        host.Content = null;
        DebugLog.Write("Settings",
            $"view let go in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms");
        if ((DataContext as MainWindowViewModel)?.Settings is { } settingsVm && SettingsLocator is { } locator)
        {
            locator.Forget(settingsVm.GetType());
            ScheduleSettingsBuildAhead(host, locator, settingsVm);
        }
        // An idle app runs no full collection on its own: the old view sat in the heap for
        // minutes (measured 12-01: private bytes unchanged 4 min after, -112 MB after a full
        // collection). The idle trim collects it, and compacts only where no one can hear it.
        MemoryTrim.RequestCompactAfterIdle("Settings released");
        // GitHub #286: the layers and textures the sheet's pages drew stay in Skia's GPU cache
        // (measured 12-14: 43 MB of cache, and 28 MB of private memory behind its atlases).
        // GpuCacheTrim frees them once that trim's collection has dropped the old view.
        return true;
    }

    private void OnSettingsViewReleaseRequested(object? sender, EventArgs e) => ReleaseSettingsView();

    private Avalonia.Threading.DispatcherTimer? _settingsBuildAhead;

    /// <summary>The view locator that holds the sheet's Settings view (the app's; tests give their own).</summary>
    private Controls.CachedViewLocator? SettingsLocator => SettingsLocatorForTests ?? App.CachedLocator;

    internal Controls.CachedViewLocator? SettingsLocatorForTests { get; set; }

    /// <summary>How soon after the release the next view is first tried (then every
    /// <see cref="SettingsView.ReleaseRetry"/>). Internal for tests.</summary>
    internal static TimeSpan SettingsBuildAheadDelay = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The next Settings view, built ahead as at start-up, at a moment nobody can see its
    /// construction (one block of the UI thread, the size of the view's XAML): under the same rule
    /// as the release (<see cref="IsQuietMomentNow"/>), looking again every 30 s. Opening Settings
    /// before then builds it on the open, as a first open of a session does.
    /// </summary>
    private void ScheduleSettingsBuildAhead(ContentControl host, Controls.CachedViewLocator locator, SettingsViewModel settingsVm)
    {
        _settingsBuildAhead?.Stop();
        var timer = new Avalonia.Threading.DispatcherTimer(Avalonia.Threading.DispatcherPriority.Background) { Interval = SettingsBuildAheadDelay };
        timer.Tick += (_, _) =>
        {
            if (host.Content is not null) { timer.Stop(); return; }
            if (!IsQuietMomentNow()) { timer.Interval = SettingsView.ReleaseRetry; return; }
            timer.Stop();
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            locator.Build(settingsVm);
            DebugLog.Write("Settings",
                $"next view built ahead in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:0} ms");
        };
        _settingsBuildAhead = timer;
        timer.Start();
    }

    private void WireSettingsView(SettingsView view)
    {
        view.Background = Avalonia.Media.Brushes.Transparent;
        view.CardSizeRequested += SizeSettingsCard;
        view.ReleaseRequested += OnSettingsViewReleaseRequested;
        view.IsQuietMoment = IsQuietMomentNow;
    }

    private long _lastInputTicks = Environment.TickCount64;

    /// <summary>Test seam: what <see cref="IsQuietMomentNow"/> reads (null: the window's own state).</summary>
    internal Func<QuietMoment.State>? QuietStateForTests { get; set; }

    /// <summary>Now is a moment a short block of the UI thread cannot be seen (<see cref="QuietMoment"/>).</summary>
    internal bool IsQuietMomentNow() => QuietMoment.IsQuiet(QuietStateForTests?.Invoke() ?? CurrentQuietState());

    private QuietMoment.State CurrentQuietState()
    {
        var vm = DataContext as MainWindowViewModel;
        var view = vm?.CurrentView;
        var videoPlaying = false;
        if (!IsInBackground)
            foreach (var video in this.GetVisualDescendants().OfType<Controls.VideoBackdrop>())
                if (video.IsActive && !video.IsPaused && video.IsEffectivelyVisible) { videoPlaying = true; break; }
        return new QuietMoment.State(
            WindowHidden: IsInBackground,
            SinceInput: TimeSpan.FromMilliseconds(Environment.TickCount64 - _lastInputTicks),
            Playing: vm?.Player.IsPlaying == true,
            LyricsOnScreen: view is LyricsViewModel || vm?.IsLyricsPanelShown == true,
            MiniPlayerLyricsOnScreen: _miniPlayer is { IsVisible: true, DataContext: MiniPlayerViewModel { IsLyricsForm: true } },
            CoverFlowOnScreen: vm?.TopBar.IsCoverFlowMode == true || view is CoverFlowViewModel,
            VisualizerOnScreen: view is VisualizerViewModel,
            VideoPlaying: videoPlaying);
    }

    private void NoteInput(object? sender, RoutedEventArgs e) => _lastInputTicks = Environment.TickCount64;

    /// <summary>
    /// The sheet's Settings view: the one the startup warm-up built ahead (MainWindowViewModel posts
    /// CachedLocator.Build for Settings) when it is free, so its construction stays off the first
    /// open's click without a second Settings tree living next to the sheet's (8.6 MB managed and
    /// ~10 MB private, measured 11-29). Internal for tests.
    /// </summary>
    internal static SettingsView SettingsViewForSheet(Control? prebuilt) =>
        prebuilt is SettingsView { Parent: null } free ? free : new SettingsView();

    /// <summary>The Settings card's own MaxWidth/MaxHeight (MainWindow.axaml), read on first use.</summary>
    private Avalonia.Size? _settingsCardSize;

    /// <summary>
    /// <see cref="SettingsView.CardSizeRequested"/>: the card and its frost grow so the Settings
    /// view inside gets <paramref name="content"/> (a plugin's own view open in place of its page),
    /// never below their own size; null puts them back. The window still caps them (they stretch
    /// within the overlay's margin), and their MaxWidth/MaxHeight transitions make it a glide.
    /// </summary>
    internal void SizeSettingsCard(Avalonia.Size? content)
    {
        var card = _settingsCard ?? this.FindControl<Border>("SettingsCard");
        if (card is null) return;
        var normal = _settingsCardSize ??= new Avalonia.Size(card.MaxWidth, card.MaxHeight);
        var border = card.BorderThickness;
        var width = content is { } c ? Math.Max(normal.Width, Math.Ceiling(c.Width + border.Left + border.Right)) : normal.Width;
        var height = content is { } d ? Math.Max(normal.Height, Math.Ceiling(d.Height + border.Top + border.Bottom)) : normal.Height;
        foreach (var box in new Control?[] { card, _settingsGlass ?? this.FindControl<Controls.GlassPanel>("SettingsGlass") })
        {
            if (box is null) continue;
            box.MaxWidth = width;
            box.MaxHeight = height;
        }
    }

    private void WireWindowLevelHandlers()
    {
        // Close queue popup on outside click (tunnel so it fires before button commands)
        AddHandler(PointerPressedEvent, OnGlobalPointerPressed, RoutingStrategies.Tunnel);

        // Last pointer or key input, for QuietMoment (the Settings view is let go only when
        // nobody touched the app for a while).
        foreach (var routed in new RoutedEvent[] { PointerMovedEvent, PointerPressedEvent, PointerWheelChangedEvent, KeyDownEvent })
            AddHandler(routed, NoteInput, RoutingStrategies.Tunnel, handledEventsToo: true);

        // Space = play/pause has to beat whatever currently holds focus. Avalonia's
        // Button treats Space as its keyboard "click" and marks KeyDown handled, so the
        // bubbling handler below never saw the key once the user had clicked anything:
        // click a lyric line to seek and Space re-seeked to it, click the fullscreen
        // toggle and Space toggled fullscreen again. Tunnel it, same reasoning as the
        // queue-popup handler above.
        // Every rebindable shortcut goes through the same tunnel pair, resolved against
        // ShortcutService so Settings › Shortcuts can change any of them at runtime.
        AddHandler(KeyDownEvent, OnGlobalShortcutKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnGlobalShortcutKeyUp, RoutingStrategies.Tunnel);
        // Queue-row keys (GitHub #85). Tunnel at the window. A page's WindowKeyForwarder is
        // added later and so runs first (newest first); it stands aside through
        // IsOverlayCapturingKeys, so Ctrl+A / Escape inside the queue don't hit the page.
        AddHandler(KeyDownEvent, OnQueueKeyDown, RoutingStrategies.Tunnel);
        // GitHub #207: a click anywhere in the queue panel (its header too) makes it the
        // keyboard target, and a click on the island keeps it so; focus alone did not.
        _queueKeys = new QueueKeyFocus(this, () => _queuePopupPanel,
            () => this.FindControl<ContentControl>("PageHost"),
            v => v.FindAncestorOfType<PlaybackBarView>(includeSelf: true) != null);

        // Volume control via mouse wheel and keyboard
        KeyDown += OnWindowKeyDown;

        // Drag-drop handlers are registered in OnLoaded (after visual tree is ready).

        Closing += OnMainWindowClosing;
        Closed += OnWindowClosed;

        // A second launch (taskbar/pinned icon while we sit in the tray) signals
        // the single-instance pipe — surface this window, and play any files
        // that launch was asked to open ("Open with Noctis" while running).
        _singleInstanceActivationHandler = files => Dispatcher.UIThread.Post(() =>
        {
            ShowFromTray();
            if (files.Count > 0 && DataContext is MainWindowViewModel vm)
                vm.OpenExternalFiles(files);
        });
        Helpers.SingleInstanceGuard.ActivationRequested += _singleInstanceActivationHandler;

        // macOS delivers "Open With Noctis", Finder double-clicks and Dock-icon drops as
        // an open-documents event instead (see FileActivation) — at a cold launch too,
        // once the run loop starts, which is before InitializeAsync has restored the queue.
        _detachFileActivation = Helpers.FileActivation.Subscribe(
            Application.Current?.TryGetFeature<IActivatableLifetime>(),
            files => Dispatcher.UIThread.Post(() =>
            {
                ShowFromTray();
                if (DataContext is MainWindowViewModel vm)
                    vm.OpenExternalFilesWhenReady(files);
            }));

        // macOS: a Dock-icon click or relaunch only sends the running app a reopen, so a
        // window hidden into the menu-bar tray (close/minimize to tray, start minimized)
        // had no way back but the status item. With the mini player up there is a visible
        // window, and AppKit's convention then is to just activate — leave it.
        _detachReopenActivation = Helpers.FileActivation.SubscribeReopen(
            Application.Current?.TryGetFeature<IActivatableLifetime>(),
            () => Dispatcher.UIThread.Post(() =>
            {
                if (_miniPlayer == null)
                    ShowFromTray();
            }));

        // Minimize-to-tray: hide the window when it minimizes and the setting is on.
        // Every WindowState change also re-evaluates the fullscreen-lyrics sidebar
        // rule here — F11, Escape and WM-initiated transitions all funnel through
        // this one observer.
        // GitHub #289: the window's own buttons while it is full screen (Windows and Linux; macOS
        // full screen keeps its title bar at the top edge).
        if (!OperatingSystem.IsMacOS()
            && this.FindControl<Border>("FullScreenRevealEdge") is { } fullScreenEdge
            && this.FindControl<Border>("FullScreenCaption") is { } fullScreenBar)
            _fullScreenCaption = new FullScreenCaption(fullScreenEdge, fullScreenBar,
                () => WindowState == WindowState.FullScreen, this.FindControl<Control>("CornerActions"));

        // Discord 12-08: in full screen the pointer hides when it rests on the lyrics page, in
        // Cover Flow (the top bar's Cover Flow page) or on the Albums page in its Cover Flow
        // (carousel) layout (Settings > Lyrics > Hide the Mouse Pointer in Full Screen), never over
        // the Settings sheet. On the Albums page only the carousel strip counts as the page: the
        // top bar's buttons above it keep the pointer. The artist page's carousel does not count:
        // it is one section of a long page that is scrolled and clicked around. Full screen and
        // the window's activity it follows itself.
        _pointerIdle = new FullScreenPointerIdle(this,
            () => DataContext is MainWindowViewModel { Settings.FullScreenHideIdlePointer: true, IsSettingsModalOpen: false } pvm
                  && (pvm.IsLyricsViewActive || pvm.CurrentView is CoverFlowViewModel
                      || pvm.CurrentView is LibraryAlbumsViewModel { IsCarouselView: true }),
            v => v is LyricsView or CoverFlowView or Noctis.Controls.AlbumCarousel);
        if (DataContext is MainWindowViewModel idleVm)
        {
            idleVm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(MainWindowViewModel.CurrentView) or nameof(MainWindowViewModel.IsSettingsModalOpen))
                    _pointerIdle?.Sync();
            };
            // Grid / carousel switched on the Albums page (the top bar mirrors the page's layout).
            idleVm.TopBar.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(TopBarViewModel.IsAlbumCarouselView)) _pointerIdle?.Sync();
            };
            idleVm.Settings.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SettingsViewModel.FullScreenHideIdlePointer)) _pointerIdle?.Sync();
            };
        }

        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
                _fullScreenCaption?.Sync(announce: IsVisible);
            if (e.Property != WindowStateProperty)
                return;
            // Minimized from full screen or maximized (taskbar button, Win+D; to the tray with
            // "Minimize to tray"): the tray and the mini player bring it back that way, not as
            // a normal window.
            if (WindowState == WindowState.Minimized)
                _stateBeforeMinimized = e.OldValue is WindowState.FullScreen or WindowState.Maximized
                    ? (WindowState)e.OldValue
                    : WindowState.Normal;
            _fullScreenCaption?.Sync(announce: IsVisible && e.OldValue is not WindowState.FullScreen);
            // "Open in full screen" with a start minimized to the tray: full screen when first
            // shown (GitHub #289), from the tray, the taskbar or a second launch alike.
            if (_fullScreenWhenShown && e.OldValue is WindowState.Minimized && WindowState == WindowState.Normal)
            {
                _fullScreenWhenShown = false;
                WindowState = WindowState.FullScreen;
                return;
            }
            UpdateImmersiveLyricsState();
            if (OperatingSystem.IsMacOS() && e.OldValue is WindowState.FullScreen)
                ResyncMacSurfaceAfterFullScreen();
            if (WindowState != WindowState.Minimized)
                return;
            if (IsTrayUsable
                && DataContext is MainWindowViewModel trayVm
                && trayVm.Settings.MinimizeToTray
                && _miniPlayer == null)
            {
                Hide();
            }
        };

        // Minimized, in the tray or behind the mini player for a while: let go of what only
        // pages nobody is looking at hold (see ScheduleBackgroundTrim).
        // From here on the desktop reports its windows, and the working-set trim waits for the
        // app to be in the background (see MemoryTrim.MayTrimWorkingSet).
        MemoryTrim.SetAppInBackground(false);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty)
                ScheduleBackgroundTrim();
            if (e.Property == ClientSizeProperty) RememberNormalPlacement();
        };
        PositionChanged += (_, _) => RememberNormalPlacement();

        // If the main window goes down (OS shutdown, etc.) take the mini player with it
        // so it can't outlive the app shell as an orphaned topmost window.
        Closed += (_, _) =>
        {
            if (_miniPlayer is { } mini)
            {
                mini.Closed -= OnMiniPlayerClosed;
                _miniPlayer = null;
                mini.Close();
            }
        };
    }

    // True once the saved placement was applied before the window was shown; the settings
    // load then leaves the window where it is (the user may already have moved it).
    private bool _placementRestoredAtLaunch;

    /// <summary>
    /// Puts the window where it was last closed BEFORE it is shown, from the launch readers
    /// (no settings load yet). Restoring only after the settings load showed the window on
    /// the main monitor at the default size for the whole first layout, then moved it to
    /// its saved monitor (measured 11-29: 1.5 s). Nothing saved yet: left to the settings load.
    /// </summary>
    internal void RestoreWindowPlacementAtLaunch(string dataDirectory)
    {
        // The title bar before the size: the saved size is the client area's. Merged only by the
        // settings load, the caption's 31 px joined a client area already restored, and the window
        // came back that much taller at every start (live 12-16: 1000, 1031, 1062, 1093).
        if (DataContext is MainWindowViewModel vm)
            vm.Settings.TitleBarStyle = TitleBarStyleSettings.Parse(
                PersistenceService.ReadStringSettingAtLaunch(dataDirectory, nameof(AppSettings.TitleBarStyle))).ToString();

        var x = PersistenceService.ReadDoubleSettingAtLaunch(dataDirectory, nameof(AppSettings.WindowX), double.NaN);
        var y = PersistenceService.ReadDoubleSettingAtLaunch(dataDirectory, nameof(AppSettings.WindowY), double.NaN);
        var width = PersistenceService.ReadDoubleSettingAtLaunch(dataDirectory, nameof(AppSettings.WindowWidth), double.NaN);
        var height = PersistenceService.ReadDoubleSettingAtLaunch(dataDirectory, nameof(AppSettings.WindowHeight), double.NaN);
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(width) || !double.IsFinite(height))
            return;

        var state = PersistenceService.ReadStringSettingAtLaunch(dataDirectory, nameof(AppSettings.MainWindowState));
        ApplyWindowPlacement(width, height, x, y, state,
            PersistenceService.ReadBoolSettingAtLaunch(dataDirectory, nameof(AppSettings.OpenInFullScreen)));
        _placementRestoredAtLaunch = true;
    }

    private void RestoreWindowPlacement(AppSettings settings)
    {
        if (_placementRestoredAtLaunch) return;
        ApplyWindowPlacement(settings.WindowWidth, settings.WindowHeight,
            settings.WindowX, settings.WindowY, settings.MainWindowState, settings.OpenInFullScreen);
    }

    /// <summary>The state a minimized window is brought back to by the tray or the mini player.</summary>
    private WindowState _stateBeforeMinimized = WindowState.Normal;

    /// <summary>"Open in full screen" with the window started minimized to the tray: it goes
    /// full screen when it is first shown.</summary>
    private bool _fullScreenWhenShown;

    private void ApplyWindowPlacement(double width, double height, double x, double y, string? state,
        bool openFullScreen = false)
    {
        var sizeIsValid = double.IsFinite(width) && double.IsFinite(height)
            && width >= MinWidth && height >= MinHeight;

        // The position before the size. Moving onto a monitor with another scale makes the
        // platform report the window's size again, and that report writes Width and Height
        // back: a size set first was lost, and the window opened at its default size on
        // every start (measured 11-29: saved 1584x961 on a 100% monitor next to a 125% main
        // monitor came back as 1280x800).
        if (double.IsFinite(x) && double.IsFinite(y))
        {
            var restored = new PixelPoint((int)Math.Round(x), (int)Math.Round(y));

            // Only restore a position that still lands on a connected screen. A window
            // last closed on a secondary monitor persists negative or large-offset
            // coordinates; with that monitor gone it was restored fully off-screen, and
            // because close-to-tray keeps the process alive the user had no way back
            // short of editing settings.json.
            if (IsPositionOnAScreen(restored, width, height))
            {
                // Manual: a window not shown yet would otherwise be centred when it opens.
                WindowStartupLocation = WindowStartupLocation.Manual;
                Position = restored;
                // What a window opened maximized restores to, and what closing it maximized
                // saves (it was never seen Normal, so nothing else records it).
                _normalPosition = restored;
                if (sizeIsValid) _normalSize = new Size(width, height);
            }
            else
                WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (sizeIsValid)
        {
            Width = width;
            Height = height;
        }

        // Don't undo the pre-realize minimize when the app was launched to start hidden:
        // restoring the saved state here would flash the window open for the rest of
        // startup, which is the thing that minimize was for.
        if (!App.StartMinimizedAtLogin
            && Enum.TryParse<WindowState>(state, out var savedState))
        {
            WindowState = savedState is WindowState.Minimized or WindowState.FullScreen
                ? WindowState.Normal
                : savedState;
        }

        // GitHub #289 "Open in full screen": the state F11 gives, on the screen placed above.
        // The saved state stays what leaving it returns to, and what closing it saves.
        if (openFullScreen)
        {
            _preFullScreenState = Enum.TryParse<WindowState>(state, out var restoreTo) && restoreTo == WindowState.Maximized
                ? WindowState.Maximized
                : WindowState.Normal;
            if (App.StartMinimizedAtLogin) _fullScreenWhenShown = true;
            else WindowState = WindowState.FullScreen;
        }
    }

    /// <summary>
    /// True when a meaningful part of the restored window — specifically its title-bar
    /// strip, the part the user needs to drag it back — overlaps a connected screen.
    /// </summary>
    private bool IsPositionOnAScreen(PixelPoint position, double width, double height)
    {
        try
        {
            var all = Screens?.All;
            if (all == null || all.Count == 0) return true; // can't tell — don't fight it

            var w = (int)Math.Max(1, double.IsFinite(width) ? width : MinWidth);
            var h = (int)Math.Max(1, double.IsFinite(height) ? height : MinHeight);
            // Title-bar strip rather than the whole window: a window whose body spills
            // off the edge is fine, one whose title bar is gone is not.
            var titleBar = new PixelRect(position.X, position.Y, w, Math.Min(h, 48));

            foreach (var screen in all)
                if (screen.Bounds.Intersects(titleBar))
                    return true;

            return false;
        }
        catch
        {
            return true;
        }
    }

    // ── macOS menu bar ──

    /// <summary>
    /// Builds the macOS menu bar (issue #38). Without this Avalonia exports only its
    /// default app menu, so the bar showed a bare "Avalonia Application" entry with no
    /// options. App-level items land inside the bold app menu (Avalonia appends the
    /// standard Hide/Quit entries itself); the window-level menu contributes the
    /// Playback menu next to it. No-op off macOS — Windows/Linux use the in-app UI.
    /// </summary>
    private void InitializeMacMenuBar(MainWindowViewModel vm)
    {
        if (!OperatingSystem.IsMacOS()) return;

        try
        {
            // Gestures mirror Music.app (⌘, settings, ⌘→ next, ⌘← previous) by default, and
            // follow whatever the user rebinds in Settings › Shortcuts (GitHub #131: the
            // Settings item used a fixed ⌘, that a rebind left behind, still opening Settings).
            var shortcuts = vm.Settings.ShortcutService;

            var appMenu = new NativeMenu();
            var settings = new NativeMenuItem("Settings…")
            {
                Gesture = shortcuts.Get(ShortcutAction.OpenSettings),
            };
            settings.Click += (_, _) => vm.OpenSettingsCommand.Execute(null);
            appMenu.Items.Add(settings);
            NativeMenu.SetMenu(Application.Current!, appMenu);

            var playback = new NativeMenu();

            var playPause = new NativeMenuItem(Noctis.Localization.Loc.T("Shortcuts.Action.PlayPause"));
            playPause.Click += (_, _) => vm.Player.PlayPauseCommand.Execute(null);
            playback.Items.Add(playPause);

            var next = new NativeMenuItem(Noctis.Localization.Loc.T("Shortcuts.Action.NextTrack"))
            {
                Gesture = shortcuts.Get(ShortcutAction.NextTrack),
            };
            next.Click += (_, _) => vm.Player.NextCommand.Execute(null);
            playback.Items.Add(next);

            var previous = new NativeMenuItem(Noctis.Localization.Loc.T("Shortcuts.Action.PreviousTrack"))
            {
                Gesture = shortcuts.Get(ShortcutAction.PreviousTrack),
            };
            previous.Click += (_, _) => vm.Player.PreviousCommand.Execute(null);
            playback.Items.Add(previous);

            shortcuts.Changed += (_, _) =>
            {
                settings.Gesture = shortcuts.Get(ShortcutAction.OpenSettings);
                next.Gesture = shortcuts.Get(ShortcutAction.NextTrack);
                previous.Gesture = shortcuts.Get(ShortcutAction.PreviousTrack);
            };

            var windowMenu = new NativeMenu();
            windowMenu.Items.Add(new NativeMenuItem(Noctis.Localization.Loc.T("Shortcuts.Group.Playback")) { Menu = playback });
            NativeMenu.SetMenu(this, windowMenu);

            // Dock icon menu: the macOS counterpart of the Windows taskbar thumbnail buttons
            // (InitializeTaskbarButtons) — Previous, Play/Pause, Next, Favorite.
            var dock = new NativeMenu();
            void AddDockItem(string header, Action run)
            {
                var item = new NativeMenuItem(header);
                item.Click += (_, _) => run();
                dock.Items.Add(item);
            }
            AddDockItem(Noctis.Localization.Loc.T("Shortcuts.Action.PlayPause"), () => vm.Player.PlayPauseCommand.Execute(null));
            AddDockItem(Noctis.Localization.Loc.T("Shortcuts.Action.NextTrack"), () => vm.Player.NextCommand.Execute(null));
            AddDockItem(Noctis.Localization.Loc.T("Shortcuts.Action.PreviousTrack"), () => vm.Player.PreviousCommand.Execute(null));
            dock.Items.Add(new NativeMenuItemSeparator());
            AddDockItem(Noctis.Localization.Loc.T("Main.Favorite"), () => vm.Player.ToggleCurrentTrackFavoriteCommand.Execute(null));
            NativeDock.SetMenu(Application.Current!, dock);
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.UI, "MacMenu.Init", ex.Message);
        }
    }

    // ── System tray ──

    private void InitializeTrayIcon(MainWindowViewModel vm)
    {
        if (_trayIcon != null) return;

        try
        {
            // Settings › Appearance › App Icon picks the tray icon too; classic if it can't load.
            var icon = AppIconService.CurrentIcon
                ?? new WindowIcon(Avalonia.Platform.AssetLoader.Open(new Uri("avares://Noctis.UI/Assets/Icons/Noctis.ico")));

            var menu = new NativeMenu();

            var open = new NativeMenuItem(Noctis.Localization.Loc.T("Tray.OpenNoctis"));
            open.Click += (_, _) => ShowFromTray();
            menu.Items.Add(open);

            menu.Items.Add(new NativeMenuItemSeparator());

            // Basic playback control without leaving the tray.
            var playPause = new NativeMenuItem(Noctis.Localization.Loc.T("Shortcuts.Action.PlayPause"));
            playPause.Click += (_, _) => vm.Player.PlayPauseCommand.Execute(null);
            menu.Items.Add(playPause);

            var next = new NativeMenuItem(Noctis.Localization.Loc.T("Shortcuts.Action.NextTrack"));
            next.Click += (_, _) => vm.Player.NextCommand.Execute(null);
            menu.Items.Add(next);

            var previous = new NativeMenuItem(Noctis.Localization.Loc.T("Shortcuts.Action.PreviousTrack"));
            previous.Click += (_, _) => vm.Player.PreviousCommand.Execute(null);
            menu.Items.Add(previous);

            menu.Items.Add(new NativeMenuItemSeparator());

            var quit = new NativeMenuItem(Noctis.Localization.Loc.T("Tray.Quit"));
            quit.Click += (_, _) =>
            {
                _exitRequestedFromTray = true;
                Close();
            };
            menu.Items.Add(quit);

            // The menu above opens in Avalonia's own transparent window; always frost it
            // (GitHub #150 — owner wants it frosted, not only with Liquid Glass), tinted with
            // the theme's menu colour. With Windows Transparency effects off it stays unfrosted
            // (TrayMenuFrost.TransparencyEffectsOn): DWM drew the blur black at the corners.
            TrayMenuFrost.Register(() => true,
                () => ResolveThemeColor("AppSidebarBackground", Color.Parse("#141414")));

            _trayIcon = new TrayIcon
            {
                Icon = icon,
                ToolTipText = "Noctis",
                Menu = menu,
                IsVisible = true,
            };
            _trayIcon.Clicked += (_, _) => ShowFromTray();
            TrayIcon.SetIcons(Application.Current!, new TrayIcons { _trayIcon });
            _appIconChangedHandler = (_, _) =>
            {
                if (_trayIcon != null && AppIconService.CurrentIcon is { } next)
                    _trayIcon.Icon = next;
            };
            AppIconService.Changed += _appIconChangedHandler;

            // Keep the tooltip and the play/pause label current. Both were set once and
            // never updated, so hovering the tray icon of a player deliberately running
            // headless told the user nothing about what was playing, and the menu item
            // never showed which action it would perform.
            _trayStateHandler = (_, e) =>
            {
                if (e.PropertyName is not (nameof(PlayerViewModel.CurrentTrack)
                    or nameof(PlayerViewModel.State))) return;

                Dispatcher.UIThread.Post(() =>
                {
                    try
                    {
                        var track = vm.Player.CurrentTrack;
                        if (_trayIcon != null)
                        {
                            _trayIcon.ToolTipText = track == null
                                ? "Noctis"
                                : Truncate($"{track.Title} — {track.Artist}", 120);
                        }
                        playPause.Header = Noctis.Localization.Loc.T(vm.Player.State == PlaybackState.Playing ? "PlaybackBar.Pause" : "LibraryAlbums.Play");
                    }
                    catch { /* tray backends vary; never let this bubble */ }
                });
            };
            vm.Player.PropertyChanged += _trayStateHandler;
        }
        catch (Exception ex)
        {
            // Tray support is best-effort (e.g. some Linux DEs have no tray).
            DebugLogger.Error(DebugLogger.Category.UI, "TrayIcon.Init", ex.Message);
        }
    }

    private System.ComponentModel.PropertyChangedEventHandler? _trayStateHandler;
    private EventHandler? _appIconChangedHandler;

    /// <summary>
    /// Whether hiding into the tray leaves a way back. A TrayIcon object alone does not: on
    /// Linux Avalonia creates one even with nothing hosting it (stock GNOME), so every
    /// hide-to-tray path also needs a live StatusNotifierWatcher (audit P29).
    /// </summary>
    private bool IsTrayUsable => LinuxTrayHost.IsTrayUsable(
        _trayIcon != null, OperatingSystem.IsLinux(), _trayHost?.IsAvailable == true);

    private async Task SettleStartMinimizedAsync()
    {
        try
        {
            if (_trayHost != null)
            {
                // At login the panel may register its tray a moment after we start.
                await _trayHost.WaitForHostAsync(TimeSpan.FromSeconds(5));
                // Brought up meanwhile (second launch): ShowFromTray already settled it.
                if (ShowInTaskbar)
                    return;
            }
            SettleStartMinimized(this, IsTrayUsable);
        }
        catch (Exception ex)
        {
            DebugLogger.Error(DebugLogger.Category.UI, "TrayIcon.StartMinimized", ex.Message);
            ShowInTaskbar = true;
        }
    }

    /// <summary>
    /// A login launch arrives minimized with no taskbar button (see App). Into the tray when
    /// there is one; otherwise give the taskbar button back, or the app runs with no window,
    /// no taskbar entry and no tray icon. Internal for tests.
    /// </summary>
    internal static void SettleStartMinimized(Window window, bool trayUsable)
    {
        if (trayUsable)
            window.Hide();
        else
            window.ShowInTaskbar = true;
    }

    private static string Truncate(string s, int max)
        => string.IsNullOrEmpty(s) || s.Length <= max ? s : s[..max];

    private void ShowFromTray()
    {
        // Close the mini player first. ToggleMiniPlayer hides the main window when the
        // mini player opens, so surfacing the main window without closing it left the
        // user with both on screen — with a Topmost mini player floating over the app.
        // Its Closed handler restores and activates the main window, so returning here
        // is correct.
        if (_miniPlayer != null)
        {
            try { _miniPlayer.Close(); return; }
            catch { /* fall through and show the main window directly */ }
        }

        // A login launch starts minimized with no taskbar button (see App); the first
        // trip out of the tray is where it earns them back.
        ShowInTaskbar = true;
        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = _stateBeforeMinimized;
        Activate();
    }

    private void OnMainWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        // Close-to-tray: intercept user-initiated closes only. OS shutdown and
        // explicit app shutdown (tray Exit) always pass through.
        if (!_exitRequestedFromTray
            && e.CloseReason == WindowCloseReason.WindowClosing
            && IsTrayUsable
            && _miniPlayer == null
            && DataContext is MainWindowViewModel vm
            && vm.Settings.CloseToTray)
        {
            e.Cancel = true;
            // Session boundary: the process may be killed later without a
            // graceful shutdown (OS shutdown while in tray), so snapshot the
            // queue now for next launch's restore.
            vm.Player.SaveQueueStateInBackground();
            // macOS fullscreen: hiding in place leaves a black, empty Space (see helper).
            LeaveMacFullScreenThen(Hide);
            return;
        }

        // GitHub #243: the window really closes and the app exits after it. Start the exit pause
        // (with the user's fade) now: the window teardown and App's shutdown handler (background
        // work stops, saves) all run before the shutdown save's own pause and took seconds.
        if (!e.Cancel && DataContext is MainWindowViewModel closingVm)
            closingVm.SilencePlaybackForExit();

        CaptureWindowPlacement();
    }

    // The window's last size and spot while it was Normal: what a maximized window restores to.
    private PixelPoint? _normalPosition;
    private Size? _normalSize;

    private bool _normalPlacementQueued;

    private void RememberNormalPlacement()
    {
        // A moment later: maximizing moves the window before WindowState says Maximized, and
        // that move recorded the maximized corner as the spot to restore to (live 11-24).
        if (_normalPlacementQueued) return;
        _normalPlacementQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _normalPlacementQueued = false;
            if (WindowState != WindowState.Normal || !IsVisible) return;
            _normalPosition = Position;
            _normalSize = Bounds.Size;
        }, DispatcherPriority.Background);
    }

    private void CaptureWindowPlacement()
    {
        if (DataContext is not MainWindowViewModel vm) return;

        var settings = vm.Settings.GetSettings();
        if (WindowState == WindowState.Normal)
        {
            settings.WindowWidth = Math.Max(MinWidth, Bounds.Width);
            settings.WindowHeight = Math.Max(MinHeight, Bounds.Height);
            settings.WindowX = Position.X;
            settings.WindowY = Position.Y;
        }
        else if (WindowState != WindowState.Minimized && _normalPosition is { } normalPosition)
        {
            // Closed maximized: the spot was never saved, so the window reopened (maximized)
            // wherever it last closed un-maximized, the main monitor for someone who keeps it
            // maximized on a second one (live 11-24). Save the spot it restores to, moved onto
            // the monitor it is maximized on when it got there while maximized (Win+Shift+Arrow).
            var position = normalPosition;
            if (Screens?.ScreenFromWindow(this) is { } here && !here.WorkingArea.Contains(normalPosition))
                position = new PixelPoint(here.WorkingArea.X + 40, here.WorkingArea.Y + 40);
            settings.WindowX = position.X;
            settings.WindowY = position.Y;
            if (_normalSize is { } size)
            {
                settings.WindowWidth = Math.Max(MinWidth, size.Width);
                settings.WindowHeight = Math.Max(MinHeight, size.Height);
            }
        }

        // Never restore into Minimized; fullscreen (F11) is a transient view state,
        // so persist the state it would restore to instead.
        settings.MainWindowState = WindowState switch
        {
            WindowState.Minimized => WindowState.Normal.ToString(),
            WindowState.FullScreen => _preFullScreenState.ToString(),
            _ => WindowState.ToString(),
        };

        // Snapshot the UI-bound collections here, on the UI thread, before handing the
        // save to a worker. SyncToSettings enumerates CustomThemes / MusicFolders /
        // FolderRules / EqBands — all ObservableCollections mutated from the UI thread —
        // so a concurrent add/remove during shutdown threw InvalidOperationException
        // inside SaveAsync's catch and silently dropped the final write, including the
        // window geometry this method exists to persist.
        vm.Settings.SnapshotCollectionsForSave();

        // Persist geometry in the background so window close isn't blocked on disk I/O.
        // Closing is cooperative — this fires before the window tears down, and the
        // write is atomic (temp file + Move) so a crash during shutdown is safe.
        // FlushPendingSaveAsync also cancels any in-flight debounce timer so the last
        // slider drag or keystroke isn't lost to a save that never fires.
        _ = Task.Run(async () =>
        {
            try { await vm.Settings.FlushPendingSaveAsync(); } catch { }
        });
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        if (_singleInstanceActivationHandler != null)
        {
            Helpers.SingleInstanceGuard.ActivationRequested -= _singleInstanceActivationHandler;
            _singleInstanceActivationHandler = null;
        }
        _detachFileActivation?.Invoke();
        _detachFileActivation = null;
        _detachReopenActivation?.Invoke();
        _detachReopenActivation = null;

        _taskbar?.Dispose();
        _volumeHook?.Dispose();
        _volumeHook = null;
        _smtc?.Dispose();
        _smtc = null;
        _mpris?.Dispose();
        _mpris = null;
        _resumeWatcher?.Dispose();
        _resumeWatcher = null;
        _trayHost?.Dispose();
        _trayHost = null;
        _macNowPlaying?.Dispose();
        _macNowPlaying = null;
        if (_appIconChangedHandler != null)
        {
            AppIconService.Changed -= _appIconChangedHandler;
            _appIconChangedHandler = null;
        }
        if (_trayIcon != null)
        {
            _trayIcon.IsVisible = false;
            _trayIcon.Dispose();
            _trayIcon = null;
        }

        // Unsubscribe from all event handlers to prevent memory leak
        if (DataContext is MainWindowViewModel vm)
        {
            if (_themeChangedHandler != null)
                vm.Settings.ThemeChanged -= _themeChangedHandler;

            if (_accentChangedHandler != null)
                vm.Settings.AccentChanged -= _accentChangedHandler;

            if (_artworkAccentPlayerHandler != null)
                vm.Player.PropertyChanged -= _artworkAccentPlayerHandler;
            if (_artworkAccentSettingsHandler != null)
                vm.Settings.PropertyChanged -= _artworkAccentSettingsHandler;

            if (_accentWindowTintGlassHandler != null)
                App.AccentApplied -= _accentWindowTintGlassHandler;
            if (_themeResourcesApplyingHandler != null)
                App.ThemeResourcesApplying -= _themeResourcesApplyingHandler;

            if (_liquidGlassChangedHandler != null)
                vm.Settings.LiquidGlassChanged -= _liquidGlassChangedHandler;
            if (_settingsBackdropRefreshHandler != null)
                vm.Settings.PropertyChanged -= _settingsBackdropRefreshHandler;

            if (_sidebarAlwaysExpandedHandler != null)
                vm.Settings.SidebarAlwaysExpandedChanged -= _sidebarAlwaysExpandedHandler;
            if (_sidebarAutoHideHandler != null)
                vm.Settings.PropertyChanged -= _sidebarAutoHideHandler;

            if (_playerPropertyChangedHandler != null)
                vm.Player.PropertyChanged -= _playerPropertyChangedHandler;

            if (_queuePopupStateHandler != null)
                vm.Player.PropertyChanged -= _queuePopupStateHandler;

            if (_trayStateHandler != null)
                vm.Player.PropertyChanged -= _trayStateHandler;

            if (_trackedFavoriteTrack != null && _currentTrackPropertyChangedHandler != null)
            {
                _trackedFavoriteTrack.PropertyChanged -= _currentTrackPropertyChangedHandler;
                _trackedFavoriteTrack = null;
            }

            if (_mainVmPropertyChangedHandler != null)
                vm.PropertyChanged -= _mainVmPropertyChangedHandler;
        }
    }

    /// <summary>
    /// Subscribes the player-state handling that the *window* needs, independent of the
    /// Windows taskbar integration.
    ///
    /// This used to live entirely inside <see cref="InitializeTaskbarButtons"/>, which
    /// returns early off Windows and swallows its own exceptions. The queue popup is
    /// declared IsVisible="False" in XAML and is only ever shown from the
    /// IsQueuePopupOpen branch below — so on macOS and Linux (and on Windows whenever
    /// TryGetPlatformHandle returned null or the taskbar COM init threw) the Queue
    /// button, the Songs-page Queue action and Escape-to-close all silently did nothing,
    /// and the queue↔lyrics-panel mutual exclusion was dead too.
    /// </summary>
    private void InitializeQueuePopupBinding(MainWindowViewModel vm)
    {
        _queuePopupStateHandler = (_, e) =>
        {
            // GitHub #134: with Keep Played Songs on the playing song is a row of the list;
            // keep it in sight as songs change and when the panel opens.
            if (e.PropertyName is nameof(PlayerViewModel.CurrentTrack) or nameof(PlayerViewModel.KeepPlayedInQueue))
            {
                // Turning it off drops the played rows and the playing row from the top of the
                // list; the offset that kept the playing row in sight would now land deep in
                // Up Next (it opened on #36 instead of #1), so go back to the top.
                if (e.PropertyName == nameof(PlayerViewModel.KeepPlayedInQueue) && !vm.Player.KeepPlayedInQueue)
                    _queueScrollToTopPending = true;
                ScheduleQueueScrollToCurrent();
                return;
            }
            if (e.PropertyName != nameof(PlayerViewModel.IsQueuePopupOpen)) return;
            if (vm.Player.IsQueuePopupOpen) ScheduleQueueScrollToCurrent();

            // Queue popup and lyrics panel share the right edge — mutual exclusion. A kept-open
            // panel (Discord 12-08) only steps aside meanwhile (MainWindowViewModel.IsLyricsPanelShown).
            if (vm.Player.IsQueuePopupOpen)
            {
                if (!vm.Settings.LyricsPanelDocked) vm.IsLyricsPanelOpen = false;
            }
            else _queueKeys?.Disarm();
            if (!vm.Player.IsQueuePopupOpen && _queueSelection is { Count: > 0 } selection)
            {
                // A closed panel doesn't keep a selection to reappear with (GitHub #85).
                selection.Clear();
                RefreshQueueSelectionVisuals();
            }
            QueueDrawerGlass.Animate(_queuePopupPanel, _queueGlass, vm.Player.IsQueuePopupOpen, AppGlass.IsActive,
                () => DataContext is MainWindowViewModel m && !m.Player.IsQueuePopupOpen);
        };
        vm.Player.PropertyChanged += _queuePopupStateHandler;

        // GitHub #147: a stored width never pushes the drawer past the window's left edge.
        if (_queuePopupPanel?.Parent is Control host)
        {
            host.SizeChanged += (_, _) => UpdateQueuePanelMaxWidth();
            UpdateQueuePanelMaxWidth();
        }
    }

    // GitHub #147: left-edge resize of the queue drawer. The drag writes Player.QueuePanelWidth
    // live (the drawer, its frost and the row titles bind to it); release persists it.
    private bool _queueResizeDragging;
    private bool _queueResizeChanged;
    private double _queueResizeStartX;
    private double _queueResizeStartWidth;

    /// <summary>The widest the drawer may be in this window: its host less the 8px margins.</summary>
    private double QueuePanelHostMaxWidth() =>
        _queuePopupPanel?.Parent is Control { Bounds.Width: > 0 } host
            ? Math.Max(QueuePanelMetrics.Min, host.Bounds.Width - 16)
            : QueuePanelMetrics.Max;

    private void UpdateQueuePanelMaxWidth()
    {
        var max = QueuePanelHostMaxWidth();
        if (_queuePopupPanel != null) _queuePopupPanel.MaxWidth = max;
        if (_queueGlass != null) _queueGlass.MaxWidth = max;
    }

    private void OnQueueResizeGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control grip || DataContext is not MainWindowViewModel vm) return;
        if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;

        if (e.ClickCount == 2)
        {
            // Double-click the edge: back to the stock width, persisted like a drag.
            _queueResizeDragging = false;
            vm.Player.CommitQueuePanelWidth(QueuePanelMetrics.Default);
            e.Handled = true;
            return;
        }

        _queueResizeDragging = true;
        _queueResizeChanged = false;
        _queueResizeStartX = e.GetPosition(this).X;
        // The arranged width: MaxWidth may be clamping a wider stored value.
        _queueResizeStartWidth = _queuePopupPanel is { Bounds.Width: > 0 } panel
            ? panel.Bounds.Width
            : vm.Player.QueuePanelWidth;
        e.Pointer.Capture(grip);
        e.Handled = true;
    }

    private void OnQueueResizeGripMoved(object? sender, PointerEventArgs e)
    {
        if (!_queueResizeDragging || DataContext is not MainWindowViewModel vm) return;
        // The drawer is pinned to the right edge, so pulling its left edge left widens it.
        var target = _queueResizeStartWidth - (e.GetPosition(this).X - _queueResizeStartX);
        target = QueuePanelMetrics.Clamp(Math.Min(target, QueuePanelHostMaxWidth()));
        if (Math.Abs(vm.Player.QueuePanelWidth - target) >= 1)
        {
            vm.Player.QueuePanelWidth = target;
            _queueResizeChanged = true;
        }
        e.Handled = true;
    }

    private void OnQueueResizeGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_queueResizeDragging) return;
        _queueResizeDragging = false;
        e.Pointer.Capture(null);
        CommitQueueResize();
        e.Handled = true;
    }

    private void OnQueueResizeGripCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_queueResizeDragging) return;
        _queueResizeDragging = false;
        // The width already changed on screen; keep Settings and disk in step with it.
        CommitQueueResize();
    }

    private void CommitQueueResize()
    {
        if (_queueResizeChanged && DataContext is MainWindowViewModel vm)
            vm.Player.CommitQueuePanelWidth(vm.Player.QueuePanelWidth);
        _queueResizeChanged = false;
    }

    private bool _queueScrollToCurrentPending;
    /// <summary>Keep Played Songs went off: the list returns to the top when it is next in sight.</summary>
    private bool _queueScrollToTopPending;

    /// <summary>GitHub #134: once the rows settle, scroll the open queue list so the playing
    /// row is second from the top. Not while a row is dragged or a band is drawn.</summary>
    private void ScheduleQueueScrollToCurrent()
    {
        if (_queueScrollToCurrentPending) return;
        _queueScrollToCurrentPending = true;
        Dispatcher.UIThread.Post(() =>
        {
            _queueScrollToCurrentPending = false;
            if (DataContext is not MainWindowViewModel { Player: { IsQueuePopupOpen: true } player }
                || _queueDragActive || _queueBandActive || QueueLiquid is { IsSettling: true }
                || this.FindControl<ListBox>("QueuePopupListBox") is not { } listBox)
                return;
            if (player.QueueCurrentRow < 0)
            {
                if (_queueScrollToTopPending && QueuePanelRows.ScrollToTop(listBox))
                    _queueScrollToTopPending = false;
                return;
            }
            _queueScrollToTopPending = false;
            QueuePanelRows.ScrollRowNearTop(listBox, player.QueueCurrentRow);
        }, DispatcherPriority.Background);
    }

    private void InitializeTaskbarButtons(MainWindowViewModel vm)
    {
        if (!Helpers.PlatformHelper.IsWindows) return;

        try
        {
            var handle = TryGetPlatformHandle();
            if (handle == null) return;

            _taskbar = new TaskbarIntegrationService();
            // Before Initialize, so the first add already honours the setting (no flash).
            _taskbar.SetButtonsVisible(vm.Settings.TaskbarMediaControlsEnabled);
            _taskbar.Initialize(handle.Handle);

            // Wire button clicks to player commands (dispatched to UI thread)
            _taskbar.PreviousClicked += () =>
                Dispatcher.UIThread.Post(() => vm.Player.PreviousCommand.Execute(null));
            _taskbar.PlayPauseClicked += () =>
                Dispatcher.UIThread.Post(() => vm.Player.PlayPauseCommand.Execute(null));
            _taskbar.NextClicked += () =>
                Dispatcher.UIThread.Post(() => vm.Player.NextCommand.Execute(null));
            _taskbar.FavoriteClicked += () =>
                Dispatcher.UIThread.Post(() => vm.Player.ToggleCurrentTrackFavoriteCommand.Execute(null));

            // Tracks IsFavorite changes on the *current* track so we can swap the heart icon.
            _currentTrackPropertyChangedHandler = (_, e) =>
            {
                if (e.PropertyName == nameof(Track.IsFavorite))
                    _taskbar?.UpdateFavoriteState(vm.Player.CurrentTrack?.IsFavorite == true);
            };

            void RebindCurrentTrack()
            {
                if (_trackedFavoriteTrack != null && _currentTrackPropertyChangedHandler != null)
                    _trackedFavoriteTrack.PropertyChanged -= _currentTrackPropertyChangedHandler;

                _trackedFavoriteTrack = vm.Player.CurrentTrack;

                if (_trackedFavoriteTrack != null && _currentTrackPropertyChangedHandler != null)
                    _trackedFavoriteTrack.PropertyChanged += _currentTrackPropertyChangedHandler;

                _taskbar?.UpdateFavoriteState(_trackedFavoriteTrack?.IsFavorite == true);
            }

            // Update play/pause icon when playback state changes
            _playerPropertyChangedHandler = (_, e) =>
            {
                if (e.PropertyName == nameof(PlayerViewModel.State))
                {
                    _taskbar?.UpdatePlayPauseState(vm.Player.State == PlaybackState.Playing);
                    UpdateTaskbarProgress(vm);
                }
                else if (e.PropertyName is nameof(PlayerViewModel.Position) or nameof(PlayerViewModel.Duration))
                {
                    UpdateTaskbarProgress(vm);
                }
                // IsQueuePopupOpen is handled by InitializeQueuePopupBinding, which runs
                // on every platform — it must not depend on the taskbar being available.
                else if (e.PropertyName == nameof(PlayerViewModel.CurrentTrack))
                {
                    RebindCurrentTrack();
                }
            };
            vm.Player.PropertyChanged += _playerPropertyChangedHandler;

            // Seed initial state so icons reflect reality on first paint.
            RebindCurrentTrack();

            // Taskbar progress (GitHub #53) follows its Settings toggle live: switching
            // it off must clear the overlay, not leave the last frame painted. The
            // thumbnail buttons follow theirs the same way.
            vm.Settings.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(SettingsViewModel.TaskbarProgressEnabled))
                    UpdateTaskbarProgress(vm);
                else if (e.PropertyName == nameof(SettingsViewModel.TaskbarMediaControlsEnabled))
                    _taskbar?.SetButtonsVisible(vm.Settings.TaskbarMediaControlsEnabled);
            };
            UpdateTaskbarProgress(vm);
        }
        catch
        {
            // Non-critical — taskbar buttons are a nice-to-have
        }
    }

    /// <summary>Pushes the current song position onto the taskbar button, or clears it
    /// when the setting is off or nothing is playing. The service de-duplicates values,
    /// so calling this on every position tick is cheap.</summary>
    private void UpdateTaskbarProgress(MainWindowViewModel vm)
    {
        if (_taskbar == null) return;
        var player = vm.Player;
        if (!vm.Settings.TaskbarProgressEnabled || player.State == PlaybackState.Stopped || player.CurrentTrack == null)
        {
            _taskbar.ClearProgress();
            return;
        }
        _taskbar.SetProgress(player.Position.TotalSeconds, player.Duration.TotalSeconds,
            paused: player.State != PlaybackState.Playing);
    }

    private void OnWindowDragOver(object? sender, DragEventArgs e)
    {
        MoveDragChip(e);
        _dragOverTicks++;

        // GitHub #189: over a queue list the drop goes where its insertion line is.
        if (TrackQueueDrop(e)) return;

        // Don't show import overlay for internal drags (album/track tiles dragged within the app)
        if (Helpers.DragFileBehavior.IsInternalDrag(e.DataTransfer))
            return;

        var paths = GetDroppedLocalPaths(e.DataTransfer);
        var hasImportable = paths.Any(IsImportablePath);
        e.DragEffects = hasImportable ? DragDropEffects.Copy : DragDropEffects.None;
        ShowDragOverlay(hasImportable, paths);
        if (hasImportable)
            TrackDropTarget(e);
        e.Handled = true;
    }

    private void OnWindowDragLeave(object? sender, DragEventArgs e)
    {
        // DragLeave also arrives for every element-to-element crossing inside the window;
        // only a real exit hides the chip (it comes back on the next DragOver in here).
        if (!new Rect(Bounds.Size).Contains(e.GetPosition(this)))
            SetDragChipShown(false);
        // The overlay and a lit sidebar playlist row go away only when no DragEnter / DragOver
        // follows (the drag left the window or was cancelled). Hiding the overlay on every
        // crossing flashed it on and off while the pointer moved over tiles and rows (09-30,
        // owner report), the same blink SidebarView.OnPlaylistDragLeave had.
        var ticks = _dragOverTicks;
        Dispatcher.UIThread.Post(() =>
        {
            if (ticks != _dragOverTicks) return;
            ShowDragOverlay(false);
            SidebarPane?.EndExternalFileDrop();
            QueueDropTarget.HideAll();
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// GitHub #189: a drag over a queue list that it takes — files / folders from outside the
    /// app, or (queue panel only, GitHub #71) rows dragged from the library — shows the list's
    /// insertion line instead of the drop overlay. False elsewhere (every line hidden).
    /// </summary>
    private bool TrackQueueDrop(DragEventArgs e)
    {
        var target = QueueDropTargetFor(e);
        QueueDropTarget.HideAll(target);
        if (target == null) return false;
        target.Track(v => e.GetPosition(v));
        ShowDragOverlay(false);
        SidebarPane?.EndExternalFileDrop();
        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
        return true;
    }

    /// <summary>The queue list under the pointer, when it takes this drag's payload.</summary>
    private QueueDropTarget? QueueDropTargetFor(DragEventArgs e)
    {
        if (DataContext is not MainWindowViewModel) return null;
        if (QueueDropTarget.At(v => e.GetPosition(v)) is not { } target) return null;
        if (Helpers.DragFileBehavior.IsInternalDrag(e.DataTransfer))
            return target.AcceptsInternalRows && Helpers.DragFileBehavior.GetDraggedTracks(e.DataTransfer) is { Count: > 0 }
                ? target : null;
        return GetDroppedLocalPaths(e.DataTransfer).Any(IsImportablePath) ? target : null;
    }

    /// <summary>GitHub #189: a drop onto a queue list inserts there (see <see cref="TrackQueueDrop"/>).
    /// Files are played from where they are, as a drop outside the zones does with "Import
    /// dropped files" off; nothing is imported.</summary>
    private bool TryQueueDrop(DragEventArgs e)
    {
        if (QueueDropTargetFor(e) is not { } target || DataContext is not MainWindowViewModel vm) return false;
        var index = target.Track(v => e.GetPosition(v));
        QueueDropTarget.HideAll();
        ShowDragOverlay(false);
        SidebarPane?.EndExternalFileDrop();
        e.Handled = true;
        if (Helpers.DragFileBehavior.GetDraggedTracks(e.DataTransfer) is { Count: > 0 } rows)
        {
            // The rows land in the open queue list itself: that is the confirmation.
            vm.Player.InsertIntoQueue(index, rows.ToList(), announce: false);
            return true;
        }
        _ = vm.QueueExternalMediaAsync(GetDroppedLocalPaths(e.DataTransfer), index);
        return true;
    }

    /// <summary>Counts DragEnter / DragOver, so a DragLeave can tell a crossing from an exit.</summary>
    private int _dragOverTicks;

    // ── Drag chip (a picture of what is being dragged) ──

    private bool _dragChipActive;

    private void OnDragPreviewStarted(TopLevel top, Helpers.DragFileBehavior.DragPreview preview)
    {
        if (!ReferenceEquals(top, this)) return;
        // Set the title Run, not TextBlock.Text: Text would replace the inline E badge.
        if (this.FindControl<TextBlock>("DragChipTitle") is { Inlines: { } inlines }
            && inlines.OfType<Avalonia.Controls.Documents.Run>().FirstOrDefault() is { } titleRun)
            titleRun.Text = preview.Title;
        if (this.FindControl<Border>("DragChipExplicit") is { } explicitBadge)
            explicitBadge.IsVisible = preview.IsExplicit;
        if (this.FindControl<TextBlock>("DragChipSubtitle") is { } subtitle)
        {
            subtitle.Text = preview.Subtitle;
            subtitle.IsVisible = !string.IsNullOrWhiteSpace(preview.Subtitle);
        }
        if (this.FindControl<Controls.CachedImage>("DragChipArt") is { } art) art.SourcePath = preview.ArtworkPath;
        if (this.FindControl<Border>("DragChipCount") is { } badge) badge.IsVisible = preview.Count > 1;
        if (this.FindControl<TextBlock>("DragChipCountText") is { } count) count.Text = preview.Count.ToString();
        // Shown by the first DragOver, which is the first time the pointer position is known.
        _dragChipActive = true;
    }

    private void OnDragPreviewEnded(TopLevel top)
    {
        if (!ReferenceEquals(top, this)) return;
        _dragChipActive = false;
        SetDragChipShown(false);
    }

    /// <summary>Keeps the chip just below-right of the pointer, like a cursor label.</summary>
    private void MoveDragChip(DragEventArgs e)
    {
        if (!_dragChipActive || this.FindControl<Border>("DragChip") is not { } chip) return;
        if (chip.GetVisualParent() is not Visual parent) return;
        var p = e.GetPosition(parent);
        if (chip.RenderTransform is TranslateTransform tt)
        {
            tt.X = p.X + 16;
            tt.Y = p.Y + 18;
        }
        SetDragChipShown(true);
    }

    private void SetDragChipShown(bool shown)
    {
        if (this.FindControl<Border>("DragChip") is not { } chip) return;
        if (shown)
        {
            if (chip.IsVisible && chip.Opacity > 0) return;
            chip.IsVisible = true;
            // Next frame, so the opacity transition animates the fade-in.
            Dispatcher.UIThread.Post(() => { if (_dragChipActive) chip.Opacity = 1; }, DispatcherPriority.Render);
            return;
        }
        chip.Opacity = 0;
        DispatcherTimer.RunOnce(() =>
        {
            if (chip.Opacity == 0) chip.IsVisible = false;
        }, TimeSpan.FromMilliseconds(130));
    }

    private async void OnWindowDrop(object? sender, DragEventArgs e)
    {
        if (TryQueueDrop(e)) return;
        QueueDropTarget.HideAll();

        // Ignore internal drags (album/track tiles dragged within the app)
        if (Helpers.DragFileBehavior.IsInternalDrag(e.DataTransfer))
            return;

        e.Handled = true;
        // Where the pointer is now decides the drop (read before the overlay hides).
        var (zone, playlist) = TrackDropTarget(e);
        ShowDragOverlay(false);
        SidebarPane?.EndExternalFileDrop();
        if (DataContext is not MainWindowViewModel vm) return;

        var paths = GetDroppedLocalPaths(e.DataTransfer);
        if (paths.Count == 0) return;

        try
        {
            // GitHub #71: "Import dropped files" off never relocates the drop into Noctis
            // Imports; #108: it goes where the pointer lets go — a sidebar playlist, the
            // library or a new playlist, all in place — and anywhere else plays / queues.
            switch (DropOverlay.ActionFor(vm.Settings.ImportDroppedMedia, zone, playlist != null))
            {
                case DropAction.AddToPlaylist:
                    await vm.AddDroppedFilesToPlaylistAsync(playlist!.Value, paths);
                    break;
                case DropAction.Import:
                    await vm.ImportDroppedMediaAsync(paths);
                    break;
                case DropAction.AddToLibrary:
                    await vm.AddDroppedFilesToLibraryAsync(paths);
                    break;
                case DropAction.NewPlaylist:
                    await vm.CreatePlaylistFromDroppedFilesAsync(paths);
                    break;
                default:
                    await vm.QueueExternalMediaAsync(paths);
                    break;
            }
        }
        catch (OperationCanceledException)
        {
            // Drop import was cancelled; no action needed.
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MainWindow] Drop import failed: {ex.Message}");
        }
    }

    /// <summary>
    /// GitHub #108: lights what a drop right here would hit — a sidebar playlist row, else
    /// the drop zone under the pointer — and returns it.
    /// </summary>
    private (DropZone Zone, Guid? Playlist) TrackDropTarget(DragEventArgs e)
    {
        var playlist = SidebarPane?.TrackExternalFileDrop(v => e.GetPosition(v));
        var zone = playlist == null ? DragDropOverlay?.ZoneAt(v => e.GetPosition(v)) ?? DropZone.None : DropZone.None;
        DragDropOverlay?.Highlight(zone);
        return (zone, playlist);
    }

    private void ShowDragOverlay(bool show, IReadOnlyList<string>? paths = null)
    {
        if (DragDropOverlay is not { } overlay) return;
        // GitHub #86 / #90: with "Import dropped files" off the drop never imports, so "Drop
        // files to import" promised something that would not happen. #108: the zones say
        // what each drop does — play (nothing loaded) or queue, add to the library, or make
        // a playlist named after the files' folder.
        if (show && DataContext is MainWindowViewModel vm)
        {
            if (vm.Settings.ImportDroppedMedia)
                overlay.ShowImport();
            else
                overlay.ShowZones(vm.DropStartsPlayback, DropPlaylistName(paths ?? Array.Empty<string>()),
                    _rootPanel?.Margin.Left ?? 0);
        }
        else if (!show)
        {
            overlay.Highlight(DropZone.None);
        }
        overlay.IsVisible = show;
        overlay.Opacity = show ? 1 : 0;
    }

    // DragOver repeats for as long as the pointer moves; the name only changes with the drop.
    private string? _dropNameKey;
    private string _dropName = string.Empty;

    private string DropPlaylistName(IReadOnlyList<string> paths)
    {
        var key = paths.Count == 0 ? string.Empty : $"{paths.Count}|{paths[0]}|{paths[^1]}";
        if (key != _dropNameKey)
        {
            _dropNameKey = key;
            _dropName = DroppedFilesService.PlaylistNameFor(paths, Localization.Loc.T("Main.DropPlaylistFallbackName"));
        }
        return _dropName;
    }

    private static List<string> GetDroppedLocalPaths(IDataTransfer data)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            // Primary: Avalonia IStorageItem API (works for Explorer drops on most platforms).
            foreach (var item in data.TryGetFiles() ?? Enumerable.Empty<IStorageItem>())
            {
                try
                {
                    var uri = item.Path;
                    if (uri is { IsFile: true })
                        TryAddPath(uri.LocalPath);
                    else if (item.Name is { } name && !string.IsNullOrWhiteSpace(name))
                        TryAddPath(name);
                }
                catch
                {
                    // Skip items with inaccessible Path property.
                }
            }

            // Fallback: raw Text payload (some drag sources provide newline-separated paths).
            // Only accept lines that look like real file paths (drive letter or UNC prefix).
            if (paths.Count == 0 && data.Contains(DataFormat.Text))
            {
                var text = data.TryGetText();
                if (!string.IsNullOrWhiteSpace(text))
                {
                    foreach (var line in text.Split('\n', '\r'))
                    {
                        var trimmed = line.Trim();
                        if (trimmed.Length >= 2 &&
                            ((char.IsLetter(trimmed[0]) && trimmed[1] == ':') ||
                             trimmed.StartsWith(@"\\") ||
                             trimmed.StartsWith("/")))
                        {
                            TryAddPath(trimmed);
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed drag payloads.
        }

        return paths.ToList();

        void TryAddPath(string? rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return;
            var candidate = rawPath.Trim();

            if (Uri.TryCreate(candidate, UriKind.Absolute, out var uri) && uri.IsFile)
                candidate = uri.LocalPath;

            try
            {
                var fullPath = Path.GetFullPath(candidate);
                if (!string.IsNullOrWhiteSpace(fullPath))
                    paths.Add(fullPath);
            }
            catch
            {
                // Ignore invalid path entries in drag payload.
            }
        }
    }

    private static bool IsImportablePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        if (Directory.Exists(path)) return true;
        if (!File.Exists(path)) return false;
        return MetadataService.SupportedExtensions.Contains(Path.GetExtension(path));
    }

    /// <summary>
    /// Set when the tunnelling KeyDown handler ran a shortcut, so the matching KeyUp is
    /// swallowed too. Avalonia's Button raises Click on key *up*, so swallowing only the
    /// press still let the focused button fire on the way back up.
    /// </summary>
    private ShortcutAction? _consumedShortcut;

    private ShortcutService? Shortcuts => (DataContext as MainWindowViewModel)?.Settings.ShortcutService;

    private void OnGlobalShortcutKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || Shortcuts is not { } shortcuts) return;
        // A Shortcuts-tab chip is waiting for a chord: the chip owns every key until it
        // is done, otherwise pressing the key you are trying to assign would run it.
        if (vm.Settings.Shortcuts.IsRecording) return;
        // A plugin's view shown in Settings owns its keys, as in its own window (where the app's
        // shortcuts never reached it): Space presses its focused button instead of play/pause.
        if (IsInHostedPluginView(e.Source)) return;
        if (shortcuts.TryMatch(e) is not { } action) return;
        // Space (or Enter) on a control reached with the keyboard, its focus ring showing,
        // presses that control. After a mouse click it stays play/pause, so clicking Next and
        // then pressing Space doesn't skip again.
        if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Space or Key.Enter && IsKeyboardFocusedControl(e.Source)) return;
        // Cover Flow with the focus (12-17): Space and Enter play its middle cover (pause it when
        // it is the one playing), the same rule as a click on it.
        if (e.KeyModifiers == KeyModifiers.None && e.Key is Key.Space or Key.Enter
            && e.Source is CoverFlowView { DataContext: CoverFlowViewModel { HasItems: true } }) return;

        // An unmodified key (Space, or whatever the user bound) must still type in an
        // edit box: typing a space in the search box stays typing a space. Ctrl+←/→ in
        // the search box or Lyrics Studio moves the caret by a word, not the track.
        if (e.Source is TextBox && ShortcutDefaults.IsTextBoxKey(e.Key, e.KeyModifiers)) return;

        if (!ExecuteShortcut(vm, action)) return;
        _consumedShortcut = action;
        e.Handled = true;
    }

    /// <summary>A button, switch or drop-down that has keyboard focus (reached with Tab or the
    /// arrow keys, so its focus ring shows), not one that was last clicked.</summary>
    internal static bool IsKeyboardFocusedControl(object? source)
        => source is Control c && c.Classes.Contains(":focus-visible")
           && c is Button or ComboBox or Noctis.Controls.LottieToggle;

    /// <summary>The key came from inside a plugin view hosted in Settings (PluginViewHost).</summary>
    private static bool IsInHostedPluginView(object? source)
        => source is Visual v && v.GetSelfAndVisualAncestors().OfType<ContentControl>().Any(c => c.Name == "PluginViewHost");

    private void OnGlobalShortcutKeyUp(object? sender, KeyEventArgs e)
    {
        if (_consumedShortcut is null) return;
        _consumedShortcut = null;
        e.Handled = true;
    }

    /// <summary>Runs the command behind a shortcut. Returns false for actions this window
    /// does not handle, so the key falls through untouched.</summary>
    private bool ExecuteShortcut(MainWindowViewModel vm, ShortcutAction action)
    {
        // Transport, volume, shuffle/repeat/mute, seek, favorite, queue.
        if (PlayerShortcuts.Run(vm.Player, action) is { } ran) return ran;

        switch (action)
        {
            case ShortcutAction.ToggleFullscreen:
                ToggleFullScreen();
                return true;
            case ShortcutAction.SearchLibrary:
                // With Settings open the search key belongs to the settings search box.
                if (vm.IsSettingsModalOpen
                    && this.FindControl<ContentControl>("SettingsViewHost")?.Content is SettingsView settingsView)
                {
                    settingsView.FocusSearch();
                    return true;
                }
                vm.Sidebar.TopBar.ToggleSearchCommand.Execute(null);
                return true;
            case ShortcutAction.CommandPalette:
                _ = vm.OpenCommandPaletteAsync();
                return true;
            case ShortcutAction.NewPlaylist:
                vm.Sidebar.CreatePlaylistCommand.Execute(null);
                return true;
            case ShortcutAction.ToggleLyrics:
                // Same toggle as the island's Lyrics button (GitHub #103).
                vm.ToggleLyricsCommand.Execute(null);
                return true;
            // ── GitHub #131 ──
            case ShortcutAction.OpenSettings:
                vm.OpenSettingsCommand.Execute(null);
                return true;
            case ShortcutAction.ScanReplayGain:
            {
                // GitHub #206: the selection the keys address first (the queue panel's when it
                // is the keyboard target), then the other one, then the playing track.
                var queue = QueueSelectedTracks(vm);
                var page = PageSelectedTracks(vm);
                var tracks = IsQueueKeyTarget()
                    ? TrackSelection.ForReplayGain(queue, page, vm.Player.CurrentTrack)
                    : TrackSelection.ForReplayGain(page, queue, vm.Player.CurrentTrack);
                if (tracks.Count == 0) return false;
                _ = MetadataHelper.OpenReplayGainScannerDialog(tracks);
                return true;
            }
            case ShortcutAction.ToggleMiniPlayer:
                ToggleMiniPlayer();
                return true;
            case ShortcutAction.ToggleSidebar:
                return vm.ToggleSidebarPinned();
            // With the Settings sheet up, Back / Forward close it (it is the page on top);
            // the Go-to keys close it and land on the page.
            case ShortcutAction.GoBack:
                if (vm.IsSettingsModalOpen) vm.CloseSettingsCommand.Execute(null);
                else vm.GoBackInHistoryCommand.Execute(null);
                return true;
            case ShortcutAction.GoForward:
                if (vm.IsSettingsModalOpen) vm.CloseSettingsCommand.Execute(null);
                else vm.GoForwardInHistoryCommand.Execute(null);
                return true;
            case ShortcutAction.GoHome:
                return GoToSection(vm, "home");
            case ShortcutAction.GoSongs:
                return GoToSection(vm, "songs");
            case ShortcutAction.GoAlbums:
                return GoToSection(vm, "albums");
            case ShortcutAction.GoArtists:
                return GoToSection(vm, "artists");
            default:
                return false;
        }
    }

    private static bool GoToSection(MainWindowViewModel vm, string key)
    {
        if (vm.IsSettingsModalOpen) vm.CloseSettingsCommand.Execute(null);
        vm.NavigateCommand.Execute(key);
        return true;
    }

    /// <summary>The queue panel's row selection, while the panel is open. Its indices
    /// are rows of QueueRows (GitHub #134: played songs and the playing one come first with
    /// Keep Played Songs on), not of Up Next: read against Up Next, rows past the played ones
    /// mapped to later songs or to nothing, and the shortcut fell back to the playing track
    /// (GitHub #206).</summary>
    private IReadOnlyList<Track>? QueueSelectedTracks(MainWindowViewModel vm) =>
        _queueSelection is { Count: > 0 } selection && _queueKeys?.IsPanelShown == true
            ? QueueSelectionTracks(vm.Player, selection)
            : null;

    internal static List<Track> QueueSelectionTracks(PlayerViewModel player, QueueRowSelection<Track> selection) =>
        TrackSelection.FromIndices(player.QueueRows, selection.Snapshot());

    /// <summary>The Ctrl-selection on the page currently shown, unless the Settings sheet
    /// covers it.</summary>
    private IReadOnlyList<Track>? PageSelectedTracks(MainWindowViewModel vm)
    {
        if (vm.IsSettingsModalOpen) return null;
        var host = this.GetVisualDescendants().OfType<ContentControl>().FirstOrDefault(c => c.Classes.Contains("page-host"));
        if (host == null) return null;
        foreach (var source in host.GetVisualDescendants().OfType<ITrackSelectionSource>())
        {
            if (source is Visual { IsEffectivelyVisible: false }) continue;
            var tracks = source.GetSelectedTracks();
            if (tracks.Count > 0) return tracks;
        }
        return null;
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;

        // Escape is the one fixed key: it closes the topmost open surface, in z-order.
        // Everything rebindable is dispatched by OnGlobalShortcutKeyDown (tunnelling) so
        // a focused button can't swallow it first.
        if (e.Key != Key.Escape) return;

        // Escape used to check only the queue popup and otherwise unconditionally clear
        // the search box — so with the Settings modal or the lyrics side panel open it
        // silently wiped the user's search while the modal stayed up.
        if (WindowState == WindowState.FullScreen)
        {
            // Fullscreen counts as the topmost surface — leave it first, browser-style,
            // before closing any in-app overlay.
            ToggleFullScreen();
        }
        else if (vm.IsSettingsModalOpen && vm.Settings.IsPluginViewOpen)
        {
            // A plugin's view is the topmost surface in Settings: back to its page, like the
            // Back pill (a search typed in it isn't thrown away with Settings).
            vm.Settings.ClosePluginViewCommand.Execute(null);
        }
        else if (vm.IsSettingsModalOpen && vm.Settings.IsIntegrationPopupOpen)
        {
            // Integrations' pop-up over the sheet (owner 12-17): Esc closes it, not Settings.
            vm.Settings.CloseIntegrationPopupCommand.Execute(null);
        }
        else if (vm.IsSettingsModalOpen)
        {
            vm.CloseSettingsCommand.Execute(null);
        }
        else if (vm.IsArtistAboutOpen)
        {
            vm.CloseArtistAboutCommand.Execute(null);
        }
        else if (vm.IsLyricsPanelShown && !vm.Settings.LyricsPanelDocked)
        {
            // A kept-open panel is part of the layout, not an overlay: Esc goes on to the queue / search.
            vm.IsLyricsPanelOpen = false;
        }
        else if (vm.Player.IsQueuePopupOpen)
        {
            vm.Player.IsQueuePopupOpen = false;
        }
        else
        {
            vm.TopBar.ClearSearchCommand.Execute(null);
        }
        e.Handled = true;
    }

    // ── Fullscreen toggle (issue #22) ──

    /// <summary>State to restore when leaving fullscreen, so a Maximized window comes
    /// back Maximized instead of Normal.</summary>
    private WindowState _preFullScreenState = WindowState.Normal;

    /// <summary>GitHub #289: the full-screen window's own buttons (FullScreenCaption).</summary>
    private FullScreenCaption? _fullScreenCaption;

    /// <summary>Discord 12-08: the pointer hides when it rests in full screen (FullScreenPointerIdle).</summary>
    private FullScreenPointerIdle? _pointerIdle;

    /// <summary>Tests drive the pointer's idle timer.</summary>
    internal FullScreenPointerIdle? PointerIdle => _pointerIdle;

    private void OnExitFullScreenClick(object? sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.FullScreen) ToggleFullScreen();
    }

    /// <summary>The same close as the title bar's button: close to tray when that is on.</summary>
    private void OnFullScreenCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void ToggleFullScreen()
    {
        if (WindowState == WindowState.FullScreen)
        {
            WindowState = _preFullScreenState;
        }
        else
        {
            _preFullScreenState = WindowState == WindowState.Minimized ? WindowState.Normal : WindowState;
            WindowState = WindowState.FullScreen;
        }
    }

    /// <summary>
    /// Fullscreen lyrics own the whole screen: the sidebar hides while the window is
    /// FullScreen with the lyrics page up, and comes back the moment either condition
    /// ends — leaving fullscreen, or navigating off the page (windowed included, since
    /// nothing else would un-hide it). The same condition feeds the lyrics VM's
    /// fullscreen flag, which gates the opt-in focus dimming. Runs off both the
    /// WindowState observer and the IsLyricsViewActive handler so every path lands on
    /// the same answer. "Hide sidebar until hover" (GitHub #233) hides it on every page.
    /// </summary>
    private void UpdateImmersiveLyricsState()
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var immersive = WindowState == WindowState.FullScreen && vm.IsLyricsViewActive;
        var hidden = immersive || vm.Settings.SidebarAutoHide;
        if (vm.IsSidebarHidden != hidden)
            vm.IsSidebarHidden = hidden;
        if (vm.Lyrics.IsFullScreenPageActive != immersive)
            vm.Lyrics.IsFullScreenPageActive = immersive;
    }

    // ── Queue popup event handlers ──

    private void OnGlobalPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // Mouse back/forward buttons drive in-app navigation (browser-style).
        var props = e.GetCurrentPoint(this).Properties;
        if (props.IsXButton1Pressed || props.IsXButton2Pressed)
        {
            if (DataContext is MainWindowViewModel navVm)
            {
                if (props.IsXButton1Pressed)
                    navVm.GoBackInHistoryCommand.Execute(null);
                else
                    navVm.GoForwardInHistoryCommand.Execute(null);
                e.Handled = true;
            }
            return;
        }

        // Queue popup is now sticky — it only closes via the Queue toggle button or Escape.
        // Clicks elsewhere in the app (player controls, sidebar, content area) do not dismiss it.
    }

    private void OnQueueClearClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        vm.Player.ClearQueue();
    }

    /// <summary>GitHub #134: Clear Played (the header chip and the played rows' menu).</summary>
    private void OnQueueClearPlayedClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        vm.Player.ClearPlayed();
    }

    private void OnQueueItemDoubleTapped(object? sender, Avalonia.Input.TappedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        if (sender is not ListBox listBox) return;

        var index = listBox.SelectedIndex;
        if (index < 0) return;

        // Play the tapped track but keep the popup open, so the user can keep
        // browsing/queuing without it dismissing out from under them. By row (GitHub
        // #134): a played row plays again, an Up Next row plays from there.
        vm.Player.PlayQueueRow(index);
    }

    private void OnQueueRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        if (sender is not MenuItem menuItem) return;

        // The MenuItem's DataContext is the Track from the DataTemplate. The row it was
        // opened on was recorded by index (IndexOf resolves a track queued twice to its
        // first copy); the IndexOf fallback covers a queue that shifted meanwhile.
        if (menuItem.DataContext is not Track track) return;
        var index = QueueContextRowFor(vm.Player, track);
        if (index < 0) return;

        // GitHub #85: on a selected row, the menu removes the whole selection. By row
        // (GitHub #134): played rows can be removed too; the playing one never is.
        if (_queueSelection is { } selection && selection.Contains(index))
            vm.Player.RemoveQueueRows(selection.Snapshot());
        else
            vm.Player.RemoveQueueRows(new[] { index });
    }

    /// <summary>The row the open context menu belongs to, or -1.</summary>
    private int QueueContextRowFor(PlayerViewModel player, Track track)
    {
        var rows = player.QueueRows;
        return _queueContextRow >= 0 && _queueContextRow < rows.Count
               && ReferenceEquals(rows[_queueContextRow], track)
            ? _queueContextRow
            : rows.IndexOf(track);
    }

    private async void OnQueueScanReplayGainClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        if (sender is not MenuItem { DataContext: Track track }) return;
        var rows = vm.Player.QueueRows;
        var index = QueueContextRowFor(vm.Player, track);

        // GitHub #105: on a selected row the scan covers the whole selection (Ctrl+A in
        // the panel = the whole queue). The dialog drops repeats of a track queued twice.
        var tracks = index >= 0 && _queueSelection is { } selection && selection.Contains(index)
            ? selection.Snapshot().Where(i => i < rows.Count).Select(i => rows[i]).ToList()
            : new List<Track> { track };
        try { await MetadataHelper.OpenReplayGainScannerDialog(tracks); }
        catch (Exception ex) { DebugLog.Write("ReplayGain", $"Queue scan failed to open: {ex.Message}"); }
    }

    // ── Queue row selection (GitHub #85) ──
    //
    // Click selects one row, Ctrl+Click toggles, Shift+Click selects the range from the
    // anchor; Ctrl+A / Delete / Escape act while keyboard focus is inside the panel. The
    // selection is keyed by row index (QueueRowSelection), shown via the ctrl-selected
    // class on the row containers.

    private const string QueueSelectedClass = "ctrl-selected";
    private QueueRowSelection<Track>? _queueSelection;
    /// <summary>Row pressed without modifiers while part of a multi-selection: the
    /// selection collapses to it on release, unless the press became a block drag.</summary>
    private int _queuePendingCollapseRow = -1;
    /// <summary>Row whose context menu is open (set on ContextRequested).</summary>
    private int _queueContextRow = -1;

    private static int QueueRowIndex(ListBox listBox, Control rowControl) =>
        rowControl.FindAncestorOfType<ListBoxItem>() is { } item ? listBox.IndexFromContainer(item) : -1;

    /// <summary>Re-applies the selection class to the realized rows (they are recycled).</summary>
    private void SyncQueueSelectionVisuals(ListBox listBox)
    {
        // One selected row is a quiet fill, two or more have the outline, as in the song lists.
        listBox.Classes.Set(TrackListKeys<Track>.MultiClass, _queueSelection is { Count: > 1 });
        listBox.Classes.Set(TrackListKeys<Track>.ClickClass, _queueSelection is { IsClickPick: true });
        foreach (var container in listBox.GetRealizedContainers())
            container.Classes.Set(QueueSelectedClass,
                _queueSelection?.Contains(listBox.IndexFromContainer(container)) == true);
    }

    private void RefreshQueueSelectionVisuals()
    {
        if (this.FindControl<ListBox>("QueuePopupListBox") is { } listBox)
            SyncQueueSelectionVisuals(listBox);
    }

    private void OnQueueRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        _queueContextRow = sender is Control row && this.FindControl<ListBox>("QueuePopupListBox") is { } listBox
            ? QueueRowIndex(listBox, row)
            : -1;

        // GitHub #134: the playing row can't be removed; played rows offer Clear Played.
        if (sender is Control { ContextMenu: { } menu } && DataContext is MainWindowViewModel vm)
        {
            var kind = _queueContextRow >= 0 ? vm.Player.GetQueueRowKind(_queueContextRow) : QueueRowKind.Upcoming;
            foreach (var item in menu.Items.OfType<MenuItem>())
            {
                if (item.Classes.Contains("queue-menu-remove")) item.IsVisible = kind != QueueRowKind.Current;
                else if (item.Classes.Contains("queue-menu-clear-played")) item.IsVisible = kind == QueueRowKind.Played;
            }
        }
    }

    private QueueKeyFocus? _queueKeys;

    /// <summary>
    /// The queue panel's keys (Ctrl+A, Delete, Escape) and selection are what the keyboard
    /// addresses (GitHub #207): focus is in the panel, or it was clicked last (header
    /// included; island clicks since don't count), or the page under it is Lyrics or the
    /// Visualizer, which have nothing of their own to select. Never under the Settings sheet.
    /// </summary>
    private bool IsQueueKeyTarget() =>
        DataContext is MainWindowViewModel { IsSettingsModalOpen: false } vm
        && _queueKeys?.IsKeyTarget(pageHasNothingToSelect: vm.IsLyricsViewActive || vm.CurrentView is VisualizerViewModel) == true;

    /// <summary>Page shortcuts (Ctrl+A, Escape) stay off the page while the Settings sheet
    /// covers it or the queue panel takes the keys; the sheet and panel handle those keys.</summary>
    bool IPageKeyOverlayHost.IsOverlayCapturingKeys =>
        DataContext is MainWindowViewModel { IsSettingsModalOpen: true } || IsQueueKeyTarget();

    private void OnQueueKeyDown(object? sender, KeyEventArgs e)
    {
        // GitHub #325: Escape during a row drag cancels it: the rows go back, nothing moves and the
        // selection stays. It used to clear the selection under the drag (or close the panel), and
        // the drop then moved the held row alone, not the block the card showed.
        if (e.Key == Key.Escape && _queueDragActive)
        {
            _queuePendingCollapseRow = -1;
            ResetQueueDragState();
            e.Handled = true;
            return;
        }
        if (DataContext is not MainWindowViewModel vm || _queueSelection is not { } selection) return;
        if (e.Source is TextBox || !IsQueueKeyTarget()) return;

        if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
        {
            // With a selection, Escape clears it; otherwise it falls through and closes the panel.
            if (selection.Count == 0) return;
            selection.Clear();
        }
        else if (e.Key == Key.A && e.KeyModifiers == PlatformHelper.PrimaryModifier)
        {
            selection.SelectAll();
        }
        else if (PlatformHelper.IsDeleteKey(e.Key) && e.KeyModifiers == KeyModifiers.None)
        {
            if (selection.Count == 0) return;
            vm.Player.RemoveQueueRows(selection.Snapshot());
            selection.Clear();
        }
        else
        {
            return;
        }
        RefreshQueueSelectionVisuals();
        e.Handled = true;
    }

    // ── Queue drag-to-reorder (pointer-tracked, Apple Music style) ──
    //
    // The dragged row is rendered as a floating preview (#QueueDragPreview) that lifts and
    // springs after the pointer. Its own slot stays reserved but empty, and the other rows
    // slide apart to open a gap where it will land. On release the card glides into the
    // gap and then Player.MoveInQueue commits the move.
    //
    // Notes:
    // - No DragDrop.DoDragDrop. All tracking is via PointerPressed/Moved/Released on the row Border.
    // - Pointer capture is taken only AFTER the user crosses the movement threshold, so single
    //   clicks and double-taps continue to work normally for selection/play.
    // - The row only takes the press. Moves and the release are handled on the list (wired in
    //   OnLoaded), which also holds the capture: the edge scroll (GitHub #246) parks the pressed
    //   row's container or hands it another song, so a capture on the row would go with it.
    // - GitHub #246: a row of a multi-selection lifts the whole selection out (all its rows
    //   hide, the rest close up and open one gap the block's size) and the card carries a
    //   count; holding the card at the list's top or bottom edge scrolls it, as the mini
    //   player's queue and the band selection do.

    private const double QueueDragThreshold = 6.0;

    private Point _queueDragStartPos;
    private bool _queueDragActive;
    private Track? _queueDragTrack;
    /// <summary>The pressed row, so the drag resolves ITS index: IndexOf(_queueDragTrack)
    /// finds the first copy of a track queued twice (GitHub #85).</summary>
    private Control? _queueDragRow;
    private double _queueDragRowOffsetY;
    private double _queueDragRowHeight;
    /// <summary>The row a press landed on, for the click that collapses a multi-selection.</summary>
    private Control? _queuePressedRow;
    /// <summary>GitHub #246: the selected rows the drag carries (ascending, the playing row left
    /// out), or null for a one-row drag; re-read when the dragged row's index shifts.</summary>
    private int[]? _queueDragBlock;
    private int _queueDragBlockSource = -1;
    /// <summary>GitHub #325: how far the card reaches above the held row (the carried rows
    /// before it in the queue): the card's top is the held row's top less this.</summary>
    private double _queueDragCardLead;
    /// <summary>Last pointer Y in the list's coordinates, and the card's top in the wrapper's.</summary>
    private double _queueDragPointerY;
    private double _queueDragCardTop;
    private bool _queueDragFrameQueued;
    private long _queueDragLastFrameTicks;
    private LiquidReorder? _queueLiquid;

    /// <summary>The dragged row's current queue index, read from its container (which
    /// follows a queue that shifted mid-drag); IndexOf only if the container moved on.</summary>
    private int QueueDragSourceIndex(PlayerViewModel player, ListBox listBox)
    {
        if (_queueDragTrack is not { } track) return -1;
        var rows = player.QueueRows;
        if (_queueDragRow is { } row && QueueRowIndex(listBox, row) is var i and >= 0
            && i < rows.Count && ReferenceEquals(rows[i], track))
            return i;
        return rows.IndexOf(track);
    }

    private LiquidReorder? QueueLiquid
    {
        get
        {
            if (_queueLiquid != null) return _queueLiquid;
            var listBox = this.FindControl<ListBox>("QueuePopupListBox");
            var preview = this.FindControl<Border>("QueueDragPreview");
            if (listBox == null || preview == null) return null;
            return _queueLiquid = new LiquidReorder(this, listBox, preview, () =>
            {
                preview.DataContext = null;
                ClearQueueDragCardRows();
            });
        }
    }

    private void OnQueueItemPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control rowControl) return;
        if (rowControl.Tag is not Track track) return;
        if (!e.GetCurrentPoint(rowControl).Properties.IsLeftButtonPressed) return;
        if (DataContext is not MainWindowViewModel) return;

        // A new press lands before the last drop's glide finished: commit it now.
        QueueLiquid?.FinishNow();
        _queuePressedRow = rowControl;

        // GitHub #85: Ctrl / Shift presses only change the selection (no drag, and the
        // ListBox's own single selection is left alone). A plain press on a row of a
        // multi-selection keeps it, so the whole block can be dragged; release collapses it.
        _queuePendingCollapseRow = -1;
        if (this.FindControl<ListBox>("QueuePopupListBox") is { } listBox
            && _queueSelection is { } selection
            && QueueRowIndex(listBox, rowControl) is var row and >= 0)
        {
            var ctrl = e.KeyModifiers.HasFlag(PlatformHelper.PrimaryModifier);
            var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
            if (shift) selection.SelectRangeTo(row, additive: ctrl);
            else if (ctrl) selection.Toggle(row);
            else if (selection.Contains(row) && selection.Count > 1) _queuePendingCollapseRow = row;
            else selection.SelectOnly(row);
            SyncQueueSelectionVisuals(listBox);
            if (ctrl || shift)
            {
                e.Handled = true;
                return;
            }
        }

        // GitHub #134: the playing row (Keep Played Songs) stays put; the rest move around it.
        if (DataContext is MainWindowViewModel { Player: var player }
            && this.FindControl<ListBox>("QueuePopupListBox") is { } list
            && QueueRowIndex(list, rowControl) is var pressed and >= 0
            && player.GetQueueRowKind(pressed) == QueueRowKind.Current)
            return;

        _queueDragTrack = track;
        _queueDragRow = rowControl;
        _queueDragRowOffsetY = e.GetPosition(rowControl).Y;
        _queueDragStartPos = e.GetPosition(this);
        _queueDragActive = false;
    }

    /// <summary>Moves on the list (bubbled from the pressed row, or captured by the list).</summary>
    private void OnQueueDragListMoved(object? sender, PointerEventArgs e)
    {
        if (_queueDragTrack == null || _queueDragRow is not { } rowControl
            || QueueLiquid is not { IsSettling: false } liquid) return;
        if (sender is not ListBox listBox) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (DataContext is not MainWindowViewModel vm) return;
        if (this.FindControl<Grid>("QueueListWrapper") is not { } wrapper) return;

        var pos = e.GetPosition(this);
        if (!_queueDragActive)
        {
            if (Math.Abs(pos.X - _queueDragStartPos.X) < QueueDragThreshold &&
                Math.Abs(pos.Y - _queueDragStartPos.Y) < QueueDragThreshold)
                return;

            if (!StartQueueDrag(rowControl, listBox, wrapper, e, liquid, vm.Player)) return;
        }

        _queueDragPointerY = e.GetPosition(listBox).Y;
        _queueDragCardTop = e.GetPosition(wrapper).Y - _queueDragRowOffsetY;
        UpdateQueueDragTarget(liquid, vm.Player, listBox, wrapper);
        liquid.MoveCardTo(_queueDragCardTop - _queueDragCardLead);
        QueueDragFrameRequest();
    }

    /// <summary>
    /// Source and target from the card's position over the rows as laid out now. Re-resolved
    /// every move and edge-scroll step: a track transition (UpNext.RemoveAt(0)) or a radio
    /// refill can shift the dragged track mid-drag.
    /// </summary>
    private void UpdateQueueDragTarget(LiquidReorder liquid, PlayerViewModel player, ListBox listBox, Grid wrapper)
    {
        var source = QueueDragSourceIndex(player, listBox);
        liquid.SourceIndex = source;
        if (_queueDragBlock != null && source != _queueDragBlockSource)
        {
            _queueDragBlock = QueueDragBlock(player, source);
            _queueDragBlockSource = source;
            liquid.SourceRows = _queueDragBlock;
            _queueDragCardLead = FillQueueDragCard(player, _queueDragBlock, source, liquid.Pitch);
        }
        var target = LiquidReorder.NearestSlot(listBox, wrapper, _queueDragCardTop + _queueDragRowHeight / 2);
        if (target < 0) return;
        if (_queueDragBlock is { } block)
        {
            // The card is the grabbed row; the block lands so that row sits under the card.
            var rank = Math.Max(0, Array.IndexOf(block, source));
            liquid.TargetIndex = Math.Clamp(target - rank, 0, Math.Max(0, player.QueueRows.Count - block.Length));
        }
        else
        {
            liquid.TargetIndex = target;
        }
    }

    /// <summary>The selected rows a drag from <paramref name="source"/> carries (ascending,
    /// without the playing row, which stays put), or null when it moves only its own row.</summary>
    private int[]? QueueDragBlock(PlayerViewModel player, int source)
    {
        if (source < 0 || _queueSelection is not { Count: > 1 } selection || !selection.Contains(source))
            return null;
        var rows = selection.Snapshot()
            .Where(r => r < player.QueueRows.Count && player.GetQueueRowKind(r) != QueueRowKind.Current)
            .ToArray();
        return rows.Length > 1 && Array.IndexOf(rows, source) >= 0 ? rows : null;
    }

    private void OnQueueDragListReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_queueDragTrack == null && _queuePendingCollapseRow < 0 && _queuePressedRow == null) return;
        var pressed = _queuePressedRow;
        _queuePressedRow = null;
        if (_queueDragActive)
        {
            BeginQueueSettle();
            if (sender is ListBox list && ReferenceEquals(e.Pointer.Captured, list)) e.Pointer.Capture(null);
        }
        else
        {
            ResetQueueDragState();
            // A plain click (no drag) on a row of a multi-selection selects just that row.
            if (_queuePendingCollapseRow >= 0 && _queueSelection is { } selection
                && pressed != null
                && this.FindControl<ListBox>("QueuePopupListBox") is { } listBox
                && QueueRowIndex(listBox, pressed) is var row and >= 0)
            {
                selection.SelectOnly(row);
                SyncQueueSelectionVisuals(listBox);
            }
        }
        _queuePendingCollapseRow = -1;
    }

    private void OnQueueDragListCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!ReferenceEquals(e.Source, sender) || !_queueDragActive) return;
        // Releasing the capture on drop raises this too; the glide owns cleanup then.
        if (QueueLiquid is { IsSettling: true }) return;
        // Otherwise lost capture is a cancel: restore visuals without performing the move.
        ResetQueueDragState();
    }

    private bool StartQueueDrag(Control rowControl, ListBox listBox, Grid wrapper, PointerEventArgs e,
        LiquidReorder liquid, PlayerViewModel player)
    {
        if (this.FindControl<Border>("QueueDragPreview") is not { } preview || _queueDragTrack == null) return false;
        var source = QueueDragSourceIndex(player, listBox);
        if (source < 0) return false;
        _queueDragActive = true;

        // The list holds the capture, so the move/release events keep coming when the pointer
        // leaves the row, or the row its container (the edge scroll recycles it).
        e.Pointer.Capture(listBox);

        preview.DataContext = _queueDragTrack;
        _queueDragRowHeight = rowControl.Bounds.Height;
        var first = listBox.GetRealizedContainers().FirstOrDefault(c => c.IsVisible);
        liquid.Pitch = first == null ? 0 : first.Bounds.Height + first.Margin.Top + first.Margin.Bottom;
        liquid.SourceIndex = source;
        _queueDragBlock = QueueDragBlock(player, source);
        _queueDragBlockSource = source;
        liquid.SourceRows = _queueDragBlock;
        // Before the first move the block keeps its place (contiguous rows don't shift).
        liquid.TargetIndex = _queueDragBlock is { } block
            ? Math.Clamp(source - Array.IndexOf(block, source), 0, Math.Max(0, player.QueueRows.Count - block.Length))
            : source;
        if (this.FindControl<Border>("QueueDragCount") is { } badge)
        {
            badge.IsVisible = _queueDragBlock != null;
            if (badge.Child is TextBlock count)
                count.Text = (_queueDragBlock?.Length ?? 1).ToString(System.Globalization.CultureInfo.CurrentCulture);
        }
        _queueDragCardLead = FillQueueDragCard(player, _queueDragBlock, source, liquid.Pitch);
        // Start exactly over the grabbed row so the lift reads as the row rising.
        var rowTop = rowControl.TranslatePoint(new Point(0, 0), wrapper)?.Y
                     ?? e.GetPosition(wrapper).Y - _queueDragRowOffsetY;
        _queueDragCardTop = rowTop;
        _queueDragPointerY = e.GetPosition(listBox).Y;
        liquid.Begin(rowTop - _queueDragCardLead);
        return true;
    }

    /// <summary>
    /// GitHub #325: the card carries every row of the dragged block, in queue order, stacked at
    /// the list's row pitch, so each song sits over its own slot of the gap the block opens (only
    /// the held row showed before, the rest of the gap read as empty space). The held row is the
    /// card's own (with the count badge); the others are built from QueueDragCardRow around it.
    /// Rows farther from the held one than the window is tall can never be on screen while the
    /// pointer is in the window, so they are left out (Ctrl+A on a long queue would build them
    /// all). Returns how far the card reaches above the held row.
    /// </summary>
    private double FillQueueDragCard(PlayerViewModel player, int[]? block, int source, double pitch)
    {
        ClearQueueDragCardRows();
        if (block == null || pitch <= 0
            || this.FindControl<StackPanel>("QueueDragRows") is not { } stack
            || this.FindControl<Grid>("QueueDragHeldRow") is not { } held
            || this.FindControl<Border>("QueueDragPreview")?.Resources["QueueDragCardRow"] is not Avalonia.Controls.Templates.IDataTemplate template)
            return 0;
        var rank = Array.IndexOf(block, source);
        if (rank < 0) return 0;
        stack.Spacing = Math.Max(0, pitch - held.Height);
        var reach = (int)Math.Ceiling(Bounds.Height / pitch) + 1;
        var first = Math.Max(0, rank - reach);
        var last = Math.Min(block.Length - 1, rank + reach);
        var rows = player.QueueRows;
        Control? Build(int k)
        {
            if (block[k] >= rows.Count || template.Build(rows[block[k]]) is not { } row) return null;
            row.DataContext = rows[block[k]];
            return row;
        }
        var above = 0;
        for (var k = rank - 1; k >= first; k--)
        {
            if (Build(k) is not { } row) continue;
            stack.Children.Insert(0, row);
            above++;
        }
        for (var k = rank + 1; k <= last; k++)
            if (Build(k) is { } row) stack.Children.Add(row);
        return above * pitch;
    }

    /// <summary>Takes the carried rows off the card, leaving the held row.</summary>
    private void ClearQueueDragCardRows()
    {
        if (this.FindControl<StackPanel>("QueueDragRows") is not { } stack) return;
        for (var i = stack.Children.Count - 1; i >= 0; i--)
            if (stack.Children[i].Name != "QueueDragHeldRow") stack.Children.RemoveAt(i);
    }

    private void QueueDragFrameRequest()
    {
        if (!_queueDragActive || _queueDragFrameQueued) return;
        _queueDragFrameQueued = true;
        _queueDragLastFrameTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        RequestAnimationFrame(QueueDragFrame);
    }

    /// <summary>GitHub #246: edge scroll while the card is held near the list's top or bottom
    /// (QueueBandAutoScroll: faster the deeper the pointer is; it stops with the drag).</summary>
    private void QueueDragFrame(TimeSpan _)
    {
        _queueDragFrameQueued = false;
        if (!_queueDragActive || DataContext is not MainWindowViewModel vm
            || _queueLiquid is not { IsDragging: true } liquid) return;

        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        // Real elapsed time, clamped so a stalled UI thread can't produce one giant jump.
        var dt = Math.Min((now - _queueDragLastFrameTicks) / (double)System.Diagnostics.Stopwatch.Frequency, 0.1);
        _queueDragLastFrameTicks = now;
        if (this.FindControl<ListBox>("QueuePopupListBox") is { } listBox
            && this.FindControl<Grid>("QueueListWrapper") is { } wrapper
            && listBox.FindDescendantOfType<ScrollViewer>() is { } scroller)
        {
            var delta = QueueBandAutoScroll.Step(_queueDragPointerY, listBox.Bounds.Height, QueueBandEdge, dt);
            if (delta != 0)
            {
                var max = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                var next = Math.Clamp(scroller.Offset.Y + delta, 0, max);
                if (Math.Abs(next - scroller.Offset.Y) > 0.01)
                {
                    scroller.Offset = scroller.Offset.WithY(next);
                    // Realize/arrange the rows at the new offset before measuring off them.
                    listBox.UpdateLayout();
                    UpdateQueueDragTarget(liquid, vm.Player, listBox, wrapper);
                }
            }
        }
        _queueDragFrameQueued = true;
        RequestAnimationFrame(QueueDragFrame);
    }

    /// <summary>Release: glide the card into the open gap; the move commits when it lands.</summary>
    private void BeginQueueSettle()
    {
        var wrapper = this.FindControl<Grid>("QueueListWrapper");
        var listBox = this.FindControl<ListBox>("QueuePopupListBox");
        if (DataContext is not MainWindowViewModel vm || wrapper == null || listBox == null
            || _queueDragTrack == null || QueueLiquid is not { } liquid)
        {
            ResetQueueDragState();
            return;
        }

        // Re-resolve the source index from the dragged row at drop time. The
        // press-time index goes stale: a drag lasts long enough for a track transition
        // (UpNext.RemoveAt(0)) or a queued radio refill to shift everything, and the
        // trusted index then moved the wrong track — the bounds checks prevented a crash
        // but not the wrong move.
        var track = _queueDragTrack;
        var from = QueueDragSourceIndex(vm.Player, listBox);
        if (from < 0)
        {
            ResetQueueDragState();
            return;
        }
        var selection = _queueSelection;
        var wasSelected = selection?.Contains(from) == true;

        // GitHub #85: a row dragged out of a multi-selection carries the whole selection.
        // GitHub #246: the rows were lifted out together (the card shows the grabbed row and
        // their count) and TargetIndex is where the first of them lands in the list without
        // them; MoveQueueRows takes an INSERTION index in the current rows, so it is mapped
        // back. The rows' tracks are snapshotted so a queue that shifted during the glide (a
        // track advancing) skips the move, as the single-row path does.
        var block = QueueDragBlock(vm.Player, from);
        var blockTracks = block?.Select(i => vm.Player.QueueRows[i]).ToList();
        int to, insertIndex, landingRow;
        if (block != null)
        {
            var blockAt = Math.Clamp(liquid.TargetIndex, 0, Math.Max(0, vm.Player.QueueRows.Count - block.Length));
            liquid.SourceRows = block;
            liquid.TargetIndex = blockAt;
            insertIndex = LiquidReorder.InsertIndexFor(block, blockAt);
            // The card is the grabbed row: it lands at its own place in the block.
            landingRow = blockAt + Math.Max(0, Array.IndexOf(block, from));
            to = blockAt;
        }
        else
        {
            to = Math.Clamp(liquid.TargetIndex, 0, Math.Max(0, vm.Player.QueueRows.Count - 1));
            liquid.SourceRows = null;
            liquid.TargetIndex = to;
            insertIndex = to > from ? to + 1 : to;
            landingRow = to;
        }
        liquid.SourceIndex = from;

        // The landing spot is the target slot's layout position (its row is sliding away
        // from it), plus the row card's own 1px top margin inside the item.
        // GitHub #325: the card reaches above the held row by the carried rows before it.
        var landing = LiquidReorder.SlotTop(listBox, landingRow, wrapper) is { } top
            ? top + 1 - _queueDragCardLead
            : liquid.CardY;
        _queueDragActive = false;
        _queueDragTrack = null;
        _queueDragRow = null;
        _queueDragBlock = null;
        liquid.Settle(landing, () =>
        {
            // By row (GitHub #134): with Keep Played Songs on, played rows and Up Next rows
            // move around the playing one, which stays put (MoveQueueRows skips it).
            var rows = vm.Player.QueueRows;
            if (block != null && blockTracks != null)
            {
                var unchanged = Enumerable.Range(0, block.Length)
                    .All(k => block[k] < rows.Count && ReferenceEquals(rows[block[k]], blockTracks[k]));
                if (!unchanged) return;
                var landAt = vm.Player.MoveQueueRows(block, insertIndex);
                if (landAt >= 0) selection?.Select(Enumerable.Range(landAt, block.Length));
            }
            // By reference at the row, not IndexOf: a track queued twice is two rows.
            else if (from != to && from < rows.Count && ReferenceEquals(rows[from], track))
            {
                vm.Player.MoveQueueRow(from, to);
                // The move is a remove + insert, which drops the row from the selection.
                if (wasSelected) selection?.SelectOnly(to);
            }
            RefreshQueueSelectionVisuals();
        });
    }

    private void ResetQueueDragState()
    {
        QueueLiquid?.Cancel();
        _queueDragActive = false;
        _queueDragTrack = null;
        _queueDragRow = null;
        _queueDragBlock = null;
        _queueDragCardLead = 0;
    }

    // ── GitHub #88: rubber-band selection ────────────────────────────────────
    // A band starts from the popup's empty space (the row gutters, below the last row) or
    // from a Ctrl/Shift press on a row; a plain press on a row stays click / drag-to-reorder.
    // Rows are virtualized, so the band's start is kept in fractional ROW units measured off
    // a realized row (rows are a fixed height). That keeps it pinned to its rows while the
    // list auto-scrolls under a band held near the top or bottom edge.

    private const double QueueBandEdge = 28.0;
    private bool _queueBandPending;
    private bool _queueBandActive;
    private bool _queueBandClearOnClick;
    private Point _queueBandStartPos;
    private double _queueBandStartRow;
    private Point _queueBandLastPos;
    private int[]? _queueBandKeep;
    // Band auto-scroll runs on the compositor frame clock (one step per rendered frame) —
    // a 16 ms DispatcherTimer on Windows lands on the 15.6 ms USER-timer grid and ticked at
    // 41–48/s with uneven 16/31 ms steps. One frame in flight at a time; the loop ends
    // itself when the band is released.
    private bool _queueBandFrameQueued;
    private long _queueBandLastFrameTicks;

    /// <summary>First on-screen realized row: its index, its top (margin included) in
    /// <paramref name="listBox"/> coordinates, and the row pitch.</summary>
    private static bool TryQueueRowMetrics(ListBox listBox, out int index, out double top, out double pitch)
    {
        index = -1; top = 0; pitch = 0;
        foreach (var container in listBox.GetRealizedContainers())
        {
            var i = listBox.IndexFromContainer(container);
            if (i < 0 || !container.IsVisible || (index >= 0 && i >= index)) continue;
            if (container.TranslatePoint(new Point(0, 0), listBox) is not { } p) continue;
            var h = container.Bounds.Height + container.Margin.Top + container.Margin.Bottom;
            // Skip a container kept realized far off-screen (e.g. the focused one).
            if (h <= 0 || p.Y + h < -h || p.Y > listBox.Bounds.Height + h) continue;
            index = i;
            top = p.Y - container.Margin.Top;
            pitch = h;
        }
        return index >= 0;
    }

    private void OnQueueBandPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not ListBox listBox || _queueSelection is null) return;
        if (e.Pointer.Type == PointerType.Touch) return;
        if (!e.GetCurrentPoint(listBox).Properties.IsLeftButtonPressed) return;
        if (QueueLiquid is { IsSettling: true }) return;

        var onRow = (e.Source as Visual)?.GetSelfAndVisualAncestors()
            .Any(v => v is Border b && b.Classes.Contains("queue-row")) == true;
        var modifiers = e.KeyModifiers & (PlatformHelper.PrimaryModifier | KeyModifiers.Shift);
        if (onRow && modifiers == KeyModifiers.None) return;

        var pos = e.GetPosition(listBox);
        if (!TryQueueRowMetrics(listBox, out var index, out var top, out var pitch)) return;

        _queueBandPending = true;
        _queueBandActive = false;
        _queueBandClearOnClick = !onRow && modifiers == KeyModifiers.None;
        _queueBandStartPos = _queueBandLastPos = pos;
        _queueBandStartRow = index + (pos.Y - top) / pitch;
        // The row press handler already ran (it sits deeper), so a Ctrl/Shift band keeps
        // what that click just selected.
        _queueBandKeep = modifiers != KeyModifiers.None ? _queueSelection.Snapshot() : null;
    }

    private void OnQueueBandMoved(object? sender, PointerEventArgs e)
    {
        if (!_queueBandPending || sender is not ListBox listBox) return;
        var pos = e.GetPosition(listBox);
        if (!_queueBandActive)
        {
            if (!e.GetCurrentPoint(listBox).Properties.IsLeftButtonPressed)
            {
                EndQueueBand();
                return;
            }
            if (Math.Abs(pos.X - _queueBandStartPos.X) < QueueDragThreshold &&
                Math.Abs(pos.Y - _queueBandStartPos.Y) < QueueDragThreshold)
                return;
            _queueBandActive = true;
            e.Pointer.Capture(listBox);
            _queueBandLastFrameTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            QueueBandFrameRequest();
        }
        _queueBandLastPos = pos;
        UpdateQueueBand(listBox);
        e.Handled = true;
    }

    private void OnQueueBandReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_queueBandPending) return;
        var wasActive = _queueBandActive;
        // A plain click on empty space (no band) clears the selection, like a file list.
        if (!wasActive && _queueBandClearOnClick && _queueSelection is { } selection
            && sender is ListBox listBox)
        {
            selection.Clear();
            SyncQueueSelectionVisuals(listBox);
        }
        EndQueueBand();
        if (wasActive)
        {
            e.Pointer.Capture(null);
            e.Handled = true;
        }
    }

    private void OnQueueBandCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!ReferenceEquals(e.Source, sender) || !_queueBandActive) return;
        EndQueueBand();
    }

    private void UpdateQueueBand(ListBox listBox)
    {
        if (_queueSelection is not { } selection
            || !TryQueueRowMetrics(listBox, out var index, out var top, out var pitch))
            return;

        var currentRow = index + (_queueBandLastPos.Y - top) / pitch;
        selection.SelectBand((int)Math.Floor(_queueBandStartRow), (int)Math.Floor(currentRow), _queueBandKeep);
        SyncQueueSelectionVisuals(listBox);

        if (this.FindControl<Grid>("QueueListWrapper") is not { } wrapper
            || this.FindControl<Border>("QueueMarquee") is not { } marquee)
            return;
        // The start row may have scrolled away: draw the band clipped to the list.
        var startY = top + (_queueBandStartRow - index) * pitch;
        var y1 = Math.Clamp(Math.Min(startY, _queueBandLastPos.Y), 0, listBox.Bounds.Height);
        var y2 = Math.Clamp(Math.Max(startY, _queueBandLastPos.Y), 0, listBox.Bounds.Height);
        var x1 = Math.Clamp(Math.Min(_queueBandStartPos.X, _queueBandLastPos.X), 0, listBox.Bounds.Width);
        var x2 = Math.Clamp(Math.Max(_queueBandStartPos.X, _queueBandLastPos.X), 0, listBox.Bounds.Width);
        if (listBox.TranslatePoint(new Point(x1, y1), wrapper) is not { } origin) return;
        marquee.Margin = new Thickness(origin.X, origin.Y, 0, 0);
        marquee.Width = x2 - x1;
        marquee.Height = y2 - y1;
        marquee.IsVisible = true;
    }

    private void QueueBandFrameRequest()
    {
        if (!_queueBandActive || _queueBandFrameQueued) return;
        _queueBandFrameQueued = true;
        RequestAnimationFrame(QueueBandFrame);
    }

    private void QueueBandFrame(TimeSpan _)
    {
        _queueBandFrameQueued = false;
        if (!_queueBandActive) return;

        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        // Real elapsed time, clamped so a stalled UI thread can't produce one giant jump.
        var dt = Math.Min((now - _queueBandLastFrameTicks) / (double)System.Diagnostics.Stopwatch.Frequency, 0.1);
        _queueBandLastFrameTicks = now;

        if (this.FindControl<ListBox>("QueuePopupListBox") is { } listBox
            && listBox.FindDescendantOfType<ScrollViewer>() is { } scroller)
        {
            var delta = QueueBandAutoScroll.Step(_queueBandLastPos.Y, listBox.Bounds.Height, QueueBandEdge, dt);
            if (delta != 0)
            {
                var max = Math.Max(0, scroller.Extent.Height - scroller.Viewport.Height);
                var next = Math.Clamp(scroller.Offset.Y + delta, 0, max);
                if (Math.Abs(next - scroller.Offset.Y) > 0.01)
                {
                    scroller.Offset = scroller.Offset.WithY(next);
                    // Realize/arrange the rows at the new offset before measuring off them.
                    listBox.UpdateLayout();
                    UpdateQueueBand(listBox);
                }
            }
        }

        QueueBandFrameRequest();
    }

    private void EndQueueBand()
    {
        _queueBandPending = false;
        _queueBandActive = false;
        _queueBandKeep = null;
        if (this.FindControl<Border>("QueueMarquee") is { } marquee)
            marquee.IsVisible = false;
    }

    protected override void OnLoaded(RoutedEventArgs e)
    {
        base.OnLoaded(e);

        Helpers.DragFileBehavior.DragPreviewStarted += OnDragPreviewStarted;
        Helpers.DragFileBehavior.DragPreviewEnded += OnDragPreviewEnded;
        Closed += (_, _) =>
        {
            Helpers.DragFileBehavior.DragPreviewStarted -= OnDragPreviewStarted;
            Helpers.DragFileBehavior.DragPreviewEnded -= OnDragPreviewEnded;
        };

        // Register drag-drop for file import on both the Window and root Panel.
        // AllowDrop must be set on the actual hit-test target, not just the Window.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnWindowDragOver, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(DragDrop.DropEvent, OnWindowDrop, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(DragDrop.DragLeaveEvent, OnWindowDragLeave, RoutingStrategies.Tunnel, handledEventsToo: true);

        // The window's root Panel (RootPanel now sits one level down, in AppContentLayer).
        var rootPanel = Content as Panel;
        if (rootPanel != null)
        {
            DragDrop.SetAllowDrop(rootPanel, true);
            // DragEnter too: crossing into another element raises DragLeave + DragEnter, not
            // DragOver, and the overlay / lit drop target must survive the crossing.
            rootPanel.AddHandler(DragDrop.DragEnterEvent, OnWindowDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
            rootPanel.AddHandler(DragDrop.DragOverEvent, OnWindowDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
            rootPanel.AddHandler(DragDrop.DropEvent, OnWindowDrop, RoutingStrategies.Bubble, handledEventsToo: true);
            rootPanel.AddHandler(DragDrop.DragLeaveEvent, OnWindowDragLeave, RoutingStrategies.Bubble, handledEventsToo: true);
        }

        // GitHub #71 (3): rows dragged from any library page drop onto the queue popup.
        // GitHub #189: so do files and folders from outside the app, and both land where the
        // insertion line shows (the window handlers above route them, QueueDropTarget).
        if (this.FindControl<ListBox>("QueuePopupListBox") is { } queueDropTarget)
        {
            DragDrop.SetAllowDrop(queueDropTarget, true);
            if (this.FindControl<Border>("QueueDropLine") is { } dropLine)
            {
                var popupDrop = new QueueDropTarget(queueDropTarget, dropLine,
                    row => (DataContext as MainWindowViewModel)?.Player.QueueInsertRowToUpNextIndex(row) ?? 0,
                    index => (DataContext as MainWindowViewModel)?.Player.UpNextIndexToQueueRow(index) ?? index,
                    () => DataContext is MainWindowViewModel { Player.IsQueuePopupOpen: true })
                {
                    Priority = 1, // the panel sits over the page, the Queue page's list included
                    AcceptsInternalRows = true,
                };
                QueueDropTarget.Register(popupDrop);
                Closed += (_, _) => QueueDropTarget.Unregister(popupDrop);
            }
            // GitHub #88 rubber band. handledEventsToo: rows / ListBoxItems handle presses.
            queueDropTarget.AddHandler(PointerPressedEvent, OnQueueBandPressed, RoutingStrategies.Bubble, handledEventsToo: true);
            queueDropTarget.AddHandler(PointerMovedEvent, OnQueueBandMoved, RoutingStrategies.Bubble, handledEventsToo: true);
            queueDropTarget.AddHandler(PointerReleasedEvent, OnQueueBandReleased, RoutingStrategies.Bubble, handledEventsToo: true);
            queueDropTarget.AddHandler(PointerCaptureLostEvent, OnQueueBandCaptureLost, RoutingStrategies.Direct);
            // Row drag-to-reorder: the row takes the press, the list the rest (GitHub #246).
            queueDropTarget.AddHandler(PointerMovedEvent, OnQueueDragListMoved, RoutingStrategies.Bubble, handledEventsToo: true);
            queueDropTarget.AddHandler(PointerReleasedEvent, OnQueueDragListReleased, RoutingStrategies.Bubble, handledEventsToo: true);
            queueDropTarget.AddHandler(PointerCaptureLostEvent, OnQueueDragListCaptureLost, RoutingStrategies.Direct);
        }
    }

    // Backdrop click closes the Settings modal; clicks inside the card are swallowed.
    private void OnSettingsBackdropTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
            vm.IsSettingsModalOpen = false;
    }

    private void OnSettingsCardTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;
    }

    // ── Artist About pop-up (owner 11-30) ──
    // The Settings sheet's way of showing a sheet, on its scrim: the same live blur and stand-in
    // (the Hole is this card's frost while it is up), the same retake hold while its text scrolls,
    // the same SheetCover notices to what lies under it, the same 140 ms fade and scale.

    private void InitializeArtistAboutSheet()
    {
        _aboutOverlay = this.FindControl<Border>("ArtistAboutOverlay");
        _aboutSheet = this.FindControl<Panel>("ArtistAboutSheet");
        _aboutCard = this.FindControl<Border>("ArtistAboutCard");
        _aboutGlass = this.FindControl<Controls.GlassPanel>("ArtistAboutGlass");
        _aboutView = this.FindControl<ArtistAboutSheetView>("ArtistAboutView");
        if (_aboutCard != null) _settingsScrim?.HoldRetakesWhileScrolling(_aboutCard);
        if (_aboutOverlay != null)
            _aboutOverlay.SizeChanged += (_, e) => SizeArtistAboutSheet(e.NewSize.Height);
    }

    /// <summary>At most 80 % of the window's height (and inside its 24 px margins); the text scrolls
    /// inside the card past that.</summary>
    internal static double ArtistAboutMaxHeight(double windowHeight) =>
        Math.Max(0, Math.Min(windowHeight * 0.8, windowHeight - 48));

    private void SizeArtistAboutSheet(double height)
    {
        if (_aboutSheet != null && height > 0) _aboutSheet.MaxHeight = ArtistAboutMaxHeight(height);
    }

    private void OnArtistAboutPageChanged(MainWindowViewModel vm)
    {
        if (_aboutOverlay == null || _aboutView == null) return;
        if (vm.ArtistAboutPage is { } page)
        {
            var reopened = _aboutOverlay.IsVisible;
            _aboutView.DataContext = page;
            _aboutView.ResetScroll();
            if (!reopened) _aboutFocusReturn = FocusManager?.GetFocusedElement();
            if (_settingsScrim != null) _settingsScrim.Hole = _aboutGlass;
            SizeArtistAboutSheet(_aboutOverlay.Bounds.Height > 0 ? _aboutOverlay.Bounds.Height : Bounds.Height);
            _aboutOverlay.IsVisible = true;
            SetSettingsScrim(visible: true, opacity: null);
            RevealArtistAboutSheet();
            return;
        }

        // Mirror of the open, then out of the tree once the 140 ms transitions have played.
        var closeEpoch = ++_aboutSheetEpoch;
        if (!vm.IsSettingsModalOpen) SetSettingsScrim(visible: null, opacity: 0);
        SetArtistAboutSheet(shown: false);
        if (_aboutFocusReturn is Visual { IsEffectivelyVisible: true } back && back.IsAttachedToVisualTree())
            (back as IInputElement)?.Focus();
        _aboutFocusReturn = null;
        Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            if (closeEpoch != _aboutSheetEpoch || DataContext is not MainWindowViewModel m || m.IsArtistAboutOpen) return;
            if (_aboutOverlay != null) _aboutOverlay.IsVisible = false;
            _aboutGlass?.ReleaseBackdropCopy(); // as the Settings card's frost
            // A closed pop-up holds no page (the page may leave the history and be disposed).
            if (_aboutView != null) _aboutView.DataContext = null;
            if (!m.IsSettingsModalOpen)
            {
                SetSettingsScrim(visible: false, opacity: null);
                _settingsScrim?.Release();
                if (_settingsScrim != null) _settingsScrim.Hole = _settingsGlass;
            }
        }, TimeSpan.FromMilliseconds(150));
    }

    /// <summary>RevealSettingsSheet for the About pop-up: waits for the scrim (at most its budget,
    /// normally a frame), then fades the scrim in and plays the card's entrance. A close in the
    /// meantime wins.</summary>
    private async void RevealArtistAboutSheet()
    {
        try
        {
            var epoch = ++_aboutSheetEpoch;
            if (_settingsScrim is { HasSnapshot: false } scrim)
                await scrim.PrepareAsync();
            else
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Render);
            if (epoch != _aboutSheetEpoch || DataContext is not MainWindowViewModel { IsArtistAboutOpen: true })
                return;
            SetSettingsScrim(visible: null, opacity: 1);
            SetArtistAboutSheet(shown: true);
            _aboutView?.FocusContent();
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MainWindow] About pop-up reveal failed: {ex.Message}");
        }
    }

    /// <summary>Card fade/scale and its frost's, together (SetSettingsSheet's pair).</summary>
    private void SetArtistAboutSheet(bool shown)
    {
        var scale = Avalonia.Media.Transformation.TransformOperations.Parse(shown ? "scale(1)" : "scale(0.96)");
        if (_aboutCard != null)
        {
            _aboutCard.Opacity = shown ? 1 : 0;
            _aboutCard.RenderTransform = scale;
        }
        if (_aboutGlass != null)
        {
            _aboutGlass.Fade = shown ? 1 : 0;
            _aboutGlass.RenderTransform = scale;
        }
    }

    // A click on the blurred app around the pop-up closes it; clicks in the card are its own
    // (OnSettingsCardTapped).
    private void OnArtistAboutBackdropTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) vm.CloseArtistAboutCommand.Execute(null);
    }

    /// <summary>The View menu's "View Options" row (Songs): the menu closes before the row's
    /// command opens the dialog, or it would stay open behind it.</summary>
    private void OnSongsViewOptionsRowClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (this.FindControl<Button>("ViewMenuButton")?.Flyout is { } flyout) flyout.Hide();
    }
}
