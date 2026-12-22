using System;
using System.Collections.Generic;
using System.Linq;
using NAudio.Wave;
using Noctis.Controls;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The player bar's EQ bars against synthetic sound through the real meter path: the output
/// chain's tap (<see cref="BeatTapProvider"/>, 10 ms reads like the WASAPI period) feeds the beat
/// and spectrum meters on a fake clock, the control's own read (<see cref="EqVisualizer.ReadLive"/>,
/// <see cref="RowEqMotion.LeadMs"/> ahead) and <see cref="RowEqMotion"/> step on the control's
/// ~31.6 ms tick. A 120 BPM click track must make the bars jump when each click is heard; a held
/// tone or silence must not move them.
/// </summary>
public class RowEqMotionSyncTests
{
    private const int Rate = 48000;
    private const double TickMs = 31.6;   // EqVisualizer.FrameInterval as measured on Windows

    private readonly ITestOutputHelper _out;
    public RowEqMotionSyncTests(ITestOutputHelper output) => _out = output;

    /// <summary>A stereo float source playing <c>sampleAt(seconds)</c>.</summary>
    private sealed class Synth(Func<double, float> sampleAt) : ISampleProvider
    {
        private long _frame;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);

        public int Read(float[] buffer, int offset, int count)
        {
            for (var i = 0; i < count / 2; i++)
            {
                var s = sampleAt(_frame++ / (double)Rate);
                buffer[offset + 2 * i] = s;
                buffer[offset + 2 * i + 1] = s;
            }
            return count;
        }
    }

    /// <summary>
    /// Plays <paramref name="seconds"/> of <paramref name="sampleAt"/> through the tap at
    /// <paramref name="latencyMs"/> of output depth and returns the bar levels at every tick.
    /// </summary>
    private static List<(double Ms, float[] Levels)> Play(Func<double, float> sampleAt, double seconds,
        int latencyMs = 100, double tickPhaseMs = 0)
    {
        double clock = 0;
        var beat = new BeatMeter(() => clock);
        var spectrum = new SpectrumMeter(() => clock);
        var tap = new BeatTapProvider(new Synth(sampleAt), latencyMs, beat, spectrum);
        var buffer = new float[Rate / 100 * 2];
        var bands = new float[5];
        var motion = new RowEqMotion();
        var ticks = new List<(double, float[])>();
        double nextTick = tickPhaseMs, lastTick = 0;
        for (var ms = 0; ms < seconds * 1000; ms++)
        {
            clock = ms;
            if (ms % 10 == 0) tap.Read(buffer, 0, buffer.Length);
            if (ms < nextTick) continue;
            var dt = ms - lastTick;
            lastTick = ms;
            nextTick += TickMs;
            if (EqVisualizer.ReadLive(beat, spectrum, bands, out var pulse))
            {
                motion.Step(pulse, bands, dt);
                ticks.Add((ms, motion.Levels.ToArray()));
            }
            else
            {
                motion.Settle(dt);
            }
        }
        return ticks;
    }

    /// <summary>A 60 Hz kick, an 80 ms decaying burst every half second (120 BPM) from <paramref name="startS"/>.</summary>
    private static Func<double, float> Kicks(double startS) => t =>
    {
        var x = t - startS;
        if (x < 0) return 0f;
        var inBeat = x % 0.5;
        return inBeat > 0.08 ? 0f : (float)(0.8 * Math.Exp(-inBeat / 0.03) * Math.Sin(2 * Math.PI * 60 * x));
    };

    private static double PeakToPeak(List<(double Ms, float[] Levels)> ticks, double fromMs)
    {
        var settled = ticks.Where(x => x.Ms >= fromMs).ToList();
        double worst = 0;
        for (var i = 0; i < 5; i++)
            worst = Math.Max(worst, settled.Max(x => x.Levels[i]) - settled.Min(x => x.Levels[i]));
        return worst;
    }

    /// <summary>
    /// 120 BPM clicks at three output depths, every click position inside the 20 ms detection
    /// block and every tick phase: each click makes the bars jump, and the tick where the row
    /// passes half its jump sits a little BEFORE the click is heard (the frame then still has to
    /// reach the screen: about one to two 16.7 ms frames), never after it.
    /// </summary>
    [Fact]
    public void ClickTrack_120Bpm_BarsJumpWhenEachClickIsHeard()
    {
        var offsets = new List<double>();
        var missed = 0;
        foreach (var latency in new[] { 50, 100, 150 })
            for (var clickShift = 0.0; clickShift < 0.02; clickShift += 0.0037)
                for (var phase = 0.0; phase < TickMs; phase += 7.3)
                {
                    var start = 1.0 + clickShift;
                    var ticks = Play(Kicks(start), 7, latency, phase);
                    for (var n = 1; n < 10; n++)
                    {
                        var heard = (start + n * 0.5) * 1000 + latency;
                        double Row((double Ms, float[] Levels) x) => x.Levels.Average();
                        var before = ticks.Where(x => x.Ms > heard - 150 && x.Ms < heard - 60).Select(Row).Average();
                        var around = ticks.Where(x => x.Ms > heard - 150 && x.Ms < heard + 200).ToList();
                        var peak = around.Max(Row);
                        if (peak - before < 0.3) { missed++; continue; }
                        var half = before + (peak - before) / 2;
                        offsets.Add(around.First(x => Row(x) >= half).Ms - heard);
                    }
                }

        _out.WriteLine($"half-jump tick vs click heard: mean {offsets.Average():0.0} ms, " +
                       $"earliest {offsets.Min():0.0}, latest {offsets.Max():0.0}, clicks {offsets.Count}, missed {missed}");
        Assert.Equal(0, missed);
        Assert.InRange(offsets.Average(), -35, -15);
        Assert.All(offsets, o => Assert.InRange(o, -50, 0));
    }

    /// <summary>The same click track read at "now" (no lead), as before: the jump trailed the
    /// click at the tick already, before the frame's own way to the screen.</summary>
    [Fact]
    public void ClickTrack_WithoutTheLead_TrailsTheClick()
    {
        double clock = 0;
        var beat = new BeatMeter(() => clock);
        var tap = new BeatTapProvider(new Synth(Kicks(1.0)), 100, beat, new SpectrumMeter(() => clock));
        var buffer = new float[Rate / 100 * 2];
        var risesAt = new List<double>();
        double prev = 0;
        for (var ms = 0; ms < 6000; ms++)
        {
            clock = ms;
            if (ms % 10 == 0) tap.Read(buffer, 0, buffer.Length);
            if (beat.TryRead(clock, out var pulse) && pulse > 0.5 && prev <= 0.5) risesAt.Add(ms);
            beat.TryRead(clock, out prev);
        }
        var lags = risesAt.Skip(1).Select(r => (r - 100 - 1000) % 500).ToList();
        _out.WriteLine($"pulse read at now rises {lags.Average():0.0} ms after the click is heard (tick and screen come on top)");
        Assert.All(lags, l => Assert.InRange(l, 1, 40));
    }

    /// <summary>A held note (bass, mid, a chord) holds the bars still; the old free-running sway
    /// moved them by ~0.23 of their range (about 1.8 px) on the same sound.</summary>
    [Theory]
    [InlineData(60.0, 0.0, 0.0)]
    [InlineData(0.0, 440.0, 0.0)]
    [InlineData(60.0, 440.0, 5000.0)]
    public void SteadyTone_DoesNotDance(double bassHz, double midHz, double trebleHz)
    {
        float Tone(double t) => (float)(
            (bassHz > 0 ? 0.3 * Math.Sin(2 * Math.PI * bassHz * t) : 0) +
            (midHz > 0 ? 0.2 * Math.Sin(2 * Math.PI * midHz * t) : 0) +
            (trebleHz > 0 ? 0.1 * Math.Sin(2 * Math.PI * trebleHz * t) : 0));
        var ticks = Play(Tone, 6);
        var pp = PeakToPeak(ticks, 2000);
        _out.WriteLine($"{bassHz}/{midHz}/{trebleHz} Hz: peak-to-peak {pp:0.000} of the range ({pp * 7.75:0.00} px)");
        Assert.True(pp < 0.03, $"bars moved {pp:0.000} on a held tone");
    }

    /// <summary>Live silence (the engine renders zeros between tracks): all five bars at rest, still.</summary>
    [Fact]
    public void Silence_RestsStill()
    {
        var ticks = Play(_ => 0f, 3);
        Assert.Equal(0, PeakToPeak(ticks, 1000), 4);
        Assert.All(ticks.Last().Levels, l => Assert.Equal(RowEqMotion.Rest, l, 3));
    }

    /// <summary>Loud bands from the first live frame are the baseline, not a rise (with no beat
    /// the row only tilts by the spectrum); a rise after that lifts its bar; after a gap
    /// (<see cref="RowEqMotion.Settle"/>) the next live frame is a fresh baseline again.</summary>
    [Fact]
    public void FirstLiveFrame_IsTheBaseline_NotARise()
    {
        var loud = new float[] { 0.9f, 0.8f, 0.9f, 0.7f, 0.6f };
        var motion = new RowEqMotion();
        var tilt = new float[5];
        RowEqMotion.LiveLevels(0, loud, loud, tilt);
        for (var n = 0; n < 30; n++)
        {
            motion.Step(0, loud, 31.6);
            for (var i = 0; i < 5; i++) Assert.True(motion.Levels[i] <= tilt[i] + 1e-4, $"bar {i} rose to {motion.Levels[i]:0.00}");
        }

        var kick = (float[])loud.Clone();
        kick[0] = 1f;
        motion.Step(0, kick, 31.6);
        Assert.True(motion.Levels[0] > tilt[0] + 0.15, $"the rise lifted bar 0 to {motion.Levels[0]:0.00} only");

        for (var n = 0; n < 30; n++) motion.Settle(31.6);
        Assert.All(motion.Levels.ToArray(), l => Assert.Equal(RowEqMotion.Rest, l, 3));
        motion.Step(0, new float[] { 0.2f, 0.95f, 0.95f, 0.95f, 0.95f }, 31.6);
        Assert.All(motion.Levels.ToArray(), l => Assert.True(l < 0.4, $"a fresh start read as a rise: {l:0.00}"));
    }

    /// <summary>Bass left, treble right: a hi-hat-like 9 kHz tick moves the right bar, not the left.</summary>
    [Fact]
    public void TrebleTicks_MoveTheRightBar()
    {
        var ticks = Play(t =>
        {
            var x = (t - 1.25) % 0.25;
            return t < 1.25 || x > 0.03 ? 0f : (float)(0.3 * Math.Exp(-x / 0.008) * Math.Sin(2 * Math.PI * 9000 * t));
        }, 5);
        var settled = ticks.Where(x => x.Ms > 2000).ToList();
        var left = settled.Max(x => x.Levels[0]) - settled.Min(x => x.Levels[0]);
        var right = settled.Max(x => x.Levels[4]) - settled.Min(x => x.Levels[4]);
        _out.WriteLine($"treble ticks: left bar moves {left:0.00}, right bar {right:0.00}");
        Assert.True(right > 0.4 && right > 5 * left, $"left {left:0.00}, right {right:0.00}");
    }

    /// <summary>
    /// The tap reads the output's depth on every buffer: the Linux engine's pulse stream reports
    /// its own (about 110 ms of the 200 asked for), and the beat must be stamped with that figure,
    /// the one the lyrics clock uses, or the bars trail the sound by the difference.
    /// </summary>
    [Fact]
    public void Tap_StampsWithTheOutputsCurrentDepth()
    {
        double clock = 0;
        var beat = new BeatMeter(() => clock);
        var depth = 200;
        var tap = new BeatTapProvider(new Synth(Kicks(1.0)), () => depth, beat, new SpectrumMeter(() => clock));
        var buffer = new float[Rate / 100 * 2];
        for (var ms = 0; ms < 990; ms += 10) { clock = ms; tap.Read(buffer, 0, buffer.Length); }
        depth = 110;   // the server's report arrives
        for (var ms = 990; ms < 1100; ms += 10) { clock = ms; tap.Read(buffer, 0, buffer.Length); }

        // The kick at 1.0 s is heard at 1110 ms: the pulse is up within one 20 ms detection
        // block of that, not still waiting for 1200.
        Assert.True(beat.TryRead(1100, out var early) && early < 0.05, $"pulse {early:0.00} before the click is heard");
        var up = Enumerable.Range(0, 9).Select(i => 1110.0 + 5 * i).Select(at => beat.TryRead(at, out var p) ? p : 0).Max();
        Assert.True(up > 0.9, $"pulse peaked at {up:0.00} by 1150 ms");
    }
}
