using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls.Metadata;
using Easing = Avalonia.Animation.Easings.Easing;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Helpers;
using Noctis.Services;

namespace Noctis.Controls;

/// <summary>
/// The "rounded pill" pop-up shell (owner 10-08: rounded pill design from their reference,
/// metadata window first): a blurred, dimmed copy of the app behind, and a big rounded card
/// with a soft drop shadow that fades/rises/scales in on open and plays the reverse before
/// the window really closes.
///
/// Opt in by making it the root content of a borderless, transparent overlay window that
/// DialogHelper.SizeToOwner-style code sizes over its owner (as every Noctis pop-up already
/// is), with the card's content inside:
/// <code>
/// &lt;controls:PillDialogHost&gt;
///     &lt;Grid Width="852" Height="740"&gt; … &lt;/Grid&gt;
/// &lt;/controls:PillDialogHost&gt;
/// </code>
/// It brings its own styles (Assets/PillDialog.axaml): the template plus the opt-in
/// <c>pill-field</c> / <c>pill-area</c> / <c>pill-primary</c> / <c>pill-secondary</c> classes
/// for whatever sits inside it.
///
/// Closing: every path (a button calling Close(), a view model's CloseRequested, Alt+F4)
/// goes through <see cref="Window.Closing"/>. The first one is cancelled, the close animation
/// plays, then the window is closed for real exactly once; closes requested meanwhile are
/// absorbed by the pending one. App/OS shutdown and an owner closing are never delayed.
/// Window.Close(result) loses its result on the deferred close, so a dialog that needs one
/// keeps it in a property (as RemoveFromLibraryDialog.Choice does).
/// </summary>
[TemplatePart(BackdropLayerPart, typeof(Panel))]
[TemplatePart(BackdropPart, typeof(Image))]
[TemplatePart(CardPart, typeof(Control))]
[TemplatePart(CardGlassPart, typeof(GlassPanel))]
[TemplatePart(CardFillPart, typeof(Border))]
public class PillDialogHost : ContentControl
{
    private const string BackdropLayerPart = "PART_BackdropLayer";
    private const string BackdropPart = "PART_Backdrop";
    private const string CardPart = "PART_Card";
    private const string CardGlassPart = "PART_CardGlass";
    private const string CardFillPart = "PART_CardFill";

    /// <summary>
    /// The glass card's lowest tint (GitHub #234). The card frosts the dimmed, blurred app,
    /// which can be anything from black (a dark cover) to the scrim over white; at Glass
    /// Opacity's 40% default the Light theme's black text then fell under WCAG AA on a dark
    /// patch. From this tint up every built-in theme's text reads at 4.5:1 or better over
    /// either extreme (PillDialogGlass234Tests); Glass Opacity above it is used as set.
    /// </summary>
    internal const double GlassMinTintOpacity = 0.5;

    /// <summary>The glass card's tint: Glass Opacity (the menus' GlassMenuTintOpacity), at
    /// least <see cref="GlassMinTintOpacity"/>.</summary>
    internal static double GlassTintOpacityFor(double glassOpacity) =>
        Math.Clamp(double.IsFinite(glassOpacity) ? Math.Max(glassOpacity, GlassMinTintOpacity) : GlassMinTintOpacity, 0, 1);

    /// <summary>
    /// Whether the card frosts: Liquid Glass on (AppGlass, already off on Linux) and the
    /// blurred owner snapshot up. The pop-up window is transparent, so without the snapshot
    /// (Background Blur off, no owner, a backend that can't snapshot) the glass would show the
    /// live app through the card, unblurred: the card stays the solid one instead. No OS blur
    /// is asked for, so Windows' Transparency effects switch plays no part.
    /// </summary>
    internal static bool WantsGlassCard(bool appGlassActive, bool hasBackdrop) => appGlassActive && hasBackdrop;

