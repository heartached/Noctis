using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The idle-RAM report: after startup the managed heap held ~236 MB of dead large
/// arrays (embedded cover files TagLib had materialised) that no later allocation
/// ever prompted the GC to collect. These pin the two answers: tag reads that do not
/// need pictures open files lazily, and the startup/scan producers request one
/// debounced trim when they finish.
/// </summary>
[Collection("MemoryTrim global state")]
public class MemoryTrimTests
{
    [Fact]
    public async Task OverlappingRequests_CollapseIntoOneTrim_AfterTheQuietPeriod()
    {
        var quiet = MemoryTrim.Quiet;
        var runs = 0;
        MemoryTrim.Collector = _ => Interlocked.Increment(ref runs);
        MemoryTrim.Quiet = TimeSpan.FromMilliseconds(150);
        try
        {
            MemoryTrim.RequestAfterIdle("a");
            await Task.Delay(60);
            MemoryTrim.RequestAfterIdle("b"); // restarts the quiet period
            await Task.Delay(60);
            MemoryTrim.RequestAfterIdle("c");
            await Task.Delay(80);
            Assert.Equal(0, Volatile.Read(ref runs)); // still inside the quiet period of "c"
            await Task.Delay(300);
            Assert.Equal(1, Volatile.Read(ref runs));
        }
        finally
        {
            MemoryTrim.Collector = null;
            MemoryTrim.Quiet = quiet;
        }
    }

    [Fact]
    public void TheOnlyBlockingCollection_IsTheSilentCompaction_CheckedUnderTheGateFirst()
    {
        // 11-27 follow-up: Play must never land behind a blocking collection the app asked for
        // while anything can be heard (the old compacting trim paused 306 ms on a 575 MB harness
        // heap). 11-29: one compacting collection is allowed, in CompactWhenSilent only, after
        // the MayCompact check made under Gate (playback stopped or paused for LongIdle).
        var src = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Noctis.Core", "Services", "MemoryTrim.cs")).Replace("\r\n", "\n");
        var code = string.Join("\n", src.Split('\n').Where(l => !l.TrimStart().StartsWith("//")));
        var calls = System.Text.RegularExpressions.Regex.Matches(code, @"GC\.Collect\(([^;]*)\);");
        Assert.Equal(2, calls.Count);
        var silent = code.IndexOf("internal static string? CompactWhenSilent()", StringComparison.Ordinal);
        Assert.True(silent >= 0);
        foreach (System.Text.RegularExpressions.Match call in calls)
        {
            if (call.Value.Contains("blocking: false"))
            {
                Assert.Contains("compacting: false", call.Value);
                continue;
            }
            // The blocking one: inside CompactWhenSilent, after the check under the gate.
            Assert.Contains("blocking: true", call.Value);
            Assert.True(call.Index > silent, "the blocking collection is in CompactWhenSilent");
            var body = code[silent..call.Index];
            Assert.Contains("lock (Gate)", body);
            Assert.Contains("MayCompact(AudioPlaying,", body);
        }
        Assert.DoesNotContain("GCCollectionMode.Aggressive", code);
        // CompactOnce rides on the next blocking gen2: set only in CompactWhenSilent, right before it.
        var lohMode = System.Text.RegularExpressions.Regex.Matches(code, @"GCSettings\.LargeObjectHeapCompactionMode");
        Assert.Single(lohMode);
        Assert.True(lohMode[0].Index > silent);
    }

    [Theory]
    [InlineData(false, false, 60_000, true)]   // paused a minute, window on screen
    [InlineData(false, true, 60_000, true)]    // paused a minute, hidden
    [InlineData(false, false, 59_999, false)]  // a track's tail, or a resume a moment away
    [InlineData(true, true, 600_000, false)]   // playing
    [InlineData(false, null, 600_000, false)]  // a host that reports no windows (server, phone)
    public void TheCompaction_OnlyWhenNothingCanBeHeard(bool playing, bool? background, long idleMs, bool expected) =>
        Assert.Equal(expected, MemoryTrim.MayCompact(playing, background, idleMs, TimeSpan.FromSeconds(60)));

