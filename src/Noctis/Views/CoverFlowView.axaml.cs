using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.ViewModels;

namespace Noctis.Views;

public partial class CoverFlowView : UserControl
{
    /// <summary>Below this width the now-playing column no longer fits beside the pile
    /// and drops underneath it, centred.</summary>
    internal const double SideBySideMinWidth = 1040;

    /// <summary>Opacity of the blurred cover behind the carousel (the dark wash sits on top).</summary>
    private const double BackgroundArtOpacity = 0.55;

    private bool? _isStacked;

    // ── Carousel ───────────────────────────────────────────────────────────────
    // Slot order −7..+7; each card owns one TransformGroup [Rotate3D, Scale, Translate]
    // whose values SetPose writes. Built once; a skip only changes the numbers.
    private readonly CoverFlowCard[] _slots = new CoverFlowCard[2 * CoverFlowCarouselGeometry.SideSlots + 1];
    private readonly (Rotate3DTransform Rotate, ScaleTransform Scale, TranslateTransform Move)[] _transforms =
        new (Rotate3DTransform, ScaleTransform, TranslateTransform)[2 * CoverFlowCarouselGeometry.SideSlots + 1];

    // Cascade: slots −3..+3 (index = slot + 3); each card's RotateTransform is written by
    // SetCascadePose along with its Canvas position, size, wash and opacity.
    private readonly Border[] _cascadeCards = new Border[2 * CoverFlowCascadeGeometry.SideSlots + 1];
    private readonly Border[] _cascadeWashes = new Border[2 * CoverFlowCascadeGeometry.SideSlots + 1];
    private readonly RotateTransform[] _cascadeRotates = new RotateTransform[2 * CoverFlowCascadeGeometry.SideSlots + 1];

    private CoverFlowViewModel? _vm;
    /// <summary>Slots the cards still have to travel at the slide's start (fractional when a
    /// new step lands mid-slide and carries the rest of the old one).</summary>
    private double _slideStep;
    /// <summary>Share of <see cref="_slideStep"/> not yet travelled (1 → 0 over a slide).</summary>
    private double _slideRemaining;
    private double _slideSeconds = CoverFlowCarouselGeometry.SlideDuration.TotalSeconds;
    private long _slideStartTicks;
    private bool _frameQueued;
    private bool _backgroundOnA;

    /// <summary>True while the cards are sliding after a skip or a browse step.</summary>
    internal bool IsSliding { get; private set; }

    // ── Browsing input (GitHub #152) ───────────────────────────────────────────
    /// <summary>Wheel delta not yet turned into a card step: one notch (1.0) is one card,
    /// high-resolution wheels and trackpads add up fractions until they make one.</summary>
    private double _wheelRemainder;
    private long _lastWheelTicks;
    /// <summary>A wheel pause longer than this drops a leftover fraction.</summary>
    private const double WheelRestSeconds = 0.4;

    /// <summary>Horizontal travel that moves the row one card while dragging: the spacing
    /// between two side cards.</summary>
    internal static readonly double DragStepPixels =
        CoverFlowCarouselGeometry.XAt(2) - CoverFlowCarouselGeometry.XAt(1);
    /// <summary>Pointer travel below which a press-release is a click, not a drag.</summary>
    private const double ClickSlop = 6;
    private Point? _pressPoint;
    private double _dragLastX;
    private double _dragRemainder;
    private bool _dragged;
    /// <summary>The slot of the card the press landed on (null: between cards).</summary>
    private int? _pressedSlot;
    /// <summary>The layer the press started in (the carousel host, the pile or the collage).</summary>
    private Control? _pressHost;

    // ── Layout switch (Carousel / Cascade / Collage / empty) ────────────────────
    // The four arrangements are sibling layers; the code-behind owns their visibility
    // (no IsVisible bindings) so a switch can keep both old and new alive while it morphs
    // them (CoverFlowLayoutMorph). Index = LayerCollage..LayerEmpty.
    internal const int LayerCollage = 0, LayerCarousel = 1, LayerCascade = 2, LayerEmpty = 3;
    private readonly Control[] _layers;
    private readonly MatrixTransform[] _layerTransforms = new MatrixTransform[4];
    private readonly LayerPose[] _layerPose = new LayerPose[4];
    private readonly LayerPose[] _morphFrom = new LayerPose[4];
    private readonly LayerPose[] _morphTo = new LayerPose[4];
    private readonly bool[] _morphing = new bool[4];
    private int _layoutTarget = -1;
    private long _morphStartTicks;
    private bool _morphFrameQueued;