    /// <summary>Open: backdrop and card fade over this; the card's rise/scale takes
    /// <see cref="OpenMoveDuration"/> on a long ease-out, so it settles just after the fade.</summary>
    public static readonly TimeSpan OpenFadeDuration = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan OpenMoveDuration = TimeSpan.FromMilliseconds(260);
    /// <summary>Close: everything reverses over this, then the window closes.</summary>
    public static readonly TimeSpan CloseDuration = TimeSpan.FromMilliseconds(180);

    /// <summary>How long the open waits for the backdrop snapshot before it starts anyway.
    /// The snapshot normally lands within a frame or two; a late one fades in where it is.</summary>
    private static readonly TimeSpan SnapshotWaitBudget = TimeSpan.FromMilliseconds(150);

    // Card pose when hidden: a few px low and slightly small, so it rises and grows in.
    // Both pose strings carry the same operation list so the transition interpolates them.
    private static readonly TransformOperations CardHidden = TransformOperations.Parse("translateY(10px) scale(0.94)");
    private static readonly TransformOperations CardShown = TransformOperations.Parse("translateY(0px) scale(1)");

    // Our own bezier, not Avalonia.SplineEasing (see CubicBezierEase). Same pair the
    // ComboBox drop-down animator uses: a long ease-out in, a short accelerate out.
    // Internal so the Find online panel inside the editor moves on the same curves
    // (owner 10-08: same UI + animation for search metadata).
    internal static readonly Easing OpenEase = new CubicBezierEase(0.16, 1.0, 0.3, 1.0);
    internal static readonly Easing CloseEase = new CubicBezierEase(0.4, 0.0, 1.0, 1.0);

    public static readonly StyledProperty<bool> BlurBackdropProperty =
        AvaloniaProperty.Register<PillDialogHost, bool>(nameof(BlurBackdrop), true);

    /// <summary>Show a blurred copy of the owner window behind the dim (default on). Off, or
    /// without an owner, the dim layer alone sits behind the card.</summary>
    public bool BlurBackdrop
    {
        get => GetValue(BlurBackdropProperty);
        set => SetValue(BlurBackdropProperty, value);
    }

    public static readonly StyledProperty<Thickness> CardMarginProperty =
        AvaloniaProperty.Register<PillDialogHost, Thickness>(nameof(CardMargin));

    /// <summary>Room around the card, with <see cref="ContentControl.VerticalContentAlignment"/>
    /// placing it (default: none, centred). The Ctrl+K palette sits near the top this way.</summary>
    public Thickness CardMargin
    {
        get => GetValue(CardMarginProperty);
        set => SetValue(CardMarginProperty, value);
    }

    /// <summary>
    /// Optional: something the content shows from its first frame but loads in the background
    /// (the metadata editor's cover decode). The open waits for it together with the backdrop
    /// snapshot, within the same budget, so the card does not fade in over a blank that then
    /// pops in. Null, or already complete, changes nothing.
    /// </summary>
    public Task? ContentReady { get; set; }

    private Panel? _backdropLayer;
    private Image? _backdrop;
    private Control? _card;
    private GlassPanel? _cardGlass;
    private Border? _cardFill;
    private EventHandler? _appGlassChanged;
    private Bitmap? _backdropBitmap;
    private int _backdropGeneration;
    private Window? _window;
    // Where the owner's client area sits, in this window's DIPs (unscaled).
    private Rect? _backdropPlacement;

    private DoubleTransition? _backdropFade;
    private DoubleTransition? _cardFade;
    private TransformOperationsTransition? _cardMove;
    private DoubleTransition? _glassFade;
    private TransformOperationsTransition? _glassMove;

    private bool _openRequested;
    private bool _closeAnimating;
    private bool _allowClose;
    private bool _closed;

    public PillDialogHost()
    {
        // Self-contained: the template and the pill classes come with the control, so a
        // pop-up opts in with this one element and nothing else to include.
        Styles.Add(new StyleInclude(new Uri("avares://Noctis.UI/"))
        {
            Source = new Uri("avares://Noctis.UI/Assets/PillDialog.axaml")
        });

        // Clicks and wheel on the dim area must not fall through to anything (the old
        // overlay Border's job). Bubbling, so content inside the card sees them first.
        AddHandler(PointerPressedEvent, (_, e) => e.Handled = true);
        AddHandler(PointerWheelChangedEvent, (_, e) => e.Handled = true);
        // While the close plays the card is still on screen: a second Save click or Enter
        // there would run the command again (a second tag write), so the card stops taking
        // pointer input (PlayClose) and keys stop at the host.
        AddHandler(KeyDownEvent, (_, e) => { if (_closeAnimating) e.Handled = true; }, RoutingStrategies.Tunnel);
    }

