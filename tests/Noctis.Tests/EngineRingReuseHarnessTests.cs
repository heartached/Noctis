using System.Diagnostics;
using System.Diagnostics.Tracing;
using NAudio.Wave;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #270 follow-up: every track the splice engine starts used to allocate its own PCM
/// ring (20 s of float audio: 7.7 MB at 48 kHz stereo) on the large object heap, the biggest
/// source of garbage left on a song change (allocation trace 11-30: 137 MB over 20 changes),
/// and what kept the GC's committed memory growing between idle trims. A finished or abandoned
/// track's ring now goes back to a small pool and the next track's segment takes it.
/// Plays generated files through the real player and engine with no device behind it.
/// Explicit only: skipped unless the test run sets NOCTIS_AOUT=dummy.
/// </summary>
public class EngineRingReuseHarnessTests : IDisposable
{
    private const int Rate = 48000;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-ring-" + Guid.NewGuid().ToString("N"));
    private readonly ITestOutputHelper _o;

    public EngineRingReuseHarnessTests(ITestOutputHelper o)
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

    /// <summary>Large-object float[] allocations of at least <see cref="MinBytes"/>, on any thread,
    /// from the runtime's allocation ticks (one per large allocation of this size).</summary>
    private sealed class LargeFloatArrays : EventListener
    {
        public const long MinBytes = 4L << 20;
        public long Count;
        public long Bytes;
        public volatile bool Counting;

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1); // GC
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (!Counting || e.EventName == null || !e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal) || e.Payload == null) return;
            var names = e.PayloadNames!;
            object? P(string n) { var i = names.IndexOf(n); return i >= 0 ? e.Payload[i] : null; }
            if (Convert.ToInt32(P("AllocationKind")) != 1) return; // 1 = large object heap
            if (P("TypeName") as string != "System.Single[]") return;
            var amount = Convert.ToInt64(P("AllocationAmount64") ?? P("AllocationAmount"));
            if (amount < MinBytes) return;
            Interlocked.Increment(ref Count);
            Interlocked.Add(ref Bytes, amount);
        }
    }

    private static void WaitUntil(Func<bool> done, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (!done() && sw.ElapsedMilliseconds < ms) Thread.Sleep(10);
    }

    /// <summary>Eight skips (a new track each time, the playing one abandoned): after the pool has
    /// its first rings, a track change allocates no new ring.</summary>
    [Fact]
    public void Skips_ReuseTheRing()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var files = Enumerable.Range(0, 10).Select(i => DcWav($"s{i}.wav", 2.0, (short)(1000 + i * 500))).ToArray();
        using var listener = new LargeFloatArrays();
        using var player = new VlcAudioPlayer { Volume = 100 };
        player.SetGapless(true);
        player.Play(files[0]);
        Thread.Sleep(700);
        player.Play(files[1]);
        Thread.Sleep(700);

        listener.Counting = true;
        for (var i = 2; i < files.Length; i++)
        {
            player.Play(files[i]);
            Thread.Sleep(700);
        }
        listener.Counting = false;
        player.Stop();

        _o.WriteLine($"8 skips: {listener.Count} large float[] allocations, {listener.Bytes / 1048576.0:F1} MB");
        Assert.True(listener.Count <= 1, $"{listener.Count} rings allocated over 8 skips ({listener.Bytes / 1048576.0:F1} MB)");
    }

    /// <summary>A gapless chain the way the view model drives it (PrepareNext, then Play once the
    /// next is staged): finished tracks hand their rings on.</summary>
    [Fact]
    public void GaplessChain_ReusesTheRing()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var files = Enumerable.Range(0, 7).Select(i => DcWav($"g{i}.wav", 1.5, (short)(2000 + i * 700))).ToArray();
        using var listener = new LargeFloatArrays();
        using var player = new VlcAudioPlayer { Volume = 100 };
        player.SetGapless(true);
        var current = 0;
        var prepared = -1;
        var advancing = 0;
        player.PositionChanged += (_, pos) =>
        {
            var cur = Volatile.Read(ref current);
            if (cur >= files.Length - 1 || Volatile.Read(ref advancing) != 0) return;
            var dur = player.Duration;
            if (dur <= TimeSpan.Zero) return;
            var remaining = dur - pos;
            if (prepared != cur + 1 && remaining <= TimeSpan.FromSeconds(8))
            {
                prepared = cur + 1;
                player.PrepareNext(files[cur + 1]);
            }
            if (remaining <= TimeSpan.FromSeconds(0.5) && player.IsNextStaged(files[cur + 1]) &&
                Interlocked.CompareExchange(ref advancing, 1, 0) == 0)
            {
                Volatile.Write(ref current, cur + 1);
                if (cur + 1 == 2) listener.Counting = true; // the pool is warm from tracks 0 and 1
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    player.Play(files[cur + 1]);
                    Thread.Sleep(300);
                    Volatile.Write(ref advancing, 0);
                });
            }
        };
        player.Play(files[0]);
        WaitUntil(() => Volatile.Read(ref current) == files.Length - 1, 30000);
        Thread.Sleep(2000);
        listener.Counting = false;
        player.Stop();

        Assert.Equal(files.Length - 1, Volatile.Read(ref current));
        _o.WriteLine($"gapless chain of {files.Length}: {listener.Count} large float[] allocations after the second track, {listener.Bytes / 1048576.0:F1} MB");
        Assert.True(listener.Count <= 1, $"{listener.Count} rings allocated over {files.Length - 2} gapless changes ({listener.Bytes / 1048576.0:F1} MB)");
    }
}
