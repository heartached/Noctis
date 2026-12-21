using System;
using System.Threading;
using System.Threading.Tasks;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-01 perf: after a large release (the Settings view let go) the idle trim compacts once more
/// even when this idle stretch already compacted, so the freed memory goes back to the system;
/// never while music plays or before playback has been idle a minute.
/// </summary>
[Collection("MemoryTrim global state")]
public class MemoryTrimCompactRequestTests
{
    private static async Task WaitUntil(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
            await Task.Delay(10);
    }

    /// <summary>
    /// Playback stopped asks for the idle trim a minute on; a Settings release inside that minute
    /// asked for one after the quiet period, which took the minute's place (one pending request).
    /// It ran too early to compact, so the compaction, the low-latency mode put back and the
    /// release's own compaction were all lost until some later request.
    /// </summary>
    [Fact]
    public async Task ReleaseWithinTheMinuteAfterStopping_StillCompactsOnceTheMinuteIsUp()
    {
        var quiet = MemoryTrim.Quiet;
        var longIdle = MemoryTrim.LongIdle;
        var now = MemoryTrim.Now;
        var original = System.Runtime.GCSettings.LatencyMode;
        var trims = 0;
        var compactions = 0;
        MemoryTrim.Collector = _ => Interlocked.Increment(ref trims);
        MemoryTrim.Compactor = () => Interlocked.Increment(ref compactions);
        MemoryTrim.Now = () => Environment.TickCount64; // the real clock: the minute is 600 ms here
        MemoryTrim.Quiet = TimeSpan.FromMilliseconds(50);
        try
        {
            MemoryTrim.ForgetAppState();
            MemoryTrim.LongIdle = TimeSpan.FromMilliseconds(600);
            MemoryTrim.SetAppInBackground(false);
            MemoryTrim.SetAudioPlaying(true);
            MemoryTrim.SetAudioPlaying(false); // the idle trim, LongIdle + Quiet on
            MemoryTrim.RequestCompactAfterIdle("Settings released");
            await WaitUntil(() => Volatile.Read(ref trims) >= 1);
            Assert.Equal(0, Volatile.Read(ref compactions)); // inside the minute: not yet

            await WaitUntil(() => Volatile.Read(ref compactions) >= 1);
            Assert.Equal(1, Volatile.Read(ref compactions));
            Assert.False(MemoryTrim.CompactWantedForTests);
            Assert.False(MemoryTrim.HoldingAfterStop);
        }
        finally
        {
            MemoryTrim.SetAudioPlaying(false);
            MemoryTrim.ForgetAppState();
            MemoryTrim.Collector = null;
            MemoryTrim.Compactor = null;
            MemoryTrim.Now = now;
            MemoryTrim.Quiet = quiet;
            MemoryTrim.LongIdle = longIdle;
            System.Runtime.GCSettings.LatencyMode = original;
        }
    }

    [Fact]
    public async Task ReleaseRequest_CompactsAgain_InTheSameIdleStretch_ButNotWhilePlaying()
    {
        var quiet = MemoryTrim.Quiet;
        var longIdle = MemoryTrim.LongIdle;
        var now = MemoryTrim.Now;
        var original = System.Runtime.GCSettings.LatencyMode;
        long clock = 1_000_000;
        var trims = 0;
        var compactions = 0;
        MemoryTrim.Collector = _ => Interlocked.Increment(ref trims);
        MemoryTrim.Compactor = () => Interlocked.Increment(ref compactions);
        MemoryTrim.Now = () => Volatile.Read(ref clock);
        MemoryTrim.Quiet = TimeSpan.FromMilliseconds(50);
        try
        {
            MemoryTrim.ForgetAppState();
            MemoryTrim.LongIdle = TimeSpan.FromSeconds(60);
            MemoryTrim.SetAppInBackground(false);
            MemoryTrim.SetAudioPlaying(true);
            MemoryTrim.SetAudioPlaying(false);
            Interlocked.Add(ref clock, 61_000);
            MemoryTrim.RequestAfterIdle("paused a minute");
            await WaitUntil(() => Volatile.Read(ref trims) == 1);
            Assert.Equal(1, Volatile.Read(ref compactions));

            MemoryTrim.RequestAfterIdle("something small");
            await WaitUntil(() => Volatile.Read(ref trims) == 2);
            Assert.Equal(1, Volatile.Read(ref compactions)); // once per idle stretch

            MemoryTrim.RequestCompactAfterIdle("Settings released");
            await WaitUntil(() => Volatile.Read(ref trims) == 3);
            Assert.Equal(2, Volatile.Read(ref compactions)); // the release gets its own
            Assert.False(MemoryTrim.CompactWantedForTests);

            MemoryTrim.SetAudioPlaying(true);
            MemoryTrim.RequestCompactAfterIdle("released while playing");
            await WaitUntil(() => Volatile.Read(ref trims) == 4);
            Assert.Equal(2, Volatile.Read(ref compactions)); // not while music plays
            Assert.True(MemoryTrim.CompactWantedForTests);  // still owed

            MemoryTrim.SetAudioPlaying(false);
            Interlocked.Add(ref clock, 61_000);
            MemoryTrim.RequestAfterIdle("paused a minute again");
            await WaitUntil(() => Volatile.Read(ref trims) >= 5 && Volatile.Read(ref compactions) == 3);
            Assert.Equal(3, Volatile.Read(ref compactions));
        }
        finally
        {
            MemoryTrim.SetAudioPlaying(false);
            MemoryTrim.ForgetAppState();
            MemoryTrim.Collector = null;
            MemoryTrim.Compactor = null;
            MemoryTrim.Now = now;
            MemoryTrim.Quiet = quiet;
            MemoryTrim.LongIdle = longIdle;
            System.Runtime.GCSettings.LatencyMode = original;
        }
    }
}