    [Theory]
    [InlineData(24L << 20, false)] // 11-29 session: 357 ms pause for 32 MB back
    [InlineData(64L << 20, true)]
    [InlineData(400L << 20, true)]
    public void TheCompaction_OnlyWhenTheHeapIsFragmented(long fragmented, bool expected) =>
        Assert.Equal(expected, MemoryTrim.WorthCompacting(fragmented));

    [Fact]
    public async Task Desktop_PausedAMinute_CompactsOnce_AndNeverWhilePlaying()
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
            MemoryTrim.LongIdle = TimeSpan.FromSeconds(60); // compared with the fake clock
            MemoryTrim.SetAppInBackground(false);
            MemoryTrim.SetAudioPlaying(true);
            MemoryTrim.RequestAfterIdle("while playing");
            await WaitUntil(() => Volatile.Read(ref trims) == 1);
            Assert.Equal(0, Volatile.Read(ref compactions));

            MemoryTrim.SetAudioPlaying(false);
            Interlocked.Add(ref clock, 30_000); // half a minute: a resume may still come
            MemoryTrim.RequestAfterIdle("paused 30 s");
            await WaitUntil(() => Volatile.Read(ref trims) == 2);
            Assert.Equal(0, Volatile.Read(ref compactions));

            Interlocked.Add(ref clock, 30_000); // a minute
            MemoryTrim.RequestAfterIdle("paused a minute");
            await WaitUntil(() => Volatile.Read(ref trims) == 3);
            Assert.Equal(1, Volatile.Read(ref compactions));

