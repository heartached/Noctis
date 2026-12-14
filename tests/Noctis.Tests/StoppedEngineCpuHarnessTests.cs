using System.Diagnostics;
using System.Reflection;
using NAudio.Wave;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #283 (fans while idling): live (11-30) the app cost about a third of a core with
/// playback stopped on the lyrics page, against about 1% paused. Suspected first: the audio
/// engine, whose output keeps running between tracks for gapless. This shows it is not: stopped,
/// the engine's provider is parked and the process costs no more than paused (the likely cause:
/// the lyrics page's intro dots breathing at 0:00, IntroDotsRestTests). Kept as a guard, and that
/// Play after a stop renders again. Plays through the real engine with no device behind it.
/// Explicit only: skipped unless the test run sets NOCTIS_AOUT=dummy.
/// </summary>
public class StoppedEngineCpuHarnessTests : IDisposable
{
    private const int Rate = 48000;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-stopcpu-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _o;

    public StoppedEngineCpuHarnessTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp folder */ }
    }

    private string DcWav(string name, double seconds, short level)
    {
        var path = Path.Combine(_dir, name);
        var frames = (int)(seconds * Rate);
        using var w = new WaveFileWriter(path, new WaveFormat(Rate, 16, 2));
        var buf = new byte[frames * 4];
        for (var i = 0; i < frames; i++)
        {
            BitConverter.TryWriteBytes(buf.AsSpan(i * 4), level);
            BitConverter.TryWriteBytes(buf.AsSpan(i * 4 + 2), level);
        }
        w.Write(buf, 0, buf.Length);
        return path;
    }

    /// <summary>Percent of one core this process used over <paramref name="ms"/>.</summary>
    private static double CpuPercent(int ms)
    {
        using var p = Process.GetCurrentProcess();
        var before = p.TotalProcessorTime;
        var sw = Stopwatch.StartNew();
        Thread.Sleep(ms);
        p.Refresh();
        return (p.TotalProcessorTime - before).TotalMilliseconds * 100 / sw.Elapsed.TotalMilliseconds;
    }

    private static bool ProviderParked(VlcAudioPlayer player)
    {
        var sink = (GaplessSink?)typeof(VlcAudioPlayer).GetField("_gaplessSink", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player);
        return sink?.Provider.Parked ?? true;
    }

    [Fact]
    public void Stopped_RestsLikePaused_AndPlayStartsAgain()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var a = DcWav("a.wav", 20, 6000);
        using var player = new VlcAudioPlayer { Volume = 100 };
        player.SetGapless(true);
        player.Play(a);
        Thread.Sleep(1500);
        player.Pause();
        Thread.Sleep(1000);
        var paused = CpuPercent(3000);
        player.Stop();
        Thread.Sleep(1500);
        var stopped = CpuPercent(3000);
        _o.WriteLine($"process CPU: paused {paused:F1}% of a core, stopped {stopped:F1}%; provider parked when stopped: {ProviderParked(player)}");

        Assert.True(ProviderParked(player), "stopped, the engine still renders through its chain");
        Assert.True(stopped <= paused + 5, $"stopped costs {stopped:F1}% of a core against {paused:F1}% paused");

        // Play after a stop renders again.
        player.Play(a);
        var sw = Stopwatch.StartNew();
        // macOS has no engine (VlcAudioPlayer.IsGaplessEnginePlatform): no provider to wake there;
        // the CPU figures above and the position below still hold.
        if (VlcAudioPlayer.IsGaplessEnginePlatform(OperatingSystem.IsWindows(), OperatingSystem.IsLinux()))
        {
            while (ProviderParked(player) && sw.ElapsedMilliseconds < 5000) Thread.Sleep(10);
            Assert.False(ProviderParked(player));
        }
        Thread.Sleep(800);
        Assert.True(player.Position > TimeSpan.Zero, "nothing played after the stop");
        player.Stop();
    }
}
