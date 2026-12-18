using System;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Noctis.Helpers;

namespace Noctis.Controls;

/// <summary>
/// A row of segments (the artist and genre pages' tabs, the Video | Picture switch) with one
/// pill behind the picked one that slides to the next pick and takes its width on the way, as a
/// segmented control does (owner 12-17: the white pill "teleported"). A segment is picked when it
/// carries the <c>selected</c> class (the tab buttons) or is a checked toggle (the switch's radio
/// buttons); the segments themselves paint no fill of their own while picked.
/// <para>
/// The pill moves only when the pick moves to another segment. It is put in place at once on the
/// first layout, for a page opened on any tab, and whenever the picked segment itself moves or
/// changes width (a resize, a language switch, a tab coming or going before it), so it never
/// slides in from nothing or drifts after a change that was not a click. A pick during a slide
/// carries on from where the pill is (the transitions start from the current value).
/// </para>
/// The pill is one small visual of the strip's own, drawn under the segments (a lower ZIndex) over
/// the strip's whole area; a slide only redraws it (no layout per frame).
/// </summary>
public class SlidingPillStrip : StackPanel
{
    /// <summary>How long a slide takes (owner: about 200 to 250 ms, ease-out, no bounce).</summary>
    internal static readonly TimeSpan SlideDuration = TimeSpan.FromMilliseconds(220);

    /// <summary>Quick start, soft landing, never past the end (y never above 1).</summary>
    internal static readonly CubicBezierEase SlideEase = new(0.2, 0.8, 0.2, 1);

    public static readonly StyledProperty<IBrush?> IndicatorBrushProperty =
        AvaloniaProperty.Register<SlidingPillStrip, IBrush?>(nameof(IndicatorBrush));

    /// <summary>The pill's left edge in the strip, animated.</summary>
    public static readonly StyledProperty<double> IndicatorXProperty =
        AvaloniaProperty.Register<SlidingPillStrip, double>(nameof(IndicatorX));

    /// <summary>The pill's width, animated.</summary>
    public static readonly StyledProperty<double> IndicatorWidthProperty =
        AvaloniaProperty.Register<SlidingPillStrip, double>(nameof(IndicatorWidth));

    static SlidingPillStrip()
    {
        OrientationProperty.OverrideDefaultValue<SlidingPillStrip>(Avalonia.Layout.Orientation.Horizontal);
    }

    public IBrush? IndicatorBrush
    {
        get => GetValue(IndicatorBrushProperty);
        set => SetValue(IndicatorBrushProperty, value);
    }

    public double IndicatorX
    {
        get => GetValue(IndicatorXProperty);
        private set => SetValue(IndicatorXProperty, value);
    }

    public double IndicatorWidth
    {
        get => GetValue(IndicatorWidthProperty);
        private set => SetValue(IndicatorWidthProperty, value);
    }

    private readonly Transitions _slide = new()
    {
        new DoubleTransition { Property = IndicatorXProperty, Duration = SlideDuration, Easing = SlideEase },
        new DoubleTransition { Property = IndicatorWidthProperty, Duration = SlideDuration, Easing = SlideEase },
    };

    /// <summary>The segment the pill was last put under (null: none yet, or the next placing snaps).</summary>
    private Control? _picked;
    /// <summary>Where the pill is headed: the picked segment's rect in the strip.</summary>
    private Rect _target;
    private bool _shown;
    /// <summary>Draws the pill. Not one of <see cref="Panel.Children"/>: the stack never lays it
    /// out, and it stays the last visual child (the panel inserts children before it).</summary>
    private readonly PillVisual _pill;

    public SlidingPillStrip()
    {
        _pill = new PillVisual(this) { ZIndex = -1, IsHitTestVisible = false };
        VisualChildren.Add(_pill);
        Transitions = _slide;
        Children.CollectionChanged += OnChildrenChanged;
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == IndicatorBrushProperty || change.Property == IndicatorXProperty || change.Property == IndicatorWidthProperty)
            _pill.InvalidateVisual();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var size = base.MeasureOverride(availableSize);
        _pill.Measure(size);
        return size;
    }

    /// <summary>The pill's rect where it is drawn now (mid-slide included); empty when none is picked.</summary>
    internal Rect IndicatorRect => _shown ? new Rect(IndicatorX, _target.Y, Math.Max(0, IndicatorWidth), _target.Height) : default;

    /// <summary>The picked segment's rect, where the pill comes to rest.</summary>
    internal Rect TargetRect => _shown ? _target : default;

    /// <summary>The picked segment: the first shown child with the <c>selected</c> class or checked.</summary>
    internal Control? PickedChild
    {
        get
        {
            foreach (var child in Children)
                if (child.IsVisible && IsPicked(child)) return child;
            return null;
        }
    }

    private static bool IsPicked(Control child)
        => child.Classes.Contains("selected") || child is ToggleButton { IsChecked: true };

    private void OnChildrenChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null)
            foreach (var old in e.OldItems)
                if (old is Control c) Unhook(c);
        if (e.NewItems != null)
            foreach (var added in e.NewItems)
                if (added is Control c) Hook(c);
        InvalidateArrange();
    }

    private void Hook(Control child)
    {
        child.Classes.CollectionChanged += OnChildClassesChanged;
        child.PropertyChanged += OnChildPropertyChanged;
    }

    private void Unhook(Control child)
    {
        child.Classes.CollectionChanged -= OnChildClassesChanged;
        child.PropertyChanged -= OnChildPropertyChanged;
    }

    private void OnChildClassesChanged(object? sender, NotifyCollectionChangedEventArgs e) => InvalidateArrange();

    private void OnChildPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ToggleButton.IsCheckedProperty) InvalidateArrange();
    }

    /// <summary>Another artist in the same page, or the page shown again: the pill starts where
    /// its pick is, it does not slide over from the last one's.</summary>
    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _picked = null;
        InvalidateArrange();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _picked = null;
        InvalidateArrange();
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        _pill.Arrange(new Rect(size));
        Place();
        return size;
    }

    private void Place()
    {
        var picked = PickedChild;
        if (picked == null)
        {
            // Nothing picked (for a moment, between two picks' bindings, or a hidden tab): no pill,
            // and the next one is put in place, not slid to.
            _picked = null;
            if (_shown) { _shown = false; _pill.InvalidateVisual(); }
            return;
        }
        var target = picked.Bounds;
        var slide = _picked != null && !ReferenceEquals(_picked, picked) && _shown;
        if (ReferenceEquals(_picked, picked) && target == _target && _shown) return;
        _picked = picked;
        _target = target;
        _shown = true;
        if (slide)
        {
            IndicatorX = target.X;
            IndicatorWidth = target.Width;
        }
        else
        {
            // At once: no transition for this change only.
            Transitions = null;
            IndicatorX = target.X;
            IndicatorWidth = target.Width;
            Transitions = _slide;
        }
        _pill.InvalidateVisual();
    }

    /// <summary>The pill itself, at the strip's size, drawn where the strip says.</summary>
    private sealed class PillVisual(SlidingPillStrip strip) : Control
    {
        public override void Render(DrawingContext context)
        {
            if (!strip._shown || strip.IndicatorBrush is not { } brush || strip.IndicatorWidth <= 0 || strip._target.Height <= 0) return;
            var rect = strip.IndicatorRect;
            context.DrawRectangle(brush, null, new RoundedRect(rect, rect.Height / 2));
        }
    }
}
