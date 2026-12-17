using Avalonia;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.ViewModels;
using Avalonia.LogicalTree;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;

namespace Noctis.Views;

public partial class PlaybackBarView : UserControl
{
    public static readonly StyledProperty<bool> CompactWhenLyricsPageActiveProperty =
        AvaloniaProperty.Register<PlaybackBarView, bool>(
            nameof(CompactWhenLyricsPageActive),
            defaultValue: true);

    public bool CompactWhenLyricsPageActive
    {
        get => GetValue(CompactWhenLyricsPageActiveProperty);
        set => SetValue(CompactWhenLyricsPageActiveProperty, value);
    }

    /// <summary>
    /// GitHub #211: the widest the lyrics-page pill may be drawn — the page's player column
    /// less its edge margins, set by the lyrics page. A pill whose buttons need more (the
    /// opt-in extras add 36px each) is scaled down to this width instead of running out of
    /// the window's left edge and over the lyrics. Infinity (the default) never scales.
    /// </summary>
    public static readonly StyledProperty<double> LyricsPageFitWidthProperty =
        AvaloniaProperty.Register<PlaybackBarView, double>(
            nameof(LyricsPageFitWidth),
            defaultValue: double.PositiveInfinity);

    public double LyricsPageFitWidth
    {
        get => GetValue(LyricsPageFitWidthProperty);
        set => SetValue(LyricsPageFitWidthProperty, value);
    }

    /// <summary>
    /// The plain colour under the island (MainWindow: a tinted album page or the whole-window
    /// tint), or null for the theme's own page, which the island's colours are made for. The
    /// fill is translucent, so a light colour here turns the pill light; its text and icons
    /// then follow a contrast-checked family (<see cref="IslandContrast"/>).
    /// </summary>
    public static readonly StyledProperty<Color?> BackdropColorProperty =
        AvaloniaProperty.Register<PlaybackBarView, Color?>(nameof(BackdropColor));

    public Color? BackdropColor
    {
        get => GetValue(BackdropColorProperty);
        set => SetValue(BackdropColorProperty, value);
    }

    /// <summary>True while the island wears the dark family (a light surface). Internal for tests.</summary>
    internal bool IsOnLightSurface { get; private set; }

    private const double TrackTitleOverflowThreshold = 1.0;
    private const double TrackTitleScrollSpeed = 30.0;
    private const double TrackTitleBadgeSpacing = 6.0;
    /// <summary>The hover border round the title / artist text adds 1 + 2 px of padding; the
    /// loop copy sits after that border, so one lap is text + padding + gap.</summary>
    private const double MarqueeTextPadding = 3.0;
    /// <summary>Rest at the start position between laps. A lap is a ticker pass: the text and
    /// its loop copy travel left until the copy stands where the text started, matching
    /// MarqueeTextBlock's behavior app-wide (the viewport is never blank mid-lap).</summary>
    private static readonly TimeSpan TrackTitleRestPause = TimeSpan.FromSeconds(7);
    // Frame-clock driven (TopLevel.RequestAnimationFrame), NOT a DispatcherTimer: a 16 ms
    // timer defaults to Background priority (starved by layout/render work) and beats
    // against the ~16.7 ms vsync — visible stutter. Same migration as MarqueeTextBlock,
    // the lyrics scroll, and SmoothScrollBehavior.
    private bool _marqueeRunning;
    private bool _marqueeFrameQueued;
    private long _marqueeLastTimestamp;
    private int _marqueeResumeGeneration;
    private PlayerViewModel? _observedPlayerViewModel;
    private double _trackTitleOverflow;
    /// <summary>Distance from the title's start to its loop copy's start.</summary>
    private double _trackTitleLapDistance;
    private double _trackTitleOffset;
    private double _trackTitlePauseRemainingMs = TrackTitleRestPause.TotalMilliseconds;
    private bool _trackTitleUpdateScheduled;
    private bool _trackTitleResetPending;
    private const double SeekThumbSize = 12;
    private readonly TranslateTransform _seekThumbTransform = new();

    // Artist name marquee state (syncs with title marquee via same timer)
    private double _artistNameOverflow;
    private double _artistNameLapDistance;
    private double _artistNameOffset;
    private double _artistNamePauseRemainingMs = TrackTitleRestPause.TotalMilliseconds;
    private bool _artistNameUpdateScheduled;
    private bool _artistNameResetPending;

    // Seek slider drag state — only our code sets/clears this, preventing
    // stale Thumb state or stray pointer moves from triggering seeks.
    private bool _isSeekDragging;
    private bool _isVolumeDragging;
    private const int VolumeStep = 5;
    private readonly VolumeWheelAccumulator _volumeWheel = new();
    // The pop-up was opened / driven from the keyboard while the speaker button holds focus:
    // the pointer is nowhere near it, so the hover-close must not fire (see Reevaluate…).
    private bool _volumeKeyboardHold;

    // Island edge-resize drag state (persistent bar only; the lyrics-page copy is fixed).
    // The reference visual is the TopLevel: the bar itself is Center-aligned and
    // shrink-wraps the island, so its own origin shifts as the width changes.
    private bool _isResizeDragging;
    private bool _resizeFromLeftGrip;
    private bool _resizeWidthChanged;
    private double _resizeStartX;
    private double _resizeStartWidth;
    private Visual? _resizeReference;
    private Control? _resizeHost;
    private bool _isWidthCompact;
    private PlayerViewModel? _optionsMenuPlayer;

    public PlaybackBarView()
    {
        InitializeComponent();

        // Right-click on track info area opens the options flyout
        TrackInfoPanel.AddHandler(PointerReleasedEvent, OnTrackInfoRightClick, RoutingStrategies.Bubble);
        if (OptionsButton.Flyout is MenuFlyout optionsMenu)
        {
            optionsMenu.Opening += OnOptionsMenuOpening;
            // The rows' IsVisible bindings first resolve once the items are in the open
            // presenter: on a first open the lyrics-page group still counted as shown during
            // Opening and two separators met on the main bar. Settle again once open.
            optionsMenu.Opened += (_, _) =>
            {
                MenuV2.RefreshLayout(optionsMenu.Items);
                // Save Lyrics to File keeps the menu open and says "Saved" on its row.
                if (DataContext is not PlayerViewModel vm) return;
                vm.IsOptionsMenuOpen = true;
                vm.CloseOptionsMenuRequested += optionsMenu.Hide;
                _optionsMenuPlayer = vm;
            };
            optionsMenu.Closed += (_, _) =>
            {
                if (_optionsMenuPlayer is not { } vm) return;
                _optionsMenuPlayer = null;
                vm.CloseOptionsMenuRequested -= optionsMenu.Hide;
                vm.OnOptionsMenuClosed();
            };
        }
        if (QuickPlaylistButton.Flyout is MenuFlyout quickPlaylistMenu)
            quickPlaylistMenu.Opening += OnQuickPlaylistMenuOpening;
        if (ChaptersButton.Flyout is MenuFlyout chaptersMenu)
            chaptersMenu.Opening += OnChaptersMenuOpening;

        // Seek slider: use Tunnel routing so our handlers fire BEFORE the
        // Slider's internal Thumb/Track handlers.  When we mark Handled the
        // Thumb never starts its own drag → no capture conflict, no stuck state.
        SeekSlider.AddHandler(InputElement.PointerPressedEvent, OnSeekStart, RoutingStrategies.Tunnel);
        SeekSlider.AddHandler(InputElement.PointerMovedEvent, OnSeekMove, RoutingStrategies.Tunnel);
        SeekSlider.AddHandler(InputElement.PointerReleasedEvent, OnSeekEnd, RoutingStrategies.Tunnel);
        SeekSlider.PointerCaptureLost += OnSeekCaptureLost;
        SeekThumb.RenderTransform = _seekThumbTransform;
        SeekSlider.PropertyChanged += OnSeekSliderPropertyChanged;
        SeekSlider.SizeChanged += (_, _) => UpdateSeekSliderVisual();
        DispatcherTimer.RunOnce(UpdateSeekSliderVisual, TimeSpan.FromMilliseconds(10));
        // Seek hover: the times' Opacity is the one animated value; every frame of it moves
        // the bar, the blur and the fade with it (ApplySeekHover).
        SeekHoverTimes.Transitions = new Avalonia.Animation.Transitions
        {
            new Avalonia.Animation.DoubleTransition { Property = Visual.OpacityProperty, Duration = SeekHoverDuration, Easing = SeekHoverEase },
        };
        SeekHoverTimes.PropertyChanged += (_, e) =>
        {
            if (e.Property == Visual.OpacityProperty) ApplySeekHover(SeekHoverTimes.Opacity);
        };

        // Volume slider: our own drag (Tunnel, ahead of the Slider's internals), as the seek bar.
        VolumeSlider.AddHandler(InputElement.PointerPressedEvent, OnVolumeSliderPressed, RoutingStrategies.Tunnel);
        VolumeSlider.AddHandler(InputElement.PointerMovedEvent, OnVolumeSliderMoved, RoutingStrategies.Tunnel);
        VolumeSlider.AddHandler(InputElement.PointerReleasedEvent, OnVolumeSliderReleased, RoutingStrategies.Tunnel);
        VolumeSlider.PointerCaptureLost += OnVolumeSliderCaptureLost;

        // Track volume changes (drag, wheel, keys, and outside writers: shortcuts, the mini
        // player, the Local API, MPRIS) to move the fill.
        VolumeSlider.PropertyChanged += OnVolumeSliderPropertyChanged;
        VolumeSlider.SizeChanged += (_, _) => UpdateVolumeSliderVisual();

        // Keyboard: arrows on the focused speaker button step the volume; Esc closes the pop-up.
        // Tunnel so the keys are ours before any directional focus handling sees them.
        VolumeButton.AddHandler(InputElement.KeyDownEvent, OnVolumeButtonKeyDown, RoutingStrategies.Tunnel);
        VolumeButton.LostFocus += OnVolumeButtonLostFocus;

        // Hidden pose first, transitions after, so nothing animates at construction.
        SetVolumeFlyoutRevealed(false);
        VolumeCapsule.Transitions = new Avalonia.Animation.Transitions
        {
            new Avalonia.Animation.DoubleTransition { Property = WidthProperty, Duration = VolumeFlyoutRevealDuration, Easing = VolumeFlyoutEase },
        };
        VolumeFlyoutContent.Transitions = new Avalonia.Animation.Transitions { _volumeFillFade };
        VolumePill.Transitions = new Avalonia.Animation.Transitions { _volumePillFade };

        // GitHub #96: bar tooltips sit above their button (Placement=Top, the #52 fix) —
        // exactly where the slider popup opens, and the tooltip's native window draws over
        // the overlay-hosted slider. Hovering the icon and scrolling left "Volume" covering
        // the pill. The popup already shows what the tooltip names, so mute it while open.
        VolumeFlyout.Opened += (_, _) =>
        {
            ToolTip.SetIsOpen(VolumeButton, false);
            ToolTip.SetServiceEnabled(VolumeButton, false);
            // Owner 12-17: nor any tip of the buttons the capsule lies over (Lyrics, Queue ...):
            // one still up from the way to the speaker goes, and none opens meanwhile.
            foreach (var button in RightButtons.Children)
            {
                ToolTip.SetIsOpen(button, false);
                ToolTip.SetServiceEnabled(button, false);
            }
        };
        VolumeFlyout.Closed += (_, _) =>
        {
            ToolTip.SetServiceEnabled(VolumeButton, true);
            foreach (var button in RightButtons.Children)
                button.ClearValue(ToolTip.ServiceEnabledProperty);
        };

        // Shape follows the ARRANGED width, so a window squeeze (MaxWidth clamping the
        // island) morphs the layout exactly like a user drag does.
        IslandBorder.SizeChanged += OnIslandBorderSizeChanged;
        IslandContentGrid.LayoutUpdated += (_, _) => FitTrackViewportsToSpread();
        UpdateResizeGripVisibility();

        PropertyChanged += OnPlaybackBarPropertyChanged;
        TrackTitleTextBlock.PropertyChanged += OnTrackTitleTextBlockPropertyChanged;
        TrackTitleViewport.PropertyChanged += OnTrackTitleViewportPropertyChanged;
        ArtistNameTextBlock.PropertyChanged += OnArtistNameTextBlockPropertyChanged;
        ArtistNameViewport.PropertyChanged += OnArtistNameViewportPropertyChanged;
        // Button's own PointerPressed handler marks the event handled before instance
        // handlers run, hence handledEventsToo; Click fires from inside its PointerReleased,
        // before any PointerReleased subscriber, so the name is resolved on press/move.
        ArtistNameButton.AddHandler(PointerPressedEvent, OnArtistNamePointerPressed,
            RoutingStrategies.Bubble, handledEventsToo: true);
        ArtistNameButton.PointerMoved += OnArtistNamePointerMoved;
        ArtistNameButton.PointerExited += OnArtistNamePointerExited;
        ArtistNameButton.PropertyChanged += OnArtistNameButtonPropertyChanged;
        ArtistNameButton.Click += OnArtistNameClick;
        // 12-13 (seen live): the seek hit strip lay over the lower half of the artist's name, so a
        // click there jumped the song instead of opening the artist.
        ArtistNameViewport.SizeChanged += (_, _) => UpdateSeekHitShape();
        SeekHitStrip.SizeChanged += (_, _) => UpdateSeekHitShape();
        SeekHitStrip.LayoutUpdated += (_, _) => UpdateSeekHitShape();
        AttachedToVisualTree += OnPlaybackBarAttachedToVisualTree;
        DetachedFromVisualTree += OnPlaybackBarDetachedFromVisualTree;
        DataContextChanged += OnPlaybackBarDataContextChanged;

    }

