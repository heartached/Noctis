using System;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Noctis.Services;

namespace Noctis.Controls;

/// <summary>
/// Compact row EQ indicator for the currently playing track.
/// Five bars driven by what is being heard (<see cref="RowEqMotion"/>): every bar bounces on
/// each beat (<see cref="BeatMeter"/>, the same latency-aligned pulse that breathes the lyrics
/// background) and each bar jumps when its own spectrum band rises (bass left, treble right);
/// a held note or silence keeps them at rest. The meters are read <see cref="RowEqMotion.LeadMs"/>
/// ahead so the jump reaches the screen with the sound. Where no sample tap is flowing the
/// bars rest at first (a track that has not started, a feed still opening) and the old
/// free-running oscillation takes over only after <see cref="FallbackDelay"/> without any
/// (an output with no tap at all). Eases to flat on pause.
/// A tick only repaints the bars (<see cref="EqBar"/>), never re-runs layout, at ~30 fps,
/// and the timer stops outright while the host window is minimized.
/// </summary>
public class EqVisualizer : TemplatedControl
{
    public static readonly StyledProperty<bool> IsPlayingProperty =
        AvaloniaProperty.Register<EqVisualizer, bool>(nameof(IsPlaying));

    public bool IsPlaying
    {
        get => GetValue(IsPlayingProperty);
        set => SetValue(IsPlayingProperty, value);
    }

    private EqBar? _bar1, _bar2, _bar3, _bar4, _bar5;
    private DispatcherTimer? _animTimer;
    private readonly Helpers.HostWindowWatch _hostWindow;
    private DateTime _animStart;
    private bool _initialized;

    // Pause-flatten runs on the same render timer with plain local BarHeight sets.
    // Animation.RunAsync with FillMode.Forward would pin BarHeight at animation
    // priority once finished, masking every later local set (frozen bars on
    // the next play).
    private bool _flattening;
    private DateTime _flattenStart;
    private readonly double[] _flattenFrom = new double[5];
    private static readonly Easing FlattenEasing = new CubicEaseOut();

    private const double FlatHeight = 1.75;
    private const double BarMin = 2.25;
    private const double BarMax = 10.0;
    // Phase offsets give each bar its own rhythm (radians).
    private static readonly double[] Phases = { 0.0, 1.2, 2.4, 0.8, 1.8 };
    // Slightly different frequencies per bar for an organic feel (Hz).
    private static readonly double[] Frequencies = { 1.6, 2.0, 1.4, 1.8, 1.7 };
    private static readonly TimeSpan FlattenDuration = TimeSpan.FromMilliseconds(420);

    // Frame cadence while the bars can be seen, and the slow re-check cadence while an
    // ancestor hides them (the playback bar's track box on the lyrics page, the mini
    // player's inactive Sleeve form): own IsVisible stays true there, so the frame timer
    // used to keep running for bars nobody could see. ~30 fps: the motion is time-based
    // (sines and dt-scaled smoothing), so a coarser tick samples the same curves, and
    // every tick costs the whole window a composition frame.
    // 30 ms, not 33: Win32 DispatcherTimers fire on the 15.6 ms USER-timer grid and round
    // UP — 33 ms measured 21.3 ticks/s (47 ms), 30 ms measured 31.7 ticks/s (31.6 ms).
    internal static readonly TimeSpan FrameInterval = TimeSpan.FromMilliseconds(30);
    internal static readonly TimeSpan HiddenPollInterval = TimeSpan.FromMilliseconds(250);

    // Live state: the five spectrum bands read this frame and the bars' motion.
    private readonly float[] _bands = new float[5];
    private readonly RowEqMotion _motion = new();
    private DateTime _lastTick;
    private DateTime _lastLive;

    /// <summary>Playing with no live audio this long (since the start or the last live frame)
    /// runs the free-running oscillation; before that the bars rest.</summary>
    internal static readonly TimeSpan FallbackDelay = TimeSpan.FromMilliseconds(1000);

    /// <summary>Where the beat and the bands come from (tests feed their own on a fake clock).</summary>
    internal BeatMeter BeatSource { get; set; } = BeatMeter.Shared;
    internal SpectrumMeter SpectrumSource { get; set; } = SpectrumMeter.Shared;