    /// <summary>True while a layout switch is animating.</summary>
    internal bool IsMorphing { get; private set; }

    /// <summary>The layer the page is showing or switching to (-1 before a view model arrives).</summary>
    internal int LayoutTarget => _layoutTarget;

    public CoverFlowView()
    {
        InitializeComponent();
        BuildCarousel();
        BuildCascade();
        _layers = new Control[] { CollageViewbox, CarouselHost, StageGrid, EmptyState };
        for (var i = 0; i < _layers.Length; i++)
        {
            _layerTransforms[i] = new MatrixTransform();
            _layers[i].RenderTransformOrigin = RelativePoint.TopLeft;
            _layerPose[i] = LayerPose.Rest;
        }
        DataContextChanged += OnDataContextChanged;
        ActualThemeVariantChanged += OnThemeVariantChanged;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ApplyThemeBlur();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        // Land the slide: no frame will come while we are off-screen.
        if (IsSliding) FinishSlide();
        if (IsMorphing) FinishLayoutMorph();
    }

    private void BuildCarousel()
    {
        CoverFlowCard[] ordered =
        {
            SlotPrev7, SlotPrev6, SlotPrev5, SlotPrev4, SlotPrev3, SlotPrev2, SlotPrev1,
            CenterCard,
            SlotNext1, SlotNext2, SlotNext3, SlotNext4, SlotNext5, SlotNext6, SlotNext7,
        };
        Array.Copy(ordered, _slots, ordered.Length);

        for (var i = 0; i < _slots.Length; i++)
        {
            var rotate = new Rotate3DTransform { Depth = CoverFlowCarouselGeometry.Depth };
            var scale = new ScaleTransform();
            var move = new TranslateTransform();
            _transforms[i] = (rotate, scale, move);
            var group = new TransformGroup();
            group.Children.Add(rotate);
            group.Children.Add(scale);
            group.Children.Add(move);
            _slots[i].RenderTransform = group;
            _slots[i].TitleClicked += OnCardTitleClicked;
            SetPose(i, SlotOf(i));
        }

        // One input rule in every layout (12-17): wheel, drag and a click on a side cover
        // browse, a click on the centred cover plays it. The carousel and the pile take the
        // press as it bubbles (their title / artist links are Buttons that handle their own);
        // the collage takes it on the way down, before its tiles (Buttons) can, so a drag may
        // start on a tile and a tile click is judged like a card click.
        CarouselHost.PointerPressed += OnCarouselPressed;
        PileViewbox.PointerPressed += OnCarouselPressed;
        CollageViewbox.AddHandler(PointerPressedEvent, OnCarouselPressed, RoutingStrategies.Tunnel);
        foreach (var host in new Control[] { CarouselHost, PileViewbox, CollageViewbox })
        {
            host.PointerWheelChanged += OnCarouselWheel;
            host.PointerMoved += OnCarouselMoved;
            host.PointerReleased += OnCarouselReleased;
            host.PointerCaptureLost += (_, _) => _pressPoint = null;
        }
        // Keyboard Enter / Space on a focused collage tile.
        CollageViewbox.AddHandler(Button.ClickEvent, OnCollageTileClick);
    }

    private static int SlotOf(int index) => index - CoverFlowCarouselGeometry.SideSlots;

    private void BuildCascade()
    {
        _cascadeCards[0] = CascadeSlotM3; _cascadeWashes[0] = CascadeWashM3;
        _cascadeCards[1] = CascadeSlotM2; _cascadeWashes[1] = CascadeWashM2;
        _cascadeCards[2] = CascadeSlotM1; _cascadeWashes[2] = CascadeWashM1;
        _cascadeCards[3] = CascadeCenterCover; _cascadeWashes[3] = CascadeWash0;
        _cascadeCards[4] = CascadeSlotP1; _cascadeWashes[4] = CascadeWashP1;
        _cascadeCards[5] = CascadeSlotP2; _cascadeWashes[5] = CascadeWashP2;
        _cascadeCards[6] = CascadeSlotP3; _cascadeWashes[6] = CascadeWashP3;
        for (var i = 0; i < _cascadeCards.Length; i++)
        {
            _cascadeRotates[i] = new RotateTransform();
            _cascadeCards[i].RenderTransformOrigin = RelativePoint.Center;
            _cascadeCards[i].RenderTransform = _cascadeRotates[i];
            SetCascadePose(i, CascadeSlotOf(i));
        }
    }

