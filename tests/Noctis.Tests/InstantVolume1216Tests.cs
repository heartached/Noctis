using NAudio.Wave;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-16: the volume moved off the Windows session (fed by a 1.7 s ramp against crackle) into
/// the gapless engine's output stage, on Windows as on Linux. These pin the stage's response
/// and smoothness, the one-time reset of the session level older versions left behind, and a
/// mute that a play/pause fade on a callback sink used to overwrite.
/// </summary>
public class InstantVolume1216Tests
{
    private const int Rate = 48000;

    private sealed class ConstantProvider(float value, int channels = 2) : ISampleProvider
    {
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Rate, channels);

        public int Read(float[] buffer, int offset, int count)
        {
            Array.Fill(buffer, value, offset, count);
            return count;
        }
    }

    /// <summary>
    /// A step from full to slider-20's level: the stage lands within 1 % in its 15 ms slew, and
    /// with the device buffer queued after it (WasapiOut opened at GaplessSink.OutputLatencyMs)
    /// the change is fully heard well inside 150 ms. The old ramp took 1.7 s for 0 to 100.
    /// </summary>
    [Fact]
    public void StepResponse_IncludingTheDeviceBuffer_IsUnder150Ms()
    {
        var level = new OutputLevelProvider(new ConstantProvider(1f));
        var block = new float[Rate / 100 * 2]; // 10 ms periods, stereo
        level.Read(block, 0, block.Length);

        const float target = 0.091f; // slider 20: (round(sqrt(0.2) * 100) / 100)^3
        level.Level = target;
        var frames = 0;
        var landed = -1;
        while (frames < Rate && landed < 0)
        {
            level.Read(block, 0, block.Length);
            for (var i = 0; i < block.Length; i += 2, frames++)
                if (landed < 0 && Math.Abs(block[i] - target) <= target * 0.01f) landed = frames;
        }
        var stageMs = landed * 1000.0 / Rate;
        var heardMs = stageMs + GaplessSink.OutputLatencyMs;

        Assert.InRange(stageMs, 0, 16);
        Assert.True(heardMs < 150, $"stage {stageMs:0.0} ms + buffer {GaplessSink.OutputLatencyMs} ms");
    }

    /// <summary>
    /// A fast drag: a new slider value every 4 ms, swinging across the whole range, while the
    /// device pulls 10 ms periods. No sample-to-sample gain step is larger than the stage's slew
    /// (1 / 720 at 48 kHz), the size of a 15 ms fade: nothing to crackle.
    /// </summary>
    [Fact]
    public void FastDrag_LargestGainStep_StaysAtTheSlewLimit()
    {
        var level = new OutputLevelProvider(new ConstantProvider(1f));
        var rng = new Random(1216);
        var period = new float[Rate / 100 * 2];
        var previous = 1f;
        var maxStep = 0f;
        var uiStep = Rate * 4 / 1000; // frames between slider events
        var sinceUi = 0;
        for (var p = 0; p < 300; p++) // 3 s
        {
            // The device pulls a period in pieces the size of the UI cadence, the slider moving in between.
            for (var off = 0; off < period.Length; off += 2)
            {
                if (sinceUi++ >= uiStep)
                {
                    sinceUi = 0;
                    level.Level = (float)Math.Pow(rng.NextDouble(), 3); // anywhere, cubed like the taper
                }
                level.Read(period, off, 2);
                var g = period[off];
                maxStep = Math.Max(maxStep, Math.Abs(g - previous));
                previous = g;
            }
        }

        var limit = 1f / (Rate * 15 / 1000);
        Assert.True(maxStep <= limit + 1e-6f, $"largest step {maxStep:0.000000} > {limit:0.000000}");
    }

    // ── one reset of the session level per program and device ──

    [Fact]
    public void Reset_LowLeftover_IsSetTo100_OncePerDevice()
    {
        var reset = new SessionVolumeReset(null, @"C:\Apps\Noctis.exe");
        var level = 0.358f; // slider 50 on an older version
        var writes = 0;

        Assert.True(reset.Apply("speakers", () => level, v => { level = v; writes++; }));
        Assert.Equal(1f, level);

        // The user lowers Noctis in the Windows mixer afterwards: left alone from now on.
        level = 0.4f;
        Assert.False(reset.Apply("speakers", () => level, v => { level = v; writes++; }));
        Assert.Equal(0.4f, level);
        Assert.Equal(1, writes);

        // Another device has its own remembered level: reset once there too.
        var headset = 0.2f;
        Assert.True(reset.Apply("headset", () => headset, v => headset = v));
        Assert.Equal(1f, headset);
    }

    [Fact]
    public void Reset_IsRemembered_AcrossRestarts_PerProgram()
    {
        var dir = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        var store = Path.Combine(dir, "session_volume_reset.txt");
        try
        {
            var level = 0.5f;
            Assert.True(new SessionVolumeReset(store, @"C:\Apps\Noctis.exe").Apply("dac", () => level, v => level = v));

            level = 0.5f; // the user's own choice in the mixer
            Assert.False(new SessionVolumeReset(store, @"C:\Apps\Noctis.exe").Apply("dac", () => level, v => level = v));
            Assert.Equal(0.5f, level);

            // Windows keeps the level per program: another copy of Noctis has its own.
            Assert.True(new SessionVolumeReset(store, @"D:\Test\Noctis.exe").Apply("dac", () => level, v => level = v));
            Assert.Equal(1f, level);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* temp folder */ }
        }
    }

    [Fact]
    public void Reset_AtFullLevel_WritesNothing_ButCounts()
    {
        var reset = new SessionVolumeReset(null, "noctis");
        var writes = 0;
        Assert.False(reset.Apply("dev", () => 1f, _ => writes++));
        Assert.False(reset.Apply("dev", () => 0.1f, _ => writes++));
        Assert.Equal(0, writes);
    }

    [Fact]
    public void Reset_ThatFailed_IsTriedAgain_AtTheNextOpen()
    {
        var reset = new SessionVolumeReset(null, "noctis");
        Assert.False(reset.Apply("dev", () => throw new InvalidOperationException("session gone"), _ => { }));
        Assert.False(reset.Apply("dev", () => 0.3f, _ => throw new InvalidOperationException("denied")));

        var level = 0.3f;
        Assert.True(reset.Apply("dev", () => level, v => level = v));
        Assert.Equal(1f, level);
        Assert.False(reset.Apply(null, () => 0f, _ => { }));
    }

    // ── mute during a play/pause fade on a callback sink (Exclusive Mode) ──

    /// <summary>
    /// The resume fade-in steps the sink's gain up to the level it read when it started. A mute
    /// clicked meanwhile set the gain to 0 once, and the next step put the level back: the
    /// speaker icon showed muted while the music played on.
    /// </summary>
    [Fact]
    public void SinkFade_MuteClickedMidFade_StaysMuted()
    {
        var muted = false;
        var gains = new List<float>();
        var steps = 0;
        VlcAudioPlayer.RunSinkGainFade(0f, 0.6f, 300, 35, () => false, () => muted,
            g => gains.Add(g),
            _ =>
            {
                if (++steps == 2)
                {
                    muted = true;   // the user clicks mute here; ApplyMuteToOwner writes 0 at once
                    gains.Add(0f);
                }
            });

        Assert.True(muted);
        Assert.Equal(0f, gains[^1]);
        var afterMute = gains.Skip(gains.IndexOf(0f, 1)).ToList();
        Assert.All(afterMute, g => Assert.Equal(0f, g));
    }

    [Fact]
    public void SinkFade_WithoutMute_LandsOnTheLevel()
    {
        var gains = new List<float>();
        VlcAudioPlayer.RunSinkGainFade(0f, 0.6f, 300, 35, () => false, () => false, gains.Add, _ => { });

        Assert.Equal(8, gains.Count);
        Assert.Equal(0.6f, gains[^1], 5);
        for (var i = 1; i < gains.Count; i++) Assert.True(gains[i] >= gains[i - 1]);
    }
}
