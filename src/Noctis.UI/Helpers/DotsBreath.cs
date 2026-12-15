using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace Noctis.Helpers;

/// <summary>
/// The lyrics page's intro / interlude dots breathing in scale (1 → 0.88 → 1, a 2.1 s sine
/// in-out each way, as the style animation it replaces) on the frame clock, on a breath clock
/// that runs only while <see cref="IsActiveProperty"/> and <see cref="IsPlayingProperty"/> are
/// both set. Paused, the clock stops and the dots keep their size (the animation was removed
/// on pause and they jumped back to full size); playing again they go on from there. Not
/// active, they rest at full size. Nothing runs while paused or stopped (GitHub #283).
/// The control's RenderTransform must be a <see cref="ScaleTransform"/>.
/// </summary>
public static class DotsBreath
{
    /// <summary>The smallest scale of the breath (LyricsPageMotion draws the same).</summary>
    public const double MinScale = 0.88;

    /// <summary>Seconds from full size to <see cref="MinScale"/> (and back again).</summary>
    public const double HalfPeriodSeconds = 2.1;

    public static readonly AttachedProperty<bool> IsActiveProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsActive", typeof(DotsBreath));

    public static readonly AttachedProperty<bool> IsPlayingProperty =
        AvaloniaProperty.RegisterAttached<Control, bool>("IsPlaying", typeof(DotsBreath));

    public static bool GetIsActive(Control control) => control.GetValue(IsActiveProperty);
    public static void SetIsActive(Control control, bool value) => control.SetValue(IsActiveProperty, value);
    public static bool GetIsPlaying(Control control) => control.GetValue(IsPlayingProperty);
    public static void SetIsPlaying(Control control, bool value) => control.SetValue(IsPlayingProperty, value);

    /// <summary>The scale <paramref name="seconds"/> of breathing in (0 = full size).</summary>
    public static double ScaleAt(double seconds) =>
        1 - (1 - MinScale) * (1 - Math.Cos(Math.PI * Math.Max(0, seconds) / HalfPeriodSeconds)) / 2;

    private sealed class Breath
    {
        public double Seconds;
        public double LastMs;
        public int Run;          // the frame loop running; 0 = none
        public int NextRun;
    }

    private static readonly ConditionalWeakTable<Control, Breath> Breaths = new();

    static DotsBreath()
    {
        IsActiveProperty.Changed.AddClassHandler<Control>((c, _) => Update(c));
        IsPlayingProperty.Changed.AddClassHandler<Control>((c, _) => Update(c));
    }

    private static Breath BreathOf(Control control)
    {
        if (Breaths.TryGetValue(control, out var breath)) return breath;
        breath = new Breath();
        Breaths.Add(control, breath);
        // Back on the page with the dots still breathing: the loop stopped when it left.
        control.AttachedToVisualTree += (_, _) => Update(control);
        return breath;
    }

    private static void Update(Control control)
    {
        var breath = BreathOf(control);
        if (!GetIsActive(control))
        {
            breath.Run = 0;
            breath.Seconds = 0;
            SetScale(control, 1);
            return;
        }
        if (!GetIsPlaying(control))
        {
            breath.Run = 0;      // hold
            return;
        }
        if (breath.Run != 0 || TopLevel.GetTopLevel(control) is not { } topLevel) return;
        var run = breath.Run = ++breath.NextRun;
        breath.LastMs = NowMs();
        topLevel.RequestAnimationFrame(Frame);

        void Frame(TimeSpan _)
        {
            if (breath.Run != run) return;
            if (TopLevel.GetTopLevel(control) is not { } tl)
            {
                breath.Run = 0;
                return;
            }
            var now = NowMs();
            // A stalled UI thread moves the breath on by at most a frame's worth of a slow one.
            breath.Seconds += Math.Clamp((now - breath.LastMs) / 1000.0, 0, 0.1);
            breath.LastMs = now;
            SetScale(control, ScaleAt(breath.Seconds));
            tl.RequestAnimationFrame(Frame);
        }
    }

    private static void SetScale(Control control, double scale)
    {
        if (control.RenderTransform is not ScaleTransform st) return;
        // ReSharper disable CompareOfFloatsByEqualityOperator
        if (st.ScaleX != scale) st.ScaleX = scale;
        if (st.ScaleY != scale) st.ScaleY = scale;
        // ReSharper restore CompareOfFloatsByEqualityOperator
    }

    private static double NowMs() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency;
}