    private static int CascadeSlotOf(int index) => index - CoverFlowCascadeGeometry.SideSlots;

    private void SetCascadePose(int index, double slot)
    {
        var pose = CoverFlowCascadeGeometry.At(slot);
        var card = _cascadeCards[index];
        Canvas.SetLeft(card, pose.Left);
        Canvas.SetTop(card, pose.Top);
        card.Width = pose.Size;
        card.Height = pose.Size;
        card.Opacity = pose.Opacity;
        card.ZIndex = CoverFlowCascadeGeometry.ZIndexAt(slot);
        _cascadeRotates[index].Angle = pose.Angle;
        _cascadeWashes[index].Opacity = pose.Dim;
    }

    /// <summary>Current signed slot of the Cascade card in slot <paramref name="slot"/>,
    /// read back off its canvas position (tests; fractional mid-slide).</summary>
    internal double CascadePositionOf(int slot)
    {
        var card = _cascadeCards[slot + CoverFlowCascadeGeometry.SideSlots];
        var left = Canvas.GetLeft(card);
        var top = Canvas.GetTop(card);
        // Nearest point on the piecewise path by sampling: the path is not monotone in
        // either axis, so search the whole range.
        double best = 0, bestD = double.MaxValue;
        for (var s = -(double)CoverFlowCascadeGeometry.ExitSlot; s <= CoverFlowCascadeGeometry.ExitSlot; s += 0.005)
        {
            var p = CoverFlowCascadeGeometry.At(s);
            var d = (p.Left - left) * (p.Left - left) + (p.Top - top) * (p.Top - top);
            if (d < bestD) { bestD = d; best = s; }
        }
        return best;
    }

    /// <summary>Current signed position of the card in slot <paramref name="slot"/>
    /// (−7..+7), read back off its transform — mid-slide it is fractional.</summary>
    internal double PositionOf(int slot)
    {
        var i = slot + CoverFlowCarouselGeometry.SideSlots;
        var pose = _transforms[i];
        // X is monotone in |position| on each side, so invert it by search on the keyframes.
        var x = pose.Move.X;
        var sign = x < 0 ? -1 : 1;
        var ax = Math.Abs(x);
        double lo = 0, hi = CoverFlowCarouselGeometry.ExitSlot;
        for (var k = 0; k < 40; k++)
        {
            var mid = (lo + hi) / 2;
            if (Math.Abs(CoverFlowCarouselGeometry.At(mid).X) < ax) lo = mid; else hi = mid;
        }
        return sign * (lo + hi) / 2;
    }

