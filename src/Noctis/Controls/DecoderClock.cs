using System;

namespace Noctis.Controls;

/// <summary>
/// Where a synced music video really is, between LibVLC's clock updates (Discord 12-01,
/// "choppy playback"). LibVLC's <c>Time</c> moves in steps of about 250-500 ms and reads up to
/// ~500 ms behind the picture on screen (measured with a frame-numbered clip,
/// MusicVideoSyncProbeTests), and right after a seek it reports the requested time before the
/// decoder got there. Compared with the song's position as it was, that lag looked like drift:
/// the old 350 ms tolerance re-seeked a local clip about once a second in steady play (17 seeks
/// in 20 s, each a visible jump). Here a step is taken when the clock moves (sampled per frame),
/// and the time since is added while the clip plays; a small drift is then taken in by
/// playing a little faster or slower (<see cref="NudgeRate"/>) instead of a seek.
/// Thread-safe.
/// </summary>
internal sealed class DecoderClock
{
    /// <summary>Longest the clock is carried forward without an update (a stalled stream does not run on).</summary>
    public const int MaxCarryMs = 1000;
    /// <summary>Drift taken in by the rate from this size on; under <see cref="NudgeStopMs"/> the rate is the song's again.</summary>
    public const int NudgeStartMs = 80;
    public const int NudgeStopMs = 30;
    /// <summary>Most the rate is moved off the song's (±12 %: a 500 ms drift is gone in about 4 s).</summary>
    public const double MaxNudge = 0.12;

    private readonly object _lock = new();
    private long _value = -1, _at, _lastRaw = long.MinValue;
    private bool _playing;
    private double _rate = 1;

    /// <summary>A reading of LibVLC's clock at <paramref name="now"/> (ms ticks): a new value moves the anchor.</summary>
    public void Observe(long vlcMs, long now)
    {
        lock (_lock)
        {
            if (vlcMs == _lastRaw) return;
            _lastRaw = vlcMs;
            _value = vlcMs;
            _at = now;
        }
    }

    /// <summary>A seek or start to <paramref name="ms"/>: LibVLC reports that value at once, so
    /// readings of it are not news; the next different one is.</summary>
    public void Reset(long ms, long now)
    {
        lock (_lock)
        {
            _value = ms;
            _at = now;
            _lastRaw = ms;
        }
    }

    public void SetPlaying(bool playing, long now)
    {
        lock (_lock)
        {
            if (playing == _playing) return;
            if (_value >= 0) _value = EstimateLocked(now);
            _at = now;
            _playing = playing;
        }
    }

    /// <summary>The speed the clip plays at now (the song's, or a nudge).</summary>
    public void SetRate(double rate, long now)
    {
        lock (_lock)
        {
            if (_value >= 0) _value = EstimateLocked(now);
            _at = now;
            _rate = double.IsNaN(rate) || rate <= 0 ? 1 : rate;
        }
    }

    /// <summary>The clip's position at <paramref name="now"/>, or -1 before the first reading.</summary>
    public long Estimate(long now)
    {
        lock (_lock) return EstimateLocked(now);
    }

    private long EstimateLocked(long now) =>
        _value < 0 ? -1 : _value + (_playing ? (long)(Math.Clamp(now - _at, 0, MaxCarryMs) * _rate) : 0);

    /// <summary>
    /// The speed that takes in <paramref name="driftMs"/> (song minus clip: positive = the clip
    /// is behind) at the song's <paramref name="baseRate"/>, given the clip plays at
    /// <paramref name="currentRate"/> now: faster or slower in proportion, up to
    /// <see cref="MaxNudge"/>, from <see cref="NudgeStartMs"/> on; back to the song's under
    /// <see cref="NudgeStopMs"/>; unchanged in between (no flapping).
    /// </summary>
    public static double NudgeRate(long driftMs, double baseRate, double currentRate)
    {
        var abs = Math.Abs(driftMs);
        if (abs <= NudgeStopMs) return baseRate;
        if (abs < NudgeStartMs) return currentRate;
        var factor = Math.Clamp(driftMs / 2000.0, -MaxNudge, MaxNudge);
        return baseRate * (1 + factor);
    }
}
