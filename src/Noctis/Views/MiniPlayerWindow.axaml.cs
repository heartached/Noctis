using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.ViewModels;

namespace Noctis.Views;

/// <summary>
/// Resizable always-on-top "liquid glass" mini player. The layout morphs between
/// five forms based on the window size (see <see cref="MiniPlayerViewModel.ComputeForm"/>):
/// tiny icon, horizontal bar, vertical card, tall large-icon, and a split lyrics view.
/// The "…" menu opens bottom-sheet layers (library search / queue / volume) over the
/// card. Opened/closed by the mini player button in the bottom player bar; closing it
/// restores the main window (handled by <see cref="MainWindow.ToggleMiniPlayer"/>).
/// </summary>
public partial class MiniPlayerWindow : Window
{
    private const int CloseAnimationMs = 170;
    private bool _closeAnimationDone;

    // Set when the window had to fall back to an opaque surface (no Linux compositor, or the
    // platform granted no transparency), in which case the card is squared off and must stay
    // that way through resizes.
    private bool _squareCard;
    // The opaque surface was asked for up front (no Linux compositor / NOCTIS_MINI_OPAQUE):
    // the hint is None for good, so nothing that is granted later can round the card again.
    private bool _forcedOpaque;

    /// <summary>The window colour of the opaque fallback (the dark glass card's base).</summary>
    // Immutable: a shared SolidColorBrush belongs to the thread that made it, and a window
    // on another UI thread (each headless test session has its own) threw on first paint.
    private static readonly IBrush OpaqueFallbackBrush =
        new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse("#FF141418"));

    // Debounce for the viewport-derived lyric font size (see LyricsScroll.SizeChanged).
    private Avalonia.Threading.DispatcherTimer? _lyricsFontTimer;
    private double _pendingLyricsFontSize = 21;

    // ── Flowing-artwork background (mini copy of the lyrics page's FlowBackdrop) ──
    // The same FlowingArtworkAnimator as the page and the panel; it only runs while
    // the Lyrics form, the Artwork background mode and the setting are all active,
    // so the other forms never pay for it.
    private FlowingArtworkAnimator? _flow;

    // ── Frost bands (Large icon + Lyrics forms) ──
    // Per-form brushes whose stops are re-derived from the controls' pixel height on
    // every resize (MiniFrostBand), replacing the fixed-fraction shared resources.
    private readonly LinearGradientBrush _largeFrostMask = MiniFrostBand.CreateMask();
    private readonly LinearGradientBrush _largeFrostScrim = MiniFrostBand.CreateScrim();
    private readonly LinearGradientBrush _lyricsFrostMask = MiniFrostBand.CreateMask();
    private readonly LinearGradientBrush _lyricsFrostScrim = MiniFrostBand.CreateScrim();

    // ── Form morphing ──
    // Poses the form roots animate between. Hidden forms sit at Enter, so showing one is
    // just "ease to Rest"; the one leaving eases to Exit and is collapsed afterwards.
    private static readonly Avalonia.Media.Transformation.TransformOperations FormPoseRest =
        Avalonia.Media.Transformation.TransformOperations.Parse("scale(1)");
    private static readonly Avalonia.Media.Transformation.TransformOperations FormPoseEnter =
        Avalonia.Media.Transformation.TransformOperations.Parse("scale(1.03)");
    private static readonly Avalonia.Media.Transformation.TransformOperations FormPoseExit =
        Avalonia.Media.Transformation.TransformOperations.Parse("scale(0.97)");
    // Must match the .form-root transition duration in XAML.
    private static readonly TimeSpan FormFadeDuration = TimeSpan.FromMilliseconds(180);
    private MiniPlayerForm? _visibleForm;

    // ── Eased window resize (menu jumps) ──
    private int _resizeAnimationGeneration;
    private bool _suppressPlacementCapture;

    // ── Drawer expansion ──
    // The drawer adds height to the WINDOW rather than covering the player, so these track
    // how much of the current geometry belongs to it. Placement is persisted with both
    // backed out, or quitting with the queue open would restore an oversized empty card.
    private double _drawerHeight;
    /// <summary>Upward shift the open drawer needed, in screen pixels (like Position).</summary>
    private double _drawerShiftY;

    private MiniPlayerViewModel? Vm => DataContext as MiniPlayerViewModel;

    /// <summary>Every form's seek slider (one per form and design, all the same shared class).</summary>
    internal Slider[] SeekSliders => new[] { BarSeekSlider, CardSeekSlider, LargeSeekSlider, LyricsSeekSlider, PillSeekSlider, SleeveSeekSlider };

    /// <summary>Every volume slider: the Full Artwork card's permanent bar and each form's swap-in row.</summary>
    internal Slider[] VolumeSliders => new[] { LargeVolumeSlider, BarVolumeSlider, CardVolumeSlider, LyricsVolumeSlider, PillVolumeSlider, SleeveVolumeSlider };

    /// <summary>Every form's transport row (shuffle | prev play next | repeat).</summary>
    internal Grid[] TransportRows => new[] { BarTransport, CardTransport, LargeTransport, LyricsTransport, PillTransport, SleeveTransport };

    public MiniPlayerWindow()
    {
        _lyricsScroll = new LyricsScrollDriver(this, () => LyricsScroll, () => LyricsItems,
            () => LyricsStack.Margin.Top, () => LyricsScrollDriver.PageAnchorRatio,
            () => Vm?.Lyrics, m => LyricsView.Trace("mini " + m));
        InitializeComponent();
        _classicMinSize = new Size(MinWidth, MinHeight);
        _classicMaxSize = new Size(MaxWidth, MaxHeight);
        // The page's manual-scroll detection and Ctrl+wheel timing offset (LyricsScrollDriver).
        LyricsScroll.PropertyChanged += OnLyricsOffsetChanged;
        LyricsScroll.AddHandler(PointerWheelChangedEvent, OnLyricsOffsetWheel, RoutingStrategies.Tunnel);
        // Plugin API 1.8: a lyrics renderer chosen in Settings draws these lines (none: untouched).
        Controls.PluginLyricLines.Attach(LyricsItems, Noctis.Plugins.LyricsSurface.MiniPlayer, () => (DataContext as MiniPlayerViewModel)?.Lyrics);

        // Per-pixel transparency by default — OS acrylic (AcrylicBlur) tints the WHOLE
        // window rect, which painted the transparent corners outside the rounded
        // card as black squares. The simulated glass layers in XAML carry the look.
        // The opt-in "Frosted background" setting (Windows only) asks for the OS blur
        // anyway; see ApplyTransparencyHint.
        //
        // Linux is the awkward case: per-pixel transparency needs a running compositor,
        // and Avalonia's X11 backend doesn't track compositor changes
        // (AvaloniaUI/Avalonia#3300), so without one the surface renders as
        // garbage/see-through (issue #26). This used to go opaque on ALL of Linux, which
        // fixed #26 but left every compositing desktop (KDE, GNOME, …) showing the
        // window's square corners as dark wedges outside the r=28 card. So: ask whether
        // there is actually a compositor, and only fall back when there isn't.
        //
        // NOCTIS_MINI_OPAQUE=1 forces the fallback, for a desktop where transparency
        // still misbehaves (same escape-hatch convention as NOCTIS_SOFTWARE_RENDER).
        var forceOpaque = Environment.GetEnvironmentVariable("NOCTIS_MINI_OPAQUE") == "1";
        // Whatever Avalonia paints behind a window it could not make see-through is this
        // brush (Fluent: the theme's SystemControlBackgroundAltHighBrush); the card's own
        // base colour keeps that from reading as a frame of another colour.
        TransparencyBackgroundFallback = OpaqueFallbackBrush;
        if (forceOpaque || (OperatingSystem.IsLinux() && !PlatformHelper.IsLinuxCompositorRunning()))
        {
            TransparencyLevelHint = new[] { WindowTransparencyLevel.None };
            _forcedOpaque = true;
            SetSquareCard(true);
        }
        else
        {
            ApplyTransparencyHint();
        }

        // Seek commits follow the same BeginSeek/EndSeek protocol as the playback bar
        // so drags update the UI live and send a single debounced seek on release.
        // Every form has its own seek slider; wire all of them the same way.
        foreach (var slider in SeekSliders)
        {
            slider.AddHandler(PointerPressedEvent, OnSeekPointerPressed, RoutingStrategies.Tunnel);
            slider.AddHandler(PointerReleasedEvent, OnSeekPointerReleased, RoutingStrategies.Tunnel);
            slider.PointerCaptureLost += (_, _) => Vm?.Player.EndSeek();
        }

        // Volume sliders commit once on release so VLC isn't hammered with rapid
        // changes mid-drag (anti-crackle), mirroring the playback bar.
        foreach (var slider in VolumeSliders)
        {
            slider.AddHandler(PointerReleasedEvent, (_, _) => Vm?.Player.CommitVolume(), RoutingStrategies.Tunnel);
            slider.PointerCaptureLost += (_, _) => Vm?.Player.CommitVolume();
            // A pointer resting on the swapped-in volume row keeps it up (VolumeAutoHide).
            if (slider.Parent is Control row)
                row.PointerMoved += (_, _) => Vm?.KeepVolumeShown();
        }

        // The "…" menu has light dismiss disabled (it would unmap without the close
        // animation); any press inside the window closes it with the animation instead,
        // and the press is swallowed — the first click only dismisses the menu.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (!MorePopup.IsOpen) return;
            // A popup's input routes through its parent window too, so this handler
            // also sees presses *inside* the menu. Swallowing those killed every menu
            // item (the button never got the press, so no Click ever fired) — leave
            // them alone and let the item's own Click handler close the menu.
            if (e.Source is Visual source &&
                (source == MenuCard || MenuCard.IsVisualAncestorOf(source)))
                return;

            CloseMorePopup($"tunnel source={e.Source?.GetType().Name}");
            e.Handled = true;
        }, RoutingStrategies.Tunnel);

        // Clicking another app entirely never reaches the handler above.
        Deactivated += (_, _) =>
        {
            if (MorePopup.IsOpen) LogMenu("Window.Deactivated", MenuState());
            CloseMorePopup("deactivated");
        };
        Activated += (_, _) =>
        {
            if (MorePopup.IsOpen) LogMenu("Window.Activated", MenuState());
        };
        // GitHub #79 ("…" often shows nothing, Windows 11, not reproducible here): the
        // popup's own lifecycle, next to the open/close requests logged below.
        MorePopup.Opened += (_, _) =>
        {
            LogMenu("Popup.Opened", MenuState());
            SyncFullArtworkChromeHold();
        };
        MorePopup.Closed += (_, _) =>
        {
            LogMenu("Popup.Closed", MenuState());
            SyncFullArtworkChromeHold();
        };

        // Space toggles play/pause app-wide; a focused Button would otherwise eat the
        // KeyDown and click on KeyUp, so both are tunneled (and the search box excluded).
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnPreviewKeyUp, RoutingStrategies.Tunnel);

        // RootBorder's ClipToBounds is off (so the close badge can overhang the corner),
        // which makes these explicit geometries the only thing holding the artwork /
        // acrylic layers to the rounded outline. Kept in sync with the resizable window.
        RootPanel.SizeChanged += (_, e) =>
        {
            UpdateRootClip(e.NewSize);
            // No MaxHeight any more: the drawer no longer competes with the player for the
            // card's height, it adds its own (AnimateDrawer).
        };
        // LargeArtClip / LyricsArtClip need no clip of their own any more: both forms'
        // artwork is now full bleed, so RootPanel's rounded clip above is what rounds it.

        // Nothing is bound until a form is shown (SetFormBound).
        foreach (var root in FormRoots) SetFormBound(root, false);

        _flow = new FlowingArtworkAnimator(this, MiniFlowBackdrop, MiniFlowLayer1, MiniFlowLayer2, MiniBeatGlow, GetBeatContext);

        _classicRootFill = RootBorder.Background;
        _pillSpinner = new CoverSpinner(this, PillCoverSpin);
        // The design ground follows the card's laid-out rect; the drawer palette follows
        // the theme's foreground brushes (they are copied, not aliased).
        LayoutUpdated += (_, _) => SyncDesignGround();
        // Inside a layout pass (SizeChanged) the slab's new rect is absorbed by the same
        // pass; LayoutUpdated above is the catch-all a frame later.
        FormGrid.SizeChanged += (_, _) => SyncDesignGround();
        PillFormRoot.SizeChanged += (_, _) => SyncDesignGround();
        foreach (var row in TransportRows)
            row.SizeChanged += (_, e) => SyncTransportToggles((Grid)e.Source!, e.NewSize.Width);
        SleeveFormRoot.SizeChanged += (_, _) => SyncDesignGround();
        ActualThemeVariantChanged += (_, _) => SyncDrawerPalette();
        SyncDrawerPalette();
        LargeFrostBand.OpacityMask = _largeFrostMask;
        LargeFrostScrim.Background = _largeFrostScrim;
        LyricsFrostBand.OpacityMask = _lyricsFrostMask;
        LyricsFrostScrim.Background = _lyricsFrostScrim;
        LargeIconFormRoot.SizeChanged += (_, _) =>
        {
            UpdateFrostBands();
            SyncFullArtworkAnimatedBox();
        };
        LargeControls.SizeChanged += (_, _) => UpdateFrostBands();
        LyricsArtColumn.SizeChanged += (_, _) => UpdateFrostBands();
        LyricsArtControls.SizeChanged += (_, _) => UpdateFrostBands();

        // WrapPanel word lines must wrap at the visible width — the scroller's padding
        // is not subtracted from the measure width (see the lyrics panel's MaxWidth).
        LyricsScroll.SizeChanged += (_, e) =>
        {
            LyricsItems.MaxWidth = Math.Max(120, e.NewSize.Width - 16);
            // Lyric size follows the viewport, the same way the page derives its 46px
            // from a ~1000px window: 21px suits the canonical 640x412 lyrics form and
            // larger windows get proportionally larger text. The clamp keeps lines
            // wrapping instead of overflowing at either extreme, and MaxWidth above
            // already tracks the viewport, so bigger text just wraps sooner.
            // Debounced, NOT applied per tick: the open/close ease resizes the window
            // every ~16ms, and a FontSize write re-measures every lyric line (word
            // cells, marquees, wrap panels) — doing that mid-ease stuttered the whole
            // transition. MaxWidth stays per-tick (wrap must track the live width);
            // the font settles once, right after the size stops moving.
            var fontScale = Math.Clamp(
                Math.Min(e.NewSize.Height / 390.0, e.NewSize.Width / 350.0), 0.85, 1.6);
            _pendingLyricsFontSize = Math.Round(21 * fontScale);
            if (_lyricsFontTimer == null)
            {
                _lyricsFontTimer = new Avalonia.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(120)
                };
                _lyricsFontTimer.Tick += (_, _) =>
                {
                    _lyricsFontTimer!.Stop();
                    if (Math.Abs(LyricsItems.FontSize - _pendingLyricsFontSize) >= 0.5)
                        LyricsItems.FontSize = _pendingLyricsFontSize;
                    // Re-anchor AFTER the settled layout. The entry jump in
                    // OnEnteredLyricsForm runs while the open ease is still resizing
                    // the window, and the font write above re-measures every line —
                    // either one moves the extent out from under the saved offset,
                    // which left the current lyric parked off-screen after a
                    // close/reopen. Loaded priority so the re-wrap has happened.
                    if (Vm?.IsLyricsForm == true)
                        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                        {
                            if (Vm?.IsLyricsForm == true)
                                CenterActiveLyric(animated: false);
                        }, Avalonia.Threading.DispatcherPriority.Loaded);
                };
            }
            _lyricsFontTimer.Stop();
            _lyricsFontTimer.Start();
            // Run-out padding scaled to the viewport (the window is freely resizable):
            // enough headroom above the first line for it to reach the anchor, and
            // enough tail below the last line to scroll up past it. Without the top
            // half of this, the offset clamp at 0 stalled the first half-viewport of
            // lines against the top edge, where the presenter's clip cut them off.
            var v = e.NewSize.Height;
            // The lyrics page's run-out padding and anchor (LyricsScrollDriver), so the
            // active line lands at the same place in both views.
            LyricsStack.Margin = new Thickness(
                0, Math.Round(v * LyricsScrollDriver.TopPadRatio), 8, Math.Round(v * LyricsScrollDriver.BottomPadRatio));
        };

        // The form follows the window size; ClientSize covers both live resize drags
        // and programmatic jumps (menu → Lyrics).
        Resized += (_, _) =>
        {
            // While a drawer animation drives Window.Height, the sheet takes exactly the
            // height the window has ACTUALLY gained — platform resizes land a frame after
            // the property is set, and sizing the sheet ahead of the real resize squeezed
            // the player area above it on every tick, which read as the card shaking.
            if (_drawerAnim is { } anim && anim.Generation == _resizeAnimationGeneration)
            {
                _drawerHeight = Math.Clamp(ClientSize.Height - anim.FormHeight, 0, anim.MaxDrawer);
                DrawerSheet.Height = _drawerHeight;
            }

            // The drawer's share of the height is NOT part of the form decision — a Bar at
            // 172 plus a 200px queue is 372 and would otherwise silently become a Card.
            Vm?.UpdateFromSize(ClientSize.Width, ClientSize.Height - _drawerHeight);
            SyncChromeScale();
            // A platform resize can land after the glide's last frame: settle once more when the
            // landed size itself arrives (SettleForm).
            if (_pendingSettle is { } settle && Math.Abs(ClientSize.Width - settle.Width) < 1
                && Math.Abs(ClientSize.Height - _drawerHeight - settle.Height) < 1)
            {
                _pendingSettle = null;
                Vm?.SettleForm(settle.Form, settle.Width, settle.Height);
            }
            // An eased jump raises Resized on every frame; persisting each one is pure
            // churn, so the animation captures once when it lands instead.
            if (!_suppressPlacementCapture)
                CapturePlacement();
        };

        // Drag-move and resize both need persisting, and neither is covered by close:
        // the main window shutting down closes this window *after* it has already saved.
        PositionChanged += (_, _) => CapturePlacement();

        DataContextChanged += (_, _) => HookViewModel();

        // What the OS actually granted, for "Copy Logs": on macOS a hint that falls back to
        // None paints the window opaque (square card on a dark rectangle).
        // Discord (BEAGLE): our probe above can call a desktop composited while the platform
        // still grants no transparency (Avalonia's X11 backend asks the _NET_WM_CM_S<n> owner
        // itself, under XWayland too, where WAYLAND_DISPLAY alone made us expect it — and
        // macOS can drop a level). The rounded card then sat on an opaque square of
        // TransparencyBackgroundFallback. What was actually granted decides from here on.
        Opened += (_, _) =>
        {
            LogTransparency("opened");
            ApplyGrantedTransparency(ActualTransparencyLevel);
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property != ActualTransparencyLevelProperty) return;
            LogTransparency("changed");
            if (IsVisible) ApplyGrantedTransparency(ActualTransparencyLevel);
        };

        // The root border starts faded/scaled-down in XAML; flipping the values once
        // the window is shown lets its transitions play the open animation.
        Opened += (_, _) =>
        {
            RootBorder.Opacity = 1;
            RootBorder.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(1)");

            // A fixed design opens at its own size — the stored placement belonged to
            // whatever classic form was last used.
            if (Vm is { IsStyleLocked: true } styled)
            {
                var (w, h) = MiniPlayerViewModel.CanonicalSize(styled.Form);
                Width = w;
                Height = h;
                // The placement check before Show() measured the classic size; keep the
                // design's own size on screen too (GitHub #75). No animation at open.
                if (Screens.ScreenFromWindow(this) is { } screen)
                    Position = MiniPlayerPlacement.Clamp(Position,
                        MiniPlayerPlacement.ToPixels(w, h, screen.Scaling), screen.WorkingArea);
            }
            // Lyrics below opens at its own size, the same way.
            else if (Vm is { IsLyricsBelow: true } below)
            {
                var stored = below.Settings.StoredMiniPlayerLyricsBelowSize ?? MiniPlayerViewModel.LyricsBelowSize;
                var (w, h) = FitToScreen(
                    Math.Max(stored.Width, MiniPlayerViewModel.LyricsBelowMinWidth),
                    Math.Max(stored.Height, MiniPlayerViewModel.LyricsBelowMinHeight));
                Width = w;
                Height = h;
                if (Screens.ScreenFromWindow(this) is { } screen)
                    Position = MiniPlayerPlacement.Clamp(Position,
                        MiniPlayerPlacement.ToPixels(w, h, screen.Scaling), screen.WorkingArea);
            }
            // Full Artwork opens at its own size, the same way: the stored classic size (which
            // MainWindow restored) is what it was entered from.
            else if (Vm is { IsFullArtworkActive: true } full)
            {
                var stored = full.Settings.StoredMiniPlayerFullArtworkSize ?? MiniPlayerViewModel.FullArtworkSize;
                var (w, h) = FitToScreen(stored.Width, stored.Height);
                Width = w;
                Height = h;
                if (Screens.ScreenFromWindow(this) is { } screen)
                    Position = MiniPlayerPlacement.Clamp(Position,
                        MiniPlayerPlacement.ToPixels(w, h, screen.Scaling), screen.WorkingArea);
            }
            Vm?.UpdateFromSize(ClientSize.Width, ClientSize.Height);
            // The roots all start hidden (the .form-root style), and UpdateFromSize only
            // raises Form when it CHANGES — so the opening form has to be shown explicitly
            // or the card comes up empty.
            SyncFormVisual();
            UpdateLyricsSurfaceRegistration();
            UpdateFlowAnimationState();
            if (Vm?.IsLyricsForm == true)
                OnEnteredLyricsForm();

            // Linux: the window manager may not have managed the window when the property was
            // written before the map; the message now reaches it either way.
            if (_x11Below) X11BelowState.Apply(NativeHandle("XID"), true, mapped: true);

            // Only trust Position/ClientSize once the platform window exists; before that
            // they are the pre-realize values and would overwrite a good stored placement.
            _placementTrackable = true;
        };
    }

    // ── Placement persistence ────────────────────────────────

    /// <summary>
    /// False until <see cref="Window.Opened"/>, so the restore that MainWindow applies
    /// before Show() isn't immediately overwritten by a pre-realize resize event.
    /// </summary>
    private bool _placementTrackable;

    /// <summary>
    /// Hands the current geometry to the settings view model, which debounces the write.
    /// Size is in DIPs and position in screen pixels — the same units MainWindow restores
    /// them in.
    /// </summary>
    private void CapturePlacement()
    {
        if (!_placementTrackable) return;
        // Lyrics below keeps its own size (a design under it too): the classic one stays what
        // it was entered from.
        if (Vm is { IsLyricsBelow: true } below)
        {
            below.Settings.SetMiniPlayerLyricsBelowPlacement(
                ClientSize.Width, ClientSize.Height - _drawerHeight, Position.X, Position.Y + _drawerShiftY);
            return;
        }
        // Persist the COLLAPSED geometry: back out the drawer's height and any upward shift
        // it needed to stay on screen, so reopening restores the player, not the expansion.
        // Under a fixed design only the position is written: the stored size is the
        // classic card's, and it is what Classic comes back to (this session or the next).
        if (Vm is { IsStyleLocked: true } styled)
        {
            styled.Settings.SetMiniPlayerPosition(Position.X, Position.Y + _drawerShiftY);
            return;
        }
        // Full Artwork keeps its own size: the classic one stays what it was entered from.
        if (Vm is { IsFullArtworkActive: true } full)
        {
            full.Settings.SetMiniPlayerFullArtworkPlacement(
                ClientSize.Width, ClientSize.Height - _drawerHeight, Position.X, Position.Y + _drawerShiftY);
            return;
        }
        Vm?.Settings.SetMiniPlayerPlacement(
            ClientSize.Width, ClientSize.Height - _drawerHeight,
            Position.X, Position.Y + _drawerShiftY);
    }

    // ── ViewModel wiring ─────────────────────────────────────

    private MiniPlayerViewModel? _hookedVm;

    private void HookViewModel()
    {
        if (_hookedVm != null)
        {
            _hookedVm.PropertyChanged -= OnVmPropertyChanged;
            _hookedVm.Lyrics.PropertyChanged -= OnLyricsPropertyChanged;
            _hookedVm.Lyrics.LyricsSwapped -= OnLyricsSwapped;
            _hookedVm.Lyrics.LyricsWindowMoving -= OnLyricsWindowMoving;
            _hookedVm.Lyrics.LyricsWindowMoved -= OnLyricsWindowMoved;
            _hookedVm.Player.PropertyChanged -= OnPlayerPropertyChanged;
            _hookedVm.Player.Seeked -= OnPlayerSeeked;
            _hookedVm.FormResizeRequested -= OnFormResizeRequested;
            _hookedVm.FullArtworkResizeRequested -= OnFullArtworkResizeRequested;
            _hookedVm.LyricsBelowResizeRequested -= OnLyricsBelowResizeRequested;
            _hookedVm.Settings.PropertyChanged -= OnSettingsPropertyChanged;
        }

        _hookedVm = Vm;
        if (_hookedVm == null) return;

        _lastVmForm = _hookedVm.Form;
        _hookedVm.PropertyChanged += OnVmPropertyChanged;
        _hookedVm.Lyrics.PropertyChanged += OnLyricsPropertyChanged;
        _hookedVm.Lyrics.LyricsSwapped += OnLyricsSwapped;
        _hookedVm.Lyrics.LyricsWindowMoving += OnLyricsWindowMoving;
        _hookedVm.Lyrics.LyricsWindowMoved += OnLyricsWindowMoved;
        _hookedVm.Player.PropertyChanged += OnPlayerPropertyChanged;
        _hookedVm.Player.Seeked += OnPlayerSeeked;
        _hookedVm.FormResizeRequested += OnFormResizeRequested;
        _hookedVm.FullArtworkResizeRequested += OnFullArtworkResizeRequested;
        _hookedVm.LyricsBelowResizeRequested += OnLyricsBelowResizeRequested;
        _hookedVm.Settings.PropertyChanged += OnSettingsPropertyChanged;
        // Before MainWindow restores the stored size: Full Artwork's size is past the
        // classic limits, and the restore clamps to them.
        SyncFullArtwork();
        ApplyLyricsLayout();
        UpdateDesignSegment();
        ApplyTransparencyHint();
        ApplyLayer();
        Classes.Set("plain-track-links", !_hookedVm.Settings.AccentTrackLinks);
        SyncWaveformClass();
        SyncChromeScale();

        // A DataContext arriving after Opened would otherwise leave every form hidden.
        SyncFormVisual();
        UpdateFlowAnimationState();
    }

    /// <summary>Waveform seek bar (GitHub #93) on every form at once: one window class the
    /// shared seek styles key on, instead of a Classes binding per slider.</summary>
    private void SyncWaveformClass() =>
        Classes.Set("waveform-seek", Vm?.Player.WaveformSeekBarEnabled == true);

    // ── Pin (Windows) ──
    // Pinned: no minimize box, so Show desktop / Minimize all pass the window over (it keeps
    // its taskbar button), plus a foreground hook that puts it back on top of a game that
    // raised itself. Unpinned is exactly the old window. Evidence in MiniPlayerPin.

    private TopmostKeeper? _topmostKeeper;

    // ── Layer (GitHub #272): always on top, a normal window, or on the desktop ──
    // Evidence and the per-platform means in MiniPlayerLayers. The pin applies only on top.

    private DesktopLayerKeeper? _desktopKeeper;
    /// <summary>Linux: _NET_WM_STATE_BELOW was asked for (so leaving Desktop removes it).</summary>
    private bool _x11Below;

    private IntPtr NativeHandle(string descriptor) =>
        TryGetPlatformHandle() is { } h && h.HandleDescriptor == descriptor ? h.Handle : IntPtr.Zero;

    private void ApplyLayer()
    {
        var layer = Vm?.Layer ?? Noctis.Models.MiniPlayerLayer.OnTop;
        var desktop = layer == Noctis.Models.MiniPlayerLayer.Desktop;
        // Leaving Desktop, the keeper goes first: it turns every z-order change into
        // HWND_BOTTOM, Avalonia's HWND_TOPMOST included, and a window sent to the bottom
        // loses its topmost status (measured 12-06: Desktop straight to On top stayed at the
        // bottom, not topmost).
        if (!desktop)
        {
            _desktopKeeper?.Dispose();
            _desktopKeeper = null;
        }
        // Topmost next: Avalonia's own NOTOPMOST / _NET_WM_STATE_ABOVE removal then lands
        // before the window is sent below.
        Topmost = MiniPlayerLayers.IsTopmost(layer);
        ApplyPin();

        if (desktop && OperatingSystem.IsWindows())
            _desktopKeeper ??= new DesktopLayerKeeper(NativeHandle("HWND"));

        if (OperatingSystem.IsLinux() && desktop != _x11Below)
        {
            _x11Below = desktop;
            X11BelowState.Apply(NativeHandle("XID"), desktop, mapped: IsVisible);
        }
    }

    private void ApplyPin()
    {
        var pinned = Vm is { IsPinActive: true };
        CanMinimize = MiniPlayerLayers.CanMinimize(Vm?.Layer ?? Noctis.Models.MiniPlayerLayer.OnTop, pinned);
        if (pinned)
        {
            _topmostKeeper ??= new TopmostKeeper(
                () => TryGetPlatformHandle() is { HandleDescriptor: "HWND" } h ? h.Handle : IntPtr.Zero,
                () => IsVisible && !_closeAnimationDone);
        }
        else
        {
            _topmostKeeper?.Dispose();
            _topmostKeeper = null;
        }
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MiniPlayerViewModel.Drawer):
                OnDrawerChanged();
                break;
            case nameof(MiniPlayerViewModel.IsPinActive):
                ApplyPin();
                break;
            case nameof(MiniPlayerViewModel.Layer):
                ApplyLayer();
                UpdateLayerSegment();
                break;
            case nameof(MiniPlayerViewModel.IsLyricsBelow):
                ApplyLyricsLayout();
                SyncChromeScale();
                break;
            case nameof(MiniPlayerViewModel.IsLyricsBelowMode):
                if (CurrentLimits() != SizeLimits.Classic) ApplySizeLimits(CurrentLimits());
                else ApplyPendingClassicCap(force: true);
                break;
            case nameof(MiniPlayerViewModel.IsFullArtworkActive):
                SyncFullArtwork();
                SyncChromeScale();
                break;
            case nameof(MiniPlayerViewModel.Form):
                // Leaving the split view ends the lyrics session the pre-lyrics capture
                // belonged to. The menu close consumes the capture BEFORE the form flips
                // (OnFormResizeRequested), so anything still here when Lyrics goes away
                // is a leftover from a resize-out — and "restoring" it on a later menu
                // close re-inflated the window to an obsolete size (the card came back
                // huge after hiding lyrics).
                if (_lastVmForm == MiniPlayerForm.Lyrics && Vm?.Form != MiniPlayerForm.Lyrics)
                {
                    _preLyricsSize = null;
                    LeaveLyricsScroll();
                }
                _lastVmForm = Vm?.Form;
                // The lyrics under a design reached without a glide (none running): their floor.
                if (!_sizeAnimating) ApplyDesignLyricsFloor();
                SyncChromeScale();

                SyncFormVisual();
                ApplyTransparencyHint();
                UpdateLyricsSurfaceRegistration();
                UpdateFlowAnimationState();
                if (Vm?.IsLyricsForm == true)
                    OnEnteredLyricsForm();
                break;
        }
    }

    private void OnLyricsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            // Plain (unsynced) lyrics have no active line: the list stays still, as on the
            // page. Following ScrollLineIndex there scrolled the PLAIN list to the synced
            // index, which the plain list does not share (placeholders shift it).
            case nameof(LyricsViewModel.ScrollLineIndex) when Vm is { IsLyricsForm: true, Lyrics.IsSyncTabSelected: true } && !_windowAnchor.IsMoving:
                CenterActiveLyric(animated: true);
                break;
            // Switching Synced/Plain: land on the line playing in either list (the page's
            // mapping), with following back on, as the page does.
            case nameof(LyricsViewModel.IsSyncTabSelected) when Vm is { IsLyricsForm: true } tabVm:
                _lyricsScroll.LastScrolledIndex = -1;
                _lyricsScroll.Cancel();
                _lyricsScroll.CancelAutoFollowResumeTimer();
                tabVm.Lyrics.IsAutoFollowPaused = false;
                Avalonia.Threading.Dispatcher.UIThread.Post(
                    () => CenterActiveLyric(animated: true),
                    Avalonia.Threading.DispatcherPriority.Loaded);
                break;
            // Follow pill, the auto-return timer or a committed seek: re-anchor now (the page's rule).
            case nameof(LyricsViewModel.IsAutoFollowPaused) when Vm is { IsLyricsForm: true, Lyrics.IsAutoFollowPaused: false }:
                _lyricsScroll.CancelAutoFollowResumeTimer();
                _lyricsScroll.LastScrolledIndex = -1;
                CenterActiveLyric(animated: true);
                break;
            case nameof(LyricsViewModel.IsColorModeArtwork):
                UpdateFlowAnimationState();
                break;
        }
    }

    // Long transcripts: the VM's window of lines moved (see the lyrics page) — keep the lines
    // on screen where they were.
    private readonly Helpers.LyricsWindowAnchor _windowAnchor = new();

    private void OnLyricsWindowMoving(object? sender, EventArgs e)
    {
        if (Vm is not { IsLyricsForm: true } vm) return;
        _lyricsScroll.Cancel();
        // The offset settles to the restored value; nothing in between is the user's.
        _lyricsScroll.IsProgrammaticScroll = true;
        var index = vm.Lyrics.ScrollLineIndex;
        var preferred = index >= 0 && index < vm.Lyrics.LyricLines.Count && vm.Lyrics.IsSyncTabSelected
            ? vm.Lyrics.LyricLines[index]
            : null;
        _windowAnchor.Capture(LyricsItems, LyricsScroll, preferred);
    }

    private void OnLyricsWindowMoved(object? sender, EventArgs e)
    {
        if (!_windowAnchor.IsMoving) return;
        var followed = _windowAnchor.Preferred;
        bool kept;
        try { kept = _windowAnchor.Restore(LyricsItems, LyricsScroll, y => _lyricsScroll.ApplyOffset(LyricsScroll, y)); }
        finally { _lyricsScroll.IsProgrammaticScroll = false; }
        if (!kept)
            CenterActiveLyric(animated: false);
        // The move came with a line change: chase the new line as usual.
        else if (Vm is { } vm && vm.Lyrics.ScrollLineIndex is var index and >= 0
                 && index < vm.Lyrics.LyricLines.Count && !ReferenceEquals(vm.Lyrics.LyricLines[index], followed))
            CenterActiveLyric(animated: true);
    }

    /// <summary>New lines (a track change, lyrics fetched online): the ScrollLineIndex change
    /// reached this window before they were laid out, so their containers had no place yet and
    /// the list stayed where it was (GitHub #155). Jump once the layout pass has run.</summary>
    private void OnLyricsSwapped(object? sender, EventArgs e)
    {
        if (Vm?.IsLyricsForm != true) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => CenterActiveLyric(animated: false),
            Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void OnPlayerPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.State))
            UpdatePillSpin();
        if (e.PropertyName == nameof(PlayerViewModel.WaveformSeekBarEnabled))
            SyncWaveformClass();
        // The layers' visibility is bound in XAML; this only parks/resumes the loop.
        if (e.PropertyName is nameof(PlayerViewModel.LyricsFlowingLightEnabled)
                or nameof(PlayerViewModel.LyricsFlowingStyle)
                or nameof(PlayerViewModel.LyricsDriftMovement))
            UpdateFlowAnimationState();
    }

    // ── Flowing-artwork background ──
    // Mini copy of the lyrics page's flow: the blurred cover drifts and breathes on
    // the beat behind the lyrics COLUMN only. See FlowingArtworkAnimator.

    private void UpdateFlowAnimationState()
    {
        if (_flow == null) return;
        _flow.BeatReactive = Noctis.Models.FlowingStyles.IsBeatReactive(
            Noctis.Models.FlowingStyles.Normalize(Vm?.Player.LyricsFlowingStyle));
        _flow.Speed = (Vm?.Player.LyricsDriftMovement ?? Noctis.Models.AppSettings.LyricsDriftKnobDefault) / 100.0;
        _flow.Enabled = Vm is { IsLyricsForm: true } vm && vm.Lyrics.IsColorModeArtwork &&
                        vm.Player.LyricsFlowingLightEnabled;
    }

    /// <summary>Re-anchors both frost bands to their controls' current pixel height.</summary>
    private void UpdateFrostBands()
    {
        // The controls' own sizes are in their scaled units (SyncChromeScale).
        MiniFrostBand.Apply(_largeFrostMask, _largeFrostScrim,
            MiniFrostBand.Compute(LargeIconFormRoot.Bounds.Height,
                (LargeControls.Bounds.Height + LargeControls.Margin.Bottom) * _chromeScale));
        MiniFrostBand.Apply(_lyricsFrostMask, _lyricsFrostScrim,
            MiniFrostBand.Compute(LyricsArtColumn.Bounds.Height,
                (LyricsArtControls.Bounds.Height + LyricsArtControls.Margin.Bottom) * _chromeScale));
    }

    // ── Controls scaled with the window (Settings ▸ "Scale Controls With Window Size") ──
    // Discord 12-08: in Full Artwork and the lyrics forms the title, buttons and bars stayed one
    // size however large the window was. With the setting on, each mode's controls take a layout
    // transform (LargeChromeScale / LyricsChromeScale) from MiniPlayerViewModel.ChromeScale, and
    // the split's cover column widens with them so the controls keep its proportions. Off (the
    // default), no transform is set and the window is exactly as before.

    /// <summary>The split's cover column bounds at scale 1 (XAML / ApplyLyricsLayout).</summary>
    private const double LyricsArtColumnMinWidth = 190, LyricsArtColumnMaxWidth = 320;

    /// <summary>The scale applied (1 = none).</summary>
    private double _chromeScale = 1;

    /// <summary>The controls' scale now (for tests).</summary>
    internal double ChromeScale => _chromeScale;

    private void SyncChromeScale()
    {
        var scale = Vm is { } vm
            ? MiniPlayerViewModel.ChromeScale(vm.Form, vm.IsFullArtworkActive, vm.IsLyricsBelow,
                ClientSize.Width, ClientSize.Height - _drawerHeight, vm.Settings.MiniPlayerScaleControls)
            : 1;
        if (scale == _chromeScale) return;
        _chromeScale = scale;
        LargeChromeScale.LayoutTransform = scale == 1 ? null : new ScaleTransform(scale, scale);
        LyricsChromeScale.LayoutTransform = scale == 1 ? null : new ScaleTransform(scale, scale);
        SyncLyricsArtColumnBounds();
        UpdateFrostBands();
    }

    /// <summary>The split's cover column grows and shrinks with its controls.</summary>
    private void SyncLyricsArtColumnBounds()
    {
        if (_lyricsLayoutBelow || LyricsFormRoot.ColumnDefinitions.Count != 2) return;
        var column = LyricsFormRoot.ColumnDefinitions[0];
        var min = LyricsArtColumnMinWidth * _chromeScale;
        var max = LyricsArtColumnMaxWidth * _chromeScale;
        if (column.MinWidth != min) column.MinWidth = min;
        if (column.MaxWidth != max) column.MaxWidth = max;
    }

    private BeatContext GetBeatContext()
    {
        if (Vm is not { Player: { } player }) return default;
        return new BeatContext(player.CurrentTrack?.Bpm ?? 0, player.Position.TotalMilliseconds, player.IsPlaying);
    }

    /// <summary>Exact window size (and the form it belonged to) captured when the menu
    /// jumped into the Lyrics form, so closing lyrics restores the size the user actually
    /// had — the canonical size read as "the mini player forgot my size". Lives only as
    /// long as that lyrics session: resizing out of the split view clears it (see the
    /// Form case in OnVmPropertyChanged).</summary>
    private (MiniPlayerForm Form, double Width, double Height)? _preLyricsSize;

    /// <summary>Previous VM form, kept to detect the Lyrics→other edge above.</summary>
    private MiniPlayerForm? _lastVmForm;

    /// <summary>Exact size (and form) of the classic card when a fixed design was picked,
    /// handed back when the user returns to Classic — the counterpart of _preLyricsSize.</summary>
    private (MiniPlayerForm Form, double Width, double Height)? _preDesignSize;

    private void OnFormResizeRequested(MiniPlayerForm form)
    {
        // The collapsed height: a drawer that is open adds its own rows to Height.
        var collapsedHeight = Height - _drawerHeight;

        // A drawer mid-slide shares Window.Height with the form glide (both eased the
        // same property with competing generations): the loser's timer died leaving
        // _drawerHeight stale, and the sheet kept a 64px slice of the new form — the
        // "pill shrinks" bug. Snap the drawer shut before any form jump.
        SnapDrawerClosed();

        // Out of the lyrics split under a design: the classic floor before the glide, which
        // would stop at the split's floor otherwise.
        if (form != MiniPlayerForm.Lyrics && _appliedLimits == SizeLimits.DesignLyrics)
            ApplySizeLimits(SizeLimits.Classic);

        // Out of Lyrics below (Hide Lyrics, a design): the classic limits before the glide (its
        // floor would stop a bar), the mode held until it lands so the glide never shows the
        // forms in between (a tall narrow window reads as the tall card).
        if (Vm is { IsLyricsBelowMode: true } belowVm && form != MiniPlayerForm.Lyrics)
        {
            ApplySizeLimits(SizeLimits.Classic);
            if (form is not (MiniPlayerForm.Pill or MiniPlayerForm.Sleeve) && !belowVm.IsStyleLocked)
            {
                // What the lyrics were opened from: this session's capture, else the stored
                // classic size (kept when Lyrics below was entered), else the form's own size.
                var (bForm, bw0, bh0) = _preLyricsSize is { } savedBelow && savedBelow.Form == form
                    ? savedBelow
                    : StoredClassicSize() ?? (form, MiniPlayerViewModel.CanonicalSize(form).Width,
                        MiniPlayerViewModel.CanonicalSize(form).Height);
                _preLyricsSize = null;
                var (bw, bh) = FitToScreen(
                    Math.Clamp(bw0, _classicMinSize.Width, _classicMaxSize.Width),
                    Math.Clamp(bh0, _classicMinSize.Height, _classicMaxSize.Height));
                MiniPlayerForm? settle = bw == bw0 && bh == bh0 ? bForm : null;
                AnimateSizeToThen(bw, bh, () =>
                {
                    if (Vm is not { } landedVm) return;
                    landedVm.EndLyricsBelow();
                    SettleForm(settle ?? MiniPlayerViewModel.ComputeForm(bw, bh), bw, bh);
                });
                return;
            }
        }

        if (form is MiniPlayerForm.Pill or MiniPlayerForm.Sleeve)
        {
            // Leaving a classic form for a design: remember where the card was. The VM
            // raises this BEFORE flipping Form, so Form still names the classic form.
            if (Vm is { IsDesignForm: false, IsLyricsForm: false } classicVm &&
                double.IsFinite(Width) && double.IsFinite(collapsedHeight))
                _preDesignSize = (classicVm.Form, Width, collapsedHeight);
        }
        else if (form != MiniPlayerForm.Lyrics && Vm is { IsDesignForm: true } or { IsStyleLocked: true })
        {
            // Back to Classic: the size the user left the card at — this session's
            // capture, else the persisted classic size (a design never overwrites it,
            // see CapturePlacement), else the form's canonical size.
            if (_preDesignSize is { } savedClassic)
            {
                _preDesignSize = null;
                AnimateSizeTo(savedClassic.Width, savedClassic.Height);
                return;
            }
            // Full Artwork (still on under the design) comes back at its own size.
            if (Vm is { IsFullArtworkMode: true } fullVm)
            {
                var (fw, fh) = FitToScreen(
                    (fullVm.Settings.StoredMiniPlayerFullArtworkSize ?? MiniPlayerViewModel.FullArtworkSize).Width,
                    (fullVm.Settings.StoredMiniPlayerFullArtworkSize ?? MiniPlayerViewModel.FullArtworkSize).Height);
                AnimateSizeTo(fw, fh);
                return;
            }
            if (Vm?.Settings.StoredMiniPlayerSize is { } stored)
            {
                AnimateSizeTo(Math.Clamp(stored.Width, MinWidth, MaxWidth), Math.Clamp(stored.Height, MinHeight, MaxHeight));
                return;
            }
        }

        if (form == MiniPlayerForm.Lyrics)
        {
            // Lyrics from Full Artwork opened in this session already on (reopened, restarted):
            // what it was entered from is the stored classic size, which the lyrics split is
            // about to overwrite.
            if (Vm is { IsFullArtworkActive: true })
                _preFullArtworkSize ??= StoredClassicSize();
            if (Vm is { Form: not MiniPlayerForm.Lyrics } vm &&
                double.IsFinite(Width) && double.IsFinite(collapsedHeight))
                _preLyricsSize = (vm.Form, Width, collapsedHeight);
        }
        else if (_preLyricsSize is { } saved && saved.Form == form)
        {
            // Only when the VM is returning to the form the size was captured in —
            // the Icon→Card fallback still gets Card's canonical size below.
            _preLyricsSize = null;
            // The form it was captured in settles it at that size (SettleForm).
            AnimateSizeToThen(saved.Width, saved.Height, () => SettleForm(form, saved.Width, saved.Height));
            return;
        }

        var (w, h) = MiniPlayerViewModel.CanonicalSize(form);
        // Into the lyrics under a design: their floor once the glide lands.
        AnimateSizeToThen(w, h, form == MiniPlayerForm.Lyrics ? ApplyDesignLyricsFloor : null);
    }

    // ── Lyrics below (GitHub #272) ──
    // The lyrics form's two columns stacked, as in the issue's picture: the bar on top (the art
    // column's controls with the bar's cover thumb, its full-bleed cover layers hidden) and the
    // lyrics backdrop / list / Follow pill in the row under it, the backdrop running under the
    // header too so the window reads as one card. The same controls, so the lyric lines, the
    // scroller, the empty state and every form rule carry over.

    /// <summary>The header's insets in Lyrics below: the bar form's.</summary>
    private static readonly Thickness LyricsBelowHeaderMargin = new(14, 12, 14, 10);
    /// <summary>The split's controls inset (XAML), put back when Lyrics below ends.</summary>
    private Thickness? _lyricsSplitControlsMargin;

    private void ApplyLyricsLayout()
    {
        var below = Vm?.IsLyricsBelow == true;
        if (below == _lyricsLayoutBelow) return;
        _lyricsLayoutBelow = below;
        _lyricsSplitControlsMargin ??= LyricsArtControls.Margin;
        if (below)
        {
            LyricsFormRoot.ColumnDefinitions = new ColumnDefinitions("*");
            LyricsFormRoot.RowDefinitions = new RowDefinitions("Auto,*");
        }
        else
        {
            // The split's XAML columns (the art column's bounds live on the column, see XAML).
            LyricsFormRoot.RowDefinitions = new RowDefinitions();
            LyricsFormRoot.ColumnDefinitions = new ColumnDefinitions
            {
                new ColumnDefinition(5, GridUnitType.Star)
                {
                    MinWidth = LyricsArtColumnMinWidth * _chromeScale,
                    MaxWidth = LyricsArtColumnMaxWidth * _chromeScale,
                },
                new ColumnDefinition(7, GridUnitType.Star),
            };
        }
        foreach (var part in new Control[] { LyricsBackdrop, LyricsPane, LyricsFollowButton })
        {
            Grid.SetColumn(part, below ? 0 : 1);
            Grid.SetRow(part, below ? 1 : 0);
        }
        // The backdrop also runs under the header; the header paints over it.
        Grid.SetRow(LyricsBackdrop, 0);
        Grid.SetRowSpan(LyricsBackdrop, below ? 2 : 1);
        LyricsArtColumn.ZIndex = below ? 1 : 0;
        LyricsArtLayers.IsVisible = !below;
        LyricsBelowThumb.IsVisible = below;
        LyricsArtControls.Margin = below ? LyricsBelowHeaderMargin : _lyricsSplitControlsMargin.Value;
        LyricsFormRoot.Classes.Set("lyrics-below", below);
    }

    private bool _lyricsLayoutBelow;

    private void OnLyricsBelowResizeRequested(bool enter)
    {
        var collapsedHeight = Height - _drawerHeight;
        SnapDrawerClosed();

        if (!enter)
        {
            // To the split: its canonical size, the mode held until the glide lands.
            ApplySizeLimits(SizeLimits.Classic);
            var (lw, lh) = MiniPlayerViewModel.CanonicalSize(MiniPlayerForm.Lyrics);
            AnimateSizeToThen(lw, lh, () =>
            {
                if (Vm is not { } vm) return;
                vm.EndLyricsBelow();
                SettleForm(MiniPlayerForm.Lyrics, lw, lh);
            });
            return;
        }

        if (Vm is { Form: not MiniPlayerForm.Lyrics } from &&
            double.IsFinite(Width) && double.IsFinite(collapsedHeight))
        {
            // From Full Artwork: what it was entered from stays its own (as for the split).
            if (from.IsFullArtworkActive)
                _preFullArtworkSize ??= StoredClassicSize();
            _preLyricsSize = (from.Form, Width, collapsedHeight);
            // Kept as the stored classic size, which the mode no longer writes (CapturePlacement):
            // Hide Lyrics after a reopen or a restart goes back there too. A design's and Full
            // Artwork's sizes are their own.
            if (!from.IsFullArtworkActive && !from.IsStyleLocked)
                from.Settings.SetMiniPlayerClassicSize(Width, collapsedHeight);
        }
        ApplySizeLimits(SizeLimits.LyricsBelow);
        var target = Vm?.Settings.StoredMiniPlayerLyricsBelowSize ?? MiniPlayerViewModel.LyricsBelowSize;
        var (tw, th) = FitToScreen(
            Math.Max(target.Width, MiniPlayerViewModel.LyricsBelowMinWidth),
            Math.Max(target.Height, MiniPlayerViewModel.LyricsBelowMinHeight));
        AnimateSizeTo(tw, th);
    }

    // ── Full Artwork ──
    // The whole cover at any size (Discord 12-04, Mantis). The VM keeps the form; the window
    // opens its size limits, shows the cover Uniform instead of filling the card with it, and
    // the controls come up on hover (styles keyed on the root's full-art / chrome-hold classes).

    /// <summary>The XAML limits, which every form but Full Artwork keeps.</summary>
    private readonly Size _classicMinSize, _classicMaxSize;

    /// <summary>The size and form Full Artwork was entered from, handed back when it is left.</summary>
    private (MiniPlayerForm Form, double Width, double Height)? _preFullArtworkSize;

    /// <summary>The size Full Artwork last had this session, so turning it on again comes back
    /// at the user's size rather than the default one.</summary>
    private (double Width, double Height)? _fullArtworkSize;

    private void SyncFullArtwork()
    {
        var on = Vm?.IsFullArtworkActive == true;
        ApplySizeLimits(CurrentLimits());
        LargeIconFormRoot.Classes.Set("full-art", on);
        // Whole cover (non-square ones letterboxed over LargeFullArtFill) vs the tall card's fill.
        LargeArtImage.Stretch = on ? Stretch.Uniform : Stretch.UniformToFill;
        SyncFullArtworkAnimatedBox();
        SyncFullArtworkChromeHold();
    }

    /// <summary>The window's size limits: the XAML ones, Full Artwork's, Lyrics below's, or the
    /// lyrics split's under a fixed design.</summary>
    private enum SizeLimits { Classic, FullArtwork, LyricsBelow, DesignLyrics }

    private SizeLimits CurrentLimits() =>
        Vm?.IsFullArtworkActive == true ? SizeLimits.FullArtwork
        : Vm?.IsLyricsBelowMode == true ? SizeLimits.LyricsBelow
        : Vm is { IsStyleLocked: true, IsLyricsForm: true } ? SizeLimits.DesignLyrics
        : SizeLimits.Classic;

    /// <summary>The limits last applied (ApplySizeLimits).</summary>
    private SizeLimits _appliedLimits;

    /// <summary>A glide into the lyrics landed: under a fixed design the split's floor applies
    /// from here (not before: it would snap the small design window up ahead of the glide).</summary>
    private void ApplyDesignLyricsFloor()
    {
        if (CurrentLimits() == SizeLimits.DesignLyrics) ApplySizeLimits(SizeLimits.DesignLyrics);
    }

    /// <summary>Full Artwork: no upper limit (the screen and the window manager are the limit),
    /// and a floor the controls fit in. Lyrics below: no upper limit either (a tall panel down
    /// the screen), a floor that keeps the header and a few lines. The lyrics split under a
    /// fixed design: the XAML cap and the classic split's own floor (the size no longer picks
    /// another form there, so at the XAML floor the art column took the whole window). Every
    /// other form keeps the XAML limits.</summary>
    private void ApplySizeLimits(SizeLimits limits)
    {
        _appliedLimits = limits;
        switch (limits)
        {
            case SizeLimits.FullArtwork:
                MinWidth = MiniPlayerViewModel.FullArtworkMinSize;
                MinHeight = MiniPlayerViewModel.FullArtworkMinSize;
                break;
            case SizeLimits.LyricsBelow:
                MinWidth = MiniPlayerViewModel.LyricsBelowMinWidth;
                MinHeight = MiniPlayerViewModel.LyricsBelowMinHeight;
                break;
            case SizeLimits.DesignLyrics:
                MinWidth = MiniPlayerViewModel.LyricsSplitMinWidth;
                MinHeight = MiniPlayerViewModel.LyricsSplitMinHeight;
                break;
            default:
                MinWidth = _classicMinSize.Width;
                MinHeight = _classicMinSize.Height;
                break;
        }
        // Leaving Full Artwork (or Lyrics below) larger than the classic cap: every way out
        // glides the window to a classic size (the card it came from, the lyrics split, a
        // design), and capping first snapped it to 960x840 before that glide started (and a
        // design captured that clamped size as the one to come back to). The cap lands with
        // the glide instead.
        var oversized = limits == SizeLimits.Classic
                        && (Width > _classicMaxSize.Width || Height > _classicMaxSize.Height);
        _classicCapPending = oversized;
        if (oversized) return;
        var capped = limits is SizeLimits.Classic or SizeLimits.DesignLyrics;
        MaxWidth = capped ? _classicMaxSize.Width : double.PositiveInfinity;
        MaxHeight = capped ? _classicMaxSize.Height : double.PositiveInfinity;
    }

    /// <summary>Classic limits waiting for the glide out of Full Artwork to land.</summary>
    private bool _classicCapPending;

    private void ApplyPendingClassicCap(bool force = false)
    {
        if ((!_classicCapPending && !force) || CurrentLimits() != SizeLimits.Classic) return;
        ApplySizeLimits(SizeLimits.Classic);
    }

    /// <summary>The animated cover fills its box (UniformToFill inside the control): in Full
    /// Artwork the box is the cover's square, centred, so it is not cropped to the window.</summary>
    private void SyncFullArtworkAnimatedBox()
    {
        if (Vm?.IsFullArtworkActive == true && LargeIconFormRoot.Bounds is { Width: > 0, Height: > 0 } b)
        {
            var side = Math.Min(b.Width, b.Height);
            LargeAnimatedArt.Width = side;
            LargeAnimatedArt.Height = side;
        }
        else
        {
            LargeAnimatedArt.ClearValue(WidthProperty);
            LargeAnimatedArt.ClearValue(HeightProperty);
        }
    }

    /// <summary>The controls stay up while the "…" menu (its own popup: the pointer leaves the
    /// card to reach it) or a drawer is open.</summary>
    private void SyncFullArtworkChromeHold() =>
        LargeIconFormRoot.Classes.Set("chrome-hold", MorePopup.IsOpen || Vm?.IsDrawerOpen == true);

    private void OnFullArtworkResizeRequested(bool enter)
    {
        var collapsedHeight = Height - _drawerHeight;
        SnapDrawerClosed();

        if (enter)
        {
            var target = _fullArtworkSize ?? Vm?.Settings.StoredMiniPlayerFullArtworkSize ?? MiniPlayerViewModel.FullArtworkSize;
            if (Vm?.Form == MiniPlayerForm.Lyrics && _preLyricsSize is { Form: MiniPlayerForm.LargeIcon } full)
            {
                // Hide Lyrics, the lyrics having been opened from Full Artwork: back to that size,
                // and what Full Artwork was entered from stays as it was (OnFormResizeRequested).
                target = (full.Width, full.Height);
                _preLyricsSize = null;
            }
            else if (Vm is { IsLyricsBelow: true })
            {
                // Full Artwork takes the place of Lyrics below: turning it off goes back to what
                // the lyrics were opened from (a tall panel would read as the tall card).
                _preFullArtworkSize = _preLyricsSize ?? StoredClassicSize();
                _preLyricsSize = null;
            }
            else if (Vm is { } vm && double.IsFinite(Width) && double.IsFinite(collapsedHeight))
            {
                // What turning it off goes back to (the lyrics split included).
                _preFullArtworkSize = (vm.Form, Width, collapsedHeight);
            }
            // Kept as the stored classic size, which the mode no longer writes (CapturePlacement):
            // turning it off after a reopen or a restart goes back there too.
            if (_preFullArtworkSize is { } before)
                Vm?.Settings.SetMiniPlayerClassicSize(before.Width, before.Height);
            // Open the limits before the glide: the VM turns the mode on after this returns.
            ApplySizeLimits(SizeLimits.FullArtwork);
            var (tw, th) = FitToScreen(target.Width, target.Height);
            AnimateSizeTo(tw, th);
            return;
        }

        if (double.IsFinite(Width) && double.IsFinite(collapsedHeight))
            _fullArtworkSize = (Width, collapsedHeight);
        var back = _preFullArtworkSize ?? StoredClassicSize()
                   ?? (MiniPlayerForm.Bar, MiniPlayerViewModel.CanonicalSize(MiniPlayerForm.Bar).Width,
                       MiniPlayerViewModel.CanonicalSize(MiniPlayerForm.Bar).Height);
        _preFullArtworkSize = null;
        var (bw, bh) = FitToScreen(
            Math.Clamp(back.Width, _classicMinSize.Width, _classicMaxSize.Width),
            Math.Clamp(back.Height, _classicMinSize.Height, _classicMaxSize.Height));
        // A size that had to shrink to fit is a new size: its own thresholds pick its form.
        MiniPlayerForm? form = bw == back.Width && bh == back.Height ? back.Form : null;
        // The mode (and so the form and the open limits) holds through the glide, which would
        // otherwise cross the lyrics split on its way down; it ends where the glide lands.
        AnimateSizeToThen(bw, bh, () =>
        {
            if (Vm is not { } vm) return;
            vm.EndFullArtwork(bw, bh, form);
            SettleForm(vm.Form, bw, bh);
        });
    }

    /// <summary>The stored classic size (what Full Artwork was entered from, kept across opens and
    /// restarts), with the form its size reads as.</summary>
    private (MiniPlayerForm Form, double Width, double Height)? StoredClassicSize() =>
        Vm?.Settings.StoredMiniPlayerSize is { } s
            ? (MiniPlayerViewModel.ComputeForm(s.Width, s.Height), s.Width, s.Height)
            : null;

    /// <summary>A size (DIPs) no larger than the work area of the window's screen: a stored size
    /// from a bigger monitor or another computer's layout must not open past the screen.</summary>
    private (double Width, double Height) FitToScreen(double width, double height) =>
        Screens.ScreenFromWindow(this) is { } screen
            ? FitToArea(width, height, screen.WorkingArea, screen.Scaling)
            : (width, height);

    /// <summary><see cref="FitToScreen"/> for a work area in pixels at a scaling.</summary>
    internal static (double Width, double Height) FitToArea(double width, double height, PixelRect area, double scaling)
    {
        if (scaling <= 0) scaling = 1;
        return (Math.Min(width, Math.Floor(area.Width / scaling)),
                Math.Min(height, Math.Floor(area.Height / scaling)));
    }

    /// <summary>
    /// Eases the window to a size instead of snapping to it, so a menu jump reads as the
    /// card growing into the new form. The form cross-fade rides along for free: every
    /// step raises Resized, so the threshold gets crossed partway through the glide.
    /// </summary>
    private void AnimateSizeTo(double targetWidth, double targetHeight) =>
        AnimateSizeToThen(targetWidth, targetHeight, null);

    /// <summary>A landed glide's form and size, settled again when the platform reports that size.</summary>
    private (MiniPlayerForm Form, double Width, double Height)? _pendingSettle;

    /// <summary>Settles the form a glide landed in (<see cref="MiniPlayerViewModel.SettleForm"/>),
    /// now and when that size's own Resized arrives.</summary>
    private void SettleForm(MiniPlayerForm form, double width, double height)
    {
        Vm?.SettleForm(form, width, height);
        _pendingSettle = Math.Abs(ClientSize.Width - width) < 1 && Math.Abs(ClientSize.Height - _drawerHeight - height) < 1
            ? null
            : (form, width, height);
    }

    /// <summary><see cref="AnimateSizeTo"/>, then <paramref name="onLanded"/> once the size has
    /// landed (not when a newer glide or the close supersedes it).</summary>
    private void AnimateSizeToThen(double targetWidth, double targetHeight, Action? onLanded)
    {
        _pendingSettle = null;
        var generation = ++_resizeAnimationGeneration;

        var fromWidth = Width;
        var fromHeight = Height;
        // Where the top-left has to go so the new size stays on screen (GitHub #75);
        // null when the screen is unknown, which keeps the old fixed top-left.
        var fromPosition = Position;
        var toPosition = AnchoredPosition(
            double.IsFinite(fromWidth) ? fromWidth : targetWidth,
            double.IsFinite(fromHeight) ? fromHeight : targetHeight,
            targetWidth, targetHeight);
        if (toPosition == fromPosition) toPosition = null;
        if (!double.IsFinite(fromWidth) || !double.IsFinite(fromHeight))
        {
            Width = targetWidth;
            Height = targetHeight;
            if (toPosition is { } snapTo) Position = snapTo;
            onLanded?.Invoke();
            ApplyPendingClassicCap();
            return;
        }

        const double durationMs = 280;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _suppressPlacementCapture = true;
        _sizeAnimating = true;

        // Stepped by the compositor frame clock (TopLevel.RequestAnimationFrame), not a
        // DispatcherTimer: on Windows a 16 ms DispatcherTimer fires on the 15.6 ms USER-timer
        // grid — measured 41–48 ticks/s with alternating 16/31 ms steps — so the glide ran at
        // ~40 fps with uneven jumps while the frame clock delivered one tick per refresh.
        // Whole-DIP steps stay: fractional sizes shimmer the border/clip on every frame.
        _sizeAnimationOwner = generation;
        void Frame(TimeSpan _)
        {
            // A newer jump owns the flag now, and a closing window must not be resized.
            if (generation != _resizeAnimationGeneration || _closeAnimationDone)
            {
                // Superseded (a drawer or a newer jump took the height): whatever was
                // waiting on this glide shows now rather than never.
                if (generation == _sizeAnimationOwner) { _sizeAnimating = false; RevealDeferredForm(); }
                return;
            }

            var t = Math.Clamp(clock.Elapsed.TotalMilliseconds / durationMs, 0, 1);
            var eased = 1 - Math.Pow(1 - t, 3);   // CubicEaseOut, matching the card's own curve
            Width = Math.Round(fromWidth + (targetWidth - fromWidth) * eased);
            Height = Math.Round(fromHeight + (targetHeight - fromHeight) * eased);
            // Same eased value as the size, in the same frame, so an anchored edge holds still.
            // Only when the pixel changed: Position's setter moves the native window unconditionally.
            if (toPosition is { } to)
            {
                var p = new PixelPoint(
                    (int)Math.Round(fromPosition.X + (to.X - fromPosition.X) * eased),
                    (int)Math.Round(fromPosition.Y + (to.Y - fromPosition.Y) * eased));
                if (p != Position) Position = p;
            }

            if (t < 1) { RequestGeometryFrame(Frame); return; }

            Width = targetWidth;
            Height = targetHeight;
            if (toPosition is { } landed) Position = landed;
            _suppressPlacementCapture = false;
            _sizeAnimating = false;
            onLanded?.Invoke();
            ApplyPendingClassicCap();
            CapturePlacement();
            RevealDeferredForm();
        }
        RequestGeometryFrame(Frame);
    }

    /// <summary>
    /// Schedules one step of a window-geometry glide (size / drawer) on the frame clock.
    /// macOS: a RequestAnimationFrame callback runs INSIDE AppKit's display pass
    /// (-[AvnView updateLayer]). Resizing the NSWindow there marks it as needing another
    /// display pass in the same cycle, that pass runs the next frame callback, which resizes
    /// again, and so on until AppKit throws NSGenericException ("more Display Window passes
    /// than there are views in the window") and the app aborts. Posting the step to the
    /// dispatcher keeps the frame-clock pacing but moves the resize out of the display pass.
    /// Windows / Linux keep the direct callback (the 1.6.0 smoothness fix).
    /// </summary>
    private void RequestGeometryFrame(Action<TimeSpan> step)
    {
        if (!OperatingSystem.IsMacOS())
        {
            RequestAnimationFrame(step);
            return;
        }
        RequestAnimationFrame(ts => Avalonia.Threading.Dispatcher.UIThread.Post(
            () => step(ts), Avalonia.Threading.DispatcherPriority.Normal));
    }

    /// <summary>Generation of the AnimateSizeTo that owns <see cref="_sizeAnimating"/>.</summary>
    private int _sizeAnimationOwner;

    /// <summary>Top-left that keeps a window of <paramref name="fromWidth"/> ×
    /// <paramref name="fromHeight"/> DIPs, resized to the target, anchored to its nearest
    /// screen edge and inside the work area (<see cref="MiniPlayerPlacement.Anchored"/>).
    /// Null when the window's screen is unknown.</summary>
    private PixelPoint? AnchoredPosition(double fromWidth, double fromHeight, double targetWidth, double targetHeight)
    {
        if (Screens.ScreenFromWindow(this) is not { } screen) return null;
        var scaling = screen.Scaling <= 0 ? 1 : screen.Scaling;
        var current = new PixelRect(Position, MiniPlayerPlacement.ToPixels(fromWidth, fromHeight, scaling));
        return MiniPlayerPlacement.Anchored(current, targetWidth, targetHeight, scaling, screen.WorkingArea);
    }

    /// <summary>
    /// Cross-fades the form layouts. Both are alive for the length of the fade, which is
    /// why the roots' IsVisible is driven here rather than bound to IsXForm — a binding
    /// would collapse the outgoing tree in the same frame and leave nothing to fade.
    /// </summary>
    private void SyncFormVisual()
    {
        if (Vm is not { } vm) return;

        var next = vm.Form;
        if (_visibleForm == next) return;

        var previous = _visibleForm;
        _visibleForm = next;

        if (previous is { } prev)
        {
            var outgoing = FormRoot(prev);
            outgoing.Opacity = 0;
            outgoing.RenderTransform = FormPoseExit;
            Avalonia.Threading.DispatcherTimer.RunOnce(() =>
            {
                // Guarded by identity, not a generation counter: if the drag wandered back
                // over the threshold this form is on screen again, and a generation guard
                // would have left the *other* one stranded visible at opacity 0.
                if (_visibleForm == prev) return;
                outgoing.IsVisible = false;
                outgoing.RenderTransform = FormPoseEnter;
                SetFormBound(outgoing, false);
            }, FormFadeDuration);
        }

        // A jump into or out of a fixed design glides the window between two very
        // different sizes. Cross-fading through the glide painted the incoming design at
        // full opacity inside a still-tiny window (the Sleeve's disc over its own
        // transport, the slab snapping to each frame's size). So: the outgoing form fades
        // during the glide, and the incoming one is revealed only when the glide lands,
        // at its final size — one clean swap. Classic-to-classic (drag resizes, Lyrics)
        // keeps its cross-fade.
        if (_sizeAnimating && (IsDesign(next) || (previous is { } p && IsDesign(p))))
        {
            _deferredForm = next;
            return;
        }
        _deferredForm = null;
        ShowIncomingForm(next);
    }

    private static bool IsDesign(MiniPlayerForm form) => form is MiniPlayerForm.Pill or MiniPlayerForm.Sleeve;

    /// <summary>Form waiting for the size glide to land before it fades in.</summary>
    private MiniPlayerForm? _deferredForm;

    /// <summary>True while AnimateSizeTo is easing the window.</summary>
    private bool _sizeAnimating;

    private void RevealDeferredForm()
    {
        if (_deferredForm is not { } form) return;
        _deferredForm = null;
        if (_visibleForm != form) return;
        ShowIncomingForm(form);
    }

    private void ShowIncomingForm(MiniPlayerForm next)
    {
        var incoming = FormRoot(next);
        SetFormBound(incoming, true);
        incoming.IsVisible = true;
        SyncChrome(next);
        UpdatePillSpin();
        // One frame parked at the enter pose, so the transition has a start value to
        // animate from rather than jumping straight to rest.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (_visibleForm != next) return;
            incoming.Opacity = 1;
            incoming.RenderTransform = FormPoseRest;
        }, Avalonia.Threading.DispatcherPriority.Render);
    }

    /// <summary>Every form root, in MiniPlayerForm order.</summary>
    internal Control[] FormRoots => new Control[]
        { IconFormRoot, BarFormRoot, CardFormRoot, LargeIconFormRoot, LyricsFormRoot, PillFormRoot, SleeveFormRoot };

    /// <summary>
    /// Only the form on screen is bound. A hidden form's root carries a null DataContext, so
    /// none of its bindings listen to the player: a position tick, a track change or a new
    /// cover touches the visible form only (all seven used to update their sliders, labels,
    /// marquees and artwork loads on every tick and every track — MiniPlayerUnifiedControlsTests
    /// measures it). Showing a form clears the local value, so it inherits the window's view
    /// model again and every binding re-reads the current state before it fades in.
    /// </summary>
    private static void SetFormBound(Control root, bool bound)
    {
        if (bound) root.ClearValue(DataContextProperty);
        else if (root.DataContext != null || !root.IsSet(DataContextProperty)) root.DataContext = null;
    }

    private Control FormRoot(MiniPlayerForm form) => form switch
    {
        MiniPlayerForm.Icon => IconFormRoot,
        MiniPlayerForm.Bar => BarFormRoot,
        MiniPlayerForm.Card => CardFormRoot,
        MiniPlayerForm.LargeIcon => LargeIconFormRoot,
        MiniPlayerForm.Pill => PillFormRoot,
        MiniPlayerForm.Sleeve => SleeveFormRoot,
        _ => LyricsFormRoot,
    };

    /// <summary>
    /// The fixed designs paint their own light cards (the pill is not even rectangular),
    /// so the window's dark glass — base fill, outline, sheen, specular — steps aside for
    /// them and comes back for every classic form.
    /// </summary>
    private void SyncChrome(MiniPlayerForm form)
    {
        var design = form is MiniPlayerForm.Pill or MiniPlayerForm.Sleeve;
        RootBorder.BorderThickness = design ? new Thickness(0) : new Thickness(1.5);
        RootBorder.Background = design ? Brushes.Transparent : _classicRootFill;
        GlassSheen.IsVisible = !design;
        GlassSpecular.IsVisible = !design;

        // Under a design the card and the drawer share ONE painted shape, DesignGround
        // (theme colour at the opacity setting). The sheet itself is always transparent:
        // on the classic forms it sits on the root glass, under a design on the ground.
        // Its specular top hairline is a classic-only detail — on the ground it read as
        // a seam between "two pieces".
        DrawerSheet.BorderThickness = design ? new Thickness(0) : new Thickness(0, 1, 0, 0);
        UpdateDesignGroundShadow();
        SyncDrawerPalette();
        if (design)
            SyncDesignGround(force: true);
        else
        {
            DrawerSheet.Margin = new Thickness(0);
            DrawerSheet.Padding = ClassicSheetPadding;
        }
    }

    private static readonly Thickness ClassicSheetPadding = new(12, 10, 12, 12);

    /// <summary>
    /// Keeps <c>DesignGround</c> on the design card's outline. Measured from the card's
    /// laid-out rect inside the form grid while the drawer is CLOSED (the grid is then
    /// exactly the card row, so the insets are the card's own); while a drawer is open or
    /// sliding the insets are left alone and the ground simply spans the taller grid —
    /// the card row never changes size during the slide (AnimateDrawer), so the card is
    /// still where it was measured. The sheet takes the ground's side insets and keeps its
    /// rows above the ground's bottom inset, so the drawer content stays inside the slab's
    /// rounded bottom.
    /// </summary>
    private void SyncDesignGround(bool force = false)
    {
        if (Vm is not { IsDesignForm: true } vm) return;
        var grid = FormGrid;
        if (grid.Bounds.Width <= 0) return;
        var sleeve = vm.Form == MiniPlayerForm.Sleeve;
        var card = sleeve ? SleeveCard : PillCard;
        var formRoot = sleeve ? SleeveFormRoot : PillFormRoot;
        if (card.Bounds.Width <= 0 || LayoutRectIn(card, grid) is not { } rect ||
            LayoutRectIn(formRoot, grid) is not { } rootRect) return;
        if (!force && (_drawerHeight > 0 || _drawerAnim != null || vm.IsDrawerOpen))
        {
            // Insets are frozen while a drawer is open; only the slab's height follows.
            ApplyDesignGroundRect();
            return;
        }

        // Only the closed grid is the card row; with a sheet in row 1 the bottom inset
        // would be measured through the sheet.
        var gridHeight = grid.Bounds.Height - _drawerHeight;
        var margin = new Thickness(
            Math.Round(rect.Left), Math.Round(rect.Top),
            Math.Round(grid.Bounds.Width - rect.Right), Math.Round(gridHeight - rect.Bottom));
        if (margin.Left < 0 || margin.Top < 0 || margin.Right < 0 || margin.Bottom < 0) return;
        var rootOffset = rootRect.Position;
        if (!force && NearlyEqual(margin, _designGroundInsets) && rootOffset == _designGroundRootOffset)
        {
            ApplyDesignGroundRect();
            return;
        }

        _designGroundInsets = margin;
        _designGroundRootOffset = rootOffset;
        ApplyDesignGroundRect();
        DrawerSheet.Margin = new Thickness(margin.Left, 0, margin.Right, 0);
        DrawerSheet.Padding = new Thickness(
            ClassicSheetPadding.Left, ClassicSheetPadding.Top,
            ClassicSheetPadding.Right, ClassicSheetPadding.Bottom + margin.Bottom);
    }

    /// <summary>The child's LAYOUT rect in the ancestor's coordinates — Bounds offsets
    /// only, no render transforms. The form roots ease in from scale(1.03), and a
    /// TransformToVisual taken mid-ease inflated the ground by that pose (and no layout
    /// pass follows a render-transform transition to correct it).</summary>
    private static Rect? LayoutRectIn(Visual child, Visual ancestor)
    {
        var offset = new Point();
        for (Visual? v = child; v != ancestor; v = v.GetVisualParent())
        {
            if (v == null) return null;
            offset += v.Bounds.Position;
        }
        return new Rect(offset, child.Bounds.Size);
    }

    /// <summary>The ground's insets from the form grid's edges (left, top, right, and the
    /// bottom inset that stays constant while a drawer stretches the grid).</summary>
    private Thickness _designGroundInsets = new(66, 6, 10, 6);

    /// <summary>Where the active design's form root sits in the form grid (its margin),
    /// so grid-relative insets can be laid out inside the root-hosted Canvas.</summary>
    private Point _designGroundRootOffset = new(6, 6);

    /// <summary>The active design's ground slab and its Canvas host.</summary>
    private (Canvas Host, Border Ground)? ActiveGround() => Vm?.Form switch
    {
        MiniPlayerForm.Pill => (PillGroundHost, PillGround),
        MiniPlayerForm.Sleeve => (SleeveGroundHost, SleeveGround),
        _ => null,
    };

    /// <summary>Lays the slab out from the stored insets: the grid's full rect (drawer
    /// row included) minus the insets, expressed in the form root's coordinates — so it
    /// runs past the root's bottom edge while a drawer is open.</summary>
    private void ApplyDesignGroundRect()
    {
        if (ActiveGround() is not { } g) return;
        var grid = FormGrid.Bounds.Size;
        if (grid.Width <= 0 || grid.Height <= 0) return;
        var i = _designGroundInsets;
        var trim = Vm?.Form == MiniPlayerForm.Pill ? PillGroundTrim : 0;
        Canvas.SetLeft(g.Ground, i.Left - _designGroundRootOffset.X);
        Canvas.SetTop(g.Ground, i.Top - _designGroundRootOffset.Y + trim);
        g.Ground.Width = Math.Max(0, grid.Width - i.Left - i.Right);
        g.Ground.Height = Math.Max(0, grid.Height - i.Top - i.Bottom - 2 * trim);
    }

    /// <summary>The Pill's slab is the cover's height on paper, but the slab (a Canvas child)
    /// and the cover snap to device pixels separately: at 125% the slab's top landed a pixel
    /// above the cover's and its square left corner showed as a step. A DIP in from the top
    /// and bottom keeps the slab's edge inside the cover's outline at any scale.</summary>
    internal const double PillGroundTrim = 1;

    private static bool NearlyEqual(Thickness a, Thickness b) =>
        Math.Abs(a.Left - b.Left) < 0.5 && Math.Abs(a.Top - b.Top) < 0.5 &&
        Math.Abs(a.Right - b.Right) < 0.5 && Math.Abs(a.Bottom - b.Bottom) < 0.5;

    /// <summary>The ground's drop shadow per design (Pill 0 6 22, Sleeve 0 8 26, #33).
    /// None while frosted: the window region ends FrostRegionBleed past the slab, so the
    /// shadow's darkest band would be cut there into a hard, stair-stepped line.</summary>
    private void UpdateDesignGroundShadow()
    {
        if (ActiveGround() is not { } g) return;
        if (_frosted)
        {
            g.Ground.BoxShadow = default;
            return;
        }
        var sleeve = Vm?.Form == MiniPlayerForm.Sleeve;
        g.Ground.BoxShadow = new BoxShadows(new BoxShadow
        {
            OffsetY = sleeve ? 8 : 6,
            Blur = sleeve ? 26 : 22,
            Color = Color.FromArgb(0x33, 0, 0, 0),
        });
    }

    /// <summary>The Pill cover's XAML shadow, put back when the frost goes off.</summary>
    private BoxShadows? _pillCoverShadow;

    /// <summary>Drops the shadows that fall outside the frost region (design ground, Pill
    /// cover) while frosted, and restores them after.</summary>
    private void UpdateFrostShadows()
    {
        _pillCoverShadow ??= PillCover.BoxShadow;
        PillCover.BoxShadow = _frosted ? default : _pillCoverShadow.Value;
        UpdateDesignGroundShadow();
    }

    // Drawer ink under a design: the sheet sits on the theme-coloured ground, so the
    // classic white palette (Window.Resources MiniDrawer*) is overridden on the sheet
    // with the theme's foreground brushes. Copied per call (re-run on theme change).
    private static readonly (string Key, string Theme)[] DesignDrawerPalette =
    {
        ("MiniDrawerText", "SystemControlForegroundBaseHighBrush"),
        ("MiniDrawerTextHeader", "SystemControlForegroundBaseMediumHighBrush"),
        ("MiniDrawerTextSoft", "SystemControlForegroundBaseMediumBrush"),
        ("MiniDrawerTextFaint", "SystemControlForegroundBaseMediumLowBrush"),
        ("MiniDrawerFieldFill", "SystemControlForegroundBaseLowBrush"),
        ("MiniDrawerFieldStroke", "SystemControlForegroundBaseMediumLowBrush"),
        ("MiniDrawerRowHover", "SystemControlForegroundBaseLowBrush"),
        ("MiniDrawerDisc", "SystemControlForegroundBaseLowBrush"),
        ("MiniDrawerDiscHover", "SystemControlForegroundBaseMediumLowBrush"),
        ("MiniDrawerDiscPressed", "SystemControlForegroundBaseMediumBrush"),
        ("MiniDrawerBadgeFill", "SystemControlForegroundBaseLowBrush"),
        ("MiniDrawerBadgeText", "SystemControlForegroundBaseHighBrush"),
        ("MiniDrawerTrack", "SystemControlForegroundBaseMediumLowBrush"),
        ("MiniGlyph", "SystemControlForegroundBaseMediumHighBrush"),
    };

    private void SyncDrawerPalette()
    {
        var design = Vm is { IsDesignForm: true };
        foreach (var (key, theme) in DesignDrawerPalette)
        {
            if (this.TryFindResource(theme, ActualThemeVariant, out var brush) && brush is IBrush b)
            {
                // The design roots always sit on the theme-coloured card: their controls
                // read the theme ink under the same keys the classic forms read white.
                PillFormRoot.Resources[key] = b;
                SleeveFormRoot.Resources[key] = b;
                if (design) DrawerSheet.Resources[key] = b;
                else DrawerSheet.Resources.Remove(key);
            }
            else
            {
                PillFormRoot.Resources.Remove(key);
                SleeveFormRoot.Resources.Remove(key);
                DrawerSheet.Resources.Remove(key);
            }
        }
    }

    // ── "…" menu ▸ Design segment ──
    // A highlight pill slides under the selected design (translate transition on the
    // thumb); the three labels are transparent buttons over it.

    private void OnSettingsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.MiniPlayerStyle))
            UpdateDesignSegment();
        else if (e.PropertyName == nameof(SettingsViewModel.MiniPlayerFrostedBackground))
            ApplyTransparencyHint();
        else if (e.PropertyName == nameof(SettingsViewModel.AccentTrackLinks))
            Classes.Set("plain-track-links", !(Vm?.Settings.AccentTrackLinks ?? true));
        else if (e.PropertyName == nameof(SettingsViewModel.MiniPlayerScaleControls))
            SyncChromeScale();
    }

    // ── Frosted background (GitHub #76) ──
    // Opt-in OS blur-behind. The OS backdrop fills the whole window RECT, so on its own it
    // showed as frosted square corners outside Classic's r=28 card and a frosted box around
    // the Pill's round cover / the Sleeve's slab. While frosted the window is therefore
    // clipped to the design's own outline with a Win32 window region (SetWindowRgn clips
    // everything the window presents, the composition backdrop included). Region edges are
    // not anti-aliased, so the region runs a little past the outline (FrostRegionBleed): the
    // card's own anti-aliased edge is painted whole over the blur, and the stair-step lands
    // between blurred and unblurred desktop, where it barely reads. Shadows outside the
    // outline are dropped while frosted. Mica is left out on purpose: it tints from the
    // wallpaper instead of blurring what is behind.
    //
    // Why not something anti-aliased: Avalonia's only rounded backdrop is the process-wide
    // Win32PlatformOptions.WinUICompositionBackdropCornerRadius (one radius for every window,
    // the main window's Liquid Glass included, and a rounded rect can't follow the Pill's
    // cover), and DWM's Win11 corner preference is a fixed 4/8 px radius.

    /// <summary>The transparency levels asked for, and what the frost toggle maps to.
    /// One shared array per choice: the hint is set again whenever the view model is
    /// (re)attached, and Avalonia compares arrays by reference. On macOS a second, equal
    /// hint that arrives as a new array is re-applied, the native backend skips the level
    /// it already has and falls back to Opaque, and the window paints its fallback brush
    /// behind the card as a dark square (Avalonia.Native TopLevelImpl, 12.1.3).</summary>
    internal static WindowTransparencyLevel[] TransparencyLevels(bool frosted) => frosted ? FrostedLevels : ClearLevels;

    private static readonly WindowTransparencyLevel[] FrostedLevels =
        { WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.Blur, WindowTransparencyLevel.Transparent };
    private static readonly WindowTransparencyLevel[] ClearLevels = { WindowTransparencyLevel.Transparent };

    private bool _frosted;

    /// <summary>Whether to ask for the OS blur: Windows, the setting on, and Windows'
    /// Transparency effects on. With those off DWM paints the blur-behind as a solid colour
    /// (see <see cref="Helpers.TrayMenuFrost.TransparencyEffectsOn"/>) — the card would sit
    /// on a solid slab. Per-pixel transparency is not part of that switch: the plain hint
    /// stays and the window keeps its see-through corners.</summary>
    internal static bool WantsFrost(bool isWindows, bool setting, bool transparencyEffectsOn) =>
        isWindows && setting && transparencyEffectsOn;

    /// <summary>Follows the transparency the platform GRANTED (not the hint): none means
    /// everything outside the card is painted opaque, so the card squares off on one opaque
    /// colour (the same fallback as a desktop without a compositor); transparency granted
    /// again (a compositor started) rounds it back. The hint is left as asked.</summary>
    internal void ApplyGrantedTransparency(WindowTransparencyLevel actual)
    {
        if (_forcedOpaque) return;
        var opaque = actual == WindowTransparencyLevel.None;
        if (opaque == _squareCard) return;
        SetSquareCard(opaque);
    }

    private void SetSquareCard(bool square)
    {
        _squareCard = square;
        // Square the card to match the window it can't see past. Rounding it here
        // buys nothing — the corners outside the arc are opaque either way — and
        // reads as a broken card rather than a deliberate one.
        if (square)
        {
            Background = OpaqueFallbackBrush;
            RootBorder.CornerRadius = new CornerRadius(0);
        }
        else
        {
            Background = Brushes.Transparent;
            RootBorder.CornerRadius = new CornerRadius(28);
        }
        if (RootPanel.Bounds.Size is { Width: > 0, Height: > 0 } size) UpdateRootClip(size);
    }

    /// <summary>Radius = RootBorder.CornerRadius - BorderThickness, so the clip follows the
    /// inside of the stroke. On the opaque fallback the card is squared off, so the clip has
    /// to square off with it or the glass layers would pull away from the corners the border
    /// now paints straight through.</summary>
    private void UpdateRootClip(Size size)
    {
        var radius = _squareCard ? 0 : 26.5;
        RootPanel.Clip = new RectangleGeometry(new Rect(0, 0, size.Width, size.Height), radius, radius);
    }

    private void ApplyTransparencyHint()
    {
        // The opaque fallback (no compositor / NOCTIS_MINI_OPAQUE) owns the hint.
        if (_forcedOpaque) return;
        // Every design (GitHub #76, #150). The Pill and Sleeve were dropped from the frost on
        // 10-05 (e2340d26) because the region below sat ON their outline and cut the
        // anti-aliased edge into stair-steps (1v1ctus). The region now runs FrostRegionBleed
        // past the outline (RegionPixels), so the painted edge stays whole and only the
        // blurred desktop meets the region's edge; the shadows that would be cut there are
        // dropped while frosted (UpdateFrostShadows).
        var frosted = WantsFrost(OperatingSystem.IsWindows(), Vm?.Settings.MiniPlayerFrostedBackground == true,
            OperatingSystem.IsWindows() && Helpers.TrayMenuFrost.TransparencyEffectsOn());
        TransparencyLevelHint = TransparencyLevels(frosted);
        if (frosted == _frosted) return;
        _frosted = frosted;
        UpdateFrostShadows();
        if (frosted) LayoutUpdated += OnFrostLayoutUpdated;
        else LayoutUpdated -= OnFrostLayoutUpdated;
        _appliedRegion = null;
        ApplyFrostRegion();
    }

    /// <summary>One piece of the window's outline, in window DIPs.</summary>
    internal readonly record struct RegionShape(Rect Rect, double Radius, bool Ellipse);

    /// <summary>The active design's outline: Classic's glass card, the Pill's slab plus its
    /// round cover, the Sleeve's slab. Layout rects (no render transforms), so the form
    /// cross-fade's scale pose never leaks in. Empty when nothing is laid out yet.</summary>
    internal RegionShape[] FrostRegionShapes()
    {
        var shapes = new System.Collections.Generic.List<RegionShape>(2);
        if (Vm is { IsDesignForm: true } vm)
        {
            var pill = vm.Form == MiniPlayerForm.Pill;
            var ground = pill ? PillGround : SleeveGround;
            if (LayoutRectIn(ground, this) is { Width: > 0, Height: > 0 } slab)
                shapes.Add(new RegionShape(slab, ground.CornerRadius.TopRight, false));
            if (pill && LayoutRectIn(PillCover, this) is { Width: > 0, Height: > 0 } cover)
                shapes.Add(new RegionShape(cover, cover.Width / 2, true));
        }
        else if (LayoutRectIn(RootBorder, this) is { Width: > 0, Height: > 0 } card)
        {
            shapes.Add(new RegionShape(card, RootBorder.CornerRadius.TopLeft, false));
        }
        return shapes.ToArray();
    }

    /// <summary>How far (DIPs) the frost region runs past each shape's outline. The region's
    /// edge is never anti-aliased; on the outline it sliced the card's soft edge pixels into
    /// stair-steps (the Pill/Sleeve report, 10-05). Past it the whole edge is painted, over
    /// the blur. Two DIPs clear the ~1 px edge ramp plus CreateRoundRectRgn's arc rounding.</summary>
    internal const double FrostRegionBleed = 2;

    /// <summary>The shapes grown by <see cref="FrostRegionBleed"/> (same corner centres:
    /// the radius grows with them), in whole device pixels (left, top, right, bottom,
    /// corner diameter) — what CreateRoundRectRgn / CreateEllipticRgn take.</summary>
    internal static (int L, int T, int R, int B, int D, bool Ellipse)[] RegionPixels(
        RegionShape[] shapes, double scaling)
    {
        var px = new (int, int, int, int, int, bool)[shapes.Length];
        for (var i = 0; i < shapes.Length; i++)
        {
            var (r, radius, ellipse) = shapes[i];
            r = r.Inflate(FrostRegionBleed);
            radius += FrostRegionBleed;
            // Region rects exclude their right / bottom edge, hence the +1.
            px[i] = ((int)Math.Floor(r.X * scaling), (int)Math.Floor(r.Y * scaling),
                     (int)Math.Ceiling(r.Right * scaling) + 1, (int)Math.Ceiling(r.Bottom * scaling) + 1,
                     (int)Math.Round(radius * 2 * scaling), ellipse);
        }
        return px;
    }

    private (int L, int T, int R, int B, int D, bool Ellipse)[]? _appliedRegion;

    private void OnFrostLayoutUpdated(object? sender, EventArgs e) => ApplyFrostRegion();

    private void ApplyFrostRegion()
    {
        if (!OperatingSystem.IsWindows()) return;
        if (TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle) return;
        if (!_frosted)
        {
            Win32Region.Set(handle.Handle, null);
            return;
        }
        var shapes = FrostRegionShapes();
        if (shapes.Length == 0) return;
        var px = RegionPixels(shapes, RenderScaling);
        if (_appliedRegion != null && _appliedRegion.AsSpan().SequenceEqual(px)) return;
        _appliedRegion = px;
        Win32Region.Set(handle.Handle, px);
    }

    internal static class Win32Region
    {
        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        private static extern IntPtr CreateEllipticRgn(int left, int top, int right, int bottom);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        private static extern int CombineRgn(IntPtr dest, IntPtr src1, IntPtr src2, int mode);
        [System.Runtime.InteropServices.DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr obj);
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool redraw);
        private const int RGN_OR = 2;

        /// <summary>Clips the window to the union of the shapes; null removes the clip.
        /// The system owns the region once SetWindowRgn succeeds.</summary>
        public static void Set(IntPtr hwnd, (int L, int T, int R, int B, int D, bool Ellipse)[]? shapes)
        {
            if (shapes == null)
            {
                SetWindowRgn(hwnd, IntPtr.Zero, true);
                return;
            }
            var region = IntPtr.Zero;
            foreach (var (l, t, r, b, d, ellipse) in shapes)
            {
                var piece = ellipse ? CreateEllipticRgn(l, t, r, b) : CreateRoundRectRgn(l, t, r, b, d, d);
                if (piece == IntPtr.Zero) continue;
                if (region == IntPtr.Zero) { region = piece; continue; }
                CombineRgn(region, region, piece, RGN_OR);
                DeleteObject(piece);
            }
            if (region == IntPtr.Zero) return;
            if (SetWindowRgn(hwnd, region, true) == 0) DeleteObject(region);
        }
    }

    private void UpdateDesignSegment()
    {
        if (Vm == null) return;
        var width = DesignSegmentPanel.Bounds.Width;
        if (width <= 0) return;
        var segment = width / 3;
        var index = Vm.Settings.MiniPlayerStyleMode switch
        {
            Noctis.Models.MiniPlayerStyle.Pill => 1,
            Noctis.Models.MiniPlayerStyle.Sleeve => 2,
            _ => 0,
        };
        DesignSegmentThumb.Width = segment;
        // Invariant: on a comma-decimal locale "54,67px" parses as two values and throws
        // (GitHub #79 log) — mid OnMoreMenuClick, leaving the popup open at opacity 0.
        DesignSegmentThumb.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse(
            FormattableString.Invariant($"translateX({segment * index:0.##}px)"));
    }

    // Wheel over a design card: volume, 5 per notch (the classic forms have their own bar
    // or the Volume drawer; the designs' only volume affordance is the drawer item).
    // Touchpads and hi-res wheels report fractions at a high rate: "any delta = one notch" made
    // a small swipe jump 0→100 (10-08). The playback bar's accumulator turns them into notches.
    private readonly PlaybackBarView.VolumeWheelAccumulator _volumeWheel = new();

    private void OnDesignVolumeWheel(object? sender, PointerWheelEventArgs e)
    {
        if (Vm == null || e.Delta.Y == 0) return;
        e.Handled = true;
        var notches = _volumeWheel.Add(e.Delta.Y, e.Timestamp);
        if (notches != 0) Vm.NudgeVolume(notches);
    }

    private IBrush? _classicRootFill;

    // Pill design: the round cover turns like a disc while music plays.
    private CoverSpinner? _pillSpinner;

    private void UpdatePillSpin()
    {
        if (_pillSpinner == null) return;
        _pillSpinner.IsSpinning = Vm is { IsPillForm: true, Player.IsPlaying: true };
    }

    // ── Close / lifecycle ────────────────────────────────────

    // Any close path (close button, toggling from the player bar) first plays the
    // reverse fade/scale, then really closes once the animation has run.
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_closeAnimationDone)
        {
            e.Cancel = true;
            _closeAnimationDone = true;
            // Last good geometry, before teardown can report anything odd.
            CapturePlacement();
            _placementTrackable = false;
            RootBorder.Opacity = 0;
            RootBorder.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(0.92)");
            Avalonia.Threading.DispatcherTimer.RunOnce(Close, TimeSpan.FromMilliseconds(CloseAnimationMs));
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        LeaveLyricsScroll();
        _lyricsScroll.Stop();
        _lyricsFontTimer?.Stop();
        _pillSpinner?.Stop();
        _flow?.Dispose();
        _topmostKeeper?.Dispose();
        _topmostKeeper = null;
        _desktopKeeper?.Dispose();
        _desktopKeeper = null;
        if (_lyricsSurfaceRegistered && _hookedVm != null)
        {
            _lyricsSurfaceRegistered = false;
            _hookedVm.Lyrics.SetLyricsSurfaceVisible(false);
            _hookedVm.Lyrics.SetWordClockHost(null);
        }
        if (_hookedVm != null)
        {
            _hookedVm.PropertyChanged -= OnVmPropertyChanged;
            _hookedVm.Lyrics.PropertyChanged -= OnLyricsPropertyChanged;
            _hookedVm.Lyrics.LyricsSwapped -= OnLyricsSwapped;
            _hookedVm.Lyrics.LyricsWindowMoving -= OnLyricsWindowMoving;
            _hookedVm.Lyrics.LyricsWindowMoved -= OnLyricsWindowMoved;
            _hookedVm.Player.PropertyChanged -= OnPlayerPropertyChanged;
            _hookedVm.Player.Seeked -= OnPlayerSeeked;
            _hookedVm.FormResizeRequested -= OnFormResizeRequested;
            _hookedVm.LyricsBelowResizeRequested -= OnLyricsBelowResizeRequested;
            // The settings VM outlives this window; a later toggle must not reach it.
            _hookedVm.Settings.PropertyChanged -= OnSettingsPropertyChanged;
            _hookedVm = null;
        }
        base.OnClosed(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    // ── Input ────────────────────────────────────────────────

    private void OnSeekPointerPressed(object? sender, PointerPressedEventArgs e) =>
        Vm?.Player.BeginSeek();

    private void OnSeekPointerReleased(object? sender, PointerReleasedEventArgs e) =>
        Vm?.Player.EndSeek();

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (MorePopup.IsOpen)
                CloseMorePopup("escape");
            else if (Vm?.IsDrawerOpen == true)
                Vm.CloseDrawerCommand.Execute(null);
            else
                Close();
            e.Handled = true;
            return;
        }

        // Typing a space in the search box stays typing a space.
        if (e.Key == Key.Space && e.KeyModifiers == KeyModifiers.None && e.Source is not TextBox)
        {
            Vm?.Player.PlayPauseCommand.Execute(null);
            _spaceShortcutConsumed = true;
            e.Handled = true;
        }
    }

    /// <summary>
    /// True between the Space press we consumed as play/pause and its release. Button
    /// raises Click on key *up*, so swallowing only the press still let the focused
    /// button fire on the way back up.
    /// </summary>
    private bool _spaceShortcutConsumed;

    private void OnPreviewKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || !_spaceShortcutConsumed) return;
        _spaceShortcutConsumed = false;
        e.Handled = true;
    }

    // The window has no title bar, so any press on the glass (not on a control) drags it.
    // Window drag is armed on press and only STARTED once the pointer has travelled a
    // few pixels. BeginMoveDrag hands the window to the OS move loop (on Windows a modal
    // WM_SYSCOMMAND loop) the instant it is called, and while the mouse is merely held
    // still that loop starves the UI thread's frame callbacks — the Sleeve's disc and
    // the Pill's cover (RequestAnimationFrame spinners) froze for a beat and then
    // lurched to catch up. A held-still press now never enters that loop.
    private const double DragStartThreshold = 4;
    private PointerPressedEventArgs? _armedDrag;
    private Point _armedDragOrigin;

    /// <summary>True between an eligible press and either the drag starting or the release.</summary>
    internal bool IsDragArmed => _armedDrag != null;

    private void OnRootPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        _armedDrag = null;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (!ShouldBeginWindowDrag(e.Source))
            return;

        // Double-click on the glass returns to the full window (GitHub #80). Close()
        // plays the exit animation; MainWindow's Closed handler shows the main window.
        if (e.ClickCount == 2)
        {
            e.Handled = true;
            Close();
            return;
        }

        _armedDrag = e;
        _armedDragOrigin = e.GetPosition(this);
    }

    private void OnRootPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_armedDrag is not { } armed) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _armedDrag = null;
            return;
        }
        var delta = e.GetPosition(this) - _armedDragOrigin;
        if (Math.Abs(delta.X) < DragStartThreshold && Math.Abs(delta.Y) < DragStartThreshold)
            return;

        _armedDrag = null;
        BeginMoveDrag(armed);
    }

    private void OnRootPointerReleased(object? sender, PointerReleasedEventArgs e) => _armedDrag = null;

    private void OnRootPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e) => _armedDrag = null;

    /// <summary>Least room between a toggle and the transport beside it.</summary>
    private const double TransportToggleGap = 4;

    /// <summary>
    /// Shuffle / Repeat need ~194 px beside prev / play / next. Every canonical size has it,
    /// but the window resizes down to 160 wide (and the lyrics split's art column to 190).
    /// Narrower than that the toggles step aside and the row is the three transport buttons,
    /// rather than five that overlap. Same rule on every form's row. Their slots are Auto
    /// columns of a stretched grid, so hiding them does not change the width this reads.
    /// </summary>
    internal static void SyncTransportToggles(Grid row, double width)
    {
        Button? shuffle = null, repeat = null;
        StackPanel? center = null;
        foreach (var child in row.Children)
        {
            if (child is Button b && b.Classes.Contains("mini-shuffle")) shuffle = b;
            else if (child is Button r && r.Classes.Contains("mini-repeat")) repeat = r;
            else if (child is StackPanel sp && sp.Classes.Contains("mini-transport-center")) center = sp;
        }
        if (shuffle == null || repeat == null || center == null) return;
        var need = shuffle.Width + repeat.Width + center.DesiredSize.Width + 2 * TransportToggleGap;
        var show = width >= need;
        shuffle.IsVisible = show;
        repeat.IsVisible = show;
    }

    // ── Queue drawer: drag to reorder, Delete to remove ──────────
    //
    // The main Queue panel's pointer-tracked drag (MainWindow "Queue drag-to-reorder") on the
    // drawer's list: a press arms it, crossing the threshold captures the pointer and lifts the
    // row onto MiniQueueDragPreview (LiquidReorder opens the gap), release glides it in and
    // MoveQueueRow commits. Up Next rows only: played rows (Keep Played Songs) stay put and a
    // drag can't land among them. Queue rows are excluded from the window drag
    // (ShouldBeginWindowDrag), so a row drag never moves the window as well. The drawer shows
    // three or four rows, so a card held at its top or bottom edge scrolls the list (the main
    // panel's band-selection edge scroll, QueueBandAutoScroll, on the frame clock).

    private const double QueueDragThreshold = 6.0;
    private const double QueueDragEdge = 28.0;
    private Point _queueDragStart;
    private bool _queueDragActive;
    private MiniQueueRow? _queueDragRow;
    private Control? _queueDragRowControl;
    private double _queueDragRowOffsetY;
    private double _queueDragRowHeight;
    /// <summary>The row the last press landed on; a click (no drag) focuses it for Delete.</summary>
    private Control? _queuePressedRow;
    /// <summary>Last pointer Y in QueueScroller coordinates.</summary>
    private double _queueDragPointerY;
    private bool _queueDragFrameQueued;
    private long _queueDragLastFrameTicks;
    private LiquidReorder? _queueLiquid;

    private LiquidReorder QueueLiquid => _queueLiquid ??=
        new LiquidReorder(this, QueueList, MiniQueueDragPreview, () => MiniQueueDragPreview.DataContext = null);

    /// <summary>The dragged row's index in the list now: its container's, while that still
    /// shows the same song (a refresh can recycle it); else the song's Up Next row.</summary>
    private int QueueDragSourceIndex(MiniPlayerViewModel vm)
    {
        if (_queueDragRow is not { } dragged) return -1;
        var rows = vm.QueuePreview;
        // The row Border is its template's root, so its visual parent is the item container.
        if (_queueDragRowControl?.GetVisualParent() is Control container
            && QueueList.IndexFromContainer(container) is var i and >= 0
            && i < rows.Count && rows[i] is MiniQueueRow { IsPlayed: false } row
            && ReferenceEquals(row.Track, dragged.Track))
            return i;
        // Recycled (the edge scroll): the row at its own Up Next index, so the second copy of
        // a song queued twice is not taken for the first; the song's first row only when a
        // live edit has moved it since.
        var own = vm.QueueUpNextStart + dragged.Index;
        if (own < rows.Count && rows[own] is MiniQueueRow { IsPlayed: false } same
            && ReferenceEquals(same.Track, dragged.Track))
            return own;
        for (var k = vm.QueueUpNextStart; k < rows.Count; k++)
            if (rows[k] is MiniQueueRow { IsPlayed: false } r && ReferenceEquals(r.Track, dragged.Track))
                return k;
        return -1;
    }

    private void OnMiniQueueRowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control rowControl || rowControl.DataContext is not MiniQueueRow row) return;
        if (!e.GetCurrentPoint(rowControl).Properties.IsLeftButtonPressed) return;

        // A new press lands before the last drop's glide finished: commit it now.
        QueueLiquid.FinishNow();
        _queuePressedRow = rowControl;
        if (row.IsPlayed) return;

        _queueDragRow = row;
        _queueDragRowControl = rowControl;
        _queueDragRowOffsetY = e.GetPosition(rowControl).Y;
        _queueDragStart = e.GetPosition(this);
        _queueDragActive = false;
    }

    /// <summary>Moves bubble here from the pressed row until the drag starts, then arrive
    /// captured (see QueueScroller in the XAML).</summary>
    private void OnMiniQueueDragPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_queueDragRow == null || QueueLiquid is not { IsSettling: false } liquid) return;
        if (_queueDragRowControl is not { } rowControl || Vm is not { } vm) return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;

        var pos = e.GetPosition(this);
        if (!_queueDragActive)
        {
            if (Math.Abs(pos.X - _queueDragStart.X) < QueueDragThreshold &&
                Math.Abs(pos.Y - _queueDragStart.Y) < QueueDragThreshold)
                return;
            if (!StartQueueDrag(rowControl, e, liquid, vm)) return;
        }

        _queueDragPointerY = e.GetPosition(QueueScroller).Y;
        liquid.MoveCardTo(_queueDragPointerY - _queueDragRowOffsetY);
        UpdateQueueDragTarget(liquid, vm);
        QueueDragFrameRequest();
    }

    /// <summary>Source and target from the card's position over the rows as laid out now.</summary>
    private void UpdateQueueDragTarget(LiquidReorder liquid, MiniPlayerViewModel vm)
    {
        liquid.SourceIndex = QueueDragSourceIndex(vm);
        var cardTop = _queueDragPointerY - _queueDragRowOffsetY;
        var target = LiquidReorder.NearestSlot(QueueList, QueueScroller, cardTop + _queueDragRowHeight / 2);
        if (target >= 0) liquid.TargetIndex = Math.Clamp(target, vm.QueueUpNextStart, Math.Max(vm.QueueUpNextStart, vm.QueuePreview.Count - 1));
    }

    private void QueueDragFrameRequest()
    {
        if (!_queueDragActive || _queueDragFrameQueued) return;
        _queueDragFrameQueued = true;
        _queueDragLastFrameTicks = System.Diagnostics.Stopwatch.GetTimestamp();
        RequestAnimationFrame(QueueDragFrame);
    }

    /// <summary>Edge scroll while the card is held near the list's top or bottom.</summary>
    private void QueueDragFrame(TimeSpan _)
    {
        _queueDragFrameQueued = false;
        if (!_queueDragActive || Vm is not { } vm || _queueLiquid is not { IsDragging: true } liquid) return;

        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        // Real elapsed time, clamped so a stalled UI thread can't produce one giant jump.
        var dt = Math.Min((now - _queueDragLastFrameTicks) / (double)System.Diagnostics.Stopwatch.Frequency, 0.1);
        _queueDragLastFrameTicks = now;
        var delta = QueueBandAutoScroll.Step(_queueDragPointerY, QueueScroller.Bounds.Height, QueueDragEdge, dt);
        if (delta != 0)
        {
            var max = Math.Max(0, QueueScroller.Extent.Height - QueueScroller.Viewport.Height);
            var next = Math.Clamp(QueueScroller.Offset.Y + delta, 0, max);
            if (Math.Abs(next - QueueScroller.Offset.Y) > 0.01)
            {
                QueueScroller.Offset = QueueScroller.Offset.WithY(next);
                // Realize/arrange the rows at the new offset before measuring off them.
                QueueList.UpdateLayout();
                UpdateQueueDragTarget(liquid, vm);
            }
        }
        _queueDragFrameQueued = true;
        RequestAnimationFrame(QueueDragFrame);
    }

    private bool StartQueueDrag(Control rowControl, PointerEventArgs e, LiquidReorder liquid, MiniPlayerViewModel vm)
    {
        var source = QueueDragSourceIndex(vm);
        if (source < 0 || _queueDragRow == null) return false;
        _queueDragActive = true;
        _queueDragRowHeight = rowControl.Bounds.Height;
        // Keep the move/release events even when the pointer leaves the row, or the row its
        // container (the edge scroll recycles it).
        e.Pointer.Capture(QueueScroller);

        MiniQueueDragPreview.DataContext = _queueDragRow.Track;
        var container = QueueList.ContainerFromIndex(source);
        liquid.Pitch = container == null ? rowControl.Bounds.Height : container.Bounds.Height + container.Margin.Top + container.Margin.Bottom;
        liquid.SourceIndex = liquid.TargetIndex = source;
        // Start exactly over the grabbed row so the lift reads as the row rising.
        var rowTop = rowControl.TranslatePoint(new Point(0, 0), QueueScroller)?.Y
                     ?? e.GetPosition(QueueScroller).Y - _queueDragRowOffsetY;
        liquid.Begin(rowTop);
        return true;
    }

    private void OnMiniQueueDragPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_queueDragActive) BeginQueueSettle();
        else
        {
            ResetQueueDragState();
            // A click: the row takes focus, so Delete removes it (and it keeps the hover wash).
            // Not on the press, where focus would scroll a half-visible row under the pointer
            // just as a drag starts.
            if (_queuePressedRow is { } pressed && e.Source is Visual source
                && (ReferenceEquals(pressed, source) || pressed.IsVisualAncestorOf(source)))
                pressed.Focus(NavigationMethod.Pointer);
        }
        _queuePressedRow = null;
        if (ReferenceEquals(e.Pointer.Captured, QueueScroller)) e.Pointer.Capture(null);
    }

    private void OnMiniQueueDragPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        // Releasing the capture on drop raises this too; the glide owns cleanup then.
        if (QueueLiquid.IsSettling) return;
        ResetQueueDragState();
    }

    /// <summary>Release: glide the card into the gap; the move commits when it lands.</summary>
    private void BeginQueueSettle()
    {
        if (Vm is not { } vm || _queueDragRow is not { } row)
        {
            ResetQueueDragState();
            return;
        }
        var liquid = QueueLiquid;
        var from = QueueDragSourceIndex(vm);
        if (from < 0)
        {
            ResetQueueDragState();
            return;
        }
        var start = vm.QueueUpNextStart;
        var to = Math.Clamp(liquid.TargetIndex, start, Math.Max(start, vm.QueuePreview.Count - 1));
        liquid.SourceIndex = from;
        liquid.TargetIndex = to;
        var landing = LiquidReorder.SlotTop(QueueList, to, QueueScroller) ?? liquid.CardY;
        _queueDragActive = false;
        _queueDragRow = null;
        _queueDragRowControl = null;
        // Rows, not list slots: the row's own Up Next index moves to the target's.
        var fromRow = vm.QueuePreview[from] as MiniQueueRow;
        liquid.Settle(landing, () =>
        {
            if (from != to && fromRow != null && ReferenceEquals(fromRow.Track, row.Track))
                vm.MoveQueueRow(fromRow, to - start);
        });
    }

    private void ResetQueueDragState()
    {
        _queueLiquid?.Cancel();
        _queueDragActive = false;
        _queueDragRow = null;
        _queueDragRowControl = null;
    }

    /// <summary>Row menu ▸ Remove from Queue. A Click handler, as the main Queue panel's menu
    /// uses: the menu item's DataContext is the row it opened on.</summary>
    private void OnMiniQueueRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: MiniQueueRow row })
            Vm?.RemoveFromQueueCommand.Execute(row);
    }

    /// <summary>Delete on a clicked (focused) queue row removes it, as in the main Queue panel.</summary>
    private void OnMiniQueueRowKeyDown(object? sender, KeyEventArgs e)
    {
        if (!PlatformHelper.IsDeleteKey(e.Key) || e.KeyModifiers != KeyModifiers.None) return;
        if (sender is not Control { DataContext: MiniQueueRow row } || Vm is not { } vm) return;
        vm.RemoveFromQueueCommand.Execute(row);
        e.Handled = true;
    }

    /// <summary>
    /// True when a press landed on the window's own glass rather than on a control.
    /// The "…" menu lives in a popup whose input still routes through this window, so
    /// presses inside it are rejected outright — otherwise a press on the menu's padding
    /// would drag the window out from under the open menu. (The popup is a separate
    /// window on desktop and an overlay layer elsewhere; the menu-card check covers both.)
    /// </summary>
    internal bool ShouldBeginWindowDrag(object? source)
    {
        if (source is not Visual visual)
            return true;
        if (visual == MenuCard || MenuCard.IsVisualAncestorOf(visual))
            return false;
        if (TopLevel.GetTopLevel(visual) is { } root && !ReferenceEquals(root, this))
            return false;

        foreach (var ancestor in visual.GetSelfAndVisualAncestors())
        {
            if (ancestor is Button or Slider or TextBox)
                return false;
            if (ancestor is Border b && b.Classes.Contains("resize-grip"))
                return false;
            // Queue drawer rows are dragged to reorder (OnMiniQueueRowPointerPressed).
            if (ancestor is Border row && row.Classes.Contains("mini-queue-row"))
                return false;
        }

        return true;
    }

    private void OnResizeGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        if (sender is not Border grip || grip.Tag is not string tag)
            return;

        var edge = tag switch
        {
            "North" => WindowEdge.North,
            "South" => WindowEdge.South,
            "East" => WindowEdge.East,
            "West" => WindowEdge.West,
            "NorthEast" => WindowEdge.NorthEast,
            "NorthWest" => WindowEdge.NorthWest,
            "SouthEast" => WindowEdge.SouthEast,
            _ => WindowEdge.SouthWest,
        };

        e.Handled = true;
        BeginResizeDrag(edge, e);
    }

    // ── "…" menu popup ───────────────────────────────────────

    // Mirrors the Settings modal: fade + scale(0.96 → 1) over 0.18s on open, the
    // reverse on close, and the popup unmaps once the exit animation has run.
    private int _menuCloseGeneration;

    private void OnMoreMenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control anchor) return;
        LogMenu("OnMoreMenuClick",
            $"form={Vm?.Form} style={Vm?.Style} anchor={anchor.Bounds} anchorVisible={anchor.IsEffectivelyVisible} {MenuState()}");

        // Pressing the "…" button while its menu is open already closed it in the
        // window's tunnel handler (which swallows the press, so no Click arrives).
        _menuCloseGeneration++;

        // A button in the lower half of the card (Full Artwork, the lyrics split, the Sleeve's
        // title row) opens its menu upward, over the card, instead of down past the window.
        var openUp = anchor.TranslatePoint(new Point(0, anchor.Bounds.Height / 2), this) is { } mid
                     && mid.Y > ClientSize.Height / 2;
        MorePopup.Placement = openUp ? PlacementMode.TopEdgeAlignedRight : PlacementMode.BottomEdgeAlignedRight;
        MorePopup.VerticalOffset = openUp ? -6 : 6;
        MorePopup.PlacementTarget = anchor;

        // Liquid Glass frosts the card (GitHub #169); its motion then fades the glass's Fade.
        GlassMenus.ApplyCardPopup(MorePopup);
        EnsureMenuFadeTransition();
        var fade = MenuOpenAnimation.FadePropertyOf(MenuCard);
        if (fade != Visual.OpacityProperty) MenuCard.Opacity = 1;
        MenuCard.SetValue(fade, 0.0);
        MenuCard.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(0.96)");
        MorePopup.IsOpen = true;
        // The popup's content lays out now; the segment sizes itself from that pass.
        DesignSegmentPanel.SizeChanged -= OnDesignSegmentSizeChanged;
        DesignSegmentPanel.SizeChanged += OnDesignSegmentSizeChanged;
        UpdateDesignSegment();
        LayerSegmentPanel.SizeChanged -= OnLayerSegmentSizeChanged;
        LayerSegmentPanel.SizeChanged += OnLayerSegmentSizeChanged;
        UpdateLayerSegment();

        // Apply the shown target on the next render tick so the transitions animate
        // from the hidden state instead of snapping.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (!MorePopup.IsOpen) { LogMenu("ShowSkipped", MenuState()); return; }
            MenuCard.SetValue(fade, 1.0);
            MenuCard.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(1)");
        }, Avalonia.Threading.DispatcherPriority.Render);
    }

    private bool _menuFadeTransition;

    /// <summary>The card's XAML transitions ease Opacity; a frosted card fades
    /// MenuOpenAnimation.Fade instead (the blur ignores Opacity), with the same curve.</summary>
    private void EnsureMenuFadeTransition()
    {
        if (_menuFadeTransition) return;
        _menuFadeTransition = true;
        // Hidden at rest, like the card's Opacity="0": the first open fades in from it.
        MenuOpenAnimation.SetFade(MenuCard, 0);
        (MenuCard.Transitions ??= new Avalonia.Animation.Transitions()).Add(new Avalonia.Animation.DoubleTransition
        {
            Property = MenuOpenAnimation.FadeProperty,
            Duration = TimeSpan.FromMilliseconds(180),
            Easing = new Avalonia.Animation.Easings.CubicEaseOut(),
        });
    }

    private void OnMenuItemClick(object? sender, RoutedEventArgs e) => CloseMorePopup("item");

    private void OnDesignSegmentSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateDesignSegment();

    private void OnLayerSegmentSizeChanged(object? sender, SizeChangedEventArgs e) => UpdateLayerSegment();

    /// <summary>The layer segment's thumb: a share of the row per offered choice (two where
    /// the platform has no Desktop), slid under the chosen one.</summary>
    private void UpdateLayerSegment()
    {
        if (Vm == null) return;
        var width = LayerSegmentPanel.Bounds.Width;
        if (width <= 0) return;
        var count = Vm.CanUseDesktopLayer ? 3 : 2;
        var segment = width / count;
        var index = Vm.Layer switch
        {
            Noctis.Models.MiniPlayerLayer.Normal => 1,
            Noctis.Models.MiniPlayerLayer.Desktop => 2,
            _ => 0,
        };
        LayerSegmentThumb.Width = segment;
        LayerSegmentThumb.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse(
            FormattableString.Invariant($"translateX({segment * index:0.##}px)"));
    }

    private void CloseMorePopup(string reason)
    {
        if (!MorePopup.IsOpen) return;
        LogMenu("CloseMorePopup", $"reason={reason} {MenuState()}");

        var generation = ++_menuCloseGeneration;
        MenuCard.SetValue(MenuOpenAnimation.FadePropertyOf(MenuCard), 0.0);
        MenuCard.RenderTransform = Avalonia.Media.Transformation.TransformOperations.Parse("scale(0.96)");
        Avalonia.Threading.DispatcherTimer.RunOnce(() =>
        {
            if (generation == _menuCloseGeneration)
                MorePopup.IsOpen = false;
        }, TimeSpan.FromMilliseconds(200));
    }

    private string MenuState() =>
        $"isOpen={MorePopup.IsOpen} opacity={MenuCard.Opacity:0.##} fade={MenuOpenAnimation.GetFade(MenuCard):0.##} active={IsActive} gen={_menuCloseGeneration}";

    private void LogTransparency(string when) =>
        Noctis.Services.DebugLog.Write("MiniPlayer",
            $"transparency {when}: hint=[{string.Join(",", TransparencyLevelHint)}] actual={ActualTransparencyLevel}");

    // GitHub #79 diagnostics. Written straight to the session log behind Settings →
    // Developer Mode → "Copy Logs" (DebugLogger's UI entries are never shown anywhere),
    // and only while Developer Mode has the logger on.
    private static void LogMenu(string action, string metadata)
    {
        if (!Noctis.Services.DebugLogger.IsEnabled) return;
        Noctis.Services.DebugLog.Write("MiniMenu", $"{action} | {metadata}");
    }

    // ── Drawer (bottom-sheet layers) ─────────────────────────

    // Open: fade + slide-up like the playback bar's flyouts. Close: reverse, and unmap
    // only once the exit transition has finished so it doesn't snap.
    /// <summary>How much window height each drawer asks for. Fixed rather than
    /// content-sized so the card always grows by the same amount; long queues and result
    /// lists scroll inside their own section.</summary>
    private static double DrawerTargetHeight(MiniDrawer drawer) => drawer switch
    {
        MiniDrawer.Queue => 200,
        MiniDrawer.Search => 240,
        _ => 0,
    };

    // True while SnapDrawerClosed is collapsing the VM's drawer state without animation.
    private bool _suppressDrawerAnimation;

    /// <summary>
    /// Closes the drawer instantly (no slide, no window-height animation) and clears every
    /// piece of in-flight drawer state. Used before a form jump so the jump owns
    /// Window.Height alone.
    /// </summary>
    private void SnapDrawerClosed()
    {
        _drawerAnim = null;
        var hadHeight = _drawerHeight;
        _drawerHeight = 0;
        DrawerSheet.Height = 0;
        DrawerSheet.Opacity = 0;
        DrawerSheet.IsVisible = false;
        SetDrawerOffset(14);
        if (hadHeight > 0 && double.IsFinite(Height))
            Height = Math.Max(MinHeight, Height - hadHeight);
        // Give back the upward shift the drawer needed, as its animated close does.
        // Left set, CapturePlacement kept adding it to a window that no longer had it,
        // persisting a Y below where the card really was.
        if (_drawerShiftY != 0)
        {
            var shift = _drawerShiftY;
            _drawerShiftY = 0; // first: the move below raises PositionChanged → CapturePlacement
            Position = new PixelPoint(Position.X, (int)Math.Round(Position.Y + shift));
        }
        if (Vm is { IsDrawerOpen: true } vm)
        {
            _suppressDrawerAnimation = true;
            try { vm.Drawer = MiniDrawer.None; }
            finally { _suppressDrawerAnimation = false; }
        }
        if (Vm != null) Vm.IsDrawerAnimating = false;
    }

    // No per-open chrome change under a design: DesignGround already spans the card AND
    // the sheet's row, so the slab simply stretches with the window (the classic glide),
    // instead of corners squaring off and margins snapping the moment the sheet appears.
    private void OnDrawerChanged()
    {
        SyncFullArtworkChromeHold();
        if (_suppressDrawerAnimation) return;
        var open = Vm?.IsDrawerOpen == true;
        var target = open ? DrawerTargetHeight(Vm!.Drawer) : 0;

        // Row streaming (StreamingFill) waits for the slide to land — see IsDrawerAnimating.
        if (Vm != null) Vm.IsDrawerAnimating = true;

        if (open)
        {
            DrawerSheet.IsVisible = true;
            DrawerSheet.Opacity = 0;
            SetDrawerOffset(14);
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (Vm?.IsDrawerOpen != true) return;
                DrawerSheet.Opacity = 1;
                SetDrawerOffset(0);
                if (Vm.IsSearchDrawer)
                    SearchBox.Focus();
            }, Avalonia.Threading.DispatcherPriority.Render);
            // Keep Played Songs (GitHub #124): open on where playback is, not the top of up to
            // 50 played songs. After the layout pass, so the rows the VM just filled exist.
            if (Vm!.IsQueueDrawer && Vm.QueuePreviewHasPlayed)
                Avalonia.Threading.Dispatcher.UIThread.Post(ScrollQueueToBoundary,
                    Avalonia.Threading.DispatcherPriority.Loaded);
        }
        else
        {
            DrawerSheet.Opacity = 0;
            SetDrawerOffset(14);
        }

        AnimateDrawer(target, onLanded: () =>
        {
            if (Vm != null) Vm.IsDrawerAnimating = false;
            if (Vm?.IsDrawerOpen != true)
                DrawerSheet.IsVisible = false;
        });
    }

    /// <summary>
    /// Grows or shrinks the window by the drawer's height, moving the window and the
    /// drawer on the SAME eased curve. That lockstep is the point: window height and
    /// drawer height change by the same delta at the same time, so the player area above
    /// stays exactly the same size throughout and never reflows or changes form. Setting
    /// the drawer to its full height first would starve the form row to nothing until the
    /// window caught up.
    /// </summary>
    private void AnimateDrawer(double targetDrawerHeight, Action onLanded)
    {
        var fromDrawer = _drawerHeight;
        var delta = targetDrawerHeight - fromDrawer;

        var fromHeight = Height;
        var fromShift = _drawerShiftY;
        if (!double.IsFinite(fromHeight))
        {
            _drawerHeight = targetDrawerHeight;
            DrawerSheet.Height = targetDrawerHeight;
            onLanded();
            return;
        }

        // Growing downward can run off the screen; shift the window up by the overflow so
        // the whole expanded card stays visible, and give the shift back when it collapses.
        var targetShift = 0.0;
        if (delta > 0 && Screens.ScreenFromWindow(this) is { } screen)
            targetShift = DrawerShiftPixels(Position.Y, fromHeight + delta, screen.Scaling, screen.WorkingArea);

        var generation = ++_resizeAnimationGeneration;
        const double durationMs = 240;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var startY = Position.Y;
        _suppressPlacementCapture = true;

        // The tick only eases Window.Height (whole DIPs — fractional sizes make the
        // border/clip shimmer); the Resized handler sizes the sheet from the height the
        // window has ACTUALLY reached, keeping the form row constant (see there).
        _drawerAnim = (generation, fromHeight - fromDrawer, Math.Max(fromDrawer, targetDrawerHeight));

        // Frame clock, not a DispatcherTimer — see AnimateSizeTo for the measurement.
        void Frame(TimeSpan _)
        {
            if (generation != _resizeAnimationGeneration || _closeAnimationDone)
                return; // A newer animation owns _drawerAnim (its generation differs) — leave it.

            var t = Math.Clamp(clock.Elapsed.TotalMilliseconds / durationMs, 0, 1);
            var eased = 1 - Math.Pow(1 - t, 3);

            Height = Math.Round(fromHeight + delta * eased);

            var shift = fromShift + (targetShift - fromShift) * eased;
            if (Math.Abs(shift - _drawerShiftY) > 0.01)
            {
                Position = new PixelPoint(Position.X, (int)Math.Round(startY - (shift - fromShift)));
                _drawerShiftY = shift;
            }

            if (t < 1) { RequestGeometryFrame(Frame); return; }

            _drawerAnim = null;
            Height = fromHeight + delta;
            _drawerHeight = targetDrawerHeight;
            DrawerSheet.Height = targetDrawerHeight;
            _drawerShiftY = targetShift;
            _suppressPlacementCapture = false;
            onLanded();
            CapturePlacement();
        }
        RequestGeometryFrame(Frame);
    }

    /// <summary>
    /// How many screen PIXELS the window moves up so a card <paramref name="expandedHeight"/>
    /// DIPs tall, its top at <paramref name="positionY"/>, ends inside the work area (never
    /// above its top). Pixels, because the shift is applied to and backed out of Position,
    /// which is in pixels. It was returned in DIPs (overflow / scaling) and then added to the
    /// pixel Y as is: on the owner's 125% monitor an opened drawer moved the card up only 80%
    /// of the way (its bottom stayed under the taskbar) and the saved Y was off by the rest.
    /// </summary>
    internal static double DrawerShiftPixels(int positionY, double expandedHeight, double scaling, PixelRect workArea)
    {
        var s = scaling > 0 && double.IsFinite(scaling) ? scaling : 1;
        var bottom = positionY + Math.Round(expandedHeight * s);
        var overflow = bottom - workArea.Bottom;
        return overflow > 0 ? Math.Min(overflow, Math.Max(0, positionY - workArea.Y)) : 0;
    }

    /// <summary>In-flight drawer animation: generation tag (only honored while it matches
    /// the live animation), the constant player-area height above the sheet, and the
    /// ceiling for the sheet height. Consumed by the Resized handler.</summary>
    private (int Generation, double FormHeight, double MaxDrawer)? _drawerAnim;

    /// <summary>
    /// Scrolls the Queue drawer so the last played row sits at the top of the list, with the
    /// Up Next header and the next songs under it — the boundary stays in view as the sheet
    /// grows (the offset holds while the viewport extends downward). The list is virtualized,
    /// so the row is realized first (ScrollIntoView) and placed by its real position rather
    /// than an estimate from the mixed header/song row heights.
    /// </summary>
    private void ScrollQueueToBoundary()
    {
        if (Vm is not { IsQueueDrawer: true } vm || vm.QueueBoundaryIndex < 0
            || vm.QueueBoundaryIndex >= QueueList.ItemCount)
            return;
        var index = vm.QueueBoundaryIndex;
        QueueList.ScrollIntoView(index);
        QueueList.UpdateLayout();
        if (QueueList.ContainerFromIndex(index) is not { } row
            || row.TranslatePoint(default, QueueScroller) is not { } at)
            return;
        QueueScroller.Offset = new Vector(QueueScroller.Offset.X, Math.Max(0, QueueScroller.Offset.Y + at.Y));
    }

    private void SetDrawerOffset(double y)
    {
        if (DrawerSheet.RenderTransform is TranslateTransform t)
            t.Y = y;
    }

    // ── Lyrics form ──────────────────────────────────────────

    /// <summary>
    /// The lyrics VM only runs its sync/word clocks while a lyrics surface is
    /// attached, and the word clock rides the main window's render loop — which
    /// pumps no frames while the main window is hidden behind the mini player.
    /// The lyrics form therefore registers as a surface AND as the frame source.
    /// </summary>
    private bool _lyricsSurfaceRegistered;

    private void UpdateLyricsSurfaceRegistration()
    {
        var vm = Vm;
        var active = vm?.IsLyricsForm == true;
        if (active == _lyricsSurfaceRegistered) return;
        if (vm == null) { _lyricsSurfaceRegistered = false; return; }

        _lyricsSurfaceRegistered = active;
        if (active)
        {
            vm.Lyrics.SetWordClockHost(this);
            vm.Lyrics.SetLyricsSurfaceVisible(true);
        }
        else
        {
            vm.Lyrics.SetLyricsSurfaceVisible(false);
            vm.Lyrics.SetWordClockHost(null);
        }
    }

    private void OnEnteredLyricsForm()
    {
        var vm = Vm;
        if (vm == null) return;

        // Handles the case where the track started before the lyrics form existed.
        vm.Lyrics.EnsureLyricsForCurrentTrack();

        // Jump (no animation) once the list has laid out.
        Avalonia.Threading.Dispatcher.UIThread.Post(
            () => CenterActiveLyric(animated: false),
            Avalonia.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>The lyrics page's scroll engine, driving this window's lyrics column: the same
    /// tempo-spring glide with cascading lines, scrub/seek chase, anchor, and auto-follow pause
    /// with the page's resume rules (LyricsScrollDriver).</summary>
    private readonly LyricsScrollDriver _lyricsScroll;

    /// <summary>The scroll driver (tests).</summary>
    internal LyricsScrollDriver LyricsScrollEngine => _lyricsScroll;

    /// <summary>Scrolls to the line playing: animated as the page glides/chases, or a jump.
    /// Plain lyrics land on the synced line mapped into the plain list.</summary>
    private void CenterActiveLyric(bool animated)
    {
        var vm = Vm;
        if (vm == null) return;
        var index = vm.Lyrics.IsSyncTabSelected
            ? vm.Lyrics.ScrollLineIndex
            : LyricsView.MapSyncedToUnsyncedIndex(vm.Lyrics);
        if (index < 0)
        {
            if (!vm.Lyrics.IsSyncTabSelected)
            {
                _lyricsScroll.Cancel();
                _lyricsScroll.ApplyOffset(LyricsScroll, 0);
            }
            return;
        }
        if (!animated)
        {
            _lyricsScroll.Cancel();
            _lyricsScroll.LastScrolledIndex = index;
            _lyricsScroll.JumpNow(index);
            return;
        }
        _lyricsScroll.ScrollToLine(index);
    }

    private void OnLyricsOffsetChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ScrollViewer.OffsetProperty && e.NewValue is Vector v)
            _lyricsScroll.OnOffsetChanged(v);
    }

    // Ctrl/⌘+wheel over the lyrics: the page's timing-offset nudge (same step, same store).
    // Any other turn hands the list to the reader, as on the page (LyricsScrollDriver.OnWheel).
    private void OnLyricsOffsetWheel(object? sender, PointerWheelEventArgs e)
    {
        if (LyricsScrollDriver.TryNudgeOffset(Vm?.Lyrics, LyricsScroll, e))
        {
            e.Handled = true;
            return;
        }
        _lyricsScroll.OnWheel(LyricsScroll, e);
    }

    private void OnPlayerSeeked(object? sender, TimeSpan target) => _lyricsScroll.NoteSeekCommitted();

    /// <summary>Leaving the lyrics column (other form, or closing): stop its motion and hand
    /// following back, so a pause made here does not strand the lyrics page (they share the
    /// view model's IsAutoFollowPaused).</summary>
    private void LeaveLyricsScroll()
    {
        _lyricsScroll.Cancel();
        _lyricsScroll.CancelAutoFollowResumeTimer();
        _lyricsScroll.LastScrolledIndex = -1;
        if (_hookedVm?.Lyrics is { IsAutoFollowPaused: true } lyrics)
            lyrics.IsAutoFollowPaused = false;
    }
}
