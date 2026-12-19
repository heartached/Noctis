using System;
using System.Collections.Generic;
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
/// <para>
/// One switch repeated on each page it switches (Edit Info's Plain | Synced | Timing sits on each
/// of its three pages, owner 12-18) shares a <see cref="HandoffGroup"/>: the strip of the page
/// that comes in starts its pill where the leaving page's was and slides from there, so a pick
/// slides although the page, and the strip with it, changed under the pointer.
/// </para>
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

    /// <summary>Strips that stand for one switch on several pages (see the class remarks); null: none.</summary>
    public static readonly StyledProperty<string?> HandoffGroupProperty =
        AvaloniaProperty.Register<SlidingPillStrip, string?>(nameof(HandoffGroup));

    /// <summary>
    /// The segments share the strip's whole width (Settings' sub-tabs, owner 12-19): each gets at
    /// least an equal share, a label longer than that keeps its own width and the others share
    /// what is left; when even the labels do not fit, the longest ones give way first (their
    /// labels trim). Off (the default): a plain row of segments at their own widths.
    /// </summary>
    public static readonly StyledProperty<bool> FillWidthProperty =
        AvaloniaProperty.Register<SlidingPillStrip, bool>(nameof(FillWidth));

    /// <summary>How soon after a strip of the group left the next one has to come for its pill to
    /// carry on from there (a page swap is one layout pass; a later visit starts in place).</summary>
    internal static readonly TimeSpan HandoffWindow = TimeSpan.FromMilliseconds(500);

    private readonly record struct Handoff(WeakReference<TopLevel> Window, double X, double Width, long At);

    /// <summary>The pill of the group's strip that left last, by group (UI thread only).</summary>
    private static readonly Dictionary<string, Handoff> s_handoffs = new();

    static SlidingPillStrip()
    {
        OrientationProperty.OverrideDefaultValue<SlidingPillStrip>(Avalonia.Layout.Orientation.Horizontal);
        AffectsMeasure<SlidingPillStrip>(FillWidthProperty);
    }

    public bool FillWidth
    {
        get => GetValue(FillWidthProperty);
        set => SetValue(FillWidthProperty, value);
    }

    public string? HandoffGroup
    {
        get => GetValue(HandoffGroupProperty);
        set => SetValue(HandoffGroupProperty, value);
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
        var size = FillWidth && double.IsFinite(availableSize.Width) ? MeasureFilled(availableSize) : base.MeasureOverride(availableSize);
        _pill.Measure(size);
        return size;
    }

    /// <summary>Each shown segment's width from the last <see cref="FillWidth"/> measure.</summary>
    private readonly List<double> _slots = new();

    private Size MeasureFilled(Size available)
    {
        var shown = new List<Control>();
        foreach (var child in Children)
            if (child.IsVisible) shown.Add(child);
        var natural = new double[shown.Count];
        for (var i = 0; i < shown.Count; i++)
        {
            shown[i].Measure(new Size(double.PositiveInfinity, available.Height));
            natural[i] = shown[i].DesiredSize.Width;
        }
        var room = Math.Max(0, available.Width - Spacing * Math.Max(0, shown.Count - 1));
        var widths = ShareWidth(natural, room);
        if (UseLayoutRounding) widths = WholePixels(widths, Avalonia.Layout.LayoutHelper.GetLayoutScale(this));
        _slots.Clear();
        double height = 0;
        for (var i = 0; i < shown.Count; i++)
        {
            shown[i].Measure(new Size(widths[i], available.Height));
            height = Math.Max(height, shown[i].DesiredSize.Height);
            _slots.Add(widths[i]);
        }
        return new Size(available.Width, height);
    }

    /// <summary>
    /// Shares <paramref name="room"/> between segments of the given natural widths (see
    /// <see cref="FillWidthProperty"/>): with room to spare every segment is at least
    /// room / n wide (the ones wider than that keep their width); without, every segment is at
    /// most one cap wide, the cap where the widths add up to the room.
    /// </summary>
    internal static double[] ShareWidth(IReadOnlyList<double> natural, double room)
    {
        var n = natural.Count;
        var widths = new double[n];
        if (n == 0) return widths;
        var sorted = new List<double>(natural);
        double total = 0;
        foreach (var w in natural) total += w;
        if (total <= room)
        {
            // The floor: widest first, each one wider than an equal share of what is left keeps
            // its own width.
            sorted.Sort((a, b) => b.CompareTo(a));
            var left = room;
            var floor = room / n;
            for (var i = 0; i < n; i++)
            {
                floor = left / (n - i);
                if (sorted[i] <= floor) break;
                left -= sorted[i];
            }
            for (var i = 0; i < n; i++) widths[i] = Math.Max(natural[i], floor);
        }
        else
        {
            // The cap: narrowest first, each one within an equal share of what is left keeps its
            // own width; the rest share the remainder.
            sorted.Sort();
            var left = room;
            var cap = 0.0;
            for (var i = 0; i < n; i++)
            {
                cap = left / (n - i);
                if (sorted[i] > cap) break;
                left -= sorted[i];
            }
            for (var i = 0; i < n; i++) widths[i] = Math.Min(natural[i], cap);
        }
        return widths;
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
        _window = TopLevel.GetTopLevel(this);
        _picked = null;
        InvalidateArrange();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (HandoffGroup is { Length: > 0 } group && _shown && _window is { } window)
            s_handoffs[group] = new Handoff(new WeakReference<TopLevel>(window), IndicatorX, IndicatorWidth, Environment.TickCount64);
        _window = null;
    }

    /// <summary>The window the strip is in while attached (for the handoff).</summary>
    private TopLevel? _window;

    /// <summary>Where the group's last strip left its pill, if that was just now in this window.</summary>
    private bool TakeHandoff(out double x, out double width)
    {
        x = width = 0;
        if (HandoffGroup is not { Length: > 0 } group || !s_handoffs.Remove(group, out var left)) return false;
        if (Environment.TickCount64 - left.At > HandoffWindow.TotalMilliseconds) return false;
        if (!left.Window.TryGetTarget(out var window) || !ReferenceEquals(window, _window)) return false;
        x = left.X;
        width = left.Width;
        return width > 0;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = FillWidth && _slots.Count > 0 ? ArrangeFilled(finalSize) : base.ArrangeOverride(finalSize);
        _pill.Arrange(new Rect(size));
        Place();
        return size;
    }

    private Size ArrangeFilled(Size finalSize)
    {
        double x = 0;
        var slot = 0;
        foreach (var child in Children)
        {
            if (!child.IsVisible) continue;
            var width = slot < _slots.Count ? _slots[slot++] : child.DesiredSize.Width;
            child.Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width + Spacing;
        }
        return finalSize;
    }

    /// <summary>
    /// The shares on whole device pixels with the same total: each rounded down, the pixels left
    /// over to the ones that lost the most. A share is never below its own rounded-down width, so
    /// a label that fit its share still fits (rounding each edge on its own could take a pixel off
    /// a label that needed all of it, and trim it).
    /// </summary>
    internal static double[] WholePixels(IReadOnlyList<double> shares, double scale)
    {
        var n = shares.Count;
        var result = new double[n];
        if (n == 0 || scale <= 0) return result;
        var floors = new double[n];
        double total = 0, floored = 0;
        for (var i = 0; i < n; i++)
        {
            total += shares[i] * scale;
            floors[i] = Math.Floor(shares[i] * scale + 1e-6);
            floored += floors[i];
        }
        var left = (int)Math.Round(total - floored);
        var order = new List<int>();
        for (var i = 0; i < n; i++) order.Add(i);
        order.Sort((a, b) => (shares[b] * scale - floors[b]).CompareTo(shares[a] * scale - floors[a]));
        for (var k = 0; k < left && k < n; k++) floors[order[k]]++;
        for (var i = 0; i < n; i++) result[i] = floors[i] / scale;
        return result;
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
        double handoff = 0, handoffWidth = 0;
        var handedOver = _picked == null && TakeHandoff(out handoff, out handoffWidth);
        _picked = picked;
        _target = target;
        _shown = true;
        if (slide)
        {
            IndicatorX = target.X;
            IndicatorWidth = target.Width;
        }
        else if (handedOver)
        {
            // From the leaving strip's pill, at once, then on to this pick.
            Transitions = null;
            IndicatorX = handoff;
            IndicatorWidth = handoffWidth;
            Transitions = _slide;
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
