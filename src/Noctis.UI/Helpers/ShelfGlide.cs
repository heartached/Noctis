using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;

namespace Noctis.Helpers;

/// <summary>
/// A sideways shelf's arrow scroll (Home, owner 12-18: "a smooth clean scrolling animation"):
/// instead of jumping, the offset glides to where the arrow sends it, on the wheel's own curve
/// (<see cref="SmoothScrollBehavior.Advance(double,double,double,double,ref double)"/>, a
/// critically damped spring: about half way in 100 ms, 97 % at 300 ms, landed by
/// <see cref="SettleMs"/>), stepped by the compositor frame clock against real elapsed time.
///
/// A click only moves the target, never the position or the velocity, so quick clicks add up
/// into one continuous glide instead of restarting it. Anything else that moves the shelf
/// (a touchpad or Shift+wheel scroll, a re-layout) wins: the glide sees the offset is no longer
/// the one it wrote and stops there, so the two never fight.
/// </summary>
public sealed class ShelfGlide
{
    /// <summary>How long a glide takes to land (~99 %), as the wheel's notch.</summary>
    public const double SettleMs = 380;

    private readonly ScrollViewer _shelf;
    private double _current;
    private double _target;
    private double _velocity;
    private double _applied = double.NaN;
    private long _lastFrame;
    private bool _isFrameQueued;

    public ShelfGlide(ScrollViewer shelf) => _shelf = shelf;

    public bool IsRunning { get; private set; }

    /// <summary>Where the shelf is heading: the glide's target while it runs, else where it is.</summary>
    public double Target => IsRunning ? _target : _shelf.Offset.X;

    /// <summary>Glides to <paramref name="x"/> (clamped to the shelf); mid-glide this only moves
    /// the target.</summary>
    public void GlideTo(double x)
    {
        var max = Math.Max(0, _shelf.Extent.Width - _shelf.Viewport.Width);
        // A fresh glide, or something else moved the shelf since the last frame: start from
        // where the shelf actually is, at rest.
        if (!IsRunning || double.IsNaN(_applied) || Math.Abs(_shelf.Offset.X - _applied) > 1)
        {
            _current = _shelf.Offset.X;
            _velocity = 0;
            _lastFrame = Stopwatch.GetTimestamp();
        }
        _target = Math.Clamp(x, 0, max);
        IsRunning = true;
        QueueFrame();
    }

    /// <summary>Ends a glide on its target at once (the page is leaving the screen).</summary>
    public void Land()
    {
        if (!IsRunning) return;
        Apply(Math.Clamp(_target, 0, Math.Max(0, _shelf.Extent.Width - _shelf.Viewport.Width)));
        Stop();
    }

    public void Stop()
    {
        IsRunning = false;
        _velocity = 0;
        _applied = double.NaN;
    }

    private void OnFrame(TimeSpan _)
    {
        _isFrameQueued = false;
        if (!IsRunning) return;

        // Scrolled by something else since this glide's last frame: that scroll wins.
        if (!double.IsNaN(_applied) && Math.Abs(_shelf.Offset.X - _applied) > 1)
        {
            Stop();
            return;
        }

        var max = Math.Max(0, _shelf.Extent.Width - _shelf.Viewport.Width);
        var target = Math.Clamp(_target, 0, max);
        var now = Stopwatch.GetTimestamp();
        // Real elapsed time, clamped so a stalled UI thread can't make one giant jump.
        var dt = Math.Min((now - _lastFrame) / (double)Stopwatch.Frequency, 0.1);
        _lastFrame = now;

        _current = SmoothScrollBehavior.Advance(_current, target, dt, SettleMs, ref _velocity);
        if (Math.Abs(target - _current) < 0.5 && Math.Abs(_velocity) < 20)
        {
            Apply(target);
            Stop();
            return;
        }
        Apply(_current);
        QueueFrame();
    }

    private void Apply(double x)
    {
        _shelf.Offset = new Vector(x, _shelf.Offset.Y);
        // Read back: the ScrollViewer may coerce; the next frame compares against this.
        _applied = _shelf.Offset.X;
    }

    private void QueueFrame()
    {
        if (!IsRunning || _isFrameQueued) return;
        if (TopLevel.GetTopLevel(_shelf) is not { } top)
        {
            // No frame clock (off screen): land on the target so the shelf never strands part-way.
            Land();
            return;
        }
        _isFrameQueued = true;
        top.RequestAnimationFrame(OnFrame);
    }
}
