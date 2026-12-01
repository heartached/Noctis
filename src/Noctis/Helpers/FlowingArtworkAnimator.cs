using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Noctis.Services;

namespace Noctis.Helpers;

/// <summary>
/// Drives one surface's flowing-artwork background: two drifting/rotating copies of
/// the pre-blurred cover over the static one, and a beat pulse that breathes the whole
/// backdrop and lifts a white glow. One instance per surface (lyrics page, lyrics
/// panel, mini player), all running the same <see cref="FlowingArtworkMotion"/> math.
///
/// Frame-clock driven via <c>TopLevel.RequestAnimationFrame</c> — a DispatcherTimer
/// beats against the compositor's ~16.7 ms frame interval and reads as judder (the
/// mini player's old 33 ms timer stepped 2-2-2-3 frames). Only transform/opacity
/// values are written, never layout, so a frame costs a handful of property sets.
/// The loop stops itself while the host is detached, hidden, disabled or in a minimized
/// window and resumes when it can be seen again. Paused or stopped (GitHub #283: the fans ran
/// with the lyrics page open and nothing playing), the layers hold their pace for
/// <see cref="PauseHoldMs"/>, slow to a stop over <see cref="PauseEaseMs"/> and the loop parks
/// on that pose; play picks the motion up from it over <see cref="ResumeEaseMs"/>.
/// </summary>
public sealed class FlowingArtworkAnimator : IDisposable
{
    private readonly Control _host;
    private readonly Visual _backdrop;
    private readonly Visual _layer1;
    private readonly Visual _layer2;
    private readonly Visual _glow;
    private readonly Func<BeatContext> _context;
    private readonly BeatMeter _meter;

    private readonly ScaleTransform _backdropScale = new();
    private readonly LayerTransforms _t1 = new();
    private readonly LayerTransforms _t2 = new();

    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastFrameMs;
    private double _speed = 1.0;
    private double _motionOffsetMs; // see FlowingArtworkMotion.MotionTimeMs
    /// <summary>Share of the pace in effect: 1 while playing, down to 0 after a pause.</summary>
    private double _play = 1.0;
    /// <summary>Clock time the player was last seen playing, ms.</summary>
    private double _lastPlayingMs = double.NaN;
    /// <summary>Parked at rest because nothing plays; <see cref="_playPoll"/> watches for play.</summary>
    private bool _restingPaused;
    private DispatcherTimer? _playPoll;
    private double _pulse; // smoothed on-screen pulse
    private bool _enabled;
    private bool _running;
    /// <summary>Owner 11-30: parked under the Settings sheet's still copy (SheetCover) since this
    /// clock time, ms; NaN when not parked. The pose stays where it was and the motion resumes
    /// from it, the time covered taken out of the motion clock.</summary>
    private double _coveredAtMs = double.NaN;
    private bool _disposed;
    private DispatcherTimer? _visibilityPoll;
    private readonly HostWindowWatch _hostWindow;

    /// <summary>How long a pause keeps the full pace before the slow-down starts. Internal for tests.</summary>
    internal static double PauseHoldMs { get; set; } = 1000;
    /// <summary>How long the slow-down to a stop takes. Internal for tests.</summary>
    internal static double PauseEaseMs { get; set; } = 2000;
    /// <summary>How long play takes to bring the pace back up. Internal for tests.</summary>
    internal static double ResumeEaseMs { get; set; } = 600;

    /// <summary>The pace the motion clock runs at: the Movement knob times the play share.</summary>
    private double MotionSpeed => _speed * _play;

    private sealed class LayerTransforms
    {
        public readonly ScaleTransform Scale = new();
        public readonly RotateTransform Rotate = new();
        public readonly TranslateTransform Translate = new();
        public readonly TransformGroup Group;

        public LayerTransforms()
        {
            Group = new TransformGroup();
            Group.Children.Add(Scale);
            Group.Children.Add(Rotate);
            Group.Children.Add(Translate);
        }
    }

