using System;

namespace Noctis.Services;

/// <summary>
/// The playing-row equalizer's five bars (the desktop's EqVisualizer on the player bar and the
/// playing rows, the phone's PlayingBars) driven by the audio being heard: the beat pulse
/// (<see cref="BeatMeter"/>) lifts every bar, and each bar also jumps when its own spectrum
/// band (<see cref="SpectrumMeter"/>, bass left, treble right) rises over that band's recent
/// average, so a kick moves the left bar, a hi-hat the right one. Nothing else moves them: a
/// steady tone or silence holds them still (the old mix added a free-running 1.4-2 Hz sine at
/// all times, which danced out of step with the music and on a held note or a quiet intro).
/// Raw band levels alone read as stuck (five bands three octaves wide are always loud), which
/// is why a band moves its bar by its rise over its own average, not by its level; the level
/// only tilts the resting row a little (<see cref="Tone"/>).
/// Eased per bar with a fast attack and a release that falls between beats. Pure state, no
/// clock or thread of its own: the caller reads the meters (at <see cref="LeadMs"/> ahead on
/// the desktop) and steps it once per frame.
/// </summary>
public sealed class RowEqMotion
{
    public const int BarCount = 5;

    /// <summary>Level of every bar with no beat and no rise (silence, a held note).</summary>
    public const double Rest = 0.12;
    /// <summary>Lift of every bar at a beat pulse of 1.</summary>
    public const double Bounce = 0.55;
    /// <summary>Tilt by the spectrum's shape: band − mean band.</summary>
    public const double Tone = 0.35;
    /// <summary>Lift of a bar per unit its band rises over the band's own average.</summary>
    public const double Rise = 3.0;
    /// <summary>A rise smaller than this (about 1 dB) moves nothing: a held low note's band
    /// wobbles that much with the analysis window's phase.</summary>
    public const double RiseDeadZone = 0.02;
    /// <summary>Time constant (ms) of each band's running average.</summary>
    public const double AverageTauMs = 350;
    /// <summary>Per-bar easing: a fast rise, a fall that settles between beats at 120 BPM.</summary>
    public const double AttackMs = 25;
    public const double ReleaseMs = 120;

    /// <summary>
    /// How far ahead of "now" the desktop reads the meters (ms). Both meters stamp their data
    /// with the time it is heard; what the eye sees still trails that by the beat meter's
    /// 20 ms detection block (an onset is stamped at the block's end), half a frame tick on
    /// average and the frame on its way to the screen. Every output keeps at least this much
    /// rendered ahead of the speaker (the engine 100 ms, the shared sink 50, the side decode
    /// 150), so the read finds the data. Measured: RowEqMotionSyncTests.
    /// </summary>
    public const double LeadMs = 40;

    private readonly float[] _average = new float[BarCount];
    private readonly float[] _target = new float[BarCount];
    private readonly float[] _shown = new float[BarCount];
    private bool _seeded;

    /// <summary>The eased 0..1 level of each bar, bass left.</summary>
    public ReadOnlySpan<float> Levels => _shown;

    /// <summary>One frame of live audio: <paramref name="pulse"/> (0..1) and five bands (0..1).</summary>
    public void Step(double pulse, ReadOnlySpan<float> bands, double dtMs)
    {
        if (!_seeded)
        {
            // The first live frame (a track start, audio back after a gap) is the baseline, not
            // a rise: an empty average would read the whole spectrum as one big jump.
            bands[..BarCount].CopyTo(_average);
            _seeded = true;
        }
        LiveLevels(pulse, bands, _average, _target);
        TrackAverage(_average, bands, dtMs);
        Smooth(_shown, _target, dtMs, AttackMs, ReleaseMs);
    }

    /// <summary>No live audio this frame: ease to the resting row; the next live frame re-seeds.</summary>
    public void Settle(double dtMs)
    {
        _seeded = false;
        _target.AsSpan().Fill((float)Rest);
        Smooth(_shown, _target, dtMs, AttackMs, ReleaseMs);
    }

    /// <summary>Back to nothing shown (a level of 0) and no baseline.</summary>
    public void Reset()
    {
        _seeded = false;
        Array.Clear(_shown);
        Array.Clear(_average);
    }

    /// <summary>
    /// Target 0..1 levels: Rest + Bounce·pulse + Tone·(band − mean) + Rise·max(0, band − average − dead zone).
    /// Pure; exposed for tests.
    /// </summary>
    public static void LiveLevels(double pulse, ReadOnlySpan<float> bands, ReadOnlySpan<float> average, Span<float> levels)
    {
        double mean = 0;
        for (var i = 0; i < BarCount; i++) mean += bands[i];
        mean /= BarCount;
        for (var i = 0; i < BarCount; i++)
        {
            var rise = Math.Max(0, bands[i] - average[i] - RiseDeadZone);
            var level = Rest + Bounce * pulse + Tone * (bands[i] - mean) + Rise * rise;
            levels[i] = (float)Math.Clamp(level, 0, 1);
        }
    }

    /// <summary>Moves each band's running average toward its level over <paramref name="dtMs"/>.</summary>
    public static void TrackAverage(Span<float> average, ReadOnlySpan<float> bands, double dtMs)
    {
        var k = (float)(1 - Math.Exp(-Math.Max(0, dtMs) / AverageTauMs));
        for (var i = 0; i < BarCount; i++) average[i] += (bands[i] - average[i]) * k;
    }

    /// <summary>Eases <paramref name="shown"/> toward <paramref name="target"/> over <paramref name="dtMs"/>:
    /// up with the attack, down with the release time constant (SpectrumVisualizer.Smooth's curve).</summary>
    public static void Smooth(Span<float> shown, ReadOnlySpan<float> target, double dtMs, double attackMs, double releaseMs)
    {
        var up = (float)(1 - Math.Exp(-dtMs / attackMs));
        var down = (float)(1 - Math.Exp(-dtMs / releaseMs));
        for (var i = 0; i < shown.Length; i++)
        {
            var t = target[i];
            var s = shown[i];
            shown[i] = t > s ? s + (t - s) * up : s + (t - s) * down;
        }
    }
}