    private void SetPose(int index, double position)
    {
        var pose = CoverFlowCarouselGeometry.At(position);
        var (rotate, scale, move) = _transforms[index];
        rotate.AngleY = pose.AngleY;
        scale.ScaleX = pose.Scale;
        scale.ScaleY = pose.Scale;
        move.X = pose.X;
        var card = _slots[index];
        card.Opacity = pose.Opacity;
        card.ZIndex = CoverFlowCarouselGeometry.ZIndexAt(position);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm != null)
        {
            _vm.CarouselShifted -= OnCarouselShifted;
            _vm.PropertyChanged -= OnViewModelPropertyChanged;
            _vm.FocusedSlot.PropertyChanged -= OnFocusedSlotChanged;
        }
        _vm = DataContext as CoverFlowViewModel;
        if (_vm != null)
        {
            _vm.CarouselShifted += OnCarouselShifted;
            _vm.PropertyChanged += OnViewModelPropertyChanged;
            _vm.FocusedSlot.PropertyChanged += OnFocusedSlotChanged;
            UpdateCenterTitleTip();
            CrossfadeBackground(_vm.FocusedSlot.ArtworkPath);
            // A new page (or view model) shows its layout at once; only switches animate.
            _layoutTarget = TargetLayerOf(_vm);
            FinishLayoutMorph();
        }
    }

    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            // Layout, HasQueue and Source all notify these; the first one already carries the
            // final state and the rest find the target unchanged.
            case nameof(CoverFlowViewModel.ShowCollage):
            case nameof(CoverFlowViewModel.ShowCarousel):
            case nameof(CoverFlowViewModel.ShowCascade):
            case nameof(CoverFlowViewModel.ShowEmptyState):
                if (_vm != null) SwitchLayout(TargetLayerOf(_vm));
                break;
        }
    }

    private static int TargetLayerOf(CoverFlowViewModel vm) =>
        vm.ShowCollage ? LayerCollage
        : vm.ShowCarousel ? LayerCarousel
        : vm.ShowCascade ? LayerCascade
        : LayerEmpty;

    // ── Layout switch ──────────────────────────────────────────────────────────

    /// <summary>Morph from whatever is on screen (mid-switch included) to layer
    /// <paramref name="target"/>. Every layer starts from its current pose, so a switch
    /// that interrupts another carries on smoothly instead of jumping or stacking.</summary>
    internal void SwitchLayout(int target)
    {
        if (target == _layoutTarget) return;
        var hadTarget = _layoutTarget >= 0;
        _layoutTarget = target;
        if (!hadTarget || TopLevel.GetTopLevel(this) is null || !IsEffectivelyVisible)
        {
            FinishLayoutMorph();
            return;
        }

        // The incoming layer joins invisible so it can be laid out and measured.
        var incoming = _layers[target];
        var joining = !incoming.IsVisible;
        if (joining)
        {
            _layerPose[target] = LayerPose.Rest with { Opacity = 0 };
            ApplyLayerPose(target);
            incoming.IsVisible = true;
        }
        UpdateLayout();

        var heroIn = HeroRectInParent(target);

        // The outgoing layer the eye is on: the most opaque one still showing.
        var primary = -1;
        for (var i = 0; i < _layers.Length; i++)
            if (i != target && _layers[i].IsVisible
                && (primary < 0 || _layerPose[i].Opacity > _layerPose[primary].Opacity))
                primary = i;

        for (var i = 0; i < _layers.Length; i++)
        {
            _morphing[i] = _layers[i].IsVisible;
            if (!_morphing[i]) continue;
            _morphFrom[i] = _layerPose[i];
            var offset = (Vector)_layers[i].Bounds.Position;
            if (i == target)
            {
                if (joining)
                {
                    // Start with our cover exactly where the outgoing cover is on screen now.
                    var heroOut = primary >= 0 ? HeroRectOnScreen(primary) : null;
                    _morphFrom[i] = heroIn is { } hi && heroOut is { } ho
                        ? CoverFlowLayoutMorph.Map(hi.Translate(-offset), ho.Translate(-offset), 0)
                        : CoverFlowLayoutMorph.ScaleAbout(_layers[i].Bounds.Size, CoverFlowLayoutMorph.FallbackScale, 0);
                }
                _morphTo[i] = LayerPose.Rest;
            }
            else
            {
                // Carry our cover onto the incoming layout's cover while fading out; with
                // no shared cover, just fade where we are.
                var heroOld = HeroRectInParent(i);
                _morphTo[i] = heroOld is { } ro && heroIn is { } ri
                    ? CoverFlowLayoutMorph.Map(ro.Translate(-offset), ri.Translate(-offset), 0)
                    : _layerPose[i] with { Opacity = 0 };
            }
        }

        // Incoming on top so it covers the outgoing layer before that one fades away.
        for (var i = 0; i < _layers.Length; i++)
            _layers[i].ZIndex = i == target ? 1 : 0;
        // Only the destination takes clicks and wheel.
        CarouselHost.IsHitTestVisible = target == LayerCarousel;
        StageGrid.IsHitTestVisible = target == LayerCascade;
        CollageViewbox.IsHitTestVisible = target == LayerCollage;

        _morphStartTicks = Stopwatch.GetTimestamp();
        IsMorphing = true;
        ApplyMorphFrame(0);
        QueueMorphFrame();
    }

    private void QueueMorphFrame()
    {
        if (_morphFrameQueued) return;
        if (TopLevel.GetTopLevel(this) is not { } top) { FinishLayoutMorph(); return; }
        _morphFrameQueued = true;
        top.RequestAnimationFrame(OnMorphFrame);
    }

    private void OnMorphFrame(TimeSpan _)
    {
        _morphFrameQueued = false;
        if (!IsMorphing) return;
        var elapsed = (Stopwatch.GetTimestamp() - _morphStartTicks) / (double)Stopwatch.Frequency;
        var t = elapsed / CoverFlowLayoutMorph.Duration.TotalSeconds;
        if (t >= 1)
        {
            FinishLayoutMorph();
            return;
        }
        ApplyMorphFrame(t);
        QueueMorphFrame();
    }

    /// <summary>Advance the layout switch to linear progress <paramref name="t"/> (0..1).
    /// Internal so tests can step it.</summary>
    internal void ApplyMorphFrame(double t)
    {
        for (var i = 0; i < _layers.Length; i++)
        {
            if (!_morphing[i]) continue;
            _layerPose[i] = CoverFlowLayoutMorph.Interpolate(_morphFrom[i], _morphTo[i], t);
            ApplyLayerPose(i);
        }
    }

    /// <summary>Land the switch: only the target layer visible, untransformed, opaque.</summary>
    internal void FinishLayoutMorph()
    {
        IsMorphing = false;
        if (_layoutTarget < 0) return;
        for (var i = 0; i < _layers.Length; i++)
        {
            _morphing[i] = false;
            _layerPose[i] = LayerPose.Rest;
            ApplyLayerPose(i);
            _layers[i].ZIndex = 0;
            _layers[i].IsVisible = i == _layoutTarget;
        }
        CarouselHost.IsHitTestVisible = true;
        StageGrid.IsHitTestVisible = true;
        CollageViewbox.IsHitTestVisible = true;
    }

    private void ApplyLayerPose(int i)
    {
        var pose = _layerPose[i];
        var layer = _layers[i];
        layer.Opacity = pose.Opacity;
        if (pose.HasTransform)
        {
            _layerTransforms[i].Matrix = pose.Matrix;
            if (!ReferenceEquals(layer.RenderTransform, _layerTransforms[i]))
                layer.RenderTransform = _layerTransforms[i];
        }
        else if (layer.RenderTransform != null)
        {
            layer.RenderTransform = null;
        }
    }

    /// <summary>The layer's playing cover in the layers' shared parent, as laid out (the
    /// layer's own morph transform excluded); null when the layer shows none.</summary>
    private Rect? HeroRectInParent(int layer)
    {
        Visual? hero = layer switch
        {
            LayerCollage => CollageCenterCover,
            LayerCarousel => CenterCard.FindControl<Panel>("ArtworkPanel") ?? (Visual)CenterCard,
            LayerCascade => CascadeCenterCover,
            _ => null,
        };
        var host = _layers[layer];
        if (hero is null || !hero.IsEffectivelyVisible || hero.Bounds.Width < 1) return null;
        if (hero.TransformToVisual(host) is not { } m) return null;
        var local = new Rect(hero.Bounds.Size).TransformToAABB(m);
        if (local.Width < 1) return null;
        return local.Translate((Vector)host.Bounds.Position);
    }

    /// <summary>Where the layer's playing cover is on screen right now (morph transform included).</summary>
    private Rect? HeroRectOnScreen(int layer)
    {
        if (HeroRectInParent(layer) is not { } r) return null;
        var offset = (Vector)_layers[layer].Bounds.Position;
        return _layerPose[layer].Apply(r.Translate(-offset)).Translate(offset);
    }

    // ── Slide ──────────────────────────────────────────────────────────────────

    /// <summary>The row moved <paramref name="step"/> slots: every card's content already
    /// swapped by binding, so start each card at the pose of the slot it CAME from and
    /// ease it into its own — the carousel row and the Cascade path both, from one loop
    /// (only one is visible). Step 0 (a track from outside the row) just snaps.</summary>
    internal void OnCarouselShifted(object? sender, int step)
    {
        if (step == 0 || TopLevel.GetTopLevel(this) is null)
        {
            FinishSlide();
            return;
        }

        // A step landing mid-slide (a fast wheel spin, a drag) carries on from where the
        // cards are drawn now instead of jumping them back to a whole slot.
        var carried = IsSliding ? _slideStep * _slideRemaining : 0;
        _slideStep = step + carried;
        _slideSeconds = CoverFlowCarouselGeometry.SlideDurationFor(step).TotalSeconds;
        _slideStartTicks = Stopwatch.GetTimestamp();
        IsSliding = true;
        ApplySlideFrame(0);
        QueueFrame();
    }

    private void QueueFrame()
    {
        if (_frameQueued) return;
        if (TopLevel.GetTopLevel(this) is not { } top) { FinishSlide(); return; }
        _frameQueued = true;
        top.RequestAnimationFrame(OnFrame);
    }

    private void OnFrame(TimeSpan _)
    {
        _frameQueued = false;
        if (!IsSliding) return;
        var elapsed = (Stopwatch.GetTimestamp() - _slideStartTicks) / (double)Stopwatch.Frequency;
        var t = elapsed / _slideSeconds;
        if (t >= 1)
        {
            FinishSlide();
            return;
        }
        ApplySlideFrame(CoverFlowCarouselGeometry.Ease(t));
        QueueFrame();
    }

    /// <summary>Advance the slide to eased progress <paramref name="eased"/> (0 = every card
    /// still at the slot it came from, 1 = home). Internal so tests can step it.</summary>
    internal void ApplySlideFrame(double eased)
    {
        var remaining = 1 - eased;
        _slideRemaining = remaining;
        for (var i = 0; i < _slots.Length; i++)
            SetPose(i, SlotOf(i) + _slideStep * remaining);
        for (var i = 0; i < _cascadeCards.Length; i++)
            SetCascadePose(i, CascadeSlotOf(i) + _slideStep * remaining);
    }

    internal void FinishSlide()
    {
        IsSliding = false;
        _slideStep = 0;
        _slideRemaining = 0;
        for (var i = 0; i < _slots.Length; i++)
            SetPose(i, SlotOf(i));
        for (var i = 0; i < _cascadeCards.Length; i++)
            SetCascadePose(i, CascadeSlotOf(i));
    }

    // ── Input ──────────────────────────────────────────────────────────────────

    /// <summary>The wheel browses the row, one card per notch, and never changes the track
    /// (GitHub #152). It used to play the next / previous track per wheel EVENT, gated on
    /// <see cref="IsSliding"/> — but the slide only starts once the posted queue refresh
    /// runs, so a notch a mouse reports as several events (high-resolution and free-spin
    /// wheels) got past the gate and skipped two tracks. Deltas now add up and every whole
    /// unit is one card.</summary>
    internal void OnCarouselWheel(object? sender, PointerWheelEventArgs e)
    {
        var delta = Math.Abs(e.Delta.X) > Math.Abs(e.Delta.Y) ? e.Delta.X : e.Delta.Y;
        if (delta == 0 || _vm == null) return;
        e.Handled = true;
        var now = Stopwatch.GetTimestamp();
        if ((now - _lastWheelTicks) / (double)Stopwatch.Frequency > WheelRestSeconds
            || Math.Sign(delta) != Math.Sign(_wheelRemainder))
            _wheelRemainder = 0;
        _lastWheelTicks = now;
        _wheelRemainder += delta;
        var notches = (int)Math.Truncate(_wheelRemainder);
        if (notches == 0) return;
        _wheelRemainder -= notches;
        // Wheel down / trackpad swipe left (negative) moves toward up next; up / right back.
        _vm.BrowseBy(-notches);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || _vm is not { HasItems: true } || e.KeyModifiers != KeyModifiers.None) return;
        switch (e.Key)
        {
            case Key.Right:
                _vm.BrowseBy(1);
                e.Handled = true;
                break;
            case Key.Left:
                _vm.BrowseBy(-1);
                e.Handled = true;
                break;
            case Key.Enter or Key.Space when _vm.FocusedSlot.HasItem:
                _vm.PlayFocusedCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Escape or Key.Home when _vm.IsBrowsing:
                _vm.ReturnToPlayingCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    // A press on a layer starts a drag; a release that barely moved is a click on the card
    // under it. The carousel's title / artist links are Buttons and handle their own press,
    // so they never get here (see OnCardTitleClicked).
    private void OnCarouselPressed(object? sender, PointerPressedEventArgs e)
    {
        Focus();
        if (_vm == null || sender is not Control host || !e.GetCurrentPoint(host).Properties.IsLeftButtonPressed) return;
        var p = e.GetPosition(host);
        _pressHost = host;
        _pressPoint = p;
        _dragLastX = p.X;
        _dragRemainder = 0;
        _dragged = false;
        _pressedSlot = SlotAt(e.Source as Visual, host);
        e.Pointer.Capture(host);
        // The collage sees the press first (tunnel): its tiles must not turn it into a Click.
        if (ReferenceEquals(host, CollageViewbox)) e.Handled = true;
    }

    /// <summary>The signed slot of the card (carousel card, pile card, collage tile) that
    /// <paramref name="source"/> is part of; null between cards.</summary>
    internal int? SlotAt(Visual? source, Visual host)
    {
        for (var v = source; v != null && !ReferenceEquals(v, host); v = v.GetVisualParent())
        {
            switch (v)
            {
                case CoverFlowCard card when Array.IndexOf(_slots, card) is var i and >= 0:
                    return SlotOf(i);
                case Border border when Array.IndexOf(_cascadeCards, border) is var j and >= 0:
                    return CascadeSlotOf(j);
                case Border border when ReferenceEquals(border, CollageCenterCover):
                    return 0;
                case Button { Tag: string tag } tile when tile.Classes.Contains("collage-tile") && int.TryParse(tag, out var n):
                    return n;
            }
        }
        return null;
    }

    private void OnCarouselMoved(object? sender, PointerEventArgs e)
    {
        if (_pressPoint is not { } start || _vm == null || _pressHost == null) return;
        var p = e.GetPosition(_pressHost);
        if (!_dragged && Math.Abs(p.X - start.X) < ClickSlop) return;
        _dragged = true;
        _dragRemainder += p.X - _dragLastX;
        _dragLastX = p.X;
        while (Math.Abs(_dragRemainder) >= DragStepPixels)
        {
            var dir = Math.Sign(_dragRemainder);
            _dragRemainder -= dir * DragStepPixels;
            // Drag left pulls the up-next cards in, like a touch list.
            if (!_vm.BrowseBy(-dir)) { _dragRemainder = 0; break; }
        }
    }

    private void OnCarouselReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_pressPoint == null) return;
        _pressPoint = null;
        _pressHost = null;
        e.Pointer.Capture(null);
        var slot = _pressedSlot;
        _pressedSlot = null;
        if (_dragged || slot is not { } s) return;
        OnSlotClicked(s);
    }

    /// <summary>A click anywhere on a carousel card (GitHub #152).</summary>
    internal void OnCardClicked(CoverFlowCard card)
    {
        var index = Array.IndexOf(_slots, card);
        if (index >= 0) OnSlotClicked(SlotOf(index));
    }

    /// <summary>The one rule of every layout (12-17): a side cover slides to the centre
    /// without touching playback; the centred cover plays, or pauses when it is the one
    /// playing.</summary>
    internal void OnSlotClicked(int slot)
    {
        if (_vm == null) return;
        if (slot == 0) _vm.PlayFocusedCommand.Execute(null);
        else _vm.BrowseBy(slot);
    }

    /// <summary>The caption's title link. Side card → slide it to the centre (as a click on
    /// the card does); centred card → its album when it is playing, else play it.</summary>
    private void OnCardTitleClicked(object? sender, EventArgs e)
    {
        if (_vm == null || sender is not CoverFlowCard card) return;
        var slot = SlotOf(Array.IndexOf(_slots, card));
        if (slot == 0)
            _vm.ActivateFocusedCommand.Execute(null);
        else
            _vm.BrowseBy(slot);
    }

    private void OnFocusedSlotChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(CoverFlowRowSlot.IsPlaying):
            case nameof(CoverFlowRowSlot.Album):
                UpdateCenterTitleTip();
                break;
            // The backdrop is the centred cover's, browsed or playing.
            case nameof(CoverFlowRowSlot.ArtworkPath):
                CrossfadeBackground(_vm?.FocusedSlot.ArtworkPath);
                break;
        }
    }

    /// <summary>The centred title link opens the album (of an album card, or of the playing
    /// track), and plays a browsed track.</summary>
    private void UpdateCenterTitleTip() =>
        CenterCard.TitleToolTip = Localization.Loc.T(_vm?.FocusedSlot is { Album: null, IsPlaying: false, HasItem: true }
            ? "PlaybackBar.Play" : "PlaybackBar.ViewAlbumTip");

    /// <summary>A Collage tile activated from the keyboard: it slides to the centre, as a
    /// click does (mouse clicks never reach the tile: OnCarouselPressed takes them).</summary>
    private void OnCollageTileClick(object? sender, RoutedEventArgs e)
    {
        if (_vm == null || e.Source is not Button { Tag: string tag } || !int.TryParse(tag, out var offset)) return;
        e.Handled = true;
        _vm.BrowseBy(offset);
    }

    // ── Background ─────────────────────────────────────────────────────────────

    /// <summary>Point the hidden copy at the new cover and swap opacities; the Opacity
    /// transitions on both images do the crossfade.</summary>
    private void CrossfadeBackground(string? path)
    {
        var (show, hide) = _backgroundOnA ? (BackgroundArtB, BackgroundArtA) : (BackgroundArtA, BackgroundArtB);
        if (string.Equals(show.SourcePath, path, StringComparison.Ordinal) && show.Opacity > 0) return;
        if (string.Equals(hide.SourcePath, path, StringComparison.Ordinal) && hide.Opacity > 0) return;

        show.SourcePath = path;
        show.Opacity = string.IsNullOrEmpty(path) ? 0 : BackgroundArtOpacity;
        hide.Opacity = 0;
        _backgroundOnA = !_backgroundOnA;
    }

    // ── Cascade layout (unchanged) ─────────────────────────────────────────────

    /// <summary>The stage's parent Grid insets the page by these (Margin="0,24,0,12"); the
    /// pile cancels them with negative margins so its cards are cut by the real page edge.</summary>
    private const double PageInsetTop = 24, PageInsetBottom = 12;

    /// <summary>Widest share of the page the pile square may take beside the text column.</summary>
    private const double PileMaxWidthShare = 0.62;

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        ApplyStageLayout(e.NewSize.Width, e.NewSize.Height);
    }

    internal void ApplyStageLayout(double width) => ApplyStageLayout(width, double.NaN);

    /// <summary>Wide: pile left, text column right. Narrow: text under the pile.</summary>
    internal void ApplyStageLayout(double width, double height)
    {
        var stacked = width < SideBySideMinWidth;
        ApplyPileSize(width, height, stacked);

        if (stacked == _isStacked) return;
        _isStacked = stacked;

        if (stacked)
        {
            Grid.SetRow(InfoStack, 1);
            Grid.SetColumn(InfoStack, 0);
            Grid.SetRowSpan(InfoStack, 1);
            Grid.SetColumnSpan(InfoStack, 2);
            Grid.SetRowSpan(PileViewbox, 1);
            Grid.SetColumnSpan(PileViewbox, 2);
            PileViewbox.HorizontalAlignment = HorizontalAlignment.Center;
            PileViewbox.Margin = new Thickness(0, -PageInsetTop, 0, 0);
            InfoStack.HorizontalAlignment = HorizontalAlignment.Center;
            // Match CollageViewbox's bottom margin so the stacked text clears the floating playback bar.
            InfoStack.Margin = new Thickness(24, 12, 24, 140);
        }
        else
        {
            Grid.SetRow(InfoStack, 0);
            Grid.SetColumn(InfoStack, 1);
            Grid.SetRowSpan(InfoStack, 2);
            Grid.SetColumnSpan(InfoStack, 1);
            Grid.SetRowSpan(PileViewbox, 2);
            Grid.SetColumnSpan(PileViewbox, 1);
            PileViewbox.HorizontalAlignment = HorizontalAlignment.Left;
            PileViewbox.Margin = new Thickness(0, -PageInsetTop, 0, -PageInsetBottom);
            InfoStack.HorizontalAlignment = HorizontalAlignment.Left;
            InfoStack.Margin = new Thickness(48, 0, 40, 0);
        }

        var align = stacked ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        TitleMarquee.HorizontalAlignment = align;
        ArtistLink.HorizontalAlignment = align;
        AlbumLink.HorizontalAlignment = align;
    }

    /// <summary>
    /// The 1000×1000 design canvas must map onto a SQUARE so its right edge is the playing
    /// cover's right edge and its top/bottom are the page's. Beside the text the square is
    /// the full page height (insets cancelled), capped to a share of the width on very
    /// wide-and-short windows; stacked, it is whatever width allows.
    /// </summary>
    private void ApplyPileSize(double width, double height, bool stacked)
    {
        if (double.IsNaN(height) || height <= 0 || width <= 0)
        {
            PileViewbox.Width = double.NaN;
            PileViewbox.Height = double.NaN;
            return;
        }

        var fullHeight = height + PageInsetTop + PageInsetBottom;
        var side = stacked
            ? Math.Max(200, Math.Min(width - 32, height * 0.6))
            : Math.Max(200, Math.Min(fullHeight, width * PileMaxWidthShare));
        PileViewbox.Width = side;
        PileViewbox.Height = side;
        // A full-height square beside the text has the page's own edges (the page clips the
        // cards running off it), so the Viewbox's clip only cut the playing cover's shadow at
        // its right edge — and while a layout switch scales the layer it showed as a hard box
        // in mid-air. Smaller squares (stacked, or capped by width) keep their clip.
        PileViewbox.ClipToBounds = stacked || side < fullHeight - 0.5;
    }

    private void OnThemeVariantChanged(object? sender, EventArgs e)
    {
        ApplyThemeBlur();
    }

    private void ApplyThemeBlur()
    {
        var isLight = ActualThemeVariant == ThemeVariant.Light;

        foreach (var art in new[] { BackgroundArtA, BackgroundArtB })
            if (art.Effect is BlurEffect blur)
                blur.Radius = isLight ? 32 : 48;

        BackgroundOverlay.Opacity = isLight ? 0.30 : 0.45;
    }
}