    /// <param name="host">The control whose attachment/visibility gates the loop and whose TopLevel supplies frames.</param>
    /// <param name="backdrop">The panel holding every artwork copy; scaled about its centre on the beat.</param>
    /// <param name="layer1">First drifting artwork copy.</param>
    /// <param name="layer2">Second drifting artwork copy.</param>
    /// <param name="glow">Full-bleed white rectangle whose opacity lifts on the beat.</param>
    /// <param name="context">Sampled once per frame for the BPM-grid fallback.</param>
    /// <param name="meter">Beat source; null uses <see cref="BeatMeter.Shared"/>.</param>
    public FlowingArtworkAnimator(Control host, Visual backdrop, Visual layer1, Visual layer2, Visual glow,
        Func<BeatContext> context, BeatMeter? meter = null)
    {
        _host = host;
        _backdrop = backdrop;
        _layer1 = layer1;
        _layer2 = layer2;
        _glow = glow;
        _context = context;
        _meter = meter ?? BeatMeter.Shared;

        _backdrop.RenderTransformOrigin = RelativePoint.Center;
        _backdrop.RenderTransform = _backdropScale;
        _layer1.RenderTransformOrigin = RelativePoint.Center;
        _layer1.RenderTransform = _t1.Group;
        _layer2.RenderTransformOrigin = RelativePoint.Center;
        _layer2.RenderTransform = _t2.Group;
        _glow.Opacity = 0;
        // Minimized parks the loop (OnFrame); restoring restarts it.
        _hostWindow = new HostWindowWatch(host, TryStart);
    }

    /// <summary>The smoothed pulse currently on screen (0..1) — diagnostics/tests.</summary>
    public double CurrentPulse => _pulse;

    /// <summary>False for the "Drift (no beat)" style: the layers keep drifting but the
    /// beat target is pinned at 0, so the backdrop scale and glow never swell.</summary>
    public bool BeatReactive { get; set; } = true;

    /// <summary>The Drift Movement knob as a multiplier (1 = stock pace, 0 = layers held still;
    /// GitHub #111). The beat pulse is untouched. A change keeps the current pose and only
    /// alters the pace from here on.</summary>
    public double Speed
    {
        get => _speed;
        set
        {
            if (!double.IsFinite(value)) value = 1.0;
            value = Math.Max(0, value);
            if (value == _speed) return;
            var before = MotionSpeed;
            _speed = value;
            _motionOffsetMs = FlowingArtworkMotion.RebaseOffsetMs(_clock.Elapsed.TotalMilliseconds, before, _motionOffsetMs, MotionSpeed);
        }
    }

    /// <summary>True while a frame callback is pending.</summary>
    public bool IsRunning => _running;

    /// <summary>True while parked on its last pose because nothing plays.</summary>
    internal bool IsRestingPaused => _restingPaused;

