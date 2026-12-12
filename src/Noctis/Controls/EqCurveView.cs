using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Media;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;

namespace Noctis.Controls;

/// <summary>
/// The equalizer's response curve (owner 12-12, design A): what the bands add up to, from
/// 20 Hz to 20 kHz on a logarithmic axis and from −12 to +12 dB, with a point at each band.
/// A picture of the bands as set (<see cref="ParametricEqMath.CompositeResponseDb"/>). While
/// it is on screen it listens to the band list and to each band, and draws again when a
/// frequency, a gain or a Q changes or a band comes or goes.
/// <para>
/// Each point can be dragged (step two, owner 12-12): sideways sets the band's frequency, up
/// and down its gain, so that the point stays under the pointer (the band's gain is what is
/// left after the other bands' share at that frequency). A double click puts the band back
/// at 0 dB, as a double click on its slider does. The point under the pointer grows and says
/// its frequency and gain.
/// </para>
/// </summary>
public sealed class EqCurveView : Control
{
    public static readonly StyledProperty<IEnumerable<EqBandViewModel>?> BandsProperty =
        AvaloniaProperty.Register<EqCurveView, IEnumerable<EqBandViewModel>?>(nameof(Bands));

    public static readonly StyledProperty<IBrush?> LineBrushProperty =
        AvaloniaProperty.Register<EqCurveView, IBrush?>(nameof(LineBrush));

    public static readonly StyledProperty<IBrush?> GridBrushProperty =
        AvaloniaProperty.Register<EqCurveView, IBrush?>(nameof(GridBrush));

    public static readonly StyledProperty<IBrush?> LabelBrushProperty =
        AvaloniaProperty.Register<EqCurveView, IBrush?>(nameof(LabelBrush));

    static EqCurveView()
    {
        AffectsRender<EqCurveView>(BandsProperty, LineBrushProperty, GridBrushProperty, LabelBrushProperty);
        BandsProperty.Changed.AddClassHandler<EqCurveView>((view, _) => view.Listen());
    }

    // The bands listened to, and the list they came from (only while attached, so a curve
    // that left the screen holds nothing of the view model's alive, and nothing holds it).
    private readonly List<EqBandViewModel> _heard = new();
    private INotifyCollectionChanged? _heardList;
    private bool _attached;

