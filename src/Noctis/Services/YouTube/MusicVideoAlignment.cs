using Noctis.Services.AudioAnalysis;

namespace Noctis.Services.YouTube;

/// <summary>What <see cref="MusicVideoAlignment.Align"/> found: the video's offset against the song
/// (positive: the video runs that far ahead, past an intro), and how sure it is.</summary>
/// <param name="OffsetMs">Video time minus song time for the same music.</param>
/// <param name="Correlation">Normalised correlation of the two onset envelopes at that offset (0-1).</param>
/// <param name="Margin">How much better the best offset correlates than the next best one at least a
/// second away (a beat or a bar off correlates too: the margin says the match is this offset, not the beat).</param>
/// <param name="Agreement">Share of the song's windows whose own best offset is this one: under 1 when the
/// video adds a pause (a skit) or a cut in the middle, which no single offset can follow.</param>
/// <param name="IsConfident">True when the offset can be used; false changes nothing.</param>
public sealed record MusicVideoAlignResult(int OffsetMs, double Correlation, double Margin, double Agreement, bool IsConfident)
{
    public static readonly MusicVideoAlignResult None = new(0, 0, 0, 0, false);

    public override string ToString() =>
        $"offset={OffsetMs / 1000.0:+0.00;-0.00;0} s r={Correlation:0.00} margin={Margin:0.000} agree={Agreement:0.00} {(IsConfident ? "confident" : "no confidence")}";
}

/// <summary>
/// Lines a music video up with the song by their sound (12-16, owner: "the music video from
/// youtube is very behind": the official video ran 5:10 against the song's 3:43, an intro in
/// front, so position for position the picture showed an earlier part of the song). Both are
/// decoded to mono at <see cref="SampleRate"/>; each becomes an onset envelope (how much the
/// sound grows, summed over log-spaced bands, 100 frames a second, so loudness and the codec do
/// not matter); the offset is where the two envelopes correlate best. Pure, no I/O; the decode
/// is <see cref="MusicVideoAligner"/>'s.
/// <para>
/// Confidence: the best offset must correlate clearly (<see cref="MinCorrelation"/>), beat the next
/// best offset a second or more away by <see cref="MinMargin"/>, and be the best offset of at least
/// half of the song's 30 s windows (<see cref="MinAgreement"/>). Measured on synthetic recordings
/// sharing one drum pattern (MusicVideoAlignmentTests): the same recording behind an intro, quieter,
/// duller and with hiss, margin 0.08-0.21, agreement 1; sixteen unrelated pairs r 0.24-0.32, margin
/// 0.001-0.022, agreement 0-0.5. Unrelated sound, silence or too little overlap give no
/// confidence, and nothing changes.
/// </para>
/// </summary>
public static class MusicVideoAlignment
{
    public const int SampleRate = 8000;
    /// <summary>Envelope frames a second (10 ms each).</summary>
    public const int FramesPerSecond = 100;
    private const int Hop = SampleRate / FramesPerSecond;
    private const int FrameSize = 256;
    private const int Bands = 12;
    /// <summary>Coarse search: this many envelope frames pooled into one.</summary>
    private const int Pool = 4;

    public const double MinCorrelation = 0.35;
    public const double MinMargin = 0.04;
    public const double MinAgreement = 0.5;
    /// <summary>Least overlap of song and video an offset is judged on (or the whole song when shorter).</summary>
    public const double MinOverlapSeconds = 30;
    /// <summary>Windows the agreement is read in.</summary>
    public const double WindowSeconds = 30;

    /// <summary>Band edges in FFT bins (log-spaced from ~60 Hz to 4 kHz).</summary>
    private static readonly int[] BandEdges = MakeBandEdges();

    private static int[] MakeBandEdges()
    {
        var edges = new int[Bands + 1];
        double lo = 60, hi = SampleRate / 2.0;
        for (var b = 0; b <= Bands; b++)
        {
            var hz = lo * Math.Pow(hi / lo, (double)b / Bands);
            edges[b] = Math.Clamp((int)Math.Round(hz * FrameSize / SampleRate), 1, FrameSize / 2);
        }
        for (var b = 1; b <= Bands; b++)
            if (edges[b] <= edges[b - 1]) edges[b] = Math.Min(FrameSize / 2, edges[b - 1] + 1);
        return edges;
    }