    static EqVisualizer()
    {
        IsPlayingProperty.Changed.AddClassHandler<EqVisualizer>((c, e) => c.OnIsPlayingChanged(e));
        // Rows bind IsPlaying to the GLOBAL play state and flip only this
        // control's IsVisible per row, so without this a hidden instance keeps
        // its 16ms timer running until the page is left.
        IsVisibleProperty.Changed.AddClassHandler<EqVisualizer>((c, e) => c.OnIsVisibleChanged());
    }

    public EqVisualizer()
    {
        _hostWindow = new Helpers.HostWindowWatch(this, OnHostMinimizedChanged);
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _bar1 = e.NameScope.Find<EqBar>("Bar1");
        _bar2 = e.NameScope.Find<EqBar>("Bar2");
        _bar3 = e.NameScope.Find<EqBar>("Bar3");
        _bar4 = e.NameScope.Find<EqBar>("Bar4");
        _bar5 = e.NameScope.Find<EqBar>("Bar5");

        SetAllBars(FlatHeight);
        _initialized = true;

        if (IsPlaying && IsVisible)
            StartAnimating();
    }

    protected override void OnAttachedToLogicalTree(global::Avalonia.LogicalTree.LogicalTreeAttachmentEventArgs e)
    {
        base.OnAttachedToLogicalTree(e);
        // Recycled rows re-attach without a template re-apply or an IsPlaying
        // change; restart the oscillation or the bars come back frozen.
        if (_initialized && IsPlaying && IsVisible)
            StartAnimating();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_initialized && IsPlaying && IsVisible)
            StartAnimating();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _flattening = false;
        StopAnimating();
    }

    protected override void OnDetachedFromLogicalTree(global::Avalonia.LogicalTree.LogicalTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromLogicalTree(e);
        _flattening = false;
        StopAnimating();
    }

    private void OnIsPlayingChanged(AvaloniaPropertyChangedEventArgs e)
    {
        if (!_initialized) return;

        if (IsPlaying)
        {
            _flattening = false;
            if (IsVisible)
                StartAnimating();
        }
        else if (IsVisible)
        {
            BeginFlatten();
        }
        else
        {
            // Hidden: skip the animated flatten, just land flat with no timer.
            _flattening = false;
            StopAnimating();
            SetAllBars(FlatHeight);
        }
    }

    private void OnIsVisibleChanged()
    {
        if (!_initialized) return;

        if (IsVisible)
        {
            if (IsPlaying)
            {
                _flattening = false;
                StartAnimating();
            }
        }
        else
        {
            // Park hidden instances: finish any flatten instantly and stop the
            // timer; the visible/attach paths above restart the oscillation.
            _flattening = false;
            StopAnimating();
            SetAllBars(FlatHeight);
        }
    }

    // Bindings outlive a detach: a closed mini player window keeps its DataContext, so a
    // pause→play still reaches IsPlaying on its (detached) Sleeve bars. Starting the timer
    // there let the dispatcher root the closed window for as long as music played.
    // A page kept by PageDeck stays in the logical tree while hidden but leaves the visual tree:
    // the bars animate only when on screen.
    private bool IsAttached => ((global::Avalonia.LogicalTree.ILogical)this).IsAttachedToLogicalTree && VisualRoot != null;

    // Minimized: stop outright, no poll; restoring restarts the bars. A flatten in progress
    // just lands flat — nobody is watching it ease.
    private void OnHostMinimizedChanged()
    {
        if (!_initialized) return;
        if (_hostWindow.IsMinimized)
        {
            StopAnimating();
            if (_flattening || !IsPlaying)
            {
                _flattening = false;
                SetAllBars(FlatHeight);
            }
        }
        else if (IsPlaying && IsVisible)
        {
            _flattening = false;
            StartAnimating();
        }
    }

    private void StartAnimating()
    {
        if (!IsAttached || _hostWindow.IsMinimized) return;
        _animStart = DateTime.UtcNow;
        _lastTick = _animStart;
        _lastLive = DateTime.MinValue;
        _motion.Reset();
        var timer = EnsureTimer();
        timer.Interval = FrameInterval;
        timer.Start();
    }

    private void StopAnimating()
    {
        _animTimer?.Stop();
    }

    private DispatcherTimer EnsureTimer()
    {
        if (_animTimer == null)
        {
            _animTimer = new DispatcherTimer(DispatcherPriority.Render)
            {
                Interval = FrameInterval
            };
            _animTimer.Tick += OnAnimTick;
        }
        return _animTimer;
    }

    private void BeginFlatten()
    {
        if (!IsAttached || _hostWindow.IsMinimized)
        {
            _flattening = false;
            StopAnimating();
            SetAllBars(FlatHeight);
            return;
        }
        _flattenFrom[0] = _bar1?.BarHeight ?? FlatHeight;
        _flattenFrom[1] = _bar2?.BarHeight ?? FlatHeight;
        _flattenFrom[2] = _bar3?.BarHeight ?? FlatHeight;
        _flattenFrom[3] = _bar4?.BarHeight ?? FlatHeight;
        _flattenFrom[4] = _bar5?.BarHeight ?? FlatHeight;
        _flattenStart = DateTime.UtcNow;
        _flattening = true;
        var timer = EnsureTimer();
        timer.Interval = FrameInterval;
        timer.Start();
    }

    private void OnAnimTick(object? sender, EventArgs e)
    {
        if (!IsAttached)
        {
            _flattening = false;
            StopAnimating();
            return;
        }
        if (_hostWindow.IsMinimized)
        {
            // Started in the moment before the watch saw the window minimized.
            OnHostMinimizedChanged();
            return;
        }
        if (!IsEffectivelyVisible)
        {
            if (_flattening || !IsPlaying)
            {
                // Nothing to ease out where it can't be seen: land flat and stop.
                _flattening = false;
                StopAnimating();
                SetAllBars(FlatHeight);
                return;
            }
            if (_animTimer != null && _animTimer.Interval != HiddenPollInterval)
                _animTimer.Interval = HiddenPollInterval;
            return;
        }
        if (_animTimer != null && _animTimer.Interval != FrameInterval)
            _animTimer.Interval = FrameInterval;

        if (_flattening)
        {
            var progress = (DateTime.UtcNow - _flattenStart).TotalMilliseconds / FlattenDuration.TotalMilliseconds;
            if (progress >= 1)
            {
                SetAllBars(FlatHeight);
                _flattening = false;
                StopAnimating();
                return;
            }

            var eased = FlattenEasing.Ease(progress);
            SetBarLerp(_bar1, _flattenFrom[0], eased);
            SetBarLerp(_bar2, _flattenFrom[1], eased);
            SetBarLerp(_bar3, _flattenFrom[2], eased);
            SetBarLerp(_bar4, _flattenFrom[3], eased);
            SetBarLerp(_bar5, _flattenFrom[4], eased);
            return;
        }

        var now = DateTime.UtcNow;
        var dtMs = Math.Clamp((now - _lastTick).TotalMilliseconds, 0, 100);
        _lastTick = now;

        var t = (now - _animStart).TotalSeconds;
        if (ReadLive(BeatSource, SpectrumSource, _bands, out var pulse))
        {
            _lastLive = now;
            _motion.Step(pulse, _bands, dtMs);
            SetBarLevels();
            return;
        }
        if (now - (_lastLive > _animStart ? _lastLive : _animStart) < FallbackDelay)
        {
            // No audio yet (or a short gap in the feed): rest, don't dance to nothing.
            _motion.Settle(dtMs);
            SetBarLevels();
            return;
        }

        _motion.Reset();
        SetBar(_bar1, t, 0);
        SetBar(_bar2, t, 1);
        SetBar(_bar3, t, 2);
        SetBar(_bar4, t, 3);
        SetBar(_bar5, t, 4);
    }

    /// <summary>Bar height for a 0..1 level — the same range the oscillation uses.</summary>
    public static double HeightForLevel(double level)
        => BarMin + (BarMax - BarMin) * Math.Clamp(level, 0, 1);

    /// <summary>
    /// The beat pulse and five bands (0..1, bass to treble) heard <see cref="RowEqMotion.LeadMs"/>
    /// from now; false when no live audio is flowing. Exposed for tests.
    /// </summary>
    internal static bool ReadLive(BeatMeter beat, SpectrumMeter spectrum, Span<float> bands, out double pulse)
    {
        if (!beat.TryRead(beat.NowMs + RowEqMotion.LeadMs, out pulse)) return false;
        if (!spectrum.TryRead(spectrum.NowMs + RowEqMotion.LeadMs, bands)) bands.Clear();
        return true;
    }

    private void SetBarLevels()
    {
        var levels = _motion.Levels;
        SetBarLevel(_bar1, levels[0]);
        SetBarLevel(_bar2, levels[1]);
        SetBarLevel(_bar3, levels[2]);
        SetBarLevel(_bar4, levels[3]);
        SetBarLevel(_bar5, levels[4]);
    }

    private static void SetBarLevel(EqBar? bar, float level)
    {
        if (bar == null) return;
        bar.BarHeight = HeightForLevel(level);
    }

    /// <summary>The bars' current heights, left to right (tests).</summary>
    internal double[] BarHeights => new[]
    {
        _bar1?.BarHeight ?? 0, _bar2?.BarHeight ?? 0, _bar3?.BarHeight ?? 0, _bar4?.BarHeight ?? 0, _bar5?.BarHeight ?? 0,
    };

    /// <summary>The frame timer is running (tests check it idles).</summary>
    internal bool IsAnimating => _animTimer?.IsEnabled == true;

    private static void SetBarLerp(EqBar? bar, double from, double eased)
    {
        if (bar == null) return;
        bar.BarHeight = from + (FlatHeight - from) * eased;
    }

    private static void SetBar(EqBar? bar, double t, int idx)
    {
        if (bar == null) return;
        var s = Math.Sin(2 * Math.PI * Frequencies[idx] * t + Phases[idx]);
        // Map sin in [-1,1] to [MinHeight, MaxHeight].
        var h = BarMin + (BarMax - BarMin) * (s * 0.5 + 0.5);
        bar.BarHeight = h;
    }

    private void SetAllBars(double h)
    {
        if (_bar1 != null) _bar1.BarHeight = h;
        if (_bar2 != null) _bar2.BarHeight = h;
        if (_bar3 != null) _bar3.BarHeight = h;
        if (_bar4 != null) _bar4.BarHeight = h;
        if (_bar5 != null) _bar5.BarHeight = h;
    }
}

