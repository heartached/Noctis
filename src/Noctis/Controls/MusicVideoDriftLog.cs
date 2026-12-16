using System;

namespace Noctis.Controls;

/// <summary>
/// How far a music video that follows the song is from it, summed up in the log every
/// <see cref="WindowMs"/> of play (12-16, owner: "the music video is very behind the track's
/// audio"; until then only the opt-in NOCTIS_MV_TRACE file showed it). Each sync check gives the
/// song's position (with the video's offset) minus where the decoder is: positive = the picture
/// is behind the song. The song's own seeks are left out (they are not drift). One line:
/// "MusicVideo.Drift | LyricsVideo median +40 ms, 95% 120 ms, max 310 ms, 0 seeks, rate 1.000,
/// 118 checks in 30 s". Thread-safe.
/// </summary>
internal sealed class MusicVideoDriftLog
{
    public const int WindowMs = 30_000;
    private const int MaxSamples = 512;

    private readonly object _lock = new();
    private readonly int[] _samples = new int[MaxSamples];
    private int _count;
    private long _start = -1;
    private int _seeks;

    /// <summary>One sync check: <paramref name="driftMs"/> (song minus video), whether it seeked to
    /// correct it. Returns the summary when a window is full, else null.</summary>
    public string? Add(long driftMs, bool corrected, double rate, long now)
    {
        lock (_lock)
        {
            if (_start < 0) _start = now;
            if (_count < MaxSamples) _samples[_count++] = (int)Math.Clamp(driftMs, int.MinValue / 2, int.MaxValue / 2);
            if (corrected) _seeks++;
            if (now - _start < WindowMs || _count == 0) return null;
            var line = Summary(rate, now - _start);
            _count = 0;
            _seeks = 0;
            _start = now;
            return line;
        }
    }

    private string Summary(double rate, long spanMs)
    {
        var sorted = _samples.AsSpan(0, _count).ToArray();
        Array.Sort(sorted);
        var median = sorted[sorted.Length / 2];
        var abs = Array.ConvertAll(sorted, Math.Abs);
        Array.Sort(abs);
        var p95 = abs[Math.Min(abs.Length - 1, (int)(abs.Length * 0.95))];
        var max = abs[^1];
        return string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"median {median:+0;-0;0} ms, 95% {p95} ms, max {max} ms, {_seeks} seeks, rate {rate:0.000}, {_count} checks in {spanMs / 1000.0:0} s");
    }

    /// <summary>The play stopped (pause, seek by the song, out of view): a window does not span it.</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _count = 0;
            _seeks = 0;
            _start = -1;
        }
    }
}