    /// <summary>Turns the animation on or off. Off snaps the backdrop back to rest.</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            if (value) TryStart();
            else Rest();
        }
    }

    private void TryStart()
    {
        if (_disposed || !_enabled || _running) return;
        if (_hostWindow.IsMinimized)
        {
            // No poll while minimized: restoring the window calls back into TryStart.
            StopVisibilityPoll();
            return;
        }
        if (!_host.IsEffectivelyVisible || TopLevel.GetTopLevel(_host) is not { } topLevel)
        {
            // Nothing to draw on yet — poll gently until the host can be seen. Cheaper
            // than keeping the compositor's frame loop hot for an invisible surface.
            StartVisibilityPoll();
            return;
        }
        StopVisibilityPoll();
        if (ParkWhileCovered()) return;
        if (_restingPaused)
        {
            if (!_context().IsPlaying)
            {
                StartPlayPoll();
                return;
            }
            _restingPaused = false;
            StopPlayPoll();
        }
        _running = true;
        _lastFrameMs = _clock.Elapsed.TotalMilliseconds;
        topLevel.RequestAnimationFrame(OnFrame);
    }

    /// <summary>True (and the loop parked) while the host is under the sheet's still copy.</summary>
    private bool ParkWhileCovered()
    {
        if (!SheetCover.IsCovered(_host)) return false;
        if (double.IsNaN(_coveredAtMs))
        {
            _coveredAtMs = _clock.Elapsed.TotalMilliseconds;
            SheetCover.Changed += OnSheetCoverChanged;
        }
        return true;
    }

    private void OnSheetCoverChanged(object? sender, EventArgs e)
    {
        if (double.IsNaN(_coveredAtMs) || (!_disposed && SheetCover.IsCovered(_host))) return;
        SheetCover.Changed -= OnSheetCoverChanged;
        // Resume from the pose it stopped at: the covered time never happened for the motion.
        _motionOffsetMs -= (_clock.Elapsed.TotalMilliseconds - _coveredAtMs) * MotionSpeed;
        _coveredAtMs = double.NaN;
        TryStart();
    }

    private void OnFrame(TimeSpan _)
    {
        if (!_running) return;
        if (_disposed || !_enabled || _hostWindow.IsMinimized)
        {
            _running = false;
            return;
        }
        if (!_host.IsEffectivelyVisible || TopLevel.GetTopLevel(_host) is not { } topLevel)
        {
            _running = false;
            StartVisibilityPoll();
            return;
        }
        if (ParkWhileCovered())
        {
            _running = false;
            return;
        }

        var nowMs = _clock.Elapsed.TotalMilliseconds;
        var dtMs = Math.Clamp(nowMs - _lastFrameMs, 0, 100);
        _lastFrameMs = nowMs;

        var context = _context();
        StepPlay(context.IsPlaying, nowMs, dtMs);
        var target = BeatReactive ? BeatPulseSource.Evaluate(_meter, _meter.NowMs, context) : 0;
        _pulse = FlowingArtworkMotion.Smooth(_pulse, target, dtMs);

        var size = _backdrop.Bounds.Size;
        if (size.Width > 0 && size.Height > 0)
            Apply(FlowingArtworkMotion.Evaluate(
                FlowingArtworkMotion.MotionTimeMs(nowMs, MotionSpeed, _motionOffsetMs) / 1000.0,
                size.Width, size.Height, _pulse));

        // Still and nothing playing: this pose is what every further frame would draw.
        if (!context.IsPlaying && _play <= 0 && _pulse < RestingPulse)
        {
            _running = false;
            _restingPaused = true;
            StartPlayPoll();
            return;
        }

        topLevel.RequestAnimationFrame(OnFrame);
    }

    /// <summary>Below this the beat pulse no longer shows (scale within 0.01%, glow invisible).</summary>
    private const double RestingPulse = 0.002;

    /// <summary>Moves the play share toward 1 while playing, toward 0 once a pause has held for
    /// <see cref="PauseHoldMs"/>; the motion clock is rebased so the layers never jump.</summary>
    private void StepPlay(bool playing, double nowMs, double dtMs)
    {
        if (playing || double.IsNaN(_lastPlayingMs)) _lastPlayingMs = nowMs;
        double next;
        if (playing)
            next = ResumeEaseMs <= 0 ? 1 : Math.Min(1, _play + dtMs / ResumeEaseMs);
        else if (nowMs - _lastPlayingMs < PauseHoldMs)
            next = _play;
        else
            next = PauseEaseMs <= 0 ? 0 : Math.Max(0, _play - dtMs / PauseEaseMs);
        if (next == _play) return;
        var before = MotionSpeed;
        _play = next;
        _motionOffsetMs = FlowingArtworkMotion.RebaseOffsetMs(nowMs, before, _motionOffsetMs, MotionSpeed);
    }

    /// <summary>While parked for a pause: a quarter-second look at the player (far cheaper than
    /// the frame loop) that starts the motion again on play.</summary>
    private void StartPlayPoll()
    {
        if (_playPoll != null) return;
        _playPoll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _playPoll.Tick += (_, _) =>
        {
            if (_disposed || !_enabled) { StopPlayPoll(); return; }
            if (_context().IsPlaying) TryStart();
        };
        _playPoll.Start();
    }

    private void StopPlayPoll()
    {
        if (_playPoll == null) return;
        _playPoll.Stop();
        _playPoll = null;
    }

    private void Apply(FlowFrame frame)
    {
        _backdropScale.ScaleX = frame.BackdropScale;
        _backdropScale.ScaleY = frame.BackdropScale;
        _glow.Opacity = frame.GlowOpacity;
        ApplyLayer(_t1, _layer1, frame.Layer1);
        ApplyLayer(_t2, _layer2, frame.Layer2);
    }

    private static void ApplyLayer(LayerTransforms t, Visual layer, FlowLayerPose pose)
    {
        t.Scale.ScaleX = pose.Scale;
        t.Scale.ScaleY = pose.Scale;
        t.Rotate.Angle = pose.AngleDeg;
        t.Translate.X = pose.X;
        t.Translate.Y = pose.Y;
        layer.Opacity = pose.Opacity;
    }

    private void Rest()
    {
        _running = false;
        StopVisibilityPoll();
        StopPlayPoll();
        _pulse = 0;
        _backdropScale.ScaleX = 1;
        _backdropScale.ScaleY = 1;
        _glow.Opacity = 0;
    }

    private void StartVisibilityPoll()
    {
        if (_visibilityPoll != null) return;
        _visibilityPoll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _visibilityPoll.Tick += (_, _) =>
        {
            if (_disposed || !_enabled) { StopVisibilityPoll(); return; }
            if (_host.IsEffectivelyVisible && TopLevel.GetTopLevel(_host) != null)
                TryStart();
        };
        _visibilityPoll.Start();
    }

    private void StopVisibilityPoll()
    {
        if (_visibilityPoll == null) return;
        _visibilityPoll.Stop();
        _visibilityPoll = null;
    }

    public void Dispose()
    {
        if (!double.IsNaN(_coveredAtMs)) SheetCover.Changed -= OnSheetCoverChanged;
        _coveredAtMs = double.NaN;
        _disposed = true;
        _enabled = false;
        Rest();
    }
}