/// <summary>
/// One <see cref="EqVisualizer"/> bar: a rounded rect <see cref="BarHeight"/> tall, centred
/// in a slot whose own size never changes. The bars used to be Rectangles whose Height was
/// set every tick, and every set re-ran layout (measure + arrange, then again once the
/// Shape saw its new bounds) before the frame could render; a BarHeight change only
/// repaints. It draws the rect layout rounding gave the old Rectangle (height rounded up
/// to the pixel grid, offset rounded), so the bars look and step exactly as before.
/// </summary>
public sealed class EqBar : Control
{
    public static readonly StyledProperty<IBrush?> FillProperty =
        Shape.FillProperty.AddOwner<EqBar>();

    public static readonly StyledProperty<double> BarHeightProperty =
        AvaloniaProperty.Register<EqBar, double>(nameof(BarHeight), 1.75);

    /// <summary>The old Rectangle's RadiusX/RadiusY (half its width).</summary>
    internal const double Radius = 0.875;

    private RectangleGeometry? _geometry;

    static EqBar()
    {
        AffectsRender<EqBar>(FillProperty, BarHeightProperty);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public double BarHeight
    {
        get => GetValue(BarHeightProperty);
        set => SetValue(BarHeightProperty, value);
    }

    /// <summary>The rect the current <see cref="BarHeight"/> draws, in this control's space.</summary>
    internal Rect BarRect => BarRectIn(Bounds.Size, BarHeight,
        UseLayoutRounding ? LayoutHelper.GetLayoutScale(this) : 0);

    /// <summary>
    /// Where a vertically centred child with Height = <paramref name="height"/> lands in a
    /// <paramref name="slot"/> once arranged, i.e. the old Rectangle's bounds. A
    /// <paramref name="scale"/> of 0 skips layout rounding.
    /// </summary>
    internal static Rect BarRectIn(Size slot, double height, double scale)
    {
        var h = height;
        var slotHeight = slot.Height;
        if (scale > 0)
        {
            h = LayoutHelper.RoundLayoutValueUp(h, scale);
            slotHeight = LayoutHelper.RoundLayoutValueUp(slotHeight, scale);
        }
        h = Math.Min(h, slotHeight);
        var y = (slotHeight - h) / 2;
        if (scale > 0) y = LayoutHelper.RoundLayoutValue(y, scale);
        return new Rect(0, y, slot.Width, h);
    }

    public override void Render(DrawingContext context)
    {
        if (Fill is not { } fill) return;
        var rect = BarRect;
        if (rect.Width <= 0 || rect.Height <= 0) return;
        // The geometry the Rectangle drew; rebuilt only when the rounded rect moves.
        if (_geometry == null || _geometry.Rect != rect)
            _geometry = new RectangleGeometry(rect, Radius, Radius);
        context.DrawGeometry(fill, null, _geometry);
    }
}