    /// <summary>True while the close animation plays (the window is still open).</summary>
    internal bool IsClosing => _closeAnimating;
    /// <summary>True once the open animation has been started.</summary>
    internal bool IsOpenStarted { get; private set; }
    /// <summary>The blurred owner snapshot currently shown, if any (tests).</summary>
    internal Bitmap? BackdropBitmap => _backdropBitmap;
    /// <summary>How many times <see cref="RefreshBackdropAsync"/> re-took the backdrop (tests).</summary>
    internal int BackdropRefreshes { get; private set; }

    /// <summary>
    /// Takes the blurred copy of the owner again, for a pop-up whose choices repaint the page
    /// behind it (the lyrics Background Color): the blur then shows the new look instead of
    /// the one from when it opened. The newest capture wins.
    /// </summary>
    public Task RefreshBackdropAsync()
    {
        if (_closed || _closeAnimating || !BlurBackdrop || _window is not { } window) return Task.CompletedTask;
        BackdropRefreshes++;
        return CaptureBackdropAsync(window);
    }
    internal Control? Card => _card;
    internal Panel? BackdropLayer => _backdropLayer;
    /// <summary>The card's Liquid Glass (shown only while it frosts) and its solid fill (tests).</summary>
    internal GlassPanel? CardGlass => _cardGlass;
    internal Border? CardFill => _cardFill;
    /// <summary>True while the card paints as glass instead of its solid fill.</summary>
    internal bool IsGlassCard => _cardGlass is { IsVisible: true };

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _backdropLayer = e.NameScope.Find<Panel>(BackdropLayerPart);
        _backdrop = e.NameScope.Find<Image>(BackdropPart);
        _card = e.NameScope.Find<Control>(CardPart);
        _cardGlass = e.NameScope.Find<GlassPanel>(CardGlassPart);
        _cardFill = e.NameScope.Find<Border>(CardFillPart);

        // Hidden pose with no transitions attached, so it is set instantly; the open
        // attaches them and moves to the shown pose (the 2-step pattern RenderTransform
        // needs — keyframe animations can't drive it).
        if (_backdropLayer != null)
        {
            _backdropLayer.Transitions = null;
            _backdropLayer.Opacity = 0;
        }
        if (_card != null)
        {
            _card.Transitions = null;
            _card.Opacity = 0;
            _card.RenderTransformOrigin = RelativePoint.Center;
            _card.RenderTransform = CardHidden;
        }
        if (_cardGlass != null)
        {
            _cardGlass.Transitions = null;
            _cardGlass.Fade = 0;
            _cardGlass.RenderTransformOrigin = RelativePoint.Center;
            _cardGlass.RenderTransform = CardHidden;
        }
        if (_backdrop != null && _backdropBitmap != null)
            _backdrop.Source = _backdropBitmap;
        UpdateGlassCard();

