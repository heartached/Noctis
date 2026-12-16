using System.Diagnostics;
using Noctis.Services.YouTube;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-16 (owner: "the music video from youtube is very behind compared to the track's audio"; the
/// official video ran 5:10 against the song's 3:43): the video is lined up with the song by their
/// sound. Synthetic recordings: random notes over a steady drum pattern (as repetitive as a
/// song's beat), at <see cref="MusicVideoAlignment.SampleRate"/>.
/// </summary>
public class MusicVideoAlignmentTests
{
    private const int Sr = MusicVideoAlignment.SampleRate;

    /// <summary>"Music": a kick every 0.5 s (the same in every recording) and random notes.</summary>
    internal static float[] Music(int seed, double seconds)
    {
        var rng = new Random(seed);
        var n = (int)(seconds * Sr);
        var x = new float[n];
        // Kicks: the shared beat grid.
        for (var t = 0.0; t < seconds; t += 0.5)
        {
            var at = (int)(t * Sr);
            for (var i = 0; i < Sr / 8 && at + i < n; i++)
                x[at + i] += (float)(0.5 * Math.Sin(2 * Math.PI * 60 * i / Sr) * Math.Exp(-i / (0.04 * Sr)));
        }
        // Notes: what makes one recording this one.
        var time = 0.0;
        while (time < seconds)
        {
            time += -Math.Log(1 - rng.NextDouble()) * 0.22;
            var at = (int)(time * Sr);
            var f = 110 * Math.Pow(2, rng.Next(0, 48) / 12.0);
            var amp = 0.05 + rng.NextDouble() * 0.3;
            var tau = (0.08 + rng.NextDouble() * 0.5) * Sr;
            for (var i = 0; i < (int)(tau * 4) && at + i < n; i++)
            {
                var env = Math.Exp(-i / tau);
                x[at + i] += (float)(amp * env * (Math.Sin(2 * Math.PI * f * i / Sr) + 0.4 * Math.Sin(4 * Math.PI * f * i / Sr)));
            }
        }
        return x;
    }

    /// <summary>A talking / ambient intro: noise in bursts, no beat.</summary>
    internal static float[] Skit(int seed, double seconds)
    {
        var rng = new Random(seed);
        var n = (int)(seconds * Sr);
        var x = new float[n];
        double lp = 0;
        for (var i = 0; i < n; i++)
        {
            var syllable = 0.5 + 0.5 * Math.Sin(2 * Math.PI * 3.3 * i / Sr + Math.Sin(i / (0.7 * Sr)));
            lp += 0.2 * (rng.NextDouble() * 2 - 1 - lp);
            x[i] = (float)(0.3 * syllable * lp);
        }
        return x;
    }

    internal static float[] Concat(params float[][] parts)
    {
        var all = new float[parts.Sum(p => p.Length)];
        var at = 0;
        foreach (var p in parts) { p.CopyTo(all, at); at += p.Length; }
        return all;
    }

    private static float[] Slice(float[] x, double fromSeconds, double toSeconds = double.MaxValue)
    {
        var a = (int)(fromSeconds * Sr);
        var b = (int)Math.Min(x.Length, toSeconds * Sr);
        return x[a..b];
    }

    /// <summary>Another encode of the same recording: quieter, duller (one-pole low-pass), with hiss.</summary>
    private static float[] Reencode(float[] x, double gain, int seed)
    {
        var rng = new Random(seed);
        var y = new float[x.Length];
        double lp = 0;
        for (var i = 0; i < x.Length; i++)
        {
            lp += 0.35 * (x[i] - lp);
            y[i] = (float)(gain * lp + 0.003 * (rng.NextDouble() * 2 - 1));
        }
        return y;
    }

    private static MusicVideoAlignResult Align(float[] song, float[] video, int maxMs = 150_000) =>
        MusicVideoAlignment.Align(MusicVideoAlignment.Envelope(song), MusicVideoAlignment.Envelope(video), maxMs);

    [Fact]
    public void AnIntroInFront_IsFound_ToTheFrame()
    {
        var song = Music(1, 120);
        var video = Concat(Skit(7, 12.34), song, Skit(8, 6));
        var r = Align(song, video);
        Assert.True(r.IsConfident, r.ToString());
        Assert.InRange(r.OffsetMs, 12_340 - 20, 12_340 + 20);
        Assert.True(r.Agreement >= 0.9, r.ToString());
    }

    [Fact]
    public void AnotherEncode_QuieterDullerWithHiss_IsStillFound()
    {
        var song = Music(2, 150);
        var video = Reencode(Concat(Skit(3, 61.5), song), gain: 0.25, seed: 4);
        var r = Align(song, video);
        Assert.True(r.IsConfident, r.ToString());
        Assert.InRange(r.OffsetMs, 61_500 - 20, 61_500 + 20);
    }

    [Fact]
    public void AnIntroOfAnotherSong_DoesNotFoolIt()
    {
        // The video opens with another piece of music on the same beat (a teaser of another track).
        var song = Music(5, 120);
        var video = Concat(Music(99, 30), song);
        var r = Align(song, video);
        Assert.True(r.IsConfident, r.ToString());
        Assert.InRange(r.OffsetMs, 30_000 - 20, 30_000 + 20);
    }

    [Fact]
    public void AVideoThatSkipsTheSongsStart_GetsANegativeOffset()
    {
        var song = Music(6, 120);
        var video = Slice(song, 5);
        var r = Align(song, video);
        Assert.True(r.IsConfident, r.ToString());
        Assert.InRange(r.OffsetMs, -5_000 - 20, -5_000 + 20);
    }

    [Fact]
    public void TheSameCut_IsZero()
    {
        var song = Music(9, 100);
        var r = Align(song, Reencode(song, 0.8, 1));
        Assert.True(r.IsConfident, r.ToString());
        Assert.InRange(r.OffsetMs, -20, 20);
    }

    [Theory]
    [InlineData(11, 12)]
    [InlineData(21, 22)]
    [InlineData(31, 32)]
    [InlineData(41, 42)]
    public void UnrelatedMusic_OnTheSameBeat_HasNoConfidence(int songSeed, int videoSeed)
    {
        var r = Align(Music(songSeed, 120), Concat(Skit(1, 20), Music(videoSeed, 140)));
        Assert.False(r.IsConfident, r.ToString());
    }

    [Fact]
    public void Silence_OrTooShort_HasNoConfidence()
    {
        Assert.False(Align(new float[Sr * 60], Music(1, 60)).IsConfident);
        Assert.False(Align(Music(1, 60), new float[Sr * 60]).IsConfident);
        Assert.False(Align(Music(1, 3), Music(1, 3)).IsConfident);
    }

    [Fact]
    public void ASkitInTheMiddle_FitsOnlyPartOfTheSong_AndSaysSo()
    {
        // 0-60 s of the song, a 15 s skit, then the rest: no single offset fits both halves.
        var song = Music(13, 150);
        var video = Concat(Slice(song, 0, 60), Skit(2, 15), Slice(song, 60));
        var r = Align(song, video);
        Assert.True(r.OffsetMs is > -50 and < 50 || r.OffsetMs is > 14_950 and < 15_050, r.ToString());
        Assert.InRange(r.Agreement, 0.2, 0.8);
    }

    [Fact]
    public void AFourMinuteSong_AgainstAFiveMinuteVideo_TakesLittleTime()
    {
        var song = Music(17, 223);
        var video = Concat(Skit(3, 87), song);
        var sw = Stopwatch.StartNew();
        var r = Align(song, video);
        sw.Stop();
        Assert.True(r.IsConfident, r.ToString());
        Assert.InRange(r.OffsetMs, 87_000 - 20, 87_000 + 20);
        Assert.True(sw.ElapsedMilliseconds < 5000, $"{sw.ElapsedMilliseconds} ms");
    }
}
