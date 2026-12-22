using System.Diagnostics;
using System.Reflection;
using NAudio.Wave;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-16: the user's volume through the real player and the gapless engine, measured on the
/// samples the engine renders (NullWavePlayer.Tap, after the volume stage). Plays a DC file at
/// half scale, so every rendered sample divided by 0.5 is the gain applied to it.
/// Explicit only: skipped unless the test run sets NOCTIS_AOUT=dummy (nothing is heard), and
/// on macOS, which has no engine.
/// </summary>
public class InstantVolumeHarness1216Tests : IDisposable
{
    private const short Half = 16384; // 0.5 in 16-bit
    private readonly ITestOutputHelper _o;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<(long Ms, float[] L)> _blocks = new();
    private int _rate;

    public InstantVolumeHarness1216Tests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        NullWavePlayer.Tap = null;
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp folder */ }
    }

    private static void SkipUnlessEngine()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        Assert.SkipUnless(VlcAudioPlayer.IsGaplessEnginePlatform(OperatingSystem.IsWindows(), OperatingSystem.IsLinux()) &&
                          Environment.GetEnvironmentVariable("NOCTIS_GAPLESS_ENGINE") != "0", "the engine renders the tap");
    }

    /// <summary>The level a slider position had on the Windows session up to 1.8.0, and on the
    /// Linux stage: the square-root curve in whole percent, cubed by the mmdevice taper, in
    /// per-mille (VlcAudioPlayer.ApplyVolumeCurve / CurvedVolumeToLevelMilli before 12-16).</summary>
    private static double OldLevel(int slider)
    {
        var curved = slider <= 0 ? 0 : slider >= 100 ? 100 : (int)Math.Round(Math.Pow(slider / 100.0, 0.5) * 100);
        var milli = Math.Clamp((int)Math.Round(Math.Pow(curved / 100.0, 3.0) * 1000.0), 0, 1000);
        return milli / 1000.0;
    }

    private string DcWav(string name, double seconds)
    {
        const int rate = 48000;
        var path = Path.Combine(_dir, name);
        var frames = (int)(seconds * rate);
        using var w = new WaveFileWriter(path, new WaveFormat(rate, 16, 2));
        var buf = new byte[frames * 4];
        for (var i = 0; i < frames; i++)
        {
            BitConverter.TryWriteBytes(buf.AsSpan(i * 4), Half);
            BitConverter.TryWriteBytes(buf.AsSpan(i * 4 + 2), Half);
        }
        w.Write(buf, 0, buf.Length);
        return path;
    }

    private VlcAudioPlayer StartPlayer()
    {
        NullWavePlayer.Tap = (buffer, count, format) =>
        {
            var now = _clock.ElapsedMilliseconds;
            Volatile.Write(ref _rate, format.SampleRate);
            var ch = format.Channels;
            float[] l;
            if (format.Encoding == WaveFormatEncoding.IeeeFloat)
            {
                l = new float[count / 4 / ch];
                for (var i = 0; i < l.Length; i++) l[i] = BitConverter.ToSingle(buffer, i * ch * 4);
            }
            else
            {
                l = new float[count / 2 / ch];
                for (var i = 0; i < l.Length; i++) l[i] = BitConverter.ToInt16(buffer, i * ch * 2) / 32768f;
            }
            lock (_blocks) _blocks.Add((now, l));
        };
        var player = new VlcAudioPlayer { Volume = 100 };
        player.Play(DcWav("dc.wav", 30));
        Assert.True(WaitFor(() => LastGain() is > 0.99 and < 1.01, 8000), $"never steady at full level, last gain {LastGain()}");
        return player;
    }

    private static bool WaitFor(Func<bool> done, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (!done() && sw.ElapsedMilliseconds < ms) Thread.Sleep(5);
        return done();
    }

    /// <summary>Gain on the last rendered sample.</summary>
    private double LastGain()
    {
        lock (_blocks)
            return _blocks.Count == 0 || _blocks[^1].L.Length == 0 ? -1 : _blocks[^1].L[^1] / 0.5;
    }

    private int BlockCount()
    {
        lock (_blocks) return _blocks.Count;
    }

    /// <summary>
    /// The slider from 100 to 20 at one stroke: how long until every rendered sample carries the
    /// new level (within 1 %). Plus the 100 ms WasapiOut buffer queued after the stage on Windows.
    /// </summary>
    [Fact]
    public void Step_ReachesTheNewLevel_Within150Ms_WithTheDeviceBuffer()
    {
        SkipUnlessEngine();
        using var player = StartPlayer();
        Thread.Sleep(200);

        var target = OldLevel(20);
        var from = BlockCount();
        var t0 = _clock.ElapsedMilliseconds;
        player.Volume = 20;
        Thread.Sleep(400);

        long landedMs = -1;
        lock (_blocks)
            for (var b = from; b < _blocks.Count && landedMs < 0; b++)
                if (_blocks[b].L.Length > 0 && _blocks[b].L.All(s => Math.Abs(s / 0.5 - target) <= target * 0.01))
                    landedMs = _blocks[b].Ms - t0;
        player.Stop();

        var heard = landedMs + GaplessSink.OutputLatencyMs;
        _o.WriteLine($"rate {_rate} Hz: landed in the rendered samples after {landedMs} ms (10 ms pull periods); " +
                     $"+ {GaplessSink.OutputLatencyMs} ms device buffer = {heard} ms");
        Assert.InRange(landedMs, 0, 40);
        Assert.True(heard < 150, $"{heard} ms");
    }

    /// <summary>
    /// A fast drag through the real player: a new slider value every 2 ms anywhere in 0..100 for
    /// 1.5 s. The largest gain change between two rendered samples stays at the stage's slew.
    /// </summary>
    [Fact]
    public void FastDrag_NoGainStepLargerThanTheSlew()
    {
        SkipUnlessEngine();
        using var player = StartPlayer();
        var from = BlockCount();
        var rng = new Random(16);
        var sw = Stopwatch.StartNew();
        var moves = 0;
        while (sw.ElapsedMilliseconds < 1500)
        {
            player.Volume = rng.Next(0, 101);
            moves++;
            Thread.Sleep(2);
        }
        player.Volume = 100;
        player.CommitVolume();
        Thread.Sleep(100);
        player.Stop();

        double maxStep = 0, prev = double.NaN;
        var samples = 0;
        lock (_blocks)
            for (var b = from; b < _blocks.Count; b++)
                foreach (var s in _blocks[b].L)
                {
                    var g = s / 0.5;
                    if (!double.IsNaN(prev)) maxStep = Math.Max(maxStep, Math.Abs(g - prev));
                    prev = g;
                    samples++;
                }
        var limit = 1.0 / (_rate * 15 / 1000);
        _o.WriteLine($"{moves} slider moves, {samples} samples: largest gain step {maxStep:0.000000} " +
                     $"({20 * Math.Log10(Math.Max(maxStep, 1e-12)):0.0} dBFS of full scale), slew limit {limit:0.000000}");
        Assert.True(maxStep <= limit + 1e-5, $"largest step {maxStep}");
    }

    /// <summary>Every slider position renders the level the Windows session (and the Linux
    /// stage) had before: the same loudness at 0..100.</summary>
    [Fact]
    public void EverySliderPosition_RendersTheOldLevel()
    {
        SkipUnlessEngine();
        using var player = StartPlayer();
        double worst = 0;
        var worstAt = -1;
        for (var v = 0; v <= 100; v++)
        {
            player.Volume = v;
            Thread.Sleep(45); // 15 ms slew + a 10 ms pull period, with room
            var got = LastGain();
            var diff = Math.Abs(got - OldLevel(v));
            if (diff > worst) { worst = diff; worstAt = v; }
        }
        player.Stop();
        _o.WriteLine($"largest difference from the old level over 0..100: {worst:0.000000} at {worstAt}");
        Assert.True(worst < 1e-4, $"slider {worstAt}: off by {worst}");
    }

    /// <summary>
    /// The Discord mute report: once muted, nothing may un-mute the output but the user. A
    /// volume move (as a slider firing after the click), a commit, a sink rebuild (device
    /// change), a play/pause fade and a new track all keep it silent; unmuting brings the level.
    /// </summary>
    [Fact]
    public void Muted_StaysSilent_ThroughVolumeMoves_Rebuild_Fades_AndANewTrack()
    {
        SkipUnlessEngine();
        using var player = StartPlayer();

        bool SilentSince(int fromBlock)
        {
            lock (_blocks)
                return _blocks.Count > fromBlock && _blocks.Skip(fromBlock).All(b => b.L.All(s => s == 0f));
        }

        player.IsMuted = true;
        Thread.Sleep(60);
        var mark = BlockCount();
        Thread.Sleep(60);
        Assert.True(SilentSince(mark), "mute");

        mark = BlockCount();
        player.Volume = 40;
        player.CommitVolume();
        player.Volume = 60;
        Thread.Sleep(80);
        Assert.True(SilentSince(mark), "volume moved while muted");

        var sink = (GaplessSink)typeof(VlcAudioPlayer).GetField("_gaplessSink", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
        sink.RequestRebuild();
        Thread.Sleep(300);
        mark = BlockCount();
        Thread.Sleep(80);
        Assert.True(SilentSince(mark), "after a sink rebuild");

        player.SetPlayPauseFade(true, 300);
        mark = BlockCount();
        player.Pause();
        Thread.Sleep(150);
        player.Resume();
        Thread.Sleep(450);
        Assert.True(SilentSince(mark), "pause and resume with the fade");

        mark = BlockCount();
        player.Play(DcWav("dc2.wav", 10));
        Thread.Sleep(800);
        Assert.True(SilentSince(mark), "a new track");

        player.IsMuted = false;
        Assert.True(WaitFor(() => Math.Abs(LastGain() - OldLevel(60)) < 1e-3, 1000), $"unmuted at {LastGain()}");
        player.Stop();
    }
}