        if (_openRequested)
            Dispatcher.UIThread.Post(PlayOpen, DispatcherPriority.Loaded);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_appGlassChanged is null)
        {
            _appGlassChanged = (_, _) => UpdateGlassCard();
            AppGlass.Changed += _appGlassChanged;
        }
        UpdateGlassCard();
        if (TopLevel.GetTopLevel(this) is not Window window || ReferenceEquals(window, _window))
            return;
        _window = window;
        window.Opened += OnWindowOpened;
        window.Closing += OnWindowClosing;
        window.Closed += OnWindowClosed;
        window.PropertyChanged += OnWindowPropertyChanged;
        UpdateFitSize(window);
        // Mounted into a window that is already up: open once the current work is done.
        // Not synchronously — Show() attaches the content while IsVisible is already true
        // but before Owner is set and Opened is raised; Opened then runs first and this
        // posted call finds the open already requested.
        if (window.IsVisible)
            Dispatcher.UIThread.Post(() =>
            {
                if (ReferenceEquals(_window, window) && window.IsVisible)
                    OnWindowOpened(window, EventArgs.Empty);
            }, DispatcherPriority.Loaded);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_appGlassChanged != null) AppGlass.Changed -= _appGlassChanged;
        _appGlassChanged = null;
        Unhook();
        // Whichever comes first, Closed or leaving the tree, frees the snapshot.
        ReleaseBackdrop();
    }

    private void Unhook()
    {
        if (_window is not { } window) return;
        window.Opened -= OnWindowOpened;
        window.Closing -= OnWindowClosing;
        window.Closed -= OnWindowClosed;
        window.PropertyChanged -= OnWindowPropertyChanged;
        _window = null;
    }

    /// <summary>Room kept free around the card when Interface Size decides how far it can scale.</summary>
    private const double FitGutter = 24;

    /// <summary>
    /// Interface Size (GitHub #145): the card's designed size is what has to stay on screen,
    /// so the window scales only as far as the card still fits it (UiScale.FitSize). The
    /// designed size is the content's Width/Height, else its MaxWidth/MaxHeight; an
    /// auto-sized side is left out.
    /// </summary>
    private void UpdateFitSize(Window window)
    {
        if (Content is not Avalonia.Layout.Layoutable card) return;
        static double Side(double size, double max) =>
            !double.IsNaN(size) ? size : double.IsFinite(max) ? max : 0;
        var w = Side(card.Width, card.MaxWidth);
        var h = Side(card.Height, card.MaxHeight);
        var pad = Padding;
        var margin = card.Margin;
        UiScale.SetFitSize(window, new Size(
            w > 0 ? w + pad.Left + pad.Right + margin.Left + margin.Right + 2 * FitGutter : 0,
            h > 0 ? h + pad.Top + pad.Bottom + margin.Top + margin.Bottom + 2 * FitGutter : 0));
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        // The backdrop is laid out in this host's (scaled) units: re-place it at the new scale.
        if (e.Property == UiScale.AppliedProperty) PlaceBackdrop();
    }

    private async void OnWindowOpened(object? sender, EventArgs e)
    {
        if (sender is not Window window || _openRequested) return;
        _openRequested = true;

        // Give the snapshot a moment so the blur fades in together with the dim. It never
        // throws (failures leave the dim-only backdrop). The content's own ready signal shares
        // the budget: a late one fades in where it is, as a late snapshot does.
        var capture = CaptureBackdropAsync(window);
        var ready = ContentReady is { IsCompleted: false } content ? Task.WhenAll(capture, content) : capture;
        await Task.WhenAny(ready, Task.Delay(SnapshotWaitBudget));
        PlayOpen();
    }

    /// <summary>
    /// A smaller card shown over a pop-up's own card (the album description's "Discard
    /// changes?", owner 12-11) opens and closes with the pop-up's own motion. Call once while
    /// it is hidden: sets the hidden pose with no transitions attached (instant), then attaches
    /// them, so <see cref="AnimateInnerCard"/> only moves values (the 2-step pattern
    /// RenderTransform needs).
    /// </summary>
    public static void PrepareInnerCard(Control dim, Control card)
    {
        dim.Transitions = null;
        card.Transitions = null;
        dim.Opacity = 0;
        card.Opacity = 0;
        card.RenderTransformOrigin = RelativePoint.Center;
        card.RenderTransform = CardHidden;
        dim.Transitions = new Transitions { new DoubleTransition { Property = OpacityProperty } };
        card.Transitions = new Transitions
        {
            new DoubleTransition { Property = OpacityProperty },
            new TransformOperationsTransition { Property = RenderTransformProperty },
        };
    }

    /// <summary>
    /// Shows or hides a card prepared by <see cref="PrepareInnerCard"/>: the dim fades and the
    /// card rises and grows in on the open timing and ease, and reverses over
    /// <see cref="CloseDuration"/>. The caller makes the dim visible before showing and hides
    /// it once the close has run.
    /// </summary>
    public static void AnimateInnerCard(Control dim, Control card, bool show)
    {
        var fade = show ? OpenFadeDuration : CloseDuration;
        var move = show ? OpenMoveDuration : CloseDuration;
        var ease = show ? OpenEase : CloseEase;
        foreach (var transitions in new[] { dim.Transitions, card.Transitions })
            foreach (var t in transitions ?? new Transitions())
            {
                if (t is DoubleTransition d) { d.Duration = fade; d.Easing = ease; }
                else if (t is TransformOperationsTransition m) { m.Duration = move; m.Easing = ease; }
            }
        dim.Opacity = show ? 1 : 0;
        card.Opacity = show ? 1 : 0;
        card.RenderTransform = show ? CardShown : CardHidden;
    }

    private void PlayOpen()
    {
        if (_closed || _closeAnimating || _card is null) return;
        IsOpenStarted = true;
        EnsureTransitions();
        SetTiming(OpenFadeDuration, OpenMoveDuration, OpenEase);
        if (_backdropLayer != null) _backdropLayer.Opacity = 1;
        _card.IsHitTestVisible = true;
        _card.Opacity = 1;
        _card.RenderTransform = CardShown;
        if (_cardGlass != null)
        {
            _cardGlass.Fade = 1;
            _cardGlass.RenderTransform = CardShown;
        }
    }

    private void PlayClose()
    {
        EnsureTransitions();
        SetTiming(CloseDuration, CloseDuration, CloseEase);
        if (_backdropLayer != null) _backdropLayer.Opacity = 0;
        if (_card != null)
        {
            _card.IsHitTestVisible = false;
            _card.Opacity = 0;
            _card.RenderTransform = CardHidden;
            ReleaseFocusFromCard();
        }
        if (_cardGlass != null)
        {
            _cardGlass.Fade = 0;
            _cardGlass.RenderTransform = CardHidden;
        }
    }

    /// <summary>
    /// The tunnel handler stops KeyDown while the close plays, but key gestures still run on a
    /// handled event: a text field's Enter binding fired again mid-close (10-08 — Create made
    /// a playlist twice). With nothing inside the card focused they have no target left.
    /// </summary>
    private void ReleaseFocusFromCard()
    {
        if (_card is null || TopLevel.GetTopLevel(this)?.FocusManager is not { } focus) return;
        if (focus.GetFocusedElement() is Visual focused && (ReferenceEquals(focused, _card) || _card.IsVisualAncestorOf(focused)))
            focus.Focus(null); // Avalonia 12: Focus(null) clears (ClearFocus was removed)
    }

    private void EnsureTransitions()
    {
        if (_backdropFade != null) return;
        _backdropFade = new DoubleTransition { Property = OpacityProperty };
        _cardFade = new DoubleTransition { Property = OpacityProperty };
        _cardMove = new TransformOperationsTransition { Property = RenderTransformProperty };
        _glassFade = new DoubleTransition { Property = GlassPanel.FadeProperty };
        _glassMove = new TransformOperationsTransition { Property = RenderTransformProperty };
        if (_backdropLayer != null) _backdropLayer.Transitions = new Transitions { _backdropFade };
        if (_card != null) _card.Transitions = new Transitions { _cardFade, _cardMove };
        if (_cardGlass != null) _cardGlass.Transitions = new Transitions { _glassFade, _glassMove };
    }

    /// <summary>Retimes the transitions in place. Duration/Easing are read when a value
    /// changes, so this steers the next move without swapping the Transitions collection —
    /// swapping it mid-flight would snap a reversing card to its target first.</summary>
    private void SetTiming(TimeSpan fade, TimeSpan move, Easing easing)
    {
        if (_backdropFade != null) { _backdropFade.Duration = fade; _backdropFade.Easing = easing; }
        if (_cardFade != null) { _cardFade.Duration = fade; _cardFade.Easing = easing; }
        if (_cardMove != null) { _cardMove.Duration = move; _cardMove.Easing = easing; }
        // The glass moves and fades exactly with the card it paints.
        if (_glassFade != null) { _glassFade.Duration = fade; _glassFade.Easing = easing; }
        if (_glassMove != null) { _glassMove.Duration = move; _glassMove.Easing = easing; }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_allowClose || e.Cancel || sender is not Window window) return;
        // Never hold up shutdown or an owner going away; nothing to animate without a card.
        if (e.CloseReason is WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown
                or WindowCloseReason.OwnerWindowClosing
            || _card is null)
            return;

        e.Cancel = true;
        if (_closeAnimating) return; // already on its way out: this request rides along
        _closeAnimating = true;
        PlayClose();
        _ = CloseAfterAnimationAsync(window);
    }

    /// <summary>The real close, once the reverse animation has played. Task.Delay (resumed
    /// on the UI thread) as RemoveFromLibraryDialog does, rather than a DispatcherTimer.</summary>
    private async Task CloseAfterAnimationAsync(Window window)
    {
        await Task.Delay(CloseDuration + TimeSpan.FromMilliseconds(10));
        if (_closed) return;
        _allowClose = true;
        window.Close();
        // Closed can arrive after Close() returns (it is raised by the platform window), but a
        // close that went ahead has already hidden the window; only a vetoed one is visible.
        if (_closed || !window.IsVisible) return;
        // Another Closing handler vetoed the real close: come back rather than leave an
        // invisible window up.
        _allowClose = false;
        _closeAnimating = false;
        PlayOpen();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _closed = true;
        Unhook();
        ReleaseBackdrop();
    }

    private void ReleaseBackdrop()
    {
        if (_backdrop != null) _backdrop.Source = null;
        _backdropBitmap?.Dispose();
        _backdropBitmap = null;
        UpdateGlassCard();
    }

    /// <summary>
    /// Glass card or solid card (GitHub #234, see <see cref="WantsGlassCard"/>): with glass the
    /// fill is hidden and the GlassPanel paints card, tint and shadow; without it the GlassPanel
    /// is hidden and nothing about the card differs from before. Re-run when Liquid Glass or the
    /// snapshot changes.
    /// </summary>
    private void UpdateGlassCard()
    {
        if (_cardGlass is null) return;
        var glass = WantsGlassCard(AppGlass.IsActive, _backdropBitmap != null);
        if (glass)
        {
            var opacity = this.TryFindResource("GlassMenuTintOpacity", ActualThemeVariant, out var value) && value is double d ? d : 0.4;
            _cardGlass.GlassTintOpacity = GlassTintOpacityFor(opacity);
        }
        _cardGlass.IsGlassActive = glass;
        _cardGlass.IsVisible = glass;
        if (_cardFill != null) _cardFill.IsVisible = !glass;
    }

    /// <summary>
    /// Lays the snapshot over the owner's client area. The placement is in window DIPs; this
    /// host sits under the window's Interface Size scale (GitHub #145), so it is divided by
    /// it — at 150% an unscaled owner-sized image would be drawn 1.5× too large and offset.
    /// </summary>
    internal void PlaceBackdrop(Rect placement)
    {
        _backdropPlacement = placement;
        PlaceBackdrop();
    }

    private void PlaceBackdrop()
    {
        if (_backdrop is null || _backdropPlacement is not { } r) return;
        var f = _window is { } w ? UiScale.GetApplied(w) : 1.0;
        if (!(f > 0)) f = 1.0;
        _backdrop.Margin = new Thickness(r.X / f, r.Y / f, 0, 0);
        _backdrop.Width = r.Width / f;
        _backdrop.Height = r.Height / f;
    }

    /// <summary>
    /// Blurred copy of the owner window (BackdropSnapshot), laid exactly over where the
    /// owner sits.
    /// </summary>
    private async Task CaptureBackdropAsync(Window window)
    {
        if (!BlurBackdrop || !BackdropSnapshot.IsBlurEnabled || window.Owner is not TopLevel owner) return;
        var generation = ++_backdropGeneration;
        // The menu that opened this dialog is still up (its item runs before it closes, and
        // the close fades): in the main window it sits in the owner's own popup layer, which
        // the snapshot holds, so it stayed in the blur for the dialog's whole life (12-01 b).
        if (HasClosingMenu(owner))
        {
            await WhileClosingMenuAsync(owner);
            if (generation != _backdropGeneration || _closed) return;
        }
        var bitmap = await (CaptureOwnerForTests ?? CaptureOwner)(owner);
        if (bitmap is null) return;
        // Closed or closing meanwhile (the host may have left the window: PointToScreen below
        // would throw), or a newer capture (a refresh) already started: this one is stale.
        if (_closed || _backdrop is null || generation != _backdropGeneration
            || (_closeAnimating && _backdropBitmap != null) || TopLevel.GetTopLevel(this) is null)
        {
            bitmap.Dispose();
            return;
        }

        // Where the owner's client area sits inside this window. The overlay can extend
        // over the owner's title bar (DialogHelper.SizeToOwner on Windows) or a maximized
        // window's working area, so the offset is measured, not assumed to be zero.
        var size = owner.ClientSize;
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;
        var ownerOrigin = owner.PointToScreen(new Point(0, 0));
        var hostOrigin = this.PointToScreen(new Point(0, 0));
        PlaceBackdrop(new Rect(
            (ownerOrigin.X - hostOrigin.X) / scaling,
            (ownerOrigin.Y - hostOrigin.Y) / scaling, size.Width, size.Height));

        ShowBackdrop(bitmap);
    }

    /// <summary>Longest the snapshot waits for the owner's menus to finish closing.</summary>
    internal static readonly TimeSpan MenuCloseWaitLimit = TimeSpan.FromMilliseconds(400);

    /// <summary>A menu (a light-dismiss pop-up, or a submenu) is in <paramref name="owner"/>'s
    /// own popup layer: open, or playing its close. Pop-ups that stay open on purpose (the
    /// island's volume pill) are part of the page and are not waited for.</summary>
    internal static bool HasClosingMenu(TopLevel owner)
    {
        // Window ▸ Panel ▸ VisualLayerManager ▸ popup layer ▸ OverlayPopupHost: a few levels down,
        // so a shallow walk finds the hosts without visiting the page.
        var level = new List<Visual> { owner };
        for (var depth = 0; depth < 5 && level.Count > 0; depth++)
        {
            var next = new List<Visual>();
            foreach (var visual in level)
            foreach (var child in visual.GetVisualChildren())
            {
                if (child is OverlayPopupHost { Content: StyledElement { Parent: Popup popup } }
                    && (popup.IsLightDismissEnabled || popup.TemplatedParent is MenuItem))
                    return true;
                next.Add(child);
            }
            level = next;
        }
        return false;
    }

    private static async Task WhileClosingMenuAsync(TopLevel owner)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (HasClosingMenu(owner) && clock.Elapsed < MenuCloseWaitLimit)
            await Task.Delay(16);
        // One frame more: the layer the menu left is drawn without it before the snapshot.
        await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Render);
    }

    private static Task<WriteableBitmap?> CaptureOwner(TopLevel owner) =>
        BackdropSnapshot.CaptureBlurredAsync(owner, owner, "PillDialog.Backdrop");

    /// <summary>Tests: stands in for the owner snapshot (the headless renderer cannot take one).</summary>
    internal static Func<TopLevel, Task<WriteableBitmap?>>? CaptureOwnerForTests { get; set; }

    /// <summary>Shows <paramref name="bitmap"/> as the blurred owner (the host owns it from
    /// here) and re-decides the glass card. Internal for tests: the headless test renderer
    /// cannot take the snapshot itself.</summary>
    internal void ShowBackdrop(Bitmap bitmap)
    {
        // Swap, then free the old one a frame later: the last frame drawn may still use it.
        var old = _backdropBitmap;
        _backdropBitmap = bitmap;
        if (_backdrop != null) _backdrop.Source = bitmap;
        UpdateGlassCard();
        if (old != null) Dispatcher.UIThread.Post(old.Dispose, DispatcherPriority.Background);
    }
}