    private void OnPlaybackBarPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == CompactWhenLyricsPageActiveProperty)
        {
            UpdateResizeGripVisibility();
            UpdateIslandWidth();
        }
        else if (e.Property == LyricsPageFitWidthProperty)
            UpdateIslandWidth();

        if (e.Property == BackdropColorProperty)
            UpdateSurfaceContrast();

        // The main-window bar stays mounted and IsVisible while the fullscreen lyrics page
        // is up — only its Opacity goes to 0 — so the 16 ms marquee timer went on mutating
        // TranslateTransform.X 60 times a second on a fully transparent control, for the
        // whole time the (already GPU-heavy) lyrics page was displayed.
        if (e.Property == OpacityProperty)
        {
            if (Opacity <= 0) StopTrackTitleMarqueeTimer();
            else ScheduleTrackTitleMarqueeUpdate();
        }
    }

    private void OnPlaybackBarAttachedToVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        ScheduleTrackTitleMarqueeUpdate(resetAnimation: true);
        ScheduleArtistNameMarqueeUpdate(resetAnimation: true);
        DispatcherTimer.RunOnce(RefreshTrackInfoLayout, TimeSpan.FromMilliseconds(10));

        // The resizable (persistent) bar may never be wider than its host: track the
        // host's size and clamp via MaxWidth, so the stored user width survives a
        // too-narrow window untouched and comes back when there is room again.
        if (!CompactWhenLyricsPageActive && _resizeHost == null
            && this.GetVisualParent() is Control host)
        {
            _resizeHost = host;
            host.SizeChanged += OnResizeHostSizeChanged;
            UpdateIslandMaxWidth();
        }

        UpdateIslandWidth();

        AppGlass.Changed += OnSurfaceInputsChanged;
        ActualThemeVariantChanged += OnSurfaceInputsChanged;
        ResourcesChanged += OnSurfaceResourcesChanged;
        UpdateSurfaceContrast();
    }

    private bool _surfaceContrastPosted;

    /// <summary>Glass toggled, theme or accent resources swapped: re-check once the resource
    /// bindings (the fill's IslandBackgroundColor) have taken the new values.</summary>
    private void OnSurfaceInputsChanged(object? sender, EventArgs e)
    {
        if (_surfaceContrastPosted) return;
        _surfaceContrastPosted = true;
        Dispatcher.UIThread.Post(() =>
        {
            _surfaceContrastPosted = false;
            UpdateSurfaceContrast();
        });
    }

    private void OnSurfaceResourcesChanged(object? sender, ResourcesChangedEventArgs e) =>
        OnSurfaceInputsChanged(sender, EventArgs.Empty);

    /// <summary>The island's resources as they stand above it (theme, accent), not the
    /// overrides this view writes on its own fill.</summary>
    private IBrush? InheritedIslandBrush(string key) =>
        this.TryFindResource(key, ActualThemeVariant, out var value) ? value as IBrush : null;

    /// <summary>
    /// Light album page under a translucent island (live 11-06, Lavender Haze / Lover): the
    /// pill turned light grey under white text and icons. Works out the colour the fill shows
    /// over <see cref="BackdropColor"/> and, where the theme's island text would read under
    /// 4.5:1, writes a contrast-checked family onto the fill (so everything inside it, the
    /// volume pop-up too, picks it up). The volume pop-up has its own fill (near-opaque with
    /// Liquid Glass off), so it is checked on its own surface and keeps the theme colours there.
    /// </summary>
    internal void UpdateSurfaceContrast()
    {
        // No tint under the island: the theme's own page is. On the Light theme that is white,
        // and the 40 % #202020 fill over it a light grey under #F0F0F0 text (2.1:1, 12-01); a dark
        // theme's page keeps its own colours (OverridesFor returns null there).
        var backdrop = BackdropColor
            ?? (this.TryFindResource("AppMainBackgroundColor", ActualThemeVariant, out var page) && page is Color pc ? (Color?)pc : null);
        Dictionary<string, IBrush>? island = null, volume = null;
        if (backdrop is { } under)
        {
            var islandSurface = IslandContrast.SurfaceOf(IslandGlass, under);
            island = IslandContrast.OverridesFor(islandSurface, InheritedIslandBrush);
            ApplyVolumeCapsuleFill(islandSurface);
            volume = IslandContrast.OverridesFor(IslandContrast.SurfaceOf(VolumeFlyoutContent, under), InheritedIslandBrush);
            // The pop-up sits inside the island's resource scope: where it needs the theme's
            // own colours while the island wears overrides, it re-states them.
            if (island != null && volume == null)
            {
                volume = new Dictionary<string, IBrush>();
                foreach (var key in island.Keys)
                    if (InheritedIslandBrush(key) is { } brush) volume[key] = brush;
            }
        }

        else
        {
            ApplyVolumeCapsuleFill(null);
        }

        IslandContrast.Apply(IslandGlass.Resources, island);
        IslandContrast.Apply(VolumeCapsule.Resources, volume); // the fill, the slider and the glyph all sit in it
        IsOnLightSurface = island != null
            && island.TryGetValue("IslandForeground", out var fg) && fg is ISolidColorBrush s
            && s.Color == IslandContrast.DarkForeground;
        IslandBorder.Classes.Set("on-light", IsOnLightSurface);
        _artistNameBoxPainted = null; // the next pointer move repaints the hover box in the new fill
    }

    /// <summary>
    /// The volume pill's fill (owner 12-07: the reference web player's capsule is part of the
    /// bar, not a dark pill dropped on it). With Liquid Glass off it is the island's own look
    /// over the page, made opaque — the island's fill at its Glass Opacity over
    /// <paramref name="islandSurface"/>'s backdrop, plus the dark themes' wash, plus a touch of
    /// white so the capsule still reads — because it has to cover what it lies over (the faded
    /// buttons, the track box's end). With Liquid Glass on, or no known backdrop, it is the
    /// theme's island brush as before (the frost and its tint do the covering).
    /// </summary>
    private void ApplyVolumeCapsuleFill(Color? islandSurface)
    {
        if (islandSurface is not { } surface || IslandGlass.EffectiveGlassActive)
        {
            if (InheritedIslandBrush("IslandBackground") is { } themed) VolumeFlyoutContent.Background = themed;
            return;
        }
        var color = surface;
        if (InheritedIslandBrush("IslandLiftBrush") is ISolidColorBrush lift)
            color = AlbumTintPalette.Flatten(Color.FromArgb((byte)Math.Round(lift.Color.A * lift.Opacity), lift.Color.R, lift.Color.G, lift.Color.B), color);
        color = AlbumTintPalette.Flatten(Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF), color);
        VolumeFlyoutContent.Background = new SolidColorBrush(color);
    }

    private void OnPlaybackBarDetachedFromVisualTree(object? sender, VisualTreeAttachmentEventArgs e)
    {
        AppGlass.Changed -= OnSurfaceInputsChanged;
        ActualThemeVariantChanged -= OnSurfaceInputsChanged;
        ResourcesChanged -= OnSurfaceResourcesChanged;
        CancelVolumeHoverOpen();
        CancelSeekHoverIntent();

        // Safety: ensure seek drag state is fully cleared on detach
        if (_isSeekDragging)
        {
            _isSeekDragging = false;
            if (DataContext is PlayerViewModel vm)
                vm.EndSeek();
        }

        if (_resizeHost != null)
        {
            _resizeHost.SizeChanged -= OnResizeHostSizeChanged;
            _resizeHost = null;
        }
        _isResizeDragging = false;

        StopTrackTitleMarqueeTimer();
    }

    private void OnPlaybackBarDataContextChanged(object? sender, EventArgs e)
    {
        if (_observedPlayerViewModel != null)
            _observedPlayerViewModel.PropertyChanged -= OnObservedPlayerViewModelPropertyChanged;

        _observedPlayerViewModel = DataContext as PlayerViewModel;

        if (_observedPlayerViewModel != null)
            _observedPlayerViewModel.PropertyChanged += OnObservedPlayerViewModelPropertyChanged;
        UpdateIslandMaxWidth(); // hands the drag limit to a view model arriving after attach

        // The width depends on the observed view model, so it can only be resolved once
        // the DataContext lands. If that happens after attach the pill would otherwise sit
        // at the base width until the next IsLyricsPageActive change — which, entering the
        // lyrics page, has already fired.
        UpdateIslandWidth();
        UpdateResizeGripVisibility();
        ScheduleTrackTitleMarqueeUpdate(resetAnimation: true);
        ScheduleArtistNameMarqueeUpdate(resetAnimation: true);
        DispatcherTimer.RunOnce(RefreshTrackInfoLayout, TimeSpan.FromMilliseconds(10));
        UpdateVolumeMuteLook();
    }

    private void UpdateVolumeMuteLook() => UpdateVolumeSliderVisual();

    private void OnObservedPlayerViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PlayerViewModel.IsMuted))
            UpdateVolumeMuteLook();

        if (e.PropertyName == nameof(PlayerViewModel.IslandBackgroundOpacity))
            OnSurfaceInputsChanged(this, EventArgs.Empty);

        if (e.PropertyName == nameof(PlayerViewModel.CurrentTrack) ||
            e.PropertyName == nameof(PlayerViewModel.TrackTitleMarqueeEnabled))
        {
            ScheduleTrackTitleMarqueeUpdate(resetAnimation: true);
        }

        if (e.PropertyName == nameof(PlayerViewModel.CurrentTrack) ||
            e.PropertyName == nameof(PlayerViewModel.ArtistMarqueeEnabled))
        {
            ScheduleArtistNameMarqueeUpdate(resetAnimation: true);
        }

        if (e.PropertyName == nameof(PlayerViewModel.IsLyricsPageActive) ||
            e.PropertyName == nameof(PlayerViewModel.PlaybackBarIslandWidth) ||
            e.PropertyName == nameof(PlayerViewModel.IslandShowSkipButtons) ||
            e.PropertyName == nameof(PlayerViewModel.IslandShowPlaybackSpeed) ||
            e.PropertyName == nameof(PlayerViewModel.IslandShowSleepTimer) ||
            e.PropertyName == nameof(PlayerViewModel.IslandShowShuffle) ||
            e.PropertyName == nameof(PlayerViewModel.IslandShowEqualizer) ||
            e.PropertyName == nameof(PlayerViewModel.IslandShowRepeat) ||
            e.PropertyName == nameof(PlayerViewModel.IslandShowFavorite) ||
            e.PropertyName == nameof(PlayerViewModel.IslandShowMiniPlayer) ||
            e.PropertyName == nameof(PlayerViewModel.IslandShowLyricsButton) ||
            e.PropertyName == nameof(PlayerViewModel.IslandShowQuickPlaylist) ||
            e.PropertyName == nameof(PlayerViewModel.IslandShowTrash) ||
            e.PropertyName == nameof(PlayerViewModel.IslandChaptersButtonVisible) ||
            e.PropertyName == nameof(PlayerViewModel.IslandStopButtonVisible) ||
            e.PropertyName == nameof(PlayerViewModel.IslandShowTime))
        {
            UpdateIslandWidth();
        }

        if (e.PropertyName == nameof(PlayerViewModel.IsLyricsPageActive))
            UpdateResizeGripVisibility();

        if (e.PropertyName == nameof(PlayerViewModel.IslandSpreadControls))
            UpdateSpreadControls();

        if (e.PropertyName == nameof(PlayerViewModel.IslandInlineVolume))
        {
            // The stock-width island grows (or shrinks) by the slider's room in step with it.
            AnimateNextIslandWidth();
            UpdateIslandWidth();
        }

        if (e.PropertyName == nameof(PlayerViewModel.State))
        {
            ScheduleTrackTitleMarqueeUpdate();
            ScheduleArtistNameMarqueeUpdate();
        }
    }

    private void OnTrackTitleTextBlockPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBlock.TextProperty)
        {
            ScheduleTrackTitleMarqueeUpdate(resetAnimation: true);
            return;
        }

        if (e.Property == Visual.BoundsProperty)
            ScheduleTrackTitleMarqueeUpdate();
    }

    private void OnTrackTitleViewportPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.BoundsProperty)
            ScheduleTrackTitleMarqueeUpdate();
    }

    private void ScheduleTrackTitleMarqueeUpdate(bool resetAnimation = false)
    {
        if (resetAnimation)
            _trackTitleResetPending = true;

        if (_trackTitleUpdateScheduled)
            return;

        _trackTitleUpdateScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _trackTitleUpdateScheduled = false;
            var shouldReset = _trackTitleResetPending;
            _trackTitleResetPending = false;
            UpdateTrackTitleMarquee(shouldReset);
        }, DispatcherPriority.Render);
    }

    private void UpdateTrackTitleMarquee(bool resetAnimation)
    {
        if (DataContext is not PlayerViewModel vm || vm.CurrentTrack == null)
        {
            SetTrackTitleWidth(double.NaN);
            ResetTrackTitleMarquee();
            TrackTitleViewport.Classes.Set("overflow", false);
            return;
        }

        var viewportWidth = TrackTitleViewport.Bounds.Width;
        if (viewportWidth <= 0)
            return;

        var textWidth = MeasureTrackTitleTextWidth();
        if (textWidth <= 0)
            return;

        _trackTitleOverflow = Math.Max(0, textWidth - viewportWidth);
        var hasOverflow = _trackTitleOverflow > TrackTitleOverflowThreshold;
        // Loop geometry: the copy's panel sits after the hover border (text + 3px padding),
        // the badge (already inside textWidth) and its own 42px margin + 6px spacing = 48.
        _trackTitleLapDistance = textWidth + MarqueeTextPadding + MarqueeTextBlock.LoopGap;
        var shouldAnimate = vm.TrackTitleMarqueeEnabled && hasOverflow;
        // Edge fade only while the marquee owns the title: the static path ellipsizes
        // inside the viewport and never cuts a glyph.
        TrackTitleViewport.Classes.Set("overflow", shouldAnimate);
        TrackTitleLoopCopy.IsVisible = shouldAnimate;
        if (!shouldAnimate)
        {
            ApplyTrackTitleStaticPresentation(hasOverflow, viewportWidth);
            return;
        }

        SetTrackTitleWidth(double.NaN);

        // Keep the phase across benign re-measures; reset when asked or out of the
        // lap's valid range (-lap, 0].
        if (resetAnimation || _trackTitleOffset < -_trackTitleLapDistance || _trackTitleOffset > 0)
        {
            _trackTitlePauseRemainingMs = TrackTitleRestPause.TotalMilliseconds;
            SetTrackTitleOffset(0);
        }

        switch (vm.State)
        {
            case PlaybackState.Playing:
                StartTrackTitleMarqueeTimer();
                break;
            case PlaybackState.Paused:
                StopTrackTitleMarqueeTimer();
                break;
            default:
                ResetTrackTitleMarquee();
                break;
        }
    }

    private void StartTrackTitleMarqueeTimer()
    {
        // Opacity 0 means the bar is mounted but hidden behind the lyrics page; nothing
        // it animates can be seen, so a track change or a play/pause there must not
        // restart the animation either.
        if (_marqueeRunning || VisualRoot == null || Opacity <= 0)
            return;

        _marqueeRunning = true;
        _marqueeLastTimestamp = Stopwatch.GetTimestamp();
        QueueMarqueeFrame();
    }

    private void StopTrackTitleMarqueeTimer()
    {
        _marqueeRunning = false;
        _marqueeResumeGeneration++; // cancels any pending between-laps resume
    }

    private void QueueMarqueeFrame()
    {
        if (!_marqueeRunning || _marqueeFrameQueued)
            return;
        if (TopLevel.GetTopLevel(this) is not { } topLevel)
        {
            StopTrackTitleMarqueeTimer();
            return;
        }
        _marqueeFrameQueued = true;
        topLevel.RequestAnimationFrame(OnMarqueeFrame);
    }

    private void ResetTrackTitleMarquee()
    {
        StopTrackTitleMarqueeTimer();
        _trackTitleOverflow = 0;
        _trackTitlePauseRemainingMs = TrackTitleRestPause.TotalMilliseconds;
        SetTrackTitleOffset(0);
    }

    private void ApplyTrackTitleStaticPresentation(bool constrainToViewport, double viewportWidth)
    {
        ResetTrackTitleMarquee();
        SetTrackTitleWidth(constrainToViewport ? viewportWidth : double.NaN);
    }

    private double MeasureTrackTitleTextWidth()
    {
        var text = TrackTitleTextBlock.Text;
        if (string.IsNullOrWhiteSpace(text))
            return 0;

        var formattedText = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            TrackTitleTextBlock.FlowDirection,
            new Typeface(
                TrackTitleTextBlock.FontFamily,
                TrackTitleTextBlock.FontStyle,
                TrackTitleTextBlock.FontWeight,
                TrackTitleTextBlock.FontStretch),
            TrackTitleTextBlock.FontSize,
            Brushes.Transparent);

        var width = formattedText.WidthIncludingTrailingWhitespace;

        // Include explicit badge width + spacing when visible
        if (ExplicitBadge.IsVisible)
            width += TrackTitleBadgeSpacing + GetExplicitBadgeWidth();

        return width;
    }

    private void SetTrackTitleWidth(double width)
    {
        // When constraining for static truncation, reserve space for the badge
        if (!double.IsNaN(width) && ExplicitBadge.IsVisible)
            width = Math.Max(0, width - TrackTitleBadgeSpacing - GetExplicitBadgeWidth());

        var currentWidth = TrackTitleTextBlock.Width;
        var widthsMatch = (double.IsNaN(currentWidth) && double.IsNaN(width)) ||
                          (!double.IsNaN(currentWidth) && !double.IsNaN(width) && Math.Abs(currentWidth - width) < 0.5);
        if (!widthsMatch)
            TrackTitleTextBlock.Width = width;
    }

    private double GetExplicitBadgeWidth()
    {
        if (ExplicitBadge.Bounds.Width > 0)
            return ExplicitBadge.Bounds.Width;

        return ExplicitBadge.DesiredSize.Width;
    }

    private void OnMarqueeFrame(TimeSpan frameTime)
    {
        _marqueeFrameQueued = false;
        if (!_marqueeRunning)
            return;

        if (DataContext is not PlayerViewModel { State: PlaybackState.Playing, CurrentTrack: not null } vm)
        {
            StopTrackTitleMarqueeTimer();
            return;
        }

        var now = Stopwatch.GetTimestamp();
        // Real elapsed time, clamped so a stalled UI thread can't produce one giant jump.
        var elapsedMs = Math.Min((now - _marqueeLastTimestamp) * 1000.0 / Stopwatch.Frequency, 100);
        _marqueeLastTimestamp = now;

        var titleActive = vm.TrackTitleMarqueeEnabled && _trackTitleOverflow > TrackTitleOverflowThreshold;
        var artistActive = vm.ArtistMarqueeEnabled && _artistNameOverflow > TrackTitleOverflowThreshold;

        if (!titleActive && !artistActive)
        {
            StopTrackTitleMarqueeTimer();
            if (!titleActive) ResetTrackTitleMarquee();
            if (!artistActive) ResetArtistNameMarquee();
            return;
        }

        if (elapsedMs > 0)
        {
            // Tick title marquee
            if (titleActive)
                TickMarquee(elapsedMs, _trackTitleOffset, ref _trackTitlePauseRemainingMs,
                    _trackTitleLapDistance, SetTrackTitleOffset);

            // Tick artist marquee (same speed, independent phase)
            if (artistActive)
                TickMarquee(elapsedMs, _artistNameOffset, ref _artistNamePauseRemainingMs,
                    _artistNameLapDistance, SetArtistNameOffset);
        }

        // While anything is mid-lap, ride the frame clock. When every active marquee is
        // resting, sleep until the earliest rest expires instead of forcing continuous
        // renders through a 7-second hold.
        var wait = Math.Min(
            titleActive ? _trackTitlePauseRemainingMs : double.PositiveInfinity,
            artistActive ? _artistNamePauseRemainingMs : double.PositiveInfinity);
        if (wait <= 0)
        {
            QueueMarqueeFrame();
            return;
        }

        _marqueeRunning = false;
        var generation = ++_marqueeResumeGeneration;
        DispatcherTimer.RunOnce(() =>
        {
            if (generation != _marqueeResumeGeneration)
                return;
            // Account for the slept time in BOTH rests — they have independent phases,
            // and only the earliest one has necessarily expired.
            _trackTitlePauseRemainingMs = Math.Max(0, _trackTitlePauseRemainingMs - wait);
            _artistNamePauseRemainingMs = Math.Max(0, _artistNamePauseRemainingMs - wait);
            StartTrackTitleMarqueeTimer();
        }, TimeSpan.FromMilliseconds(wait));
    }

    /// <summary>Ticker step, matching MarqueeTextBlock: the text and its loop copy travel
    /// left together; when the copy reaches the start position the offset snaps back to
    /// zero (the original now stands exactly where the copy was, so nothing visibly moves)
    /// and the marquee rests for RestPause.</summary>
    internal static void TickMarquee(double elapsedMs, double offset, ref double pauseRemainingMs,
        double lapDistance, Action<double> setOffset)
    {
        if (pauseRemainingMs > 0)
        {
            pauseRemainingMs = Math.Max(0, pauseRemainingMs - elapsedMs);
            return;
        }

        var nextOffset = offset - TrackTitleScrollSpeed * elapsedMs / 1000.0;
        if (nextOffset <= -lapDistance)
        {
            nextOffset = 0;
            pauseRemainingMs = TrackTitleRestPause.TotalMilliseconds;
        }

        setOffset(nextOffset);
    }

    private void SetTrackTitleOffset(double offset)
    {
        _trackTitleOffset = offset;

        if (TrackTitleContent.RenderTransform is TranslateTransform transform)
            transform.X = offset;

        // Leading-edge fade once the text has moved under the left edge (Classes.Set is
        // a no-op when unchanged, so this is free per frame).
        TrackTitleViewport.Classes.Set("scrolled", offset < -0.5);
    }

    // ── Artist name marquee (mirrors title marquee, synced via same timer) ──

    private void OnArtistNameTextBlockPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == TextBlock.TextProperty)
        {
            ScheduleArtistNameMarqueeUpdate(resetAnimation: true);
            RefreshArtistNameHover();
            return;
        }

        if (e.Property == Visual.BoundsProperty)
        {
            ScheduleArtistNameMarqueeUpdate();
            RefreshArtistNameHover();
        }
    }

    /// <summary>How much of the seek hit strip's foot stays the seek bar's under the artist's
    /// name: the drawn line and the room under it.</summary>
    internal const double SeekHitFootUnderArtist = 8;

    private Rect _seekHitHole;
    private Size _seekHitSize;

    /// <summary>
    /// The seek hit strip (17 px, Discord 11-23 "too hard to click") reaches up over the lower
    /// half of the artist's name: there the name wins, the strip keeps its foot
    /// (<see cref="SeekHitFootUnderArtist"/>) and all of its width beside the name. Done by
    /// cutting the name's box out of the strip's clip, which hit testing follows; the strip
    /// draws nothing itself (the line is SeekVisual), so nothing changes on screen.
    /// </summary>
    internal void UpdateSeekHitShape()
    {
        var size = SeekHitStrip.Bounds.Size;
        var hole = default(Rect);
        if (size.Width > 0 && size.Height > 0 && ArtistNameViewport.IsEffectivelyVisible
            && ArtistNameViewport.Bounds is { Width: > 0, Height: > 0 } name
            && ArtistNameViewport.TranslatePoint(default, SeekHitStrip) is { } origin)
        {
            var box = new Rect(origin, name.Size).Intersect(new Rect(0, 0, size.Width, Math.Max(0, size.Height - SeekHitFootUnderArtist)));
            if (box.Width > 0 && box.Height > 0) hole = box;
        }
        if (hole == _seekHitHole && size == _seekHitSize) return;
        _seekHitHole = hole;
        _seekHitSize = size;
        SeekHitStrip.Clip = hole == default
            ? null
            : new CombinedGeometry(GeometryCombineMode.Exclude, new RectangleGeometry(new Rect(size)), new RectangleGeometry(hole));
    }

    private void OnArtistNameViewportPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.BoundsProperty)
            ScheduleArtistNameMarqueeUpdate();
    }

    // ── Island artist link: one marquee run, one target per credited name ──
    // The credit is a single TextBlock (the ticker measures and scrolls exactly one run), so
    // the artist under the pointer is resolved from the character the pointer is over rather
    // than from separate link controls. Discord (aaron, 2026-09-23): "Kanye West, GLC,
    // Consequence" showed and behaved as a single artist.
    private string? _artistNameUnderPointer;

    // Per-name hover box (Discord, Luwi 2026-10-17: "the individual outlines/highlighting in
    // the Player Island too"): the box the rows' ArtistCreditLink paints behind the hovered
    // name, drawn here as the hovered marquee run's own Background so it rides the ticker's
    // TranslateTransform. Fills = the title link's artist-text-hover style (#22FFFFFF hover,
    // #33FFFFFF pressed, PlaybackBarView.axaml Button.artist-link-btn rules).
    private static readonly IBrush ArtistNameHoverFill = new ImmutableSolidColorBrush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF));
    private static readonly IBrush ArtistNamePressedFill = new ImmutableSolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
    // On a light surface (IsOnLightSurface) the box darkens instead, as the title's does
    // (Border#IslandBorder.on-light rules in PlaybackBarView.axaml).
    private static readonly IBrush ArtistNameHoverFillOnLight = new ImmutableSolidColorBrush(Color.FromArgb(0x1A, 0x00, 0x00, 0x00));
    private static readonly IBrush ArtistNamePressedFillOnLight = new ImmutableSolidColorBrush(Color.FromArgb(0x29, 0x00, 0x00, 0x00));
    private const double ArtistNameBoxRadius = 2;

    /// <summary>Last pointer position over the artist link, in ArtistNameButton coordinates
    /// (null while the pointer is elsewhere). Kept so a ticker scrolling under a still pointer
    /// moves the box — and the click target — on to the next name.</summary>
    private Point? _artistNamePointer;
    private (TextBlock Run, int Left, int Right, bool Pressed, Size Size)? _artistNameBoxPainted;

    private void OnArtistNamePointerPressed(object? sender, PointerPressedEventArgs e) => UpdateArtistNameUnderPointer(e);

    private void OnArtistNamePointerMoved(object? sender, PointerEventArgs e) => UpdateArtistNameUnderPointer(e);

    private void OnArtistNamePointerExited(object? sender, PointerEventArgs e)
    {
        _artistNamePointer = null;
        RefreshArtistNameHover();
    }

    private void OnArtistNameButtonPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Button.IsPressedProperty)
            RefreshArtistNameHover();
    }

    private void UpdateArtistNameUnderPointer(PointerEventArgs e)
    {
        _artistNamePointer = e.GetPosition(ArtistNameButton);
        RefreshArtistNameHover();
    }

    /// <summary>Re-resolves the name under the last pointer position: paints its box and
    /// sets the click target + tooltip. A single-name credit boxes the name but keeps the
    /// primary-artist click (and tooltip), as before.</summary>
    internal void RefreshArtistNameHover()
    {
        var hit = _artistNamePointer is { } p ? ArtistNameHitAt(p) : null;
        PaintArtistNameBox(hit is { } h && h.Right - h.Left >= 1 ? h : null);

        var text = ArtistNameTextBlock.Text;
        var name = hit is { } named && ArtistCreditSpans.Locate(text).Count > 1 ? named.Span.Name : null;
        if (name == _artistNameUnderPointer) return;
        _artistNameUnderPointer = name;
        ToolTip.SetTip(ArtistNameButton, name != null
            ? Loc.T("PlaybackBar.ViewNamedArtistTip", name)
            : Loc.T("PlaybackBar.ViewArtistTip"));
    }

    /// <summary>The credited name at <paramref name="buttonPoint"/> on whichever of the two
    /// marquee runs (text or its loop copy) is there, with its edges in that run's
    /// coordinates; null over a separator or outside both. TranslatePoint includes the runs'
    /// TranslateTransform, so a scrolling ticker resolves too.</summary>
    internal (TextBlock Run, ArtistCreditSpans.Span Span, double Left, double Right)? ArtistNameHitAt(Point buttonPoint)
    {
        var text = ArtistNameTextBlock.Text;
        if (string.IsNullOrEmpty(text)) return null;
        foreach (var run in new[] { ArtistNameTextBlock, ArtistNameLoopCopy })
        {
            if (!run.IsVisible) continue;
            if (ArtistNameButton.TranslatePoint(buttonPoint, run) is not { } local) continue;
            if (local.X < 0 || local.Y < 0 || local.X > run.Bounds.Width || local.Y > run.Bounds.Height) continue;
            return ArtistCreditLink.NameExtentAt(run, text, local) is { } hit
                ? (run, hit.Span, hit.Left, hit.Right)
                : null;
        }
        return null;
    }

    private void PaintArtistNameBox((TextBlock Run, ArtistCreditSpans.Span Span, double Left, double Right)? hit)
    {
        (TextBlock Run, int Left, int Right, bool Pressed, Size Size)? key = hit is { } h
            ? (h.Run, (int)Math.Round(h.Left), (int)Math.Round(h.Right), ArtistNameButton.IsPressed, h.Run.Bounds.Size)
            : null;
        if (Nullable.Equals(key, _artistNameBoxPainted)) return;
        _artistNameBoxPainted = key;

        foreach (var run in new[] { ArtistNameTextBlock, ArtistNameLoopCopy })
        {
            if (hit is not { } box || !ReferenceEquals(run, box.Run))
            {
                run.ClearValue(TextBlock.BackgroundProperty);
                continue;
            }
            var size = run.Bounds.Size;
            run.Background = ArtistCreditLink.NameBoxBrush(size,
                new Rect(box.Left, 0, box.Right - box.Left, size.Height),
                ArtistNameButton.IsPressed
                    ? (IsOnLightSurface ? ArtistNamePressedFillOnLight : ArtistNamePressedFill)
                    : (IsOnLightSurface ? ArtistNameHoverFillOnLight : ArtistNameHoverFill),
                ArtistNameBoxRadius);
        }
    }

    private void OnArtistNameClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PlayerViewModel vm) return;
        // Keyboard activation and clicks on a separator fall back to the primary artist —
        // the behaviour every other artist link in the app has.
        if (_artistNameUnderPointer is { } name)
            vm.ViewArtistNamedCommand.Execute(name);
        else
            vm.ViewArtistCommand.Execute(vm.CurrentTrack);
    }

    private void ScheduleArtistNameMarqueeUpdate(bool resetAnimation = false)
    {
        if (resetAnimation)
            _artistNameResetPending = true;

        if (_artistNameUpdateScheduled)
            return;

        _artistNameUpdateScheduled = true;
        Dispatcher.UIThread.Post(() =>
        {
            _artistNameUpdateScheduled = false;
            var shouldReset = _artistNameResetPending;
            _artistNameResetPending = false;
            UpdateArtistNameMarquee(shouldReset);
        }, DispatcherPriority.Render);
    }

    private void UpdateArtistNameMarquee(bool resetAnimation)
    {
        if (DataContext is not PlayerViewModel vm || vm.CurrentTrack == null)
        {
            SetArtistNameWidth(double.NaN);
            ResetArtistNameMarquee();
            return;
        }

        var viewportWidth = ArtistNameViewport.Bounds.Width;
        if (viewportWidth <= 0)
            return;

        var textWidth = MeasureArtistNameTextWidth();
        if (textWidth <= 0)
            return;

        _artistNameOverflow = Math.Max(0, textWidth - viewportWidth);
        // Copy sits after the hover border (text + 3px) with a 45px margin = one 48px gap.
        _artistNameLapDistance = textWidth + MarqueeTextPadding + MarqueeTextBlock.LoopGap;
        var hasOverflow = _artistNameOverflow > TrackTitleOverflowThreshold;
        var shouldAnimate = vm.ArtistMarqueeEnabled && hasOverflow;
        ArtistNameLoopCopy.IsVisible = shouldAnimate;
        if (!shouldAnimate)
        {
            ApplyArtistNameStaticPresentation(hasOverflow, viewportWidth);
            return;
        }

        SetArtistNameWidth(double.NaN);

        // Keep the phase across benign re-measures; reset when asked or out of the
        // lap's valid range (-lap, 0].
        if (resetAnimation || _artistNameOffset < -_artistNameLapDistance || _artistNameOffset > 0)
        {
            _artistNamePauseRemainingMs = TrackTitleRestPause.TotalMilliseconds;
            SetArtistNameOffset(0);
        }

        switch (vm.State)
        {
            case PlaybackState.Playing:
                StartTrackTitleMarqueeTimer();
                break;
            case PlaybackState.Paused:
                // Don't stop timer — title may still be animating
                break;
            default:
                ResetArtistNameMarquee();
                break;
        }
    }

    private void ResetArtistNameMarquee()
    {
        _artistNameOverflow = 0;
        _artistNamePauseRemainingMs = TrackTitleRestPause.TotalMilliseconds;
        SetArtistNameOffset(0);
    }

    private void ApplyArtistNameStaticPresentation(bool constrainToViewport, double viewportWidth)
    {
        ResetArtistNameMarquee();
        SetArtistNameWidth(constrainToViewport ? viewportWidth : double.NaN);
    }

    private double MeasureArtistNameTextWidth()
    {
        var text = ArtistNameTextBlock.Text;
        if (string.IsNullOrWhiteSpace(text))
            return 0;

        var formattedText = new FormattedText(
            text,
            CultureInfo.CurrentCulture,
            ArtistNameTextBlock.FlowDirection,
            new Typeface(
                ArtistNameTextBlock.FontFamily,
                ArtistNameTextBlock.FontStyle,
                ArtistNameTextBlock.FontWeight,
                ArtistNameTextBlock.FontStretch),
            ArtistNameTextBlock.FontSize,
            Brushes.Transparent);

        return formattedText.WidthIncludingTrailingWhitespace;
    }

    private void SetArtistNameWidth(double width)
    {
        var currentWidth = ArtistNameTextBlock.Width;
        var widthsMatch = (double.IsNaN(currentWidth) && double.IsNaN(width)) ||
                          (!double.IsNaN(currentWidth) && !double.IsNaN(width) && Math.Abs(currentWidth - width) < 0.5);
        if (!widthsMatch)
            ArtistNameTextBlock.Width = width;
    }

    private void SetArtistNameOffset(double offset)
    {
        _artistNameOffset = offset;

        if (ArtistNameTextBlock.RenderTransform is TranslateTransform transform)
            transform.X = offset;
        if (ArtistNameLoopCopy.RenderTransform is TranslateTransform copyTransform)
            copyTransform.X = offset;
        // The text moved under a still pointer: the box and click target follow the name now there.
        if (_artistNamePointer != null)
            RefreshArtistNameHover();
    }

    private void OnVolumeSliderPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Slider.ValueProperty)
        {
            UpdateVolumeSliderVisual();
        }
        else if (e.Property.Name is nameof(Bounds) or nameof(IsEnabled))
        {
            UpdateVolumeSliderVisual();
        }
    }

    private void OnSeekStart(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is not PlayerViewModel vm || sender is not Slider slider) return;
        if (!e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed) return;

        _isSeekDragging = true;
        UpdateSeekHover();
        vm.BeginSeek();
        e.Pointer.Capture(slider);
        var position = e.GetPosition(slider);
        slider.Value = GetPercentageFromPointer(slider, position);
        e.Handled = true; // Prevent Slider's Thumb from starting its own drag
    }

    private void OnSeekMove(object? sender, PointerEventArgs e)
    {
        if (sender is not Slider slider) return;

        var position = e.GetPosition(slider);
        if (!_isSeekDragging) return; // Only process seeks during OUR drag

        slider.Value = GetPercentageFromPointer(slider, position);
        e.Handled = true;
    }

    private void OnSeekEnd(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isSeekDragging) return;
        _isSeekDragging = false;
        UpdateSeekHover();

        e.Pointer.Capture(null);

        if (DataContext is PlayerViewModel vm)
            vm.EndSeek();

        e.Handled = true;
    }

    private void OnSeekCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isSeekDragging) return;
        _isSeekDragging = false;
        UpdateSeekHover();

        if (DataContext is PlayerViewModel vm)
            vm.EndSeek();
    }

    private void OnSeekSliderPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == InputElement.IsPointerOverProperty)
        {
            UpdateSeekHover();
            return;
        }
        if (e.Property == Slider.ValueProperty ||
            e.Property.Name is nameof(Bounds) or nameof(IsEnabled))
        {
            UpdateSeekSliderVisual();
        }
    }

    // ── Seek hover (owner 12-07: the reference web player's timeline) ──
    // At rest the seek line is 3px along the card's bottom edge. With the pointer on the seek
    // hit strip, or during a drag, it grows into a 7px bar pulled in from the card's sides (so
    // its own round ends show instead of the card's corner clip), the art / title / artist blur
    // and fade behind it, and the elapsed / remaining times fade in above its ends.
    private const double SeekRestThickness = 3;
    private const double SeekHoverThickness = 7;
    /// <summary>The line's bottom edge in the 6px seek row: 1px above the card's bottom.</summary>
    private const double SeekTrackBottom = 5;
    /// <summary>How far the hover bar is pulled in from each side of the card.</summary>
    private const double SeekHoverInset = 5;
    private const double SeekHoverContentOpacity = 0.16;
    private const double SeekHoverBlurRadius = 6;
    // Owner 12-07 ("smoother and cleaner"): 220 ms on a quick-start curve put most of the blur
    // and the fade into the first few frames, so it popped in and snapped back. The web's own
    // "ease" over 320 ms starts gently and settles gently, both ways.
    private static readonly TimeSpan SeekHoverDuration = TimeSpan.FromMilliseconds(320);
    private static readonly Avalonia.Animation.Easings.Easing SeekHoverEase = new CubicBezierEase(0.25, 0.1, 0.25, 1);
    // The strip covers the card's lower third, which the pointer crosses on its way to the
    // title, the artist or the buttons beside the box: the hover starts once it has rested there.
    private static readonly TimeSpan SeekHoverIntentDelay = TimeSpan.FromMilliseconds(70);
    private DispatcherTimer? _seekHoverIntentTimer;
    private bool _seekHoverShown;
    private double _seekHoverProgress;
    private readonly BlurEffect _seekHoverBlur = new();

    /// <summary>Test hooks (InternalsVisibleTo Noctis.Tests): the hover pose is the target /
    /// how far the pose has got (0 rest .. 1 hover).</summary>
    internal bool IsSeekHoverShown => _seekHoverShown;
    internal double SeekHoverProgress => _seekHoverProgress;

    /// <summary>The seek hover follows the pointer on the seek hit strip (after a short rest)
    /// and a seek drag (at once). The strip reaches below the card, outside the seek row, so
    /// the row's own :pointerover does not see it.</summary>
    private void UpdateSeekHover()
    {
        var over = SeekSlider.IsPointerOver;
        SeekRow.Classes.Set("seek-hover", _isSeekDragging || over);

        if (_isSeekDragging)
        {
            CancelSeekHoverIntent();
            SetSeekHoverShown(true);
        }
        else if (!over)
        {
            CancelSeekHoverIntent();
            SetSeekHoverShown(false);
        }
        else if (!_seekHoverShown && _seekHoverIntentTimer == null)
        {
            _seekHoverIntentTimer = new DispatcherTimer { Interval = SeekHoverIntentDelay };
            _seekHoverIntentTimer.Tick += (_, _) =>
            {
                CancelSeekHoverIntent();
                if (_isSeekDragging || SeekSlider.IsPointerOver) SetSeekHoverShown(true);
            };
            _seekHoverIntentTimer.Start();
        }
    }

    private void CancelSeekHoverIntent()
    {
        _seekHoverIntentTimer?.Stop();
        _seekHoverIntentTimer = null;
    }

    private void SetSeekHoverShown(bool shown)
    {
        if (_seekHoverShown == shown) return;
        _seekHoverShown = shown;
        // Its transition walks the value; each step lands in ApplySeekHover.
        SeekHoverTimes.Opacity = shown ? 1 : 0;
    }

    /// <summary>Lays the whole hover out for <paramref name="progress"/> (0 rest .. 1 hover).</summary>
    internal void ApplySeekHover(double progress)
    {
        var p = double.IsNaN(progress) ? 0 : Math.Clamp(progress, 0, 1);
        _seekHoverProgress = p;

        // The bar grows upward from the line's bottom edge.
        var thickness = SeekRestThickness + (SeekHoverThickness - SeekRestThickness) * p;
        SeekTrackBackground.Height = thickness;
        SeekTrackFill.Height = thickness;
        Canvas.SetTop(SeekTrackBackground, SeekTrackBottom - thickness);
        Canvas.SetTop(SeekTrackFill, SeekTrackBottom - thickness);

        TrackBoxContent.Opacity = 1 - (1 - SeekHoverContentOpacity) * p;
        if (p > 0.01)
        {
            _seekHoverBlur.Radius = SeekHoverBlurRadius * p;
            if (!ReferenceEquals(TrackBoxContent.Effect, _seekHoverBlur)) TrackBoxContent.Effect = _seekHoverBlur;
        }
        else if (TrackBoxContent.Effect != null)
        {
            TrackBoxContent.Effect = null;
        }

        UpdateSeekSliderVisual();
    }

    /// <summary>The waveform seek bar draws itself and keeps its own inset: only the plain
    /// line is pulled in from the card's sides on hover.</summary>
    private bool SeekLineInsetApplies => _observedPlayerViewModel?.WaveformSeekBarEnabled != true;

    private void UpdateSeekSliderVisual()
    {
        if (SeekSlider == null ||
            SeekTrackBackground == null ||
            SeekTrackFill == null ||
            SeekThumb == null)
            return;

        PillSliderVisualHelper.UpdateVisual(
            SeekSlider,
            SeekTrackBackground,
            SeekTrackFill,
            SeekThumb,
            _seekThumbTransform,
            SeekThumbSize);

        // No extra width trim here: the helper already ends the fill at the thumb's
        // centre (the volume slider uses it as-is). Shaving another half-thumb off
        // left a visible dark gap between the fill's rounded end and the thumb, and
        // an unfilled sliver at the track's right end even at 100%.

        // Hover: the bar is pulled in from both sides, the fill keeping its share of what is left.
        var inset = SeekHoverInset * _seekHoverProgress;
        if (inset <= 0 || !SeekSlider.IsEnabled || !SeekLineInsetApplies) return;
        var range = SeekSlider.Maximum - SeekSlider.Minimum;
        var fraction = range <= 0 ? 0 : Math.Clamp((SeekSlider.Value - SeekSlider.Minimum) / range, 0, 1);
        var inner = Math.Max(0, SeekTrackBackground.Width - 2 * inset);
        var left = SeekThumbSize / 2 + inset;
        SeekTrackBackground.Width = inner;
        Canvas.SetLeft(SeekTrackBackground, left);
        SeekTrackFill.Width = inner * fraction;
        Canvas.SetLeft(SeekTrackFill, left);
    }

    /// <summary>Pointer → position. While the hover bar shows (or is on its way: a press always
    /// brings it) the pointer is read against the pulled-in bar, so the fill ends under it.</summary>
    private double GetPercentageFromPointer(Slider slider, Point position)
    {
        if (!(_seekHoverShown || _isSeekDragging) || !SeekLineInsetApplies)
            return PillSliderVisualHelper.GetValueFromPointer(slider, position, SeekThumbSize);
        if (slider.Bounds.Width <= 0) return slider.Minimum;
        var left = SeekThumbSize / 2 + SeekHoverInset;
        var width = Math.Max(1, slider.Bounds.Width - 2 * left);
        var fraction = Math.Clamp((position.X - left) / width, 0, 1);
        return slider.Minimum + fraction * (slider.Maximum - slider.Minimum);
    }

    // Clicking the album-art thumbnail toggles the compact always-on-top mini player window.
    // The art toggles the Mini Player on a completed click (press AND release over it),
    // not on press: a press that turned into a drag, or slid off the art, used to open it.
    private bool _albumArtPressed;
    private Point _albumArtPressPoint;

    private void OnAlbumArtPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _albumArtPressed = true;
        _albumArtPressPoint = e.GetPosition(this);
        e.Handled = true;
    }

    // A press that travels past the drag threshold is a song drag (DragFileBehavior on the
    // art), not a click: a release back over the art after it must not toggle the Mini Player.
    private void OnAlbumArtMoved(object? sender, PointerEventArgs e)
    {
        if (!_albumArtPressed) return;
        var delta = e.GetPosition(this) - _albumArtPressPoint;
        if (Math.Abs(delta.X) >= DragFileBehavior.DragThreshold || Math.Abs(delta.Y) >= DragFileBehavior.DragThreshold)
            _albumArtPressed = false;
    }

    private void OnAlbumArtReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_albumArtPressed || e.InitialPressMouseButton != MouseButton.Left) return;
        _albumArtPressed = false;
        if (sender is not Control art) return;
        var p = e.GetPosition(art);
        if (p.X < 0 || p.Y < 0 || p.X > art.Bounds.Width || p.Y > art.Bounds.Height) return;

        if (TopLevel.GetTopLevel(this) is MainWindow mainWindow)
        {
            // Settings → Player → Clicking the artwork (GitHub #183); mini player by default.
            var action = (DataContext as PlayerViewModel)?.IslandArtworkClickAction ?? IslandArtworkClick.MiniPlayer;
            mainWindow.HandleIslandArtworkClick(action);
            e.Handled = true;
        }
    }

    // The right cluster's mini player button (Settings → Player, on by default): the same toggle.
    private void OnMiniPlayerButtonClick(object? sender, RoutedEventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is MainWindow mainWindow)
            mainWindow.ToggleMiniPlayer();
    }

    private void SetVolumeDragging(bool dragging)
    {
        _isVolumeDragging = dragging;
        VolumePill.Classes.Set("dragging", dragging);
    }

    /// <summary>
    /// Wheel → volume notches. A mouse notch is a delta of 1.0, but precision touchpads and
    /// free-spinning / hi-res wheels report fractions (0.1–0.25) at a high rate, and the old
    /// "any delta = ±5" rule turned one small swipe into 0→100. Fractions now accumulate to a
    /// whole notch, while the first event of a gesture (after a pause or a direction change)
    /// always moves one step, so a single slow notch that reports a fraction is never lost.
    /// Internal for tests (InternalsVisibleTo Noctis.Tests).
    /// </summary>
    internal sealed class VolumeWheelAccumulator
    {
        internal const ulong GesturePauseMs = 250;
        // Cap per event: an accelerated burst (macOS can report 3+ lines at once) moves at
        // most two steps instead of leaping.
        private const int MaxNotchesPerEvent = 2;
        private double _pending;
        private int _lastSign;
        private ulong _lastTimestamp;

        public int Add(double delta, ulong timestamp)
        {
            if (delta == 0 || double.IsNaN(delta)) return 0;
            var sign = Math.Sign(delta);
            var fresh = _lastSign == 0 || sign != _lastSign ||
                        timestamp < _lastTimestamp || timestamp - _lastTimestamp > GesturePauseMs;
            _lastSign = sign;
            _lastTimestamp = timestamp;
            if (fresh) _pending = 0;

            _pending += delta;
            var notches = (int)Math.Truncate(_pending);
            if (notches == 0)
            {
                if (!fresh) return 0;
                _pending = 0; // the gesture's first step is free; fractions after it accumulate
                return sign;
            }
            _pending -= notches;
            return Math.Clamp(notches, -MaxNotchesPerEvent, MaxNotchesPerEvent);
        }
    }

    private void OnVolumeWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (DataContext is not PlayerViewModel vm || e.Delta.Y == 0) return;
        // Handled even when the fraction has not reached a notch yet: it is still ours.
        e.Handled = true;
        var notches = _volumeWheel.Add(e.Delta.Y, e.Timestamp);
        if (notches != 0) StepVolume(vm, notches * VolumeStep);
    }

    /// <summary>Wheel and arrow keys: unmute (adjusting while muted means "let me hear it"),
    /// step within 0..100, flush to the player, and show the pop-up. Also reopens while the
    /// exit fade is running (still IsOpen, but the exit timer is about to unmap it).</summary>
    private void StepVolume(PlayerViewModel vm, int delta)
    {
        vm.UnmuteForAdjust();
        vm.Volume = Math.Clamp(vm.Volume + delta, 0, 100);
        vm.CommitVolume();
        if (_volumeInline) return; // the island's own slider already shows the level
        if (!VolumeFlyout.IsOpen || _volumeFlyoutExitTimer != null) OpenVolumeFlyout();
        else if (_volumeFlyoutCloseTimer != null)
        {
            // A close was counting down: it now counts from this change (or not at all while
            // the pointer is on it or the keyboard holds it).
            CancelVolumeFlyoutClose();
            ReevaluateVolumeFlyoutHover();
        }
    }

    private void OnVolumeButtonKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyModifiers != KeyModifiers.None) return; // Ctrl/⌘+↑/↓ are the global shortcuts
        int delta;
        switch (e.Key)
        {
            case Key.Enter:
                // Click follows from the button itself (opens, then mutes); just remember the
                // pop-up is keyboard-driven so it is not hover-closed out from under the user.
                _volumeKeyboardHold = true;
                return;
            case Key.Escape:
                if (!VolumeFlyout.IsOpen || _volumeFlyoutExitTimer != null) return;
                _volumeKeyboardHold = false;
                CloseVolumeFlyout();
                e.Handled = true;
                return;
            case Key.Up:
            case Key.Right:
                delta = VolumeStep;
                break;
            case Key.Down:
            case Key.Left:
                delta = -VolumeStep;
                break;
            default:
                return;
        }
        _volumeKeyboardHold = true;
        if (DataContext is PlayerViewModel vm) StepVolume(vm, delta);
        e.Handled = true;
    }

    // Focus moved on (Tab, a click elsewhere): a keyboard-held pop-up closes like a hovered one.
    private void OnVolumeButtonLostFocus(object? sender, RoutedEventArgs e)
    {
        if (!_volumeKeyboardHold) return;
        _volumeKeyboardHold = false;
        ReevaluateVolumeFlyoutHover();
    }

    private bool IsVolumeKeyboardHeld => _volumeKeyboardHold && VolumeButton.IsFocused;

    /// <summary>Test hooks (InternalsVisibleTo Noctis.Tests): a hover-close is pending / the
    /// exit fade is running.</summary>
    internal bool IsVolumeFlyoutCloseArmed => _volumeFlyoutCloseTimer != null;
    internal bool IsVolumeFlyoutExiting => _volumeFlyoutExitTimer != null;

    private void OnVolumeSliderPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Slider slider) return;
        if (!e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed) return;

        // Pressing the slider is an explicit "keep using this": cancel any pending
        // hover-close and, if the popup is mid exit-fade, revive it in place —
        // otherwise the exit timer unmaps it under the active drag.
        CancelVolumeFlyoutClose();
        if (_volumeFlyoutExitTimer != null)
        {
            CancelVolumeFlyoutExit();
            SetVolumeFlyoutRevealed(true);
        }

        SetVolumeDragging(true);
        (DataContext as PlayerViewModel)?.UnmuteForAdjust();
        e.Pointer.Capture(slider);
        slider.Value = GetVolumeFromPointer(slider, e.GetPosition(slider));
        e.Handled = true;
    }

    private void OnVolumeSliderMoved(object? sender, PointerEventArgs e)
    {
        if (!_isVolumeDragging || sender is not Slider slider) return;

        if (!e.GetCurrentPoint(slider).Properties.IsLeftButtonPressed)
        {
            // The release never reached us (missed Released/CaptureLost, e.g. the
            // popup unmapped mid-drag). End the drag now — a latched-true
            // _isVolumeDragging would make ScheduleVolumeFlyoutClose a no-op forever,
            // leaving the flyout stuck open on this and every future open.
            SetVolumeDragging(false);
            (DataContext as PlayerViewModel)?.CommitVolume();
            ReevaluateVolumeFlyoutHover(e);
            return;
        }

        slider.Value = GetVolumeFromPointer(slider, e.GetPosition(slider));
        e.Handled = true;
    }

    private void OnVolumeSliderReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_isVolumeDragging)
        {
            SetVolumeDragging(false);
            e.Pointer.Capture(null);
            e.Handled = true;
        }

        (DataContext as PlayerViewModel)?.CommitVolume();
        // The drag suppressed any hover-close; now that it's over, close if the
        // cursor ended up away from the icon and popup. Pass the event so the
        // check uses the actual release position — IsPointerOver is still pinned
        // to the captured slider's ancestors at this point and would read a stale
        // "over" even when the cursor ended up far away.
        ReevaluateVolumeFlyoutHover(e);
    }

    private void OnVolumeSliderCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isVolumeDragging) return;

        SetVolumeDragging(false);
        (DataContext as PlayerViewModel)?.CommitVolume();
        // Abnormal end of drag: there is no reliable pointer position here and
        // IsPointerOver may be stale (capture pinned it to the slider chain). If the
        // cursor really is outside, the popup will never receive another pointer
        // event to fire PointerExited — so always arm the close; re-entering the
        // icon or popup within the grace period cancels it as usual.
        ScheduleVolumeFlyoutClose();
    }

    /// <summary>
    /// The volume bar (owner 12-07: the reference web player's): the rest track spans the whole
    /// slider, the fill runs from its left end to the level and stops square there (round again
    /// at 100 %, where it meets the track's own round end). No thumb. Muted, the level stays
    /// visible (unmuting restores it) but dims; the slider itself stays enabled so dragging
    /// still unmutes.
    /// </summary>
    private void UpdateVolumeSliderVisual()
    {
        if (VolumeSlider == null || VolumeTrackBackground == null || VolumeTrackFill == null)
            return;
        var width = VolumeSlider.Bounds.Width;
        if (width <= 0) return;

        var range = VolumeSlider.Maximum - VolumeSlider.Minimum;
        var fraction = range <= 0 ? 0 : Math.Clamp((VolumeSlider.Value - VolumeSlider.Minimum) / range, 0, 1);
        VolumeTrackBackground.Width = width;
        Canvas.SetLeft(VolumeTrackBackground, 0);
        VolumeTrackFill.Width = width * fraction;
        Canvas.SetLeft(VolumeTrackFill, 0);
        var r = VolumeTrackFill.Height / 2;
        VolumeTrackFill.CornerRadius = fraction >= 0.995 ? new CornerRadius(r) : new CornerRadius(r, 0, 0, r);

        var dimmed = !VolumeSlider.IsEnabled || _observedPlayerViewModel?.IsMuted == true;
        VolumeTrackFill.Opacity = dimmed ? VolumeMutedStrength : 1;
        // Rest track = IslandIconFill at this strength: a soft fill like the Settings pill
        // fields (#1C white), visible on every island colour; the theme's fill only for the level.
        VolumeTrackBackground.Opacity = dimmed ? 0.12 : 0.18;
    }

    private const double VolumeMutedStrength = 0.45;

    /// <summary>Pointer to level: the bar spans the whole slider and has no thumb to allow for.</summary>
    private static double GetVolumeFromPointer(Slider slider, Point position)
    {
        if (slider.Bounds.Width <= 0) return slider.Minimum;
        var fraction = Math.Clamp(position.X / slider.Bounds.Width, 0, 1);
        return slider.Minimum + fraction * (slider.Maximum - slider.Minimum);
    }

    // Stock width: 3 transport + the track box + 3 right icons. Repeat and the favorite
    // heart became opt-in extras when the box arrived; the box itself is kept short
    // (160px title/artist viewports) so it reads as the reference LCD, not a long bar.
    // Was 626 (192px viewports + heart + dots) — AppSettings migrates that stored value.
    private const double IslandBaseWidth = 536;
    // Lyrics page hides the center track-info, so the pill only holds transport + right icons.
    private const double IslandLyricsPageWidth = 340;

    // ── User resize (persistent bar only) ──
    // Shape thresholds derived from the clusters' natural widths as declared in the
    // XAML: transport 34 + 2 + 40 + 2 + 34 = 112, + 14 margin = 126; right icons
    // 3 × 34 + 2 × 2 spacing = 106 (the options fallback only shows in the compact
    // shape, where the box is gone); the track box 3 + 34 art + 8 + 160 viewport + 8 +
    // 22 eq + 28 dots + 3 = 266, + 8 margin = 274; island chrome 24 padding + 3 border
    // = 27. Full layout therefore needs 533px; with the viewports narrowed to 110
    // ("bar-mid") it needs 483px; transport + 4 icons alone need 295px — 340 is the
    // compact layout the lyrics page already uses. Repeat / favorite / mini player / the
    // podcast extras add ExtraTransportButtonWidth each on top (see ExtraTransportWidth).
    private const double IslandFullShapeMinWidth = 534; // below: viewports narrow to 110
    private const double IslandMidShapeMinWidth = 484;  // below: track info hidden (compact pill)
    private const double IslandMinUserWidth = IslandLyricsPageWidth;
    // Each optional island button (repeat / favorite / mini player / speed / skip back /
    // skip forward / sleep / shuffle) is a 34px button plus its row's 2px spacing.
    private const double ExtraTransportButtonWidth = 36;

    /// <summary>Width the stacked elapsed / remaining labels add to the track box when
    /// Settings → Player → Playback time is on ("12:34" at 10px + its 8px gap).</summary>
    private const double IslandTimeWidth = 44;
    // Breathing room to the host's edges, matching the 8px margins the side panels use.
    private const double IslandEdgeMargin = 8;
    // Owner 12-17: the volume capsule opens and closes with the pointer, with no wait to notice
    // (1.5 s from Discord 12-15 for one day, 140 ms before). What is left only bridges the step
    // from the capsule to the speaker button, whose leave and enter come as two events.
    private static readonly TimeSpan VolumeFlyoutCloseDelay = TimeSpan.FromMilliseconds(40);
    // One duration and one curve for show AND hide: a reversal mid-flight (close while still
    // opening, reopen during the exit) simply retargets the running transitions from wherever
    // they are, with no curve swap that could restart them from an end value.
    // Owner 12-07 ("comes from the volume icon, smooth and clean"): the capsule's width runs
    // between the speaker button's and its open width over this long, on the web's own "ease".
    // Show and hide share the duration and the curve, so a reversal mid-flight (close while
    // still opening, reopen during the exit) retargets the running transition from where it is.
    private static readonly TimeSpan VolumeFlyoutRevealDuration = TimeSpan.FromMilliseconds(300);
    private static readonly Avalonia.Animation.Easings.Easing VolumeFlyoutEase = new CubicBezierEase(0.25, 0.1, 0.25, 1);
    // The fill and the slider fade faster than the capsule moves. Opening they lead (the fill is
    // there as the capsule starts to grow); closing they wait, so the capsule is seen shrinking
    // back into the speaker before it goes.
    private static readonly TimeSpan VolumeFlyoutFadeDuration = TimeSpan.FromMilliseconds(140);
    private static readonly TimeSpan VolumeFlyoutFadeOutDelay = TimeSpan.FromMilliseconds(150);
    private readonly Avalonia.Animation.DoubleTransition _volumeFillFade =
        new() { Property = GlassPanel.FadeProperty, Duration = VolumeFlyoutFadeDuration };
    private readonly Avalonia.Animation.DoubleTransition _volumePillFade =
        new() { Property = Visual.OpacityProperty, Duration = VolumeFlyoutFadeDuration };
    // The exit transition plus a frame or two of slack, so the popup unmaps only after the
    // capsule is back in the speaker (a DispatcherTimer lands on the ~15.6 ms timer grid).
    private static readonly TimeSpan VolumeFlyoutExitDuration = TimeSpan.FromMilliseconds(330);
    /// <summary>The closed capsule is the speaker button's own box.</summary>
    private const double VolumeCapsuleClosedWidth = 34;
    /// <summary>The open capsule where there is room: the speaker's 34 + 4 + the 84px bar + 14.</summary>
    private const double VolumeCapsuleMaxWidth = 136;
    /// <summary>The narrowest open capsule (a 48px bar). Narrower would not be a slider any more:
    /// with fewer buttons than that needs, it lies over the track box's end after all.</summary>
    private const double VolumeCapsuleMinWidth = 100;
    /// <summary>What the capsule holds besides the bar: the speaker's box, the gap before it, the left padding.</summary>
    private const double VolumeCapsuleChrome = 34 + 4 + 14;
    /// <summary>The always-on island slider keeps the full bar (InlineVolumeWidth counts on it).</summary>
    private const double VolumeBarFullWidth = VolumeCapsuleMaxWidth - VolumeCapsuleChrome;
    /// <summary>Clear space kept between the open capsule and the track box.</summary>
    private const double VolumeCapsuleTrackBoxGap = 4;

    /// <summary>
    /// Owner 12-07: with two buttons beside the speaker the 136px capsule lay over the track
    /// box's end, cutting its title and seek line. The open width is now what fits between the
    /// speaker and the track box (the bar shortens with it, down to 48px); only with fewer
    /// buttons than that does it still reach into the box. No track box (compact pill, lyrics
    /// page): the full width. Plain geometry on the island, so it needs no popup to be mapped.
    /// </summary>
    private void FitVolumeCapsule()
    {
        var width = VolumeCapsuleMaxWidth;
        if (TrackInfoPanel.IsVisible && TrackInfoBox.Bounds.Width > 0 && VolumeButton.Bounds.Width > 0
            && TrackInfoBox.TranslatePoint(new Point(TrackInfoBox.Bounds.Width, 0), VolumeButton) is { } boxRight)
        {
            // boxRight.X is how far left of the speaker button the box ends (negative).
            var room = VolumeButton.Bounds.Width - boxRight.X - VolumeCapsuleTrackBoxGap;
            width = Math.Clamp(Math.Floor(room), VolumeCapsuleMinWidth, VolumeCapsuleMaxWidth);
        }
        VolumeFlyoutRoot.Width = width;
        VolumeCapsuleHitArea.Width = width - VolumeCapsuleClosedWidth;
        SetVolumeBarWidth(width - VolumeCapsuleChrome);
    }

    private void SetVolumeBarWidth(double width)
    {
        VolumeTrackHost.Width = width;
        VolumeVisual.Width = width;
        VolumeSlider.Width = width;
    }

    // Owner 12-07: resting the pointer on the speaker opens the pill (the reference web player
    // opens on hover). A short rest, not the first touch: the pill covers the buttons to the
    // speaker's left, so a pointer only crossing the speaker on its way to one must not open it.
    // 40 ms (110 until 12-17, owner: instant): gone before it is noticed, yet a quick crossing passes.
    private static readonly TimeSpan VolumeHoverOpenDelay = TimeSpan.FromMilliseconds(40);
    private DispatcherTimer? _volumeHoverOpenTimer;

    private DispatcherTimer? _volumeFlyoutCloseTimer;
    private DispatcherTimer? _volumeFlyoutExitTimer;

    private void OnVolumeIconClick(object? sender, RoutedEventArgs e)
    {
        // A click on a closed pill (keyboard, touch, or faster than the hover-open) opens it
        // without muting; clicks while it's open
        // toggle mute and keep the popup visible so the user can keep adjusting.
        // A click during the close animation (still IsOpen, but fading out) re-opens it.
        // With the slider on the island there is no pop-up: a click mutes / unmutes.
        if (!_volumeInline && (!VolumeFlyout.IsOpen || _volumeFlyoutExitTimer != null))
        {
            OpenVolumeFlyout();
            return;
        }

        if (_observedPlayerViewModel?.ToggleMuteCommand.CanExecute(null) == true)
            _observedPlayerViewModel.ToggleMuteCommand.Execute(null);
    }

    private void OpenVolumeFlyout()
    {
        CancelVolumeFlyoutClose();
        // Reopened during the exit fade: the pop-up is still mapped and part-way down, so
        // turn it around from where it is. (This used to re-set the hidden pose first and
        // reveal a frame later, so the half-faded pill dipped further before coming back.)
        var reviving = VolumeFlyout.IsOpen;
        CancelVolumeFlyoutExit();
        if (reviving)
        {
            SetVolumeFlyoutRevealed(true);
        }
        else
        {
            // Start in the hidden pose (it already is, from construction or the last close),
            // map, and reveal on the next render pass so the transitions have a first frame.
            FitVolumeCapsule();
            SetVolumeFlyoutRevealed(false);
            VolumeFlyout.IsOpen = true;
            UpdateVolumeSliderVisual();
            Dispatcher.UIThread.Post(() =>
            {
                // A close that landed before this pass owns the pose now: revealing here
                // flashed the pill back to full strength while its exit timer unmapped it.
                if (VolumeFlyout.IsOpen && _volumeFlyoutExitTimer == null)
                    SetVolumeFlyoutRevealed(true);
            }, DispatcherPriority.Render);
        }
        // The popup only ever closes off pointer-exit of the icon/popup (or the
        // post-drag reevaluation). If it was opened without the cursor anywhere near
        // — keyboard activation of the icon button fires Click too — no exit will
        // ever come, so re-check once the open settles and arm the hover-close then
        // (unless the keyboard is driving it: see IsVolumeKeyboardHeld).
        Dispatcher.UIThread.Post(() => ReevaluateVolumeFlyoutHover(), DispatcherPriority.Input);
    }

    /// <summary>Shown: the capsule at its open width (its left end out over the buttons, its right
    /// end still around the speaker), fill and slider at full strength. Hidden: back at the
    /// speaker button's own width and faded out. The frost fades on GlassPanel.Fade, not Opacity
    /// — the GPU backend does not apply an opacity layer to the custom blur — and the slider
    /// fades on its own Opacity. What the capsule lies over fades the other way: the right-hand
    /// buttons always (they also stop taking clicks), the track box's bars and dots only when the
    /// capsule reaches them.</summary>
    private void SetVolumeFlyoutRevealed(bool shown)
    {
        // Hiding, the fill waits for the capsule to shrink (see VolumeFlyoutFadeOutDelay); the
        // slider goes at once (the shrinking clip is already taking it).
        _volumeFillFade.Delay = shown ? TimeSpan.Zero : VolumeFlyoutFadeOutDelay;
        VolumeFlyoutContent.Fade = shown ? 1 : 0;
        VolumePill.Opacity = shown ? 1 : 0;
        VolumeCapsule.Width = shown ? VolumeFlyoutRoot.Width : VolumeCapsuleClosedWidth;
        SetVolumeNeighboursHidden(shown);
    }

    private void SetVolumeNeighboursHidden(bool hidden)
    {
        // Coming back, the buttons wait until the capsule has mostly left them.
        if (RightButtons.Transitions is { Count: > 0 } fades && fades[0] is Avalonia.Animation.DoubleTransition fade)
            fade.Delay = hidden ? TimeSpan.Zero : VolumeFlyoutFadeOutDelay;
        RightButtons.Opacity = hidden ? 0 : 1;
        RightButtons.IsHitTestVisible = !hidden;
        var overBox = hidden && VolumePillReachesTrackBox();
        TrackBoxTrailing.Opacity = overBox ? 0 : 1;
        TrackBoxTrailing.IsHitTestVisible = !overBox;
    }

    /// <summary>Whether the open capsule's left end lies over the track box's trailing bars and
    /// dots: its right end sits on the speaker button's right edge, so this is plain geometry
    /// on the island and needs no popup to be mapped.</summary>
    private bool VolumePillReachesTrackBox()
    {
        if (!TrackInfoPanel.IsVisible) return false;
        var reach = VolumeFlyoutRoot.Width - VolumeButton.Bounds.Width;
        if (VolumeButton.TranslatePoint(new Point(-reach, 0), TrackBoxTrailing) is not { } capsuleLeft) return false;
        return capsuleLeft.X < TrackBoxTrailing.Bounds.Width;
    }

    private void CloseVolumeFlyout()
    {
        CancelVolumeFlyoutClose();
        if (!VolumeFlyout.IsOpen) return;

        // Reverse of the open animation: drop + shrink + fade out, then unmap the popup
        // once the transition has finished (setting IsOpen=false immediately would snap it shut).
        SetVolumeFlyoutRevealed(false);

        CancelVolumeFlyoutExit();
        _volumeFlyoutExitTimer = new DispatcherTimer { Interval = VolumeFlyoutExitDuration };
        _volumeFlyoutExitTimer.Tick += (_, _) =>
        {
            CancelVolumeFlyoutExit();
            VolumeFlyout.IsOpen = false;
        };
        _volumeFlyoutExitTimer.Start();
    }

    private void CancelVolumeFlyoutExit()
    {
        _volumeFlyoutExitTimer?.Stop();
        _volumeFlyoutExitTimer = null;
    }

    // Pointer leaves the icon or the popup → schedule a close.
    // A brief grace period lets the cursor cross the small gap between the icon and the popup
    // without dismissing — if it re-enters either, we cancel the pending close.
    // The pointer arriving means the mouse has taken over from the keyboard.
    private void OnVolumeButtonPointerExited(object? sender, PointerEventArgs e)
    {
        CancelVolumeHoverOpen();
        if (VolumeFlyout.IsOpen)
            ScheduleVolumeFlyoutClose();
    }

    private void OnVolumeButtonPointerEntered(object? sender, PointerEventArgs e)
    {
        _volumeKeyboardHold = false;
        CancelVolumeFlyoutClose();
        // The tip names the output device: read it again, Windows' default may have changed.
        _observedPlayerViewModel?.RefreshOutputDeviceName();
        // With the slider on the island there is no pill to open. Touch has no hover: a tap opens it.
        if (_volumeInline || e.Pointer.Type == PointerType.Touch) return;
        // Closed, or on its way out: open once the pointer has rested here.
        if (VolumeFlyout.IsOpen && _volumeFlyoutExitTimer == null) return;
        CancelVolumeHoverOpen();
        _volumeHoverOpenTimer = new DispatcherTimer { Interval = VolumeHoverOpenDelay };
        _volumeHoverOpenTimer.Tick += (_, _) =>
        {
            CancelVolumeHoverOpen();
            if (_volumeInline || !VolumeButton.IsPointerOver) return;
            if (!VolumeFlyout.IsOpen || _volumeFlyoutExitTimer != null) OpenVolumeFlyout();
        };
        _volumeHoverOpenTimer.Start();
    }

    private void CancelVolumeHoverOpen()
    {
        _volumeHoverOpenTimer?.Stop();
        _volumeHoverOpenTimer = null;
    }

    /// <summary>Test hook (InternalsVisibleTo Noctis.Tests): a hover-open is pending.</summary>
    internal bool IsVolumeHoverOpenArmed => _volumeHoverOpenTimer != null;

    private void OnVolumeFlyoutPointerExited(object? sender, PointerEventArgs e) =>
        ScheduleVolumeFlyoutClose();

    private void OnVolumeFlyoutPointerEntered(object? sender, PointerEventArgs e)
    {
        _volumeKeyboardHold = false;
        CancelVolumeFlyoutClose();
    }

    private void ScheduleVolumeFlyoutClose()
    {
        // Never close mid-drag: while adjusting volume the captured pointer can drift off
        // the thin popup strip and fire PointerExited, which would otherwise dismiss it.
        if (_isVolumeDragging) return;

        CancelVolumeFlyoutClose();
        _volumeFlyoutCloseTimer = new DispatcherTimer { Interval = VolumeFlyoutCloseDelay };
        _volumeFlyoutCloseTimer.Tick += (_, _) => CloseVolumeFlyout();
        _volumeFlyoutCloseTimer.Start();
    }

    // After a drag ends, decide whether to keep the popup open: stay if the cursor is still
    // over the icon or popup, otherwise schedule the normal hover-close.
    // When the triggering pointer event is available, the check is geometric: while a
    // pointer is captured, Avalonia pins pointer-over to the captured element's ancestor
    // chain, so right after a captured drag VolumeFlyoutContent.IsPointerOver reads true
    // no matter where the cursor actually is — and since the popup then gets no further
    // pointer events, no PointerExited would ever fire and the flyout would stick open.
    private void ReevaluateVolumeFlyoutHover(PointerEventArgs? e = null)
    {
        if (!VolumeFlyout.IsOpen) return;

        if (e is null)
        {
            // Keyboard-driven (Enter / arrows on the focused speaker button): the pointer is
            // elsewhere by definition. This used to arm the hover-close right after a keyboard
            // open, so the pop-up vanished ~140 ms after Enter. It now lasts while the button
            // keeps focus; Esc, Tab away or the mouse taking over closes it as usual.
            if (VolumeButton.IsPointerOver || VolumeCapsule.IsPointerOver || IsVolumeKeyboardHeld) return;
        }
        else if (IsPointerOverVolumeUi(e))
        {
            return;
        }

        ScheduleVolumeFlyoutClose();
    }

    // Position-based hit check against the popup content and the icon button.
    private bool IsPointerOverVolumeUi(PointerEventArgs e)
    {
        var contentPos = e.GetPosition(VolumeCapsule);
        if (contentPos.X >= 0 && contentPos.Y >= 0 &&
            contentPos.X <= VolumeCapsule.Bounds.Width &&
            contentPos.Y <= VolumeCapsule.Bounds.Height)
            return true;

        // The icon button lives in the main window while the event comes from the
        // popup's root; GetPosition can't map across visual trees (it returns default
        // for an unreachable visual, which would false-positive at the button's 0,0).
        // Round-trip through screen coordinates instead.
        if (TopLevel.GetTopLevel(VolumeCapsule) is { } popupTop &&
            TopLevel.GetTopLevel(VolumeButton) is { } mainTop)
        {
            var screenPoint = popupTop.PointToScreen(e.GetPosition(popupTop));
            var clientPoint = mainTop.PointToClient(screenPoint);
            if (mainTop.TranslatePoint(clientPoint, VolumeButton) is { } buttonPos &&
                buttonPos.X >= 0 && buttonPos.Y >= 0 &&
                buttonPos.X <= VolumeButton.Bounds.Width &&
                buttonPos.Y <= VolumeButton.Bounds.Height)
                return true;
        }

        return false;
    }

    private void CancelVolumeFlyoutClose()
    {
        _volumeFlyoutCloseTimer?.Stop();
        _volumeFlyoutCloseTimer = null;
    }

    // ── Always-on volume slider (Settings › Player Island, Discord 11-23) ──
    // The pop-up's VolumePill moves onto the island (InlineVolumeHost) instead of a second copy:
    // one slider, one set of drag / wheel / mute-look handlers. The compact shape (and the
    // lyrics page's fixed pill) have no room for it and keep the pop-up.

    /// <summary>Room the inline slider adds to the island: 3 + the 84px bar + 5 (the pill's
    /// inline margins). The host's -5 margin cancels the row spacing, so this is all it adds.</summary>
    private const double InlineVolumeWidth = 92;
    private static readonly Thickness PopupVolumePillMargin = default; // its slot in the capsule places it
    private static readonly Thickness InlineVolumePillMargin = new(3, 0, 5, 0);
    private static readonly TimeSpan InlineVolumeSlideDuration = TimeSpan.FromMilliseconds(280);
    private static readonly Avalonia.Animation.Easings.Easing InlineVolumeEase = new CubicBezierEase(0.22, 1, 0.36, 1);
    private bool _volumeInline;
    private int _inlineVolumeGeneration;
    private int _islandWidthAnimationGeneration;
    private bool _islandWidthAnimating;
    private double _islandWidthTarget;
    private Avalonia.Animation.Transitions? _inlineVolumeWidthTransitions;
    private Avalonia.Animation.Transitions? _islandWidthTransitions;

    /// <summary>The setting is on and this is the persistent bar (the lyrics page's pill is
    /// fixed and compact). Whether the slider shows also needs the full or mid shape.</summary>
    private bool WantsInlineVolume =>
        _observedPlayerViewModel?.IslandInlineVolume == true && !CompactWhenLyricsPageActive;

    /// <summary>Test hook: the volume slider is on the island, not in the pop-up.</summary>
    internal bool IsVolumeInline => _volumeInline;

    private void UpdateInlineVolume(bool animate)
    {
        var inline = WantsInlineVolume && !_isWidthCompact;
        if (inline == _volumeInline) return;
        _volumeInline = inline;
        var generation = ++_inlineVolumeGeneration;

        if (animate)
        {
            _inlineVolumeWidthTransitions ??= new Avalonia.Animation.Transitions
            {
                new Avalonia.Animation.DoubleTransition { Property = WidthProperty, Duration = InlineVolumeSlideDuration, Easing = InlineVolumeEase },
            };
            InlineVolumeHost.Transitions = _inlineVolumeWidthTransitions;
        }
        else
        {
            InlineVolumeHost.Transitions = null;
        }

        if (inline)
        {
            // The pop-up is about to lose its content: shut it at once.
            CancelVolumeHoverOpen();
            CancelVolumeFlyoutClose();
            CancelVolumeFlyoutExit();
            VolumeFlyout.IsOpen = false;
            SetVolumeNeighboursHidden(false); // it shut without its hide pose: the buttons come back
            if (!ReferenceEquals(VolumePill.Parent, InlineVolumeCanvas))
            {
                VolumePillSlot.Children.Remove(VolumePill);
                SetVolumeBarWidth(VolumeBarFullWidth); // the capsule may have fitted it shorter
                VolumePill.Margin = InlineVolumePillMargin;
                InlineVolumeCanvas.Children.Add(VolumePill);
            }
            InlineVolumeHost.IsVisible = true;
            VolumePill.Opacity = 1; // its own 180 ms fade, under the slide
            InlineVolumeHost.Width = InlineVolumeWidth;
            return;
        }

        InlineVolumeHost.Width = 0;
        VolumePill.Opacity = 0;
        if (animate)
            DispatcherTimer.RunOnce(() =>
            {
                if (generation == _inlineVolumeGeneration) ReturnVolumePillToPopup();
            }, InlineVolumeSlideDuration);
        else
            ReturnVolumePillToPopup();
    }

    /// <summary>Back into the pop-up once the island's slot has slid shut, in the pop-up's
    /// hidden pose (Opacity 0, set above) ready for its next open.</summary>
    private void ReturnVolumePillToPopup()
    {
        InlineVolumeHost.IsVisible = false;
        if (!ReferenceEquals(VolumePill.Parent, InlineVolumeCanvas)) return;
        if (_isVolumeDragging) SetVolumeDragging(false);
        InlineVolumeCanvas.Children.Remove(VolumePill);
        VolumePill.Margin = PopupVolumePillMargin;
        VolumePillSlot.Children.Add(VolumePill);
    }

    /// <summary>The island's Width is an instant write (see IslandBorder in the XAML); toggling
    /// the always-on slider is the one change that slides it, in step with the slider's slot.
    /// The transition is lent for that one write and taken back once it has run.</summary>
    private void AnimateNextIslandWidth()
    {
        if (!IsLoaded) return;
        _islandWidthTransitions ??= new Avalonia.Animation.Transitions
        {
            new Avalonia.Animation.DoubleTransition { Property = WidthProperty, Duration = InlineVolumeSlideDuration, Easing = InlineVolumeEase },
        };
        IslandBorder.Transitions = _islandWidthTransitions;
        _islandWidthAnimating = true;
        var generation = ++_islandWidthAnimationGeneration;
        DispatcherTimer.RunOnce(() =>
        {
            if (generation != _islandWidthAnimationGeneration) return;
            IslandBorder.ClearValue(TransitionsProperty);
            _islandWidthAnimating = false;
            ApplyIslandShape(IslandBorder.Bounds.Width);
        }, InlineVolumeSlideDuration + TimeSpan.FromMilliseconds(40));
    }

    // ── Search Lyrics in the lyrics-page island (song with no lyrics) ──
    // The lyrics-page pill (IslandLyricsPageWidth) has room for one more 34px button
    // beside transport + "…" / lyrics / queue / volume (295px of 340, the extras add their
    // own width), so the pill keeps its size and the clusters re-centre round it.

    private const double LyricsSearchButtonWidth = 34;
    private static readonly Avalonia.Animation.Easings.Easing LyricsSearchEase = new CubicBezierEase(0.22, 1, 0.36, 1);
    private bool _lyricsSearchShown;
    private int _lyricsSearchGeneration;
    private Avalonia.Animation.Transitions? _lyricsSearchWidthTransitions;

    /// <summary>Shows or hides the island's Search Lyrics button (lyrics page, centred
    /// no-lyrics layout). <paramref name="lyrics"/> is the page's view model, which the
    /// button binds to. Animated: the button's width grows from 0 (so its neighbours slide
    /// apart) while its glyph fades in, and the reverse on the way out; otherwise it snaps.</summary>
    public void ShowLyricsSearch(LyricsViewModel? lyrics, bool show, bool animate, TimeSpan duration)
    {
        if (lyrics != null) LyricsSearchButton.DataContext = lyrics;
        show &= LyricsSearchButton.DataContext != null;
        if (show == _lyricsSearchShown && (animate || LyricsSearchButton.IsVisible == show)) return;
        _lyricsSearchShown = show;
        var generation = ++_lyricsSearchGeneration;

        if (animate && duration > TimeSpan.Zero)
        {
            // Kept, not rebuilt: replacing the collection mid-slide would snap the width.
            // (After a snap the style's Opacity-only set is back, so compare by reference.)
            _lyricsSearchWidthTransitions ??= new Avalonia.Animation.Transitions
            {
                new Avalonia.Animation.DoubleTransition { Property = WidthProperty, Duration = duration, Easing = LyricsSearchEase },
            };
            if (!ReferenceEquals(LyricsSearchButton.Transitions, _lyricsSearchWidthTransitions))
                LyricsSearchButton.Transitions = _lyricsSearchWidthTransitions;
            LyricsSearchGlyph.Transitions ??= new Avalonia.Animation.Transitions
            {
                new Avalonia.Animation.DoubleTransition { Property = OpacityProperty, Duration = duration, Easing = LyricsSearchEase },
            };
        }
        else
        {
            // Clear rather than null: secondary-btn's style brings its own (Opacity) transition.
            LyricsSearchButton.ClearValue(TransitionsProperty);
            LyricsSearchGlyph.Transitions = null;
        }

        if (show)
        {
            LyricsSearchButton.IsVisible = true;
            LyricsSearchButton.Width = LyricsSearchButtonWidth;
            LyricsSearchGlyph.Opacity = 1;
            return;
        }

        LyricsSearchButton.Width = 0;
        LyricsSearchGlyph.Opacity = 0;
        if (!animate || duration <= TimeSpan.Zero)
            LyricsSearchButton.IsVisible = false;
        else
            // Collapse once the width has run out, so the row's spacing goes with it.
            DispatcherTimer.RunOnce(() =>
            {
                if (generation == _lyricsSearchGeneration) LyricsSearchButton.IsVisible = false;
            }, duration);
    }

    /// <summary>Sizes the pill for the page it is on. Always an instant write — see the
    /// note on IslandBorder in the XAML for why the width must never animate. The
    /// persistent bar uses the user's stored width (PlayerViewModel, hydrated from
    /// AppSettings.PlaybackBarWidth); the lyrics-page copy keeps its fixed sizes.</summary>
    private void UpdateIslandWidth()
    {
        if (_isResizeDragging) return; // the live drag owns the width until release

        UpdateSpreadControls();

        // The podcast/audiobook extras widen the transport cluster; the stock width
        // (and the fixed lyrics-page pill) grow with them so the layout budget holds.
        // A width the user chose themselves is left alone — the shape thresholds
        // below account for the extras instead.
        var extra = ExtraTransportWidth;
        if (CompactWhenLyricsPageActive && _observedPlayerViewModel?.IsLyricsPageActive == true)
        {
            IslandBorder.Width = IslandLyricsPageWidth + extra;
            // The lyrics page hosts this copy in its info column, whose width follows the
            // cover (height − 370, floored at 300) — on a short window (a 720p/768p TV,
            // or any window under ~710px tall) that column is narrower than the pill.
            // This control clips to its bounds, so being arranged at the column's width
            // chopped the pill's rounded ends straight (Discord report, 2026-09-10).
            // Carrying the pill's width as the bar's minimum lets it overflow the column
            // symmetrically (Stretch centres an oversized child) with its ends intact.
            // GitHub #211: with many extras the pill outgrew the whole page column (700px
            // in a 683px column at 1366×768: off the window's left edge, over the lyrics).
            // Past LyricsPageFitWidth it is drawn scaled down to that width, every button
            // kept, and the bar takes only that width, so its hit area stays off the lyrics.
            var scale = LyricsPageIslandScale(IslandBorder.Width, LyricsPageFitWidth);
            IslandBorder.RenderTransform = scale < 1 ? new ScaleTransform(scale, scale) : null;
            MinWidth = scale < 1 ? LyricsPageFitWidth : IslandBorder.Width;
        }
        else if (!CompactWhenLyricsPageActive && _observedPlayerViewModel is { IsLyricsPageActive: true })
        {
            // The bottom bar shows on the lyrics page only while the music video plays full
            // size (MainWindowViewModel.IsPlaybackBarVisible). Its track box is hidden there
            // (UpdateTrackInfoVisibility), so at the user's width it was a wide pill with the
            // buttons in a bunch (owner 12-09): it takes the lyrics page's own pill width.
            IslandBorder.Width = IslandLyricsPageWidth + extra;
            IslandBorder.RenderTransform = null;
        }
        else if (!CompactWhenLyricsPageActive && _observedPlayerViewModel is { } vm)
        {
            var width = ClampUserIslandWidth(vm.PlaybackBarIslandWidth);
            if (Math.Abs(width - IslandBaseWidth) < 0.5)
                width += extra;
            IslandBorder.Width = width;
            IslandBorder.RenderTransform = null;
        }
        else
        {
            IslandBorder.Width = IslandBaseWidth + extra;
            IslandBorder.RenderTransform = null;
        }

        // SizeChanged only fires when the arranged size actually changes, so re-apply
        // here too: a lyrics-page flip must refresh the track-info visibility even
        // when the width stays put.
        // While the width slides (AnimateNextIslandWidth) the shape follows where it is going:
        // the in-between widths would otherwise pass for a narrower island and flick the track
        // box out and back in on the way.
        // (Width itself reads the running transition's value; the base value is the target.)
        var target = IslandBorder.GetBaseValue(WidthProperty) is { HasValue: true } set ? set.Value : IslandBorder.Width;
        if (_islandWidthAnimating) _islandWidthTarget = target;
        ApplyIslandShape(target);
    }

    /// <summary>Spread Controls (GitHub #293): the track box takes the pill's spare room, which
    /// puts the transport at the pill's left end and the right cluster at its right end. Off,
    /// or on the lyrics page's pill: the stock layout, three groups in the middle.
    /// The seek line is left as it is: it already runs the track box's full width, so it
    /// grows with the box, and its hover bar (ApplySeekHover) keeps its own heights.</summary>
    private void UpdateSpreadControls()
    {
        if (!IsSpreadActive) ClearSpreadViewports();
    }

    private bool IsSpreadActive =>
        _observedPlayerViewModel?.IslandSpreadControls == true && !CompactWhenLyricsPageActive;

    private void ClearSpreadViewports()
    {
        if (!_spreadViewportsSet) return;
        TrackTitleViewport.ClearValue(WidthProperty);
        ArtistNameViewport.ClearValue(WidthProperty);
        TrackInfoContent.MaxWidth = TrackInfoContentMaxWidth;
        _spreadViewportsSet = false;
    }

    private bool _spreadViewportsSet;
    private const double TrackInfoContentMaxWidth = 520; // mirrors the XAML value
    /// <summary>The title / artist widths the styles give (160; 110 in the mid shape): the
    /// spread never narrows the track box below what the stock layout shows.</summary>
    private double StockViewportWidth => IslandBorder.Classes.Contains("bar-mid") ? 110 : 160;

    /// <summary>Hands the pill's spare room to the title/artist viewports so the track box
    /// grows, and shrinks, with the island; a local Width is needed because the styled 160px
    /// can't follow it. Runs after each layout pass and settles in one more.
    /// <para>The room is read from the grid's three Auto columns (what the content wants, never
    /// cut down to what it was given) against the pill's inner width. The pull request read the
    /// track box's arranged width in a star column instead: once the island was narrowed the
    /// box was simply clipped to the column, the two numbers matched, and the title stayed at
    /// its old width, cut off at the right.</para></summary>
    private void FitTrackViewportsToSpread()
    {
        if (!IsSpreadActive || !TrackInfoPanel.IsVisible || IslandContentGrid.Parent is not Control host)
            return;

        var wanted = 0.0;
        foreach (var column in IslandContentGrid.ColumnDefinitions) wanted += column.ActualWidth;
        var slack = host.Bounds.Width - wanted;
        if (host.Bounds.Width <= 0 || Math.Abs(slack) < 0.5)
            return;

        var current = TrackTitleViewport.Bounds.Width;
        var width = Math.Max(StockViewportWidth, current + slack);
        if (Math.Abs(width - current) < 0.5)
            return;

        // Back at the stock width (the island was narrowed again): the styles take over.
        if (width <= StockViewportWidth + 0.5)
        {
            ClearSpreadViewports();
            return;
        }

        TrackInfoContent.MaxWidth = double.PositiveInfinity;
        TrackTitleViewport.Width = width;
        ArtistNameViewport.Width = width;
        _spreadViewportsSet = true;
    }

    /// <summary>Width the visible island extras add to the transport cluster.</summary>
    private double ExtraTransportWidth
    {
        get
        {
            if (_observedPlayerViewModel is not { } vm) return 0;
            var buttons = (vm.IslandShowSkipButtons ? 2 : 0)
                        + (vm.IslandShowPlaybackSpeed ? 1 : 0)
                        + (vm.IslandShowSleepTimer ? 1 : 0)
                        + (vm.IslandShowShuffle ? 1 : 0)
                        + (vm.IslandShowEqualizer ? 1 : 0)
                        + (vm.IslandShowRepeat ? 1 : 0)
                        + (vm.IslandShowFavorite ? 1 : 0)
                        + (vm.IslandShowMiniPlayer ? 1 : 0)
                        + (vm.IslandShowQuickPlaylist ? 1 : 0) // GitHub #186
                        + (vm.IslandShowTrash ? 1 : 0)
                        + (vm.IslandChaptersButtonVisible ? 1 : 0) // Discord: audiobook chapters
                        + (vm.IslandStopButtonVisible ? 1 : 0) // Discord: Stop after Play/Pause
                        // GitHub #183: Lyrics is a stock button; hidden, it hands its 36px back.
                        - (vm.IslandLyricsButtonVisible ? 0 : 1);
            return buttons * ExtraTransportButtonWidth + (vm.IslandShowTime ? IslandTimeWidth : 0)
                 + (WantsInlineVolume ? InlineVolumeWidth : 0);
        }
    }

    /// <summary>Lower bound + garbage guard for a stored width; the upper bound is the
    /// window, enforced live via MaxWidth (see UpdateIslandMaxWidth).</summary>
    private static double ClampUserIslandWidth(double width) =>
        double.IsFinite(width) ? Math.Max(IslandMinUserWidth, width) : IslandBaseWidth;

    /// <summary>How far the lyrics-page pill of <paramref name="width"/> is scaled to fit
    /// <paramref name="fitWidth"/> (GitHub #211): 1 when it fits or no fit width is known.</summary>
    internal static double LyricsPageIslandScale(double width, double fitWidth) =>
        double.IsFinite(fitWidth) && fitWidth > 0 && width > fitWidth ? fitWidth / width : 1;

    /// <summary>Adapts the persistent bar's layout to its width, reusing the same
    /// hide-the-track-info trick the 340px lyrics state already relies on: full
    /// layout → "bar-mid" (title/artist viewports narrow to 120) → compact pill
    /// (track info hidden entirely). Classes only toggle on threshold crossings.</summary>
    private void ApplyIslandShape(double width)
    {
        if (!CompactWhenLyricsPageActive && width > 0)
        {
            var extra = ExtraTransportWidth;
            _isWidthCompact = width < IslandMidShapeMinWidth + extra;
            var mid = !_isWidthCompact && width < IslandFullShapeMinWidth + extra;
            if (IslandBorder.Classes.Contains("bar-mid") != mid)
            {
                if (mid) IslandBorder.Classes.Add("bar-mid");
                else IslandBorder.Classes.Remove("bar-mid");
            }
        }

        UpdateTrackInfoVisibility();
        UpdateInlineVolume(animate: IsLoaded);
    }

    /// <summary>Replaces the old IsVisible="{Binding !IsLyricsPageActive}" on
    /// TrackInfoPanel: the compact resize shape must hide it too, and a width-driven
    /// style could never beat that local binding, so both conditions live here.</summary>
    private void UpdateTrackInfoVisibility()
    {
        var visible = _observedPlayerViewModel?.IsLyricsPageActive != true && !_isWidthCompact;
        // The "…" normally sits inside the track box; while the box is hidden the right
        // cluster's OptionsButton (which owns the MenuFlyout) stands in for it.
        OptionsButton.IsVisible = !visible;
        if (TrackInfoPanel.IsVisible == visible)
            return;

        TrackInfoPanel.IsVisible = visible;
        if (!visible)
        {
            // A hidden panel's viewports report zero bounds, which makes the marquee
            // update bail out early — so stop the ticking here or the 16ms timer would
            // keep scrolling a collapsed panel. Re-showing re-schedules automatically
            // via the viewport Bounds-change handlers.
            ResetTrackTitleMarquee();
            ResetArtistNameMarquee();
        }
    }

    private void OnIslandBorderSizeChanged(object? sender, SizeChangedEventArgs e) =>
        ApplyIslandShape(_islandWidthAnimating
            ? Math.Min(_islandWidthTarget, IslandBorder.MaxWidth)
            : e.NewSize.Width);

    private void OnResizeHostSizeChanged(object? sender, SizeChangedEventArgs e) =>
        UpdateIslandMaxWidth();

    /// <summary>The island may never exceed the host: Width keeps the user's choice,
    /// MaxWidth does the clamping, so a squeezed window shrinks the bar gracefully and
    /// growing it back restores the stored width with no state loss.</summary>
    private void UpdateIslandMaxWidth()
    {
        if (_resizeHost == null) return;
        var available = _resizeHost.Bounds.Width - IslandEdgeMargin * 2;
        if (available <= 0) return;
        IslandBorder.MaxWidth = Math.Max(IslandMinUserWidth, available);
        if (_observedPlayerViewModel is { } vm) vm.IslandAvailableWidth = IslandBorder.MaxWidth;
    }

    private void UpdateResizeGripVisibility()
    {
        // Grips exist on the persistent bottom bar only; the lyrics-page copy is fixed, and so
        // is the bottom bar while it stands on the lyrics page (the music video, full size).
        var visible = !CompactWhenLyricsPageActive && _observedPlayerViewModel?.IsLyricsPageActive != true;
        LeftResizeGrip.IsVisible = visible;
        RightResizeGrip.IsVisible = visible;
    }

    private void OnResizeGripPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Border grip) return;
        if (!e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;

        if (e.ClickCount == 2)
        {
            // Double-click a grip: back to the stock width, persisted like a drag. Through
            // UpdateIslandWidth, which adds the extra buttons' room to the stock width: writing
            // IslandBaseWidth straight onto the island left it that much too narrow (squeezed
            // into the mid shape) whenever the stored width already was the stock one.
            _isResizeDragging = false;
            PersistIslandWidth(IslandBaseWidth);
            UpdateIslandWidth();
            e.Handled = true;
            return;
        }

        _resizeReference = TopLevel.GetTopLevel(this);
        if (_resizeReference == null) return;

        _isResizeDragging = true;
        _resizeWidthChanged = false;
        _resizeFromLeftGrip = ReferenceEquals(grip, LeftResizeGrip);
        _resizeStartX = e.GetPosition(_resizeReference).X;
        // Start from the ARRANGED width: if MaxWidth is currently clamping a wider
        // stored value, starting from Width would jump on the first move.
        _resizeStartWidth = IslandBorder.Bounds.Width > 0 ? IslandBorder.Bounds.Width : IslandBorder.Width;
        e.Pointer.Capture(grip);
        e.Handled = true;
    }

    private void OnResizeGripMoved(object? sender, PointerEventArgs e)
    {
        if (!_isResizeDragging || _resizeReference == null) return;

        var dx = e.GetPosition(_resizeReference).X - _resizeStartX;
        // The island stays centred, so both edges move together: pulling one edge out
        // by dx grows the width by 2*dx — the dragged edge then tracks the cursor.
        var target = _resizeFromLeftGrip ? _resizeStartWidth - dx * 2 : _resizeStartWidth + dx * 2;
        var max = double.IsFinite(IslandBorder.MaxWidth)
            ? Math.Max(IslandMinUserWidth, IslandBorder.MaxWidth)
            : double.MaxValue;
        target = Math.Round(Math.Clamp(target, IslandMinUserWidth, max));

        // Whole-pixel writes only: no allocations, no saves, and no layout pass at all
        // unless the width actually changed.
        if (Math.Abs(IslandBorder.Width - target) >= 1)
        {
            IslandBorder.Width = target;
            _resizeWidthChanged = true;
        }
        e.Handled = true;
    }

    private void OnResizeGripReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isResizeDragging) return;
        _isResizeDragging = false;
        e.Pointer.Capture(null);
        if (_resizeWidthChanged) PersistIslandWidth(IslandBorder.Width);
        e.Handled = true;
    }

    private void OnResizeGripCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isResizeDragging) return;
        _isResizeDragging = false;
        // The width already changed on screen; keep VM + disk consistent with it.
        if (_resizeWidthChanged) PersistIslandWidth(IslandBorder.Width);
    }

    /// <summary>Pushes a finished resize into the view model and, through it, into the
    /// settings save pipeline (drag release, capture loss and double-click reset).</summary>
    private void PersistIslandWidth(double width) =>
        _observedPlayerViewModel?.CommitPlaybackBarWidth(width);

    private void OnTrackInfoRightClick(object? sender, PointerReleasedEventArgs e)
    {
        if (e.InitialPressMouseButton != MouseButton.Right) return;
        if (DataContext is not PlayerViewModel { CurrentTrack: not null }) return;

        OptionsButton.Flyout?.ShowAt(BoxOptionsButton);
        e.Handled = true;
    }

    /// <summary>The track box's "…" opens the options MenuFlyout declared on the right
    /// cluster's OptionsButton (the compact/lyrics fallback), anchored to itself. One
    /// flyout, two anchors — the menu's bindings resolve through the shared DataContext.</summary>
    private void OnBoxOptionsClick(object? sender, RoutedEventArgs e) =>
        OptionsButton.Flyout?.ShowAt(BoxOptionsButton);

    // ── Options menu: the track menus' v2 layout (owner 10-10, "make it the same as Home") ──

    private Button? _quickPlayTile, _quickShuffleTile, _quickPlayNextTile, _quickQueueTile;

    /// <summary>
    /// Per open: puts the Play / Shuffle / Play Next / Add to Queue tiles on top (once), points
    /// them at the current track, fills View Artist with the credited names and settles the
    /// separators, as <see cref="TrackContextMenuBuilder"/> does for the other track menus.
    /// The menu stays a MenuFlyout so Liquid Glass can frost it (GlassMenus).
    /// </summary>
    private void OnOptionsMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout menu || DataContext is not PlayerViewModel vm) return;

        if (_quickPlayTile == null)
        {
            _quickPlayTile = MenuV2.Tile(this, menu.Hide, "MenuLinePlay", Loc.T("PlaybackBar.Play"));
            _quickShuffleTile = MenuV2.Tile(this, menu.Hide, "MenuLineShuffle", Loc.T("LibraryAlbums.Shuffle"));
            _quickPlayNextTile = MenuV2.Tile(this, menu.Hide, "MenuLinePlayNext", Loc.T("LibraryAlbums.PlayNext"));
            _quickQueueTile = MenuV2.Tile(this, menu.Hide, "MenuLineAddToQueue", Loc.T("LibraryAlbums.AddQueue"));
            menu.Items.Insert(0, MenuV2.TileRow(_quickPlayTile, _quickShuffleTile, _quickPlayNextTile, _quickQueueTile));
        }

        // Play pauses the current song while it plays: say so on the tile.
        if (vm.IsPlaying)
            MenuV2.SetTile(this, _quickPlayTile, "MenuLinePause", Loc.T("PlaybackBar.Pause"));
        else
            MenuV2.SetTile(this, _quickPlayTile, "MenuLinePlay", Loc.T("PlaybackBar.Play"));
        _quickPlayTile.Command = vm.PlayPauseCommand;
        _quickShuffleTile!.Command = vm.ShuffleCurrentAlbumCommand;
        _quickPlayNextTile!.Command = vm.PlayNextCurrentTrackCommand;
        _quickQueueTile!.Command = vm.AddCurrentTrackToQueueCommand;

        var track = vm.CurrentTrack;
        BindViewArtist(vm, track);
        TrackContextMenuBuilder.BindOtherVersions(OtherVersionsMenuItem, track);
        BindChapters(vm);
        // Discord 12-08: the panel may be kept open; the item says what a click does.
        if (this.FindLogicalAncestorOfType<MainWindow>()?.DataContext is MainWindowViewModel mainVm)
            LyricsPanelMenuItem.Header = Loc.T(mainVm.IsLyricsPanelShown ? "PlaybackBar.HideLyricsPanel" : "PlaybackBar.LyricsPanel");

        var hasOwnVideo = track != null &&
            LyricsBackgroundOverrides.HasOverride(LyricsBackgroundOverrides.KeyForTrack(track));
        LyricsBackgroundClearMenuItem.IsVisible = hasOwnVideo;
        LyricsBackgroundInStepMenuItem.IsVisible = hasOwnVideo;
        LyricsBackgroundInStepCheck.IsVisible = false;
        // What is known now; an unknown clip length is read off the UI thread (12-01).
        if (hasOwnVideo)
            _ = LyricsBackgroundOverrides.ShowInStep(track!, on =>
            {
                if (ReferenceEquals(vm.CurrentTrack, track)) LyricsBackgroundInStepCheck.IsVisible = on;
            });

        OpenWithMenuItem.Header = ExternalOpenApp.MenuHeader;
        OpenWithMenuItem.IsVisible = ExternalOpenApp.IsAvailable;
        OpenWithMenuItem.Command ??= new CommunityToolkit.Mvvm.Input.RelayCommand<Noctis.Models.Track>(ExternalOpenApp.Open);

        MenuV2.RefreshLayout(menu.Items);
    }

    /// <summary>
    /// GitHub #186: the quick playlist menu, rebuilt per open from Settings → Player's picks so a
    /// renamed playlist shows its new name and a deleted one is gone. With none picked it offers
    /// the full Add to Playlist dialog (search, every playlist, New Playlist) and a way to the
    /// pickers, instead of listing every playlist in a pop-up that has no search.
    /// </summary>
    private void OnQuickPlaylistMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout menu || DataContext is not PlayerViewModel vm) return;
        // Index 0 is the hidden placeholder from the XAML; see there.
        for (var i = menu.Items.Count - 1; i >= 1; i--) menu.Items.RemoveAt(i);
        foreach (var item in BuildQuickPlaylistItems(this, vm))
            menu.Items.Add(item);
    }

    /// <summary>The quick playlist menu's rows; internal for tests.</summary>
    internal static List<Control> BuildQuickPlaylistItems(Control host, PlayerViewModel vm)
    {
        var items = new List<Control>();
        var playlists = vm.ResolvedQuickPlaylists;
        foreach (var playlist in playlists)
        {
            var row = MenuV2.Row(host, playlist.Name, "MenuLinePlaylist");
            row.Command = vm.AddCurrentTrackToQuickPlaylistCommand;
            row.CommandParameter = playlist;
            items.Add(row);
        }
        if (playlists.Count > 0) return items;

        var addRow = MenuV2.Row(host, Loc.T("PlaybackBar.AddPlaylist"), "MenuLinePlaylistAdd");
        addRow.Command = vm.AddCurrentTrackToNewPlaylistCommand;
        items.Add(addRow);
        items.Add(new Separator());
        var chooseRow = MenuV2.Row(host, Loc.T("PlaybackBar.ChooseQuickPlaylists"), null);
        chooseRow.Command = vm.ChooseQuickPlaylistsCommand;
        items.Add(chooseRow);
        return items;
    }

    private void BindViewArtist(PlayerViewModel vm, Noctis.Models.Track? track)
    {
        var item = ViewArtistMenuItem;
        item.Items.Clear();
        var names = track != null ? TrackContextMenuBuilder.CreditedArtists(track) : Array.Empty<string>();
        item.IsVisible = names.Count > 0;
        var single = names.Count == 1;
        item.Command = single ? vm.ViewArtistNamedCommand : null;
        item.CommandParameter = single ? names[0] : null;
        var generation = ++_artistAvatarGeneration;
        if (names.Count < 2) return;
        // Each artist's round picture, as in the other track menus (owner 10-10).
        var photos = new CachedImage[names.Count];
        for (var i = 0; i < names.Count; i++)
            item.Items.Add(new MenuItem
            {
                Header = names[i], Command = vm.ViewArtistNamedCommand, CommandParameter = names[i],
                Icon = MenuV2.ArtistAvatar(out photos[i]),
            });
        if (TrackContextMenuBuilder.ArtistPhotoSource is { } source)
            ArtistAvatarsLoaded = LoadArtistAvatarsAsync(generation, names, photos, source);
    }

    /// <summary>
    /// Chapters ▸ (audiobooks): one row per chapter — its title, its start time muted on the
    /// right — seeking there on click, with the chapter under the playhead ticked like the
    /// speed and timer menus' current choice. Visibility follows HasChapters (XAML).
    /// </summary>
    private void BindChapters(PlayerViewModel vm)
    {
        var item = ChaptersMenuItem;
        item.Items.Clear();
        foreach (var row in BuildChapterItems(vm))
            item.Items.Add(row);
    }

    /// <summary>
    /// Discord "Chapter Button in Player Island": the island's Chapters menu, rebuilt per open
    /// with the same rows as "…" → Chapters ▸ (<see cref="BuildChapterItems"/>).
    /// </summary>
    private void OnChaptersMenuOpening(object? sender, EventArgs e)
    {
        if (sender is not MenuFlyout menu || DataContext is not PlayerViewModel vm) return;
        // Index 0 is the hidden placeholder from the XAML (see the quick playlist menu).
        for (var i = menu.Items.Count - 1; i >= 1; i--) menu.Items.RemoveAt(i);
        foreach (var row in BuildChapterItems(vm))
            menu.Items.Add(row);
    }

    /// <summary>One row per chapter of the playing track, for both chapter menus.</summary>
    private List<MenuItem> BuildChapterItems(PlayerViewModel vm)
    {
        var rows = new List<MenuItem>();
        if (!vm.HasChapters) return rows;
        var chapters = vm.Chapters;
        var current = TrackChapter.IndexAt(chapters, vm.Position);
        for (var i = 0; i < chapters.Count; i++)
        {
            var chapter = chapters[i];
            var title = new TextBlock
            {
                Text = chapter.Title.Length > 0 ? chapter.Title : Loc.T("PlaybackBar.ChapterNumber", i + 1),
                MaxWidth = 320, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1,
            };
            var start = new TextBlock { Text = PlayerViewModel.FormatTime(chapter.Start), Opacity = 0.6, Margin = new Thickness(16, 0, 0, 0) };
            Grid.SetColumn(start, 1);
            var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            header.Children.Add(title);
            header.Children.Add(start);
            var row = new MenuItem { Header = header, Command = vm.SeekToChapterCommand, CommandParameter = chapter };
            // A Grid header gives the row no accessible name; spell out title and start.
            Avalonia.Automation.AutomationProperties.SetName(row, $"{title.Text}, {start.Text}");
            if (i == current)
                row.Icon = new LineIcon { Data = MenuV2.FindGeometry(this, "MenuLineCheck"), Classes = { "mv2-icon", "mv2-check" } };
            rows.Add(row);
        }
        return rows;
    }

    private int _artistAvatarGeneration;

    /// <summary>The current open's artist-picture lookup (tests await it).</summary>
    internal Task ArtistAvatarsLoaded { get; private set; } = Task.CompletedTask;

    // Cache files only, off the UI thread; a later open drops this one's result.
    private async Task LoadArtistAvatarsAsync(int generation, IReadOnlyList<string> names,
        CachedImage[] photos, Func<string, string?> source)
    {
        string?[] paths;
        try
        {
            paths = await Task.Run(() => names.Select(name =>
            {
                try { return source(name); }
                catch { return null; }
            }).ToArray());
        }
        catch { return; }
        if (generation != _artistAvatarGeneration) return;
        for (var i = 0; i < photos.Length; i++)
        {
            photos[i].SourcePath = paths[i];
            photos[i].IsVisible = !string.IsNullOrEmpty(paths[i]);
        }
    }

    private void OnLyricsButtonClick(object? sender, RoutedEventArgs e)
    {
        var mainWindow = this.FindLogicalAncestorOfType<MainWindow>();
        if (mainWindow?.DataContext is MainWindowViewModel mainVm)
            mainVm.ToggleLyricsCommand.Execute(null);
    }

    private void OnLyricsPanelButtonClick(object? sender, RoutedEventArgs e)
    {
        var mainWindow = this.FindLogicalAncestorOfType<MainWindow>();
        if (mainWindow?.DataContext is MainWindowViewModel mainVm)
            mainVm.ToggleLyricsPanelCommand.Execute(null);
    }

    private void RefreshTrackInfoLayout()
    {
        ResetTrackTitleMarquee();
        ResetArtistNameMarquee();
        ScheduleTrackTitleMarqueeUpdate(resetAnimation: true);
        ScheduleArtistNameMarqueeUpdate(resetAnimation: true);
        UpdateSeekSliderVisual();
    }
}




