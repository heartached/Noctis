using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace Noctis.Controls;

/// <summary>
/// The track under an equalizer slider (owner 12-12, design A): a grey line with a tick at
/// <see cref="Origin"/> (0 dB) and the accent fill running from that tick to the value, so a
/// cut and a boost look different at a glance. The stock slider fills from its left end,
/// which made 0 dB look half full. Drawn only; the Slider laid over it (its own track
/// clear) takes the input. Its ends sit half a thumb in, where the slider's thumb centre
/// stops (<see cref="ThumbSize"/>).
/// <para>
/// The line runs through the centre of that slider's thumb, wherever the slider's template
/// puts it (owner 12-12: "make the circle center/middle"; the thumb sits 3 px under the
/// middle of a 28 px accent slider, so a line drawn in the middle passed over the circles'
/// upper third). The slider is the one sharing this control's panel.
/// </para>
/// </summary>
public sealed class BipolarTrack : Control
{
    public static readonly StyledProperty<double> MinimumProperty =
        AvaloniaProperty.Register<BipolarTrack, double>(nameof(Minimum), -12);

    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<BipolarTrack, double>(nameof(Maximum), 12);

    public static readonly StyledProperty<double> ValueProperty =
        AvaloniaProperty.Register<BipolarTrack, double>(nameof(Value));

    public static readonly StyledProperty<double> OriginProperty =
        AvaloniaProperty.Register<BipolarTrack, double>(nameof(Origin));

    public static readonly StyledProperty<IBrush?> TrackBrushProperty =
        AvaloniaProperty.Register<BipolarTrack, IBrush?>(nameof(TrackBrush));

    public static readonly StyledProperty<IBrush?> FillBrushProperty =
        AvaloniaProperty.Register<BipolarTrack, IBrush?>(nameof(FillBrush));

    static BipolarTrack()
    {
        AffectsRender<BipolarTrack>(MinimumProperty, MaximumProperty, ValueProperty, OriginProperty, TrackBrushProperty, FillBrushProperty);
    }

    public double Minimum { get => GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double Value { get => GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Origin { get => GetValue(OriginProperty); set => SetValue(OriginProperty, value); }
    public IBrush? TrackBrush { get => GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public IBrush? FillBrush { get => GetValue(FillBrushProperty); set => SetValue(FillBrushProperty, value); }

    /// <summary>The slider thumb's width (Slider.accent-slider): its centre travels from half
    /// of this to the width less half of this.</summary>
    internal const double ThumbSize = 18;

    /// <summary>The line's thickness, and the origin tick's height.</summary>
    internal const double Thickness = 6, TickHeight = 14;

    /// <summary>The x of <paramref name="value"/> on a track <paramref name="width"/> wide.</summary>
    internal static double XOf(double value, double minimum, double maximum, double width)
    {
        var span = maximum - minimum;
        var travel = Math.Max(0, width - ThumbSize);
        var share = span > 0 ? (Math.Clamp(value, minimum, maximum) - minimum) / span : 0;
        return ThumbSize / 2 + share * travel;
    }

    /// <summary>Where the fill starts and ends for a value: from the origin's x to the value's.</summary>
    internal static (double From, double To) FillSpan(double value, double origin, double minimum, double maximum, double width)
    {
        var a = XOf(origin, minimum, maximum, width);
        var b = XOf(value, minimum, maximum, width);
        return (Math.Min(a, b), Math.Max(a, b));
    }

    // The slider over this track (the other child of the panel) and its thumb.
    private Slider? _slider;
    private Thumb? _thumb;
    private double _lineY = double.NaN;

    /// <summary>The line's centre from this control's top: the thumb's centre once it is laid
    /// out, the middle before that or with no slider beside it (tests).</summary>
    internal double LineY => double.IsNaN(_lineY) ? Bounds.Height / 2 : _lineY;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _slider = (Parent as Panel)?.Children.OfType<Slider>().FirstOrDefault();
        if (_slider != null) _slider.LayoutUpdated += OnSliderLayoutUpdated;
        FollowThumb();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        if (_slider != null) _slider.LayoutUpdated -= OnSliderLayoutUpdated;
        _slider = null;
        _thumb = null;
    }

    private void OnSliderLayoutUpdated(object? sender, EventArgs e) => FollowThumb();

    private void FollowThumb()
    {
        if (_slider == null) return;
        _thumb ??= _slider.GetVisualDescendants().OfType<Thumb>().FirstOrDefault();
        if (_thumb == null || _thumb.Bounds.Height <= 0) return;
        if (_thumb.TranslatePoint(new Point(0, _thumb.Bounds.Height / 2), this) is not { } centre) return;
        // To the half pixel the layout gives: the thumb grows a little under the pointer
        // (18 to 19.44) and its centre stays where it was.
        var y = Math.Round(centre.Y * 2) / 2;
        if (y == _lineY) return;
        _lineY = y;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w <= ThumbSize || h <= 0) return;
        var mid = LineY;
        var radius = Thickness / 2;

        if (TrackBrush is { } track)
        {
            context.DrawRectangle(track, null, new Rect(ThumbSize / 2, mid - radius, w - ThumbSize, Thickness), radius, radius);
            var ox = XOf(Origin, Minimum, Maximum, w);
            context.DrawRectangle(track, null, new Rect(ox - 1, mid - TickHeight / 2, 2, TickHeight), 1, 1);
        }
        if (FillBrush is { } fill)
        {
            var (from, to) = FillSpan(Value, Origin, Minimum, Maximum, w);
            if (to - from > 0.5)
                context.DrawRectangle(fill, null, new Rect(from, mid - radius, to - from, Thickness), radius, radius);
        }
    }
}