            Interlocked.Add(ref clock, 60_000); // once per idle stretch
            MemoryTrim.RequestAfterIdle("paused two minutes");
            await WaitUntil(() => Volatile.Read(ref trims) == 4);
            Assert.Equal(1, Volatile.Read(ref compactions));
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
    public async Task Desktop_TheModeStaysLowLatencyAfterAPause_UntilTheIdleTrim()
    {
        // 11-29: back in Interactive right after Pause, the runtime compacted the fragmented heap
        // on its own (blocking gen2 of 207 ms, 2 s after Pause). The mode is held until the idle
        // trim a minute later, which compacts once and puts it back.
        var quiet = MemoryTrim.Quiet;
        var longIdle = MemoryTrim.LongIdle;
        var now = MemoryTrim.Now;
        var original = System.Runtime.GCSettings.LatencyMode;
        long clock = 1_000_000;
        var trims = 0;
        MemoryTrim.Collector = _ => Interlocked.Increment(ref trims);
        MemoryTrim.Compactor = () => { };
        MemoryTrim.Now = () => Volatile.Read(ref clock);
        MemoryTrim.Quiet = TimeSpan.FromMilliseconds(50);
        try
        {
            MemoryTrim.ForgetAppState();
            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.Interactive;
            MemoryTrim.LongIdle = TimeSpan.FromSeconds(60);
            MemoryTrim.SetAppInBackground(false);
            MemoryTrim.SetAudioPlaying(true);
            MemoryTrim.SetAudioPlaying(false);
            Assert.Equal(System.Runtime.GCLatencyMode.SustainedLowLatency, System.Runtime.GCSettings.LatencyMode);
            Assert.True(MemoryTrim.HoldingAfterStop);

            Interlocked.Add(ref clock, 30_000);
            MemoryTrim.RequestAfterIdle("paused 30 s");
            await WaitUntil(() => Volatile.Read(ref trims) == 1);
            Assert.Equal(System.Runtime.GCLatencyMode.SustainedLowLatency, System.Runtime.GCSettings.LatencyMode);

            Interlocked.Add(ref clock, 30_000);
            MemoryTrim.RequestAfterIdle("paused a minute");
            await WaitUntil(() => Volatile.Read(ref trims) == 2);
            await WaitUntil(() => !MemoryTrim.HoldingAfterStop);
            Assert.Equal(System.Runtime.GCLatencyMode.Interactive, System.Runtime.GCSettings.LatencyMode);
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
    public async Task WhileMusicPlays_TheTrimAsksForNoCollection()
    {
        // 11-29: a requested background gen2 came out blocking (49 ms, 88 MB heap) during playback.
        var quiet = MemoryTrim.Quiet;
        var isPlaying = MemoryTrim.IsAudioPlaying;
        var original = System.Runtime.GCSettings.LatencyMode;
        // Past MinHeapToCollect, so only the playing check can skip the collection. Small objects:
        // dead large arrays left behind made the next test's requested gen2 run blocking.
        var keep = new System.Collections.Generic.List<object[]>();
        while (GC.GetTotalMemory(false) < MemoryTrim.MinHeapToCollect + (16L << 20))
            keep.Add(new object[] { new string('x', 40), new byte[120] });
        MemoryTrim.Quiet = TimeSpan.FromMilliseconds(50);
        MemoryTrim.IsAudioPlaying = () => true;
        try
        {
            var before = Volatile.Read(ref MemoryTrim.RequestedCollections);
            MemoryTrim.RequestAfterIdle("while playing");
            await Task.Delay(400);
            Assert.Equal(before, Volatile.Read(ref MemoryTrim.RequestedCollections));
        }
        finally
        {
            MemoryTrim.IsAudioPlaying = isPlaying;
            MemoryTrim.Quiet = quiet;
            System.Runtime.GCSettings.LatencyMode = original;
            GC.KeepAlive(keep);
            // Leave no dead heap behind: the next test sizes its live heap with GetTotalMemory,
            // which counts the dead, and a requested gen2 on a mostly dead heap runs blocking.
            keep.Clear();
            GC.Collect();
        }
    }

    [Fact]
    public async Task Desktop_AResumeDuringTheBackgroundCollection_SkipsTheCompaction()
    {
        // The race: the decision is made when the quiet period ends, the background collection
        // before the compaction can take seconds, and Play can be pressed in between. The check
        // is repeated under the gate right before the blocking collection.
        var quiet = MemoryTrim.Quiet;
        var longIdle = MemoryTrim.LongIdle;
        var now = MemoryTrim.Now;
        var isPlaying = MemoryTrim.IsAudioPlaying;
        var original = System.Runtime.GCSettings.LatencyMode;
        long clock = 1_000_000;
        var playerPlaying = false; // the player's own state, read through IsAudioPlaying
        var checks = 0;
        var compactions = 0;
        MemoryTrim.Collector = _ => { };
        MemoryTrim.Compactor = () => Interlocked.Increment(ref compactions);
        MemoryTrim.IsAudioPlaying = () => Volatile.Read(ref playerPlaying);
        MemoryTrim.BeforeCompactCheck = () =>
        {
            // Play pressed while the background collection ran: the player state flips first,
            // MemoryTrim.SetAudioPlaying follows on the UI thread a moment later.
            Volatile.Write(ref playerPlaying, true);
            Interlocked.Increment(ref checks);
        };
        MemoryTrim.Now = () => Volatile.Read(ref clock);
        MemoryTrim.Quiet = TimeSpan.FromMilliseconds(50);
        try
        {
            MemoryTrim.ForgetAppState();
            MemoryTrim.LongIdle = TimeSpan.FromSeconds(60);
            MemoryTrim.SetAppInBackground(false);
            MemoryTrim.SetAudioPlaying(true);
            MemoryTrim.SetAudioPlaying(false);
            Interlocked.Add(ref clock, 120_000);
            MemoryTrim.RequestAfterIdle("paused two minutes");
            await WaitUntil(() => Volatile.Read(ref checks) == 1);
            await Task.Delay(50);
            Assert.Equal(0, Volatile.Read(ref compactions));
        }
        finally
        {
            MemoryTrim.BeforeCompactCheck = null;
            MemoryTrim.IsAudioPlaying = isPlaying;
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
    public void TheApp_CapsTheGen0Budget_WithTheKnobTheRuntimeHonours()
    {
        // 11-29: every gen0/gen1 collection pauses the audio render thread; at the runtime's
        // L3-sized 16 MB budget they paused 15-43 ms, at 6 MB 8-23 ms. .NET 10 reads the cap
        // from runtimeconfig.json as "System.GC.Gen0MaxBudget"; "System.GC.Gen0Size" there is
        // ignored (measured: the budget stayed 16 MB), so it must not be the one used.
        var csproj = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Noctis", "Noctis.csproj"));
        var m = System.Text.RegularExpressions.Regex.Match(csproj,
            @"<RuntimeHostConfigurationOption\s+Include=""System\.GC\.Gen0MaxBudget""\s+Value=""(\d+)""");
        Assert.True(m.Success, "Noctis.csproj sets System.GC.Gen0MaxBudget");
        var budget = long.Parse(m.Groups[1].Value);
        Assert.InRange(budget, 2L * 1024 * 1024, 8L * 1024 * 1024);
        Assert.DoesNotContain("System.GC.Gen0Size", csproj);
    }

    [Fact]
    public void TheBackgroundCollection_NeverTurnsBlocking_AndPutsTheLatencyModeBack()
    {
        // "blocking: false" alone is only a wish: in Interactive the runtime turned 4 of 48 such
        // requests into full blocking gen2s of 392-841 ms (harness). The trim requests it in
        // SustainedLowLatency, held until the background collection ends.
        var original = System.Runtime.GCSettings.LatencyMode;
        var garbage = new System.Collections.Generic.List<object[]>();
        // The trim only collects heaps of MinHeapToCollect and up (a smaller one is run blocking by
        // the runtime, see ShouldCollect): build one, as the app has after its startup burst.
        var live = new System.Collections.Generic.List<object[]>();
        while (GC.GetTotalMemory(false) < MemoryTrim.MinHeapToCollect + (16L << 20))
            live.Add(new object[] { new string('x', 40), new byte[120] });
        try
        {
            MemoryTrim.SetAudioPlaying(false);
            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.Interactive;
            var gen2 = GC.CollectionCount(2);
            for (var round = 0; round < 3; round++)
            {
                // Small dead objects for the collection to free. Made before the baseline: the
                // test's own allocation may start a collection of the runtime's choosing, and
                // only the trim's request is under test (large arrays here once did, 11-28).
                for (var i = 0; i < 100_000; i++) garbage.Add(new object[4]);
                garbage.Clear();
                var fullBlocking = GC.GetGCMemoryInfo(GCKind.FullBlocking).Index;
                Assert.True(MemoryTrim.BackgroundCollect(TimeSpan.FromSeconds(10)), "the background gen2 never finished");
                Assert.Equal(fullBlocking, GC.GetGCMemoryInfo(GCKind.FullBlocking).Index);
                Assert.Equal(System.Runtime.GCLatencyMode.Interactive, System.Runtime.GCSettings.LatencyMode);
            }
            Assert.True(GC.CollectionCount(2) >= gen2 + 3);

            // While music plays the mode stays SustainedLowLatency after the trim's own hold.
            MemoryTrim.SetAudioPlaying(true);
            Assert.True(MemoryTrim.BackgroundCollect(TimeSpan.FromSeconds(10)));
            Assert.Equal(System.Runtime.GCLatencyMode.SustainedLowLatency, System.Runtime.GCSettings.LatencyMode);
            MemoryTrim.SetAudioPlaying(false);
            Assert.Equal(System.Runtime.GCLatencyMode.Interactive, System.Runtime.GCSettings.LatencyMode);
        }
        finally
        {
            MemoryTrim.SetAudioPlaying(false);
            System.Runtime.GCSettings.LatencyMode = original;
            GC.KeepAlive(live);
        }
    }

    [Fact]
    public void WhileAudioPlays_TheGcStaysInSustainedLowLatency_AndTheModeComesBackOnStop()
    {
        // 11-27 "weird audio cut off": one 760 ms blocking gen2 (gcs=1/1/1) froze the render
        // thread far past the 100 ms device buffer. SustainedLowLatency keeps the gen2s the
        // runtime starts on its own background ones while music plays.
        var original = System.Runtime.GCSettings.LatencyMode;
        try
        {
            MemoryTrim.SetAudioPlaying(false);
            System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.Interactive;
            MemoryTrim.SetAudioPlaying(true);
            Assert.Equal(System.Runtime.GCLatencyMode.SustainedLowLatency, System.Runtime.GCSettings.LatencyMode);
            MemoryTrim.SetAudioPlaying(true); // repeated state changes (track to track) keep it
            Assert.Equal(System.Runtime.GCLatencyMode.SustainedLowLatency, System.Runtime.GCSettings.LatencyMode);
            MemoryTrim.SetAudioPlaying(false);
            Assert.Equal(System.Runtime.GCLatencyMode.Interactive, System.Runtime.GCSettings.LatencyMode);
        }
        finally
        {
            MemoryTrim.SetAudioPlaying(false);
            System.Runtime.GCSettings.LatencyMode = original;
        }
    }

    [Theory]
    [InlineData(1L << 20, false)]
    [InlineData(25L << 20, false)] // runtime runs the request blocking at this size (harness)
    [InlineData(64L << 20, true)]
    [InlineData(500L << 20, true)]
    public void ASmallHeap_IsNotCollected(long allocated, bool expected) =>
        Assert.Equal(expected, MemoryTrim.ShouldCollect(allocated));

    [Fact]
    public async Task HostsThatDoNotReportWindows_NeverTrimTheWorkingSet_AndOweNothing()
    {
        var quiet = MemoryTrim.Quiet;
        var original = System.Runtime.GCSettings.LatencyMode;
        var longIdle = MemoryTrim.LongIdle;
        var modes = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        MemoryTrim.ForgetAppState(); // server / phone
        MemoryTrim.Collector = trimWorkingSet => modes.Enqueue(trimWorkingSet);
        MemoryTrim.Quiet = TimeSpan.FromMilliseconds(50);
        MemoryTrim.LongIdle = TimeSpan.FromMilliseconds(50);
        try
        {
            MemoryTrim.SetAudioPlaying(true);
            MemoryTrim.RequestAfterIdle("scan");
            await WaitUntil(() => !modes.IsEmpty);
            Assert.Equal(new[] { false }, modes.ToArray());

            modes.Clear();
            MemoryTrim.SetAudioPlaying(false);
            MemoryTrim.RequestAfterIdle("scan");
            await WaitUntil(() => !modes.IsEmpty);
            await Task.Delay(200);
            Assert.Equal(new[] { false }, modes.ToArray()); // a background collection, nothing owed after it

            modes.Clear();
            MemoryTrim.SetAudioPlaying(true);
            MemoryTrim.SetAudioPlaying(false);
            await Task.Delay(200);
            Assert.Empty(modes);
        }
        finally
        {
            MemoryTrim.SetAudioPlaying(false);
            await Task.Delay(150);
            MemoryTrim.Collector = null;
            MemoryTrim.Quiet = quiet;
            MemoryTrim.LongIdle = longIdle;
            System.Runtime.GCSettings.LatencyMode = original;
        }
    }

    [Theory]
    // playing, app in background (null = host does not report), idle ms -> working-set trim
    [InlineData(true, null, 999_999, false)]
    [InlineData(false, null, 999_999, false)]   // server / phone: never
    [InlineData(true, true, 999_999, false)]    // never while music plays
    [InlineData(false, false, 999_999, false)]  // a play button on screen (window or mini player)
    [InlineData(false, true, 59_999, false)]    // paused a moment ago: a resume is likely
    [InlineData(false, true, 60_000, true)]     // in the background and idle for a minute
    public void TheWorkingSetTrim_OnlyWhenNothingCanBeResumedOnScreen(bool playing, bool? background, long idleMs, bool expected) =>
        Assert.Equal(expected, MemoryTrim.MayTrimWorkingSet(playing, background, idleMs, TimeSpan.FromSeconds(60)));

    [Fact]
    public async Task Desktop_PausedOnScreen_CollectsInTheBackground_AndTrimsTheWorkingSetOnceHiddenAndIdle()
    {
        // Follow-up 11-27: the working set is only given back with nothing of the app on screen
        // and playback idle a minute; before that the trim is the background collection alone.
        var quiet = MemoryTrim.Quiet;
        var longIdle = MemoryTrim.LongIdle;
        var now = MemoryTrim.Now;
        var original = System.Runtime.GCSettings.LatencyMode;
        long clock = 1_000_000;
        var modes = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        MemoryTrim.Collector = trimWorkingSet => modes.Enqueue(trimWorkingSet);
        MemoryTrim.Now = () => Volatile.Read(ref clock);
        MemoryTrim.Quiet = TimeSpan.FromMilliseconds(50);
        try
        {
            MemoryTrim.ForgetAppState();
            MemoryTrim.LongIdle = TimeSpan.FromSeconds(60); // compared with the fake clock
            MemoryTrim.SetAppInBackground(false);           // the desktop reports its windows
            MemoryTrim.SetAudioPlaying(true);
            MemoryTrim.SetAudioPlaying(false);              // paused, window on screen
            Interlocked.Add(ref clock, 120_000);            // even long after the pause

            MemoryTrim.RequestAfterIdle("window state");
            await WaitUntil(() => !modes.IsEmpty);
            Assert.Equal(new[] { false }, modes.ToArray()); // on screen: background only

            // Paused again, then hidden a moment later: still a resume away (media keys, tray).
            modes.Clear();
            MemoryTrim.SetAudioPlaying(true);
            MemoryTrim.SetAudioPlaying(false);
            MemoryTrim.SetAppInBackground(true);
            Interlocked.Add(ref clock, 59_000);
            MemoryTrim.RequestAfterIdle("window in the background");
            await WaitUntil(() => !modes.IsEmpty);
            Assert.Equal(new[] { false }, modes.ToArray());

            // A minute idle and still hidden: the working-set trim it was owed runs.
            modes.Clear();
            Interlocked.Add(ref clock, 1_000);
            MemoryTrim.RequestAfterIdle("window in the background");
            await WaitUntil(() => !modes.IsEmpty);
            Assert.Equal(new[] { true }, modes.ToArray());
        }
        finally
        {
            MemoryTrim.SetAudioPlaying(false);
            MemoryTrim.ForgetAppState();
            MemoryTrim.Collector = null;
            MemoryTrim.Now = now;
            MemoryTrim.Quiet = quiet;
            MemoryTrim.LongIdle = longIdle;
            System.Runtime.GCSettings.LatencyMode = original;
        }
    }

    [Fact]
    public async Task Desktop_AnOwedWorkingSetTrim_IsAskedFor_WhenTheAppGoesToTheBackground()
    {
        var quiet = MemoryTrim.Quiet;
        var longIdle = MemoryTrim.LongIdle;
        var now = MemoryTrim.Now;
        var original = System.Runtime.GCSettings.LatencyMode;
        long clock = 5_000_000;
        var modes = new System.Collections.Concurrent.ConcurrentQueue<bool>();
        MemoryTrim.Collector = trimWorkingSet => modes.Enqueue(trimWorkingSet);
        MemoryTrim.Now = () => Volatile.Read(ref clock);
        MemoryTrim.Quiet = TimeSpan.FromMilliseconds(50);
        // Small, so the deferred requests fire within the test; the idle rule then compares the
        // fake clock (which only moves when the test says so) against it.
        MemoryTrim.LongIdle = TimeSpan.FromMilliseconds(50);
        try
        {
            MemoryTrim.ForgetAppState();
            MemoryTrim.SetAppInBackground(false);
            MemoryTrim.SetAudioPlaying(true);
            MemoryTrim.RequestAfterIdle("startup");
            await WaitUntil(() => !modes.IsEmpty);
            Assert.Equal(new[] { false }, modes.ToArray()); // playing: background, working-set trim owed

            modes.Clear();
            MemoryTrim.SetAudioPlaying(false); // asks again after LongIdle: the window is on screen
            await WaitUntil(() => !modes.IsEmpty);
            Assert.Equal(new[] { false }, modes.ToArray());

            modes.Clear();
            Interlocked.Add(ref clock, 1_000);
            MemoryTrim.SetAppInBackground(true); // owed: this asks for it
            await WaitUntil(() => !modes.IsEmpty);
            Assert.Equal(new[] { true }, modes.ToArray());

            modes.Clear();
            MemoryTrim.SetAppInBackground(false);
            MemoryTrim.SetAppInBackground(true); // nothing owed any more
            await Task.Delay(200);
            Assert.Empty(modes);
        }
        finally
        {
            MemoryTrim.ForgetAppState();
            MemoryTrim.Collector = null;
            MemoryTrim.Now = now;
            MemoryTrim.Quiet = quiet;
            MemoryTrim.LongIdle = longIdle;
            System.Runtime.GCSettings.LatencyMode = original;
        }
    }

    [Fact]
    public void TheMainWindow_ReportsTheAppInTheBackground_OnlyWithoutAMiniPlayer()
    {
        var src = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Noctis", "Views", "MainWindow.axaml.cs"));
        Assert.Contains("MemoryTrim.SetAppInBackground(IsInBackground && _miniPlayer == null);", src);
        Assert.Contains("MemoryTrim.SetAppInBackground(false);", src);
    }

    [Fact]
    public void ThePlayerStateDrivesTheGcMode()
    {
        var vm = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Noctis", "ViewModels", "MainWindowViewModel.cs"))
            .Replace("\r\n", "\n"); // a Windows checkout may give CRLF
        Assert.Contains("e.PropertyName == nameof(PlayerViewModel.State))\n                Services.MemoryTrim.SetAudioPlaying(Player.IsPlaying);", vm);
    }

    [Fact]
    public void StartupAndScan_RequestATrim_WhenTheyFinish()
    {
        var vm = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Noctis", "ViewModels", "MainWindowViewModel.cs"));
        Assert.Contains("MemoryTrim.RequestAfterIdle(\"startup\")", vm);
        Assert.Contains("MemoryTrim.RequestAfterIdle(\"startup scan\")", vm);
        // The artwork backfill is a fire-and-forget task started by the library load,
        // outside both of the above; it produces most of the dead cover arrays.
        var lib = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Noctis.Core", "Services", "LibraryService.cs"));
        Assert.Contains("MemoryTrim.RequestAfterIdle(\"library background init\")", lib);
    }

    [Theory]
    // The player's ReplayGain read goes through the shared light reader (11-29); its TagLib
    // fallback is the one that must stay picture-lazy.
    [InlineData("../Noctis.Core/Services/ReplayGainTags.cs", "public static ReplayGainValues? ReadFile(")]
    [InlineData("../Noctis.Core/Services/MetadataService.cs", "ReadFileInfo(")]
    [InlineData("../Noctis.Core/Services/MetadataService.cs", "ReadTrackMetadata(string filePath, out byte[]? embeddedArt)")]
    public void TagReadsThatDoNotNeedPictures_OpenFilesWithPictureLazy(string relPath, string method)
    {
        var src = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "Noctis", relPath.Replace('/', Path.DirectorySeparatorChar)));
        var start = src.IndexOf(method, StringComparison.Ordinal);
        Assert.True(start >= 0, $"{method} not found in {relPath}");
        // 12-14: the scan's read opens through TagRead.Open (pictures read straight from the file).
        var create = src.IndexOf("TagLib.File.Create(", start, StringComparison.Ordinal);
        var tagRead = src.IndexOf("TagRead.Open(", start, StringComparison.Ordinal);
        var open = create < 0 ? tagRead : tagRead < 0 ? create : Math.Min(create, tagRead);
        Assert.True(open >= 0, $"no TagLib.File.Create or TagRead.Open after {method}");
        var line = src.Substring(open, src.IndexOf('\n', open) - open);
        Assert.Contains("ReadStyle.PictureLazy", line);
    }

    private static async Task WaitUntil(Func<bool> done)
    {
        for (var i = 0; i < 200 && !done(); i++)
            await Task.Delay(10);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))
                || Directory.Exists(Path.Combine(dir.FullName, "src", "Noctis", "Assets", "Icons")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo root from " + AppContext.BaseDirectory);
    }
}

// MemoryTrim is static: windows and view-models built by other test classes report to it
// (SetAppInBackground, SetAudioPlaying), so these run with nothing else in parallel.
[CollectionDefinition("MemoryTrim global state", DisableParallelization = true)]
public sealed class MemoryTrimGlobalStateCollection { }