    /// <summary>Builds an onset envelope from mono samples at <see cref="SampleRate"/> fed in any chunks.</summary>
    public sealed class EnvelopeBuilder
    {
        private readonly float[] _ring = new float[FrameSize];
        private long _samples;
        private readonly double[] _re = new double[FrameSize];
        private readonly double[] _im = new double[FrameSize];
        private readonly double[] _window = new double[FrameSize];
        private readonly double[] _prev = new double[Bands];
        private bool _hasPrev;
        private readonly List<float> _env = new();
        private int _sinceFrame;

        public EnvelopeBuilder()
        {
            for (var i = 0; i < FrameSize; i++) _window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (FrameSize - 1));
        }

        public int Frames => _env.Count;

        public void Add(ReadOnlySpan<float> samples)
        {
            foreach (var s in samples)
            {
                _ring[_samples % FrameSize] = float.IsFinite(s) ? s : 0f;
                _samples++;
                if (_samples < FrameSize) continue;
                if (++_sinceFrame < Hop && _samples > FrameSize) continue;
                _sinceFrame = 0;
                Frame();
            }
        }

        private void Frame()
        {
            var start = _samples - FrameSize;
            for (var i = 0; i < FrameSize; i++)
            {
                _re[i] = _ring[(start + i) % FrameSize] * _window[i];
                _im[i] = 0;
            }
            Fft.Forward(_re, _im);
            double flux = 0;
            for (var b = 0; b < Bands; b++)
            {
                double e = 0;
                for (var k = BandEdges[b]; k < BandEdges[b + 1]; k++) e += _re[k] * _re[k] + _im[k] * _im[k];
                var level = Math.Log(e + 1e-6);
                if (_hasPrev && level > _prev[b]) flux += level - _prev[b];
                _prev[b] = level;
            }
            _hasPrev = true;
            _env.Add((float)flux);
        }

