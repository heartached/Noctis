using System.Collections.Generic;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Markup.Xaml;
using Avalonia.Media.Imaging;
using Noctis.Helpers;

namespace Noctis.Controls;

/// <summary>
/// Plays a looping animated cover by showing frames decoded (via LibVLC video callbacks)
/// into a <see cref="WriteableBitmap"/>, drawn by an <see cref="AnimatedCoverSurface"/> — so
/// it composes inside transparent windows, clips to its parent's rounded border, and never
/// spawns a native output window. The picture always fills the control: black bars baked
/// into the file are cut away and a loop that is not square keeps its shape
/// (<see cref="CoverFraming"/>).
///
/// The decoding itself lives in <see cref="AnimatedCoverFeed"/>: every control showing the
/// same file shares one decoder, and a control only holds a lease on it while it could be
/// seen — attached, effectively visible, and in a shown, non-minimized window. Hidden mini
/// player forms, inactive Cover Flow modes and the main window's page behind an open mini
/// player therefore decode nothing.
/// </summary>
public partial class AnimatedCoverImage : UserControl
{
    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<AnimatedCoverImage, string?>(nameof(Source));

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<AnimatedCoverImage, bool>(nameof(IsActive), defaultValue: false);

    /// <summary>The song this cover belongs to is paused or stopped: once every surface showing
    /// the same file says so, the shared decoder slows to a stop on its frame (GitHub #283).
    /// Default off: a surface that is not about the playing song keeps the loop going.</summary>
    public static readonly StyledProperty<bool> IsPausedProperty =
        AvaloniaProperty.Register<AnimatedCoverImage, bool>(nameof(IsPaused));

    public bool IsPaused
    {
        get => GetValue(IsPausedProperty);
        set => SetValue(IsPausedProperty, value);
    }

    public string? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public static readonly DirectProperty<AnimatedCoverImage, bool> HasFrameProperty =
        AvaloniaProperty.RegisterDirect<AnimatedCoverImage, bool>(nameof(HasFrame), o => o.HasFrame);

    private bool _hasFrame;

    /// <summary>True while a frame is on show (the still underneath is covered). A host can
    /// fade the control in on it instead of cutting from the still to the first frame.</summary>
    public bool HasFrame
    {
        get => _hasFrame;
        private set => SetAndRaise(HasFrameProperty, ref _hasFrame, value);
    }

    private readonly AnimatedCoverSurface _image;
    private AnimatedCoverFeed? _feed;
    private readonly HostWindowWatch _hostWindow;
    private bool _attached;
    private bool _wasEffectivelyVisible;

    // Attached instances (UI thread only). IsVisible=False anywhere up the tree does not
    // detach a control, and Avalonia keeps its IsEffectivelyVisibleChanged event internal,
    // so every IsVisible change in the app (a window hidden, a form, costume or page
    // collapsed) re-checks these few controls' effective visibility.
    private static readonly List<AnimatedCoverImage> s_attached = new();

    static AnimatedCoverImage()
    {
        IsVisibleProperty.Changed.AddClassHandler<Visual>((_, _) =>
        {
            for (var i = s_attached.Count - 1; i >= 0; i--)
                s_attached[i].OnVisibilityMayHaveChanged();
        });
    }

    public AnimatedCoverImage()
    {
        InitializeComponent();
        _image = this.FindControl<AnimatedCoverSurface>("FrameImage")!;
        // Minimized/restored re-checks the lease. A hidden window (the main window while
        // the mini player is open) reaches us through the IsVisible class handler above.
        // Created before the handlers below so it has found the window by the time they run.
        _hostWindow = new HostWindowWatch(this, () => UpdateLease(linger: true));
        // Release on detach, re-lease on re-attach: a TabControl detaches the hosting
        // tab's content when you switch tabs and re-attaches it on return, and
        // Source/IsActive don't change across that, so nothing else restarts us. The
        // feed's frame cache makes the return trip seamless.
        AttachedToVisualTree += (_, _) =>
        {
            _attached = true;
            s_attached.Add(this);
            Helpers.SheetCover.Changed += OnSheetCoverChanged;
            _wasEffectivelyVisible = IsEffectivelyVisible;
            UpdateLease(linger: true);
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _attached = false;
            s_attached.Remove(this);
            Helpers.SheetCover.Changed -= OnSheetCoverChanged;
            UpdateLease(linger: true);
        };
    }

    private void InitializeComponent() => AvaloniaXamlLoader.Load(this);

    private void OnVisibilityMayHaveChanged()
    {
        var visible = IsEffectivelyVisible;
        if (visible == _wasEffectivelyVisible) return;
        _wasEffectivelyVisible = visible;
        UpdateLease(linger: true);
    }

    /// <summary>
    /// Hidden behind the Settings sheet's still copy (<see cref="Helpers.SheetCover"/>): nothing of
    /// it can be seen, so the shared decoder may stop on its frame (12-13: under the sheet a 1080 px
    /// cover went on decoding ~14 frames a second, and each frame asked the sheet's copy for a
    /// retake, about 5 a second).
    /// </summary>
    internal bool IsCovered => Helpers.SheetCover.IsCovered(this);

    private void OnSheetCoverChanged(object? sender, EventArgs e) => _feed?.UpdateRest();

    /// <summary>True while this control holds a lease on a decoder (tests, diagnostics).</summary>
    internal bool IsDecoding => _feed != null;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        // A new source or the animation switched off: the old file is no longer wanted,
        // so its decoder (if this was the last viewer) stops at once and unlocks the file.
        if (change.Property == SourceProperty || change.Property == IsActiveProperty)
            UpdateLease(linger: false);
        else if (change.Property == IsPausedProperty)
            _feed?.UpdateRest();
    }

    private void UpdateLease(bool linger)
    {
        var source = Source;
        var wanted = AnimatedCoverPolicy.ShouldDecode(
            IsActive,
            hasSource: !string.IsNullOrEmpty(source),
            isAttached: _attached,
            isEffectivelyVisible: IsEffectivelyVisible,
            windowShown: _hostWindow.Window?.IsVisible ?? true,
            windowMinimized: _hostWindow.IsMinimized);

        if (wanted && _feed != null && _feed.Source == source)
            return; // already showing it

        if (_feed != null)
        {
            var feed = _feed;
            _feed = null;
            // Let go of the shared frame: once the feed ends it belongs to the frame
            // cache, which may dispose it.
            _image.Show(null, default);
            HasFrame = false;
            feed.Release(this, linger);
        }

        if (!wanted || !File.Exists(source))
            return;

        _feed = AnimatedCoverFeed.Acquire(source!, this);
    }

    /// <summary>Called by the feed: show <paramref name="frame"/> (null = nothing yet, the
    /// static cover underneath shows through), the part of it <paramref name="framing"/>
    /// names. Must not change leases.</summary>
    internal void ShowFrame(WriteableBitmap? frame, CoverFraming framing = default)
    {
        var shapeBefore = ShownAspect;
        _image.Show(frame, framing);
        HasFrame = frame != null;
        // ReSharper disable once CompareOfFloatsByEqualityOperator
        if (ShownAspect != shapeBefore) ShownAspectChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The real width / height of the loop on show (1 with no frame, an unknown shape
    /// or a near-square one): a box of this shape shows the whole loop.</summary>
    internal double ShownAspect => HasFrame ? _image.Framing.EffectiveAspect : 1;

    /// <summary>The loop's shape became known or changed (its first frame, another loop).</summary>
    internal event EventHandler? ShownAspectChanged;

    /// <summary>How the frame on show is cut (tests).</summary>
    internal CoverFraming Framing => _image.Framing;
}