    /// <summary>How often a change of the bands asked for a new drawing (tests).</summary>
    internal int RedrawRequests { get; private set; }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _attached = true;
        Listen();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _attached = false;
        Listen();
    }

    private void Listen()
    {
        if (_heardList != null) _heardList.CollectionChanged -= OnBandListChanged;
        _heardList = null;
        foreach (var band in _heard) band.PropertyChanged -= OnBandChanged;
        _heard.Clear();
        if (!_attached || Bands is not { } bands) return;

        if (bands is INotifyCollectionChanged list)
        {
            _heardList = list;
            list.CollectionChanged += OnBandListChanged;
        }
        foreach (var band in bands)
        {
            band.PropertyChanged += OnBandChanged;
            _heard.Add(band);
        }
    }

    private void OnBandListChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        Listen();
        RedrawRequests++;
        InvalidateVisual();
    }

    private void OnBandChanged(object? sender, PropertyChangedEventArgs e)
    {
        RedrawRequests++;
        InvalidateVisual();
    }

    public IEnumerable<EqBandViewModel>? Bands
    {
        get => GetValue(BandsProperty);
        set => SetValue(BandsProperty, value);
    }

    public IBrush? LineBrush
    {
        get => GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    public IBrush? GridBrush
    {
        get => GetValue(GridBrushProperty);
        set => SetValue(GridBrushProperty, value);
    }

    public IBrush? LabelBrush
    {
        get => GetValue(LabelBrushProperty);
        set => SetValue(LabelBrushProperty, value);
    }

    /// <summary>The axis ends, and the room kept above +12 dB and below −12 dB.</summary>
    internal const double MinHz = 20, MaxHz = 20000, RangeDb = 12, EdgePad = 12;

    /// <summary>Where the curve is sampled along the axis.</summary>
    internal const int Samples = 160;

    private static readonly double[] GridHz = { 50, 100, 200, 500, 1000, 2000, 5000, 10000 };
    private static readonly double[] GridDb = { 12, 6, 0, -6, -12 };

    /// <summary>The x of <paramref name="hz"/> on an axis <paramref name="width"/> wide.</summary>
    internal static double XOf(double hz, double width)
        => Math.Log10(Math.Clamp(hz, MinHz, MaxHz) / MinHz) / Math.Log10(MaxHz / MinHz) * width;

    /// <summary>The y of <paramref name="db"/> in a box <paramref name="height"/> high (+12 dB
    /// at the top pad, −12 dB at the bottom pad; anything past them is held at the pad).</summary>
    internal static double YOf(double db, double height)
        => EdgePad + (RangeDb - Math.Clamp(db, -RangeDb, RangeDb)) / (2 * RangeDb) * Math.Max(0, height - 2 * EdgePad);

    /// <summary>The curve's points for the bands, left to right.</summary>
    internal static Point[] CurvePoints(IReadOnlyList<ParametricEqBand> bands, double width, double height)
    {
        var points = new Point[Samples + 1];
        for (var i = 0; i <= Samples; i++)
        {
            var hz = MinHz * Math.Pow(MaxHz / MinHz, i / (double)Samples);
            points[i] = new Point(XOf(hz, width), YOf(ParametricEqMath.CompositeResponseDb(bands, hz), height));
        }
        return points;
    }

    /// <summary>The frequency at <paramref name="x"/> (the inverse of <see cref="XOf"/>).</summary>
    internal static double HzAt(double x, double width)
        => width <= 0 ? MinHz : MinHz * Math.Pow(MaxHz / MinHz, Math.Clamp(x / width, 0, 1));

    /// <summary>The level at <paramref name="y"/> (the inverse of <see cref="YOf"/>).</summary>
    internal static double DbAt(double y, double height)
    {
        var span = Math.Max(1, height - 2 * EdgePad);
        return Math.Clamp(RangeDb - (y - EdgePad) / span * 2 * RangeDb, -RangeDb, RangeDb);
    }

    /// <summary>A dragged frequency as a tidy number: three significant digits (123 Hz,
    /// 1230 Hz, 12300 Hz), inside the bands' range.</summary>
    internal static double RoundHz(double hz)
    {
        hz = Math.Clamp(hz, ParametricEqMath.MinFrequencyHz, ParametricEqMath.MaxFrequencyHz);
        var step = Math.Pow(10, Math.Floor(Math.Log10(hz)) - 2);
        return Math.Clamp(Math.Round(hz / step) * step, ParametricEqMath.MinFrequencyHz, ParametricEqMath.MaxFrequencyHz);
    }

    /// <summary>How near the pointer has to be to a point to take it.</summary>
    internal const double GrabRadius = 14;

    /// <summary>Which point is under <paramref name="at"/>: the nearest within
    /// <see cref="GrabRadius"/>, or -1.</summary>
    internal static int PointAt(IReadOnlyList<Point> points, Point at)
    {
        var best = -1;
        var bestDistance = GrabRadius * GrabRadius;
        for (var i = 0; i < points.Count; i++)
        {
            var dx = points[i].X - at.X;
            var dy = points[i].Y - at.Y;
            var d = dx * dx + dy * dy;
            if (d <= bestDistance) { best = i; bestDistance = d; }
        }
        return best;
    }

    /// <summary>
    /// The gain to give band <paramref name="index"/> at <paramref name="hz"/> so that the
    /// curve there reads <paramref name="targetDb"/>: a peaking band adds exactly its gain at
    /// its own frequency, so it is the target less what the other bands add there.
    /// </summary>
    internal static double GainForPoint(IReadOnlyList<ParametricEqBand> bands, int index, double hz, double targetDb)
    {
        var others = 0.0;
        for (var i = 0; i < bands.Count; i++)
            if (i != index) others += ParametricEqMath.PeakingResponseDb(bands[i].FrequencyHz, bands[i].GainDb, bands[i].Q, hz);
        return Math.Clamp(Math.Round((targetDb - others) * 10) / 10, ParametricEqMath.MinGainDb, ParametricEqMath.MaxGainDb);
    }

    private int _hover = -1;
    private int _drag = -1;

    private List<EqBandViewModel> BandList() => (Bands ?? Enumerable.Empty<EqBandViewModel>()).ToList();

    private static List<ParametricEqBand> Snapshot(IEnumerable<EqBandViewModel> bands)
        => bands.Select(b => new ParametricEqBand { FrequencyHz = b.FrequencyHz, GainDb = b.GainDb, Q = b.Q }).ToList();

    private List<Point> BandPoints(IReadOnlyList<ParametricEqBand> bands)
        => bands.Select(b => new Point(XOf(b.FrequencyHz, Bounds.Width),
            YOf(ParametricEqMath.CompositeResponseDb(bands, b.FrequencyHz), Bounds.Height))).ToList();

    private void SetHover(int index)
    {
        if (_hover == index) return;
        _hover = index;
        Cursor = index >= 0 ? new Cursor(StandardCursorType.Hand) : Cursor.Default;
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!IsEffectivelyEnabled) return;
        var at = e.GetPosition(this);
        var live = BandList();
        if (_drag >= 0 && _drag < live.Count)
        {
            var band = live[_drag];
            var hz = RoundHz(HzAt(at.X, Bounds.Width));
            band.FrequencyHz = hz;
            band.GainDb = GainForPoint(Snapshot(live), _drag, hz, DbAt(at.Y, Bounds.Height));
            e.Handled = true;
            return;
        }
        SetHover(PointAt(BandPoints(Snapshot(live)), at));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!IsEffectivelyEnabled || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var live = BandList();
        var index = PointAt(BandPoints(Snapshot(live)), e.GetPosition(this));
        if (index < 0) return;
        if (e.ClickCount == 2)
        {
            // Back to 0 dB, as a double click on the band's slider.
            live[index].GainDb = 0;
            e.Handled = true;
            return;
        }
        _drag = index;
        SetHover(index);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_drag < 0) return;
        _drag = -1;
        e.Pointer.Capture(null);
        InvalidateVisual();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_drag < 0) return;
        _drag = -1;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_drag < 0) SetHover(-1);
    }

    private static string HzLabel(double hz) => hz >= 1000 ? (hz / 1000).ToString("0.#", CultureInfo.CurrentCulture) + "k" : hz.ToString("0", CultureInfo.CurrentCulture);

    public override void Render(DrawingContext context)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        if (w < 40 || h < 40) return;

        // Nothing is drawn over most of the box: a clear fill makes all of it take the pointer.
        context.FillRectangle(Brushes.Transparent, new Rect(0, 0, w, h));

        var grid = GridBrush;
        var label = LabelBrush;
        var line = LineBrush ?? Brushes.Gray;
        var typeface = new Typeface(TextElement.GetFontFamily(this), FontStyle.Normal, FontWeight.SemiBold);

        if (grid != null)
        {
            var thin = new Pen(grid, 1) { };
            foreach (var hz in GridHz)
            {
                var x = Math.Round(XOf(hz, w)) + 0.5;
                using (context.PushOpacity(0.45))
                    context.DrawLine(thin, new Point(x, 6), new Point(x, h - 6));
                if (label != null)
                    context.DrawText(Text(HzLabel(hz), typeface, label), new Point(x + 4, h - 17));
            }
            foreach (var db in GridDb)
            {
                var y = Math.Round(YOf(db, h)) + 0.5;
                using (context.PushOpacity(db == 0 ? 1 : 0.4))
                    context.DrawLine(thin, new Point(0, y), new Point(w, y));
            }
            if (label != null)
            {
                context.DrawText(Text("+12 dB", typeface, label), new Point(7, YOf(12, h) + 2));
                context.DrawText(Text("0 dB", typeface, label), new Point(7, YOf(0, h) - 15));
                context.DrawText(Text("-12 dB", typeface, label), new Point(7, YOf(-12, h) - 15));
            }
        }

        var live = BandList();
        var bands = Snapshot(live);
        var points = CurvePoints(bands, w, h);
        var zero = YOf(0, h);

        // The area between the curve and 0 dB, fading away from the curve's colour.
        if (line is ISolidColorBrush solid)
        {
            var area = new StreamGeometry();
            using (var g = area.Open())
            {
                g.BeginFigure(new Point(points[0].X, zero), true);
                foreach (var p in points) g.LineTo(p);
                g.LineTo(new Point(points[^1].X, zero));
                g.EndFigure(true);
            }
            var c = solid.Color;
            context.DrawGeometry(new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.FromArgb(0x50, c.R, c.G, c.B), 0),
                    new GradientStop(Color.FromArgb(0x14, c.R, c.G, c.B), 0.5),
                    new GradientStop(Color.FromArgb(0x50, c.R, c.G, c.B), 1),
                },
            }, null, area);
        }

        var curve = new StreamGeometry();
        using (var g = curve.Open())
        {
            g.BeginFigure(points[0], false);
            for (var i = 1; i < points.Length; i++) g.LineTo(points[i]);
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(line, 2.2) { LineJoin = PenLineJoin.Round, LineCap = PenLineCap.Round }, curve);

        // A point at each band, on the curve; the one under the pointer (or being dragged)
        // larger, with a halo and its frequency and gain beside it.
        var marks = BandPoints(bands);
        var active = _drag >= 0 ? _drag : _hover;
        for (var i = 0; i < marks.Count; i++)
        {
            if (i == active) continue;
            context.DrawEllipse(line, null, marks[i], 4.5, 4.5);
        }
        if (active >= 0 && active < marks.Count)
        {
            var at = marks[active];
            using (context.PushOpacity(0.28))
                context.DrawEllipse(line, null, at, 12, 12);
            context.DrawEllipse(Brushes.White, new Pen(line, 3), at, 6, 6);

            var text = Text(live[active].FrequencyLabel + "   " + live[active].GainLabel, typeface, Brushes.White);
            var box = new Rect(0, 0, text.Width + 20, 24);
            // Left of the point where there is room, else right of it; above it, else below.
            var x = at.X - box.Width - 14 >= 4 ? at.X - box.Width - 14 : Math.Min(w - box.Width - 4, at.X + 14);
            var y = at.Y - 30 >= 4 ? at.Y - 30 : Math.Min(h - box.Height - 4, at.Y + 12);
            box = box.Translate(new Vector(x, y));
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb(0xE6, 0x11, 0x11, 0x13)), null, box, 12, 12);
            context.DrawText(text, new Point(box.X + 10, box.Y + (box.Height - text.Height) / 2));
        }
    }

    private static FormattedText Text(string text, Typeface typeface, IBrush brush)
        => new(text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, typeface, 10, brush);
}