        public float[] ToArray() => _env.ToArray();
    }

    /// <summary>The onset envelope of mono samples at <see cref="SampleRate"/>.</summary>
    public static float[] Envelope(ReadOnlySpan<float> mono)
    {
        var b = new EnvelopeBuilder();
        b.Add(mono);
        return b.ToArray();
    }

    /// <summary>
    /// The video's offset against the song from their envelopes, searched within
    /// ±<paramref name="maxOffsetMs"/>: coarse on pooled frames, then refined to one frame.
    /// </summary>
    public static MusicVideoAlignResult Align(float[] songEnvelope, float[] videoEnvelope, int maxOffsetMs)
    {
        var song = Whiten(songEnvelope);
        var video = Whiten(videoEnvelope);
        if (song is null || video is null) return MusicVideoAlignResult.None;
        var maxLag = Math.Max(1, maxOffsetMs * FramesPerSecond / 1000);
        var minOverlap = Math.Min(song.Length, (int)(MinOverlapSeconds * FramesPerSecond));
        if (minOverlap < 5 * FramesPerSecond || video.Length < minOverlap) return MusicVideoAlignResult.None;

        // Coarse: pooled envelopes (a frame or two of jitter between the encodes does not matter).
        var ps = PoolMax(song);
        var pv = PoolMax(video);
        var coarseMax = maxLag / Pool + 1;
        var scores = new double[2 * coarseMax + 1];
        var best = int.MinValue;
        var bestScore = double.NegativeInfinity;
        for (var lag = -coarseMax; lag <= coarseMax; lag++)
        {
            var r = Ncc(ps, pv, lag, minOverlap / Pool);
            scores[lag + coarseMax] = r;
            if (r > bestScore) { bestScore = r; best = lag; }
        }
        if (best == int.MinValue || double.IsNegativeInfinity(bestScore)) return MusicVideoAlignResult.None;

        // Prominence: the best offset against the next best one at least a second away (a song's
        // beat makes the offsets a bar or a beat off correlate too, so those count, not the average).
        var second = double.NegativeInfinity;
        var guard = FramesPerSecond / Pool;
        for (var i = 0; i < scores.Length; i++)
        {
            var lag = i - coarseMax;
            if (Math.Abs(lag - best) <= guard) continue;
            if (scores[i] > second) second = scores[i];
        }
        var prominence = double.IsNegativeInfinity(second) ? bestScore : bestScore - second;

        // Fine: one frame, around the coarse pick.
        var fineBest = best * Pool;
        var fineScore = double.NegativeInfinity;
        for (var lag = best * Pool - 2 * Pool; lag <= best * Pool + 2 * Pool; lag++)
        {
            if (Math.Abs(lag) > maxLag) continue;
            var r = Ncc(song, video, lag, minOverlap);
            if (r > fineScore) { fineScore = r; fineBest = lag; }
        }
        if (double.IsNegativeInfinity(fineScore)) return MusicVideoAlignResult.None;

        var agreement = Agreement(ps, pv, best, coarseMax);
        var confident = fineScore >= MinCorrelation && prominence >= MinMargin && agreement >= MinAgreement;
        return new MusicVideoAlignResult(fineBest * 1000 / FramesPerSecond, fineScore, prominence, agreement, confident);
    }

    /// <summary>Share of the song's windows whose own best offset is within half a second of
    /// <paramref name="lag"/> (pooled frames). Windows with too little sound are not counted.</summary>
    private static double Agreement(float[] song, float[] video, int lag, int maxLag)
    {
        var win = (int)(WindowSeconds * FramesPerSecond / Pool);
        if (song.Length < win) return 1;
        int agree = 0, counted = 0;
        for (var start = 0; start + win <= song.Length; start += win / 2)
        {
            var part = song.AsSpan(start, win).ToArray();
            double energy = 0;
            foreach (var x in part) energy += x * x;
            if (energy < win * 0.05) continue; // a quiet stretch says nothing
            var best = int.MinValue;
            var bestScore = double.NegativeInfinity;
            for (var l = -maxLag; l <= maxLag; l++)
            {
                var r = NccAt(part, video, start, l);
                if (r > bestScore) { bestScore = r; best = l; }
            }
            counted++;
            if (Math.Abs(best - lag) * Pool <= FramesPerSecond / 2) agree++;
        }
        return counted == 0 ? 0 : (double)agree / counted;
    }

    /// <summary>Correlation of a window of the song (starting at song frame <paramref name="start"/>)
    /// with the video at <paramref name="lag"/>; -inf when the video does not cover it.</summary>
    private static double NccAt(float[] part, float[] video, int start, int lag)
    {
        var v0 = start + lag;
        if (v0 < 0 || v0 + part.Length > video.Length) return double.NegativeInfinity;
        double dot = 0, ee = 0, vv = 0;
        for (var i = 0; i < part.Length; i++)
        {
            double a = part[i], b = video[v0 + i];
            dot += a * b; ee += a * a; vv += b * b;
        }
        return ee <= 0 || vv <= 0 ? double.NegativeInfinity : dot / Math.Sqrt(ee * vv);
    }

    /// <summary>Normalised correlation of song frame i with video frame i + lag over their overlap.</summary>
    private static double Ncc(float[] song, float[] video, int lag, int minOverlap)
    {
        var s0 = Math.Max(0, -lag);
        var s1 = Math.Min(song.Length, video.Length - lag);
        var count = s1 - s0;
        if (count < minOverlap) return double.NegativeInfinity;
        double dot = 0, ss = 0, vv = 0;
        for (var i = s0; i < s1; i++)
        {
            double a = song[i], b = video[i + lag];
            dot += a * b; ss += a * a; vv += b * b;
        }
        return ss <= 0 || vv <= 0 ? double.NegativeInfinity : dot / Math.Sqrt(ss * vv);
    }

    /// <summary>The envelope minus its running mean (one second), divided by its spread; null for
    /// silence or nothing.</summary>
    private static float[]? Whiten(float[] env)
    {
        if (env.Length < FramesPerSecond) return null;
        var half = FramesPerSecond / 2;
        var prefix = new double[env.Length + 1];
        for (var i = 0; i < env.Length; i++) prefix[i + 1] = prefix[i] + env[i];
        var outp = new float[env.Length];
        double sum2 = 0;
        for (var i = 0; i < env.Length; i++)
        {
            int a = Math.Max(0, i - half), b = Math.Min(env.Length, i + half + 1);
            var d = env[i] - (prefix[b] - prefix[a]) / (b - a);
            outp[i] = (float)d;
            sum2 += d * d;
        }
        var std = Math.Sqrt(sum2 / env.Length);
        if (!(std > 1e-4)) return null;
        for (var i = 0; i < outp.Length; i++) outp[i] = (float)(outp[i] / std);
        return outp;
    }

    private static float[] PoolMax(float[] env)
    {
        var outp = new float[env.Length / Pool];
        for (var i = 0; i < outp.Length; i++)
        {
            var m = env[i * Pool];
            for (var k = 1; k < Pool; k++) m = Math.Max(m, env[i * Pool + k]);
            outp[i] = m;
        }
        return outp;
    }
}
