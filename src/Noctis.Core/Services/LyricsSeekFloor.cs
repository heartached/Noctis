using System;

namespace Noctis.Services;

/// <summary>
/// Holds the lyrics clock at a seek's target until the clock has passed it. Right after a seek
/// (a clicked line, a timeline drag's release) or Play after a pause, the playback clock
/// restarts at the player's position, and with the output latency taken off its first samples
/// fall before it: the line above the clicked one lit for a few frames, then the clicked one
/// (desktop log: seek to 73300 ms, "active 0→2 at 73200ms", 2→3 36 ms later). Nothing before
/// the target plays after the seek, so the estimate is held there, which takes at most the
/// latency. A floor further ahead than that is not this seek's (the player moved since) and is
/// dropped. Shared by the desktop's LyricsViewModel and the phone's LyricsPageViewModel, so the
/// two clocks cannot drift apart.
/// </summary>
public sealed class LyricsSeekFloor
{
    /// <summary>A seek can land a frame or so before its target; the floor still holds then.</summary>
    public const double SlackMs = 50;

    private double _floorMs = double.NaN;

    /// <summary>A floor is waiting for the clock to pass it.</summary>
    public bool IsSet => !double.IsNaN(_floorMs);

    /// <summary>The floor (ms), NaN when none.</summary>
    public double FloorMs => _floorMs;

    /// <summary>Holds the clock at <paramref name="targetMs"/> until it has passed it.</summary>
    public void Set(double targetMs) => _floorMs = targetMs;

    /// <summary>As <see cref="Set"/>, unless a floor is already waiting (Play right after a
    /// seek made while paused keeps the seek's).</summary>
    public void SetIfNone(double targetMs)
    {
        if (double.IsNaN(_floorMs)) _floorMs = targetMs;
    }

    /// <summary>Forget the floor (the song changed).</summary>
    public void Clear() => _floorMs = double.NaN;

    /// <summary>The clock's estimate <paramref name="estimateMs"/> (latency already taken off),
    /// held at the floor while it is behind it by no more than the latency.</summary>
    public double Apply(double estimateMs, double latencyMs)
    {
        if (double.IsNaN(_floorMs)) return estimateMs;
        if (estimateMs >= _floorMs || _floorMs - estimateMs > latencyMs + SlackMs)
        {
            _floorMs = double.NaN;
            return estimateMs;
        }
        return _floorMs;
    }
}
