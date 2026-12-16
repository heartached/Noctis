using System.Collections.Concurrent;
using System.Runtime;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-16: the audio cut-offs were blocking compacting gen2s of 140-264 ms, with nothing saying what
/// started them. GcWatch writes one line per gen2 while music plays: reason and type from the
/// runtime's GCStart event, the condemn reasons (why gen2), memory load, fragmentation before and
/// the pause from the collection's own GCMemoryInfo, and which Noctis caller asked when it was ours.
/// The live tests run alone: another test's GC.Collect between Asking and ours could take the tag.
/// </summary>
[Collection("GcWatch")]
public class GcWatchTests
{
    [Theory]
    [InlineData(0, "AllocSmall")]
    [InlineData(1, "Induced")]
    [InlineData(2, "LowMemory")]
    [InlineData(4, "AllocLarge")]
    [InlineData(7, "InducedNotForced")]
    [InlineData(10, "InducedCompacting")]
    [InlineData(12, "PMFullGC")]
    [InlineData(17, "InducedAggressive")]
    [InlineData(40, "reason40")]
    public void ReasonNames_FollowTheRuntimeEnum(int reason, string name) =>
        Assert.Equal(name, GcWatch.ReasonName(reason));

    [Theory]
    [InlineData(0u, "none")]
    [InlineData(0x1u, "induced_fullgc")]
    [InlineData(0x200u, "max_high_frag_m")]
    [InlineData(0x10200u, "max_high_frag_m|almost_max_alloc")]
    [InlineData(0x6000u, "gen2_too_small|induced_noforce")]
    [InlineData(0x4u, "high_mem")]
    [InlineData(0x40000000u, "aggressive")]
    [InlineData(0x80000000u, "bit31")]
    public void ConditionBits_AreNamed(uint bits, string expected) =>
        Assert.Equal(expected, GcWatch.Conditions(bits));

    private static GcWatch.Gen2Record Blocking() => new()
    {
        Count = 812,
        Reason = 0,
        Type = 0,
        StartTicks = new DateTime(2026, 12, 16, 13, 2, 11, 408, DateTimeKind.Utc).Ticks,
        EndTicks = new DateTime(2026, 12, 16, 13, 2, 11, 620, DateTimeKind.Utc).Ticks,
        HasHistory = true,
        MemoryPressure = 93,
        PauseMode = 3,
        Mechanisms = 30,
        Condemn0 = 0x18,
        Condemn1 = 0x200,
    };

    private const long GB = 1L << 30, MB = 1L << 20;

    [Fact]
    public void BlockingLine_SaysWhatStartedItAndTheMemoryAroundIt()
    {
        var memory = new GcWatch.Gen2Memory([212.44], 181 * MB, 402 * MB, 233 * MB, (long)(231.0 * MB), true,
            (long)(14.8 * GB), (long)(0.9 * 16 * GB), 16 * GB);
        var line = GcWatch.Gen2Line(Blocking(), memory, GCLatencyMode.Interactive);
        Assert.StartsWith("gen2 blocking compacting, gcIndex=812, at=", line);
        Assert.Contains(", reason=AllocSmall, why=max_high_frag_m, budgetGen=1, condemn=0x18/0x200, pauseMs=212.4, " +
            "memLoad=92% (14.8 of 16.0 GB, high from 89%), fragBeforeMB=181, heapMB=402->233, promotedMB=231.0, " +
            "latency=SustainedLowLatency", line);
        Assert.DoesNotContain("askedBy", line); // not an induced collection
    }

    [Fact]
    public void MissedInfo_KeepsTheEventFields_AndSaysSo()
    {
        var line = GcWatch.Gen2Line(Blocking(), null, GCLatencyMode.Interactive);
        Assert.EndsWith(", reason=AllocSmall, why=max_high_frag_m, budgetGen=1, condemn=0x18/0x200, tookMs=212, " +
            "memLoad=93%, info=missed, latency=SustainedLowLatency", line);
        Assert.StartsWith("gen2 blocking compacting,", line); // from GlobalMechanisms bit 1
    }

    [Fact]
    public void BackgroundLine_ListsBothPauses_AndHowLongItRan()
    {
        var r = Blocking();
        r.Type = 1;
        r.Reason = 7;
        r.AskedBy = "MemoryTrim.BackgroundCollect";
        var memory = new GcWatch.Gen2Memory([0.24, 1.5], 0, 100 * MB, 90 * MB, 80 * MB, false, 8 * GB, 14 * GB, 16 * GB);
        var line = GcWatch.Gen2Line(r, memory, GCLatencyMode.Interactive);
        Assert.StartsWith("gen2 background, gcIndex=812,", line);
        Assert.Contains("reason=InducedNotForced, askedBy=MemoryTrim.BackgroundCollect,", line);
        Assert.Contains("pausesMs=0.2+1.5, tookMs=212, memLoad=50% (8.0 of 16.0 GB, high from 87%)", line);
    }

    [Fact]
    public void Line_UsesADecimalPoint_UnderACommaCulture()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            var memory = new GcWatch.Gen2Memory([212.44], 0, 0, 0, 0, true, (long)(14.8 * GB), 15 * GB, 16 * GB);
            Assert.Contains("pauseMs=212.4, memLoad=92% (14.8 of 16.0 GB",
                GcWatch.Gen2Line(Blocking(), memory, GCLatencyMode.Interactive));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = culture;
        }
    }

    private static async Task<string?> WaitForLine(ConcurrentQueue<string> lines, string needle, int ms = 5000)
    {
        var deadline = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < deadline)
        {
            foreach (var l in lines)
                if (l.Contains(needle, StringComparison.Ordinal)) return l;
            await Task.Delay(25);
        }
        return null;
    }

    [Fact]
    public async Task ARealBlockingCollection_IsLogged_WithItsReasonAndCaller()
    {
        var lines = new ConcurrentQueue<string>();
        using var watch = new GcWatch(lines.Enqueue);
        watch.Watch(true);
        await Task.Delay(300); // the runtime's event session starts

        GcWatch.Asking("Test.Blocking");
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        var line = await WaitForLine(lines, "askedBy=Test.Blocking");

        Assert.NotNull(line);
        Assert.StartsWith("gen2 blocking compacting, gcIndex=", line);
        Assert.Contains("reason=InducedCompacting, askedBy=Test.Blocking, why=induced_fullgc,", line);
        Assert.Matches(@"pauseMs=\d+\.\d, memLoad=\d+% \(\d+\.\d of \d+\.\d GB, high from \d+%\), fragBeforeMB=\d+, heapMB=\d+->\d+, promotedMB=\d+\.\d, latency=\w+$", line);
    }

    [Fact]
    public async Task ATag_NamesOneCollectionOnly()
    {
        var lines = new ConcurrentQueue<string>();
        using var watch = new GcWatch(lines.Enqueue);
        watch.Watch(true);
        await Task.Delay(300);

        GcWatch.Asking("Test.Once");
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true); // e.g. AddMemoryPressure's own
        Assert.NotNull(await WaitForLine(lines, "askedBy=Test.Once"));
        Assert.NotNull(await WaitForLine(lines, "askedBy=not tagged"));
        Assert.Single(lines, l => l.Contains("askedBy=Test.Once", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SwitchedOff_NothingIsLogged()
    {
        var lines = new ConcurrentQueue<string>();
        using var watch = new GcWatch(lines.Enqueue);
        watch.Watch(true);
        await Task.Delay(300);
        watch.Watch(false);

        GcWatch.Asking("Test.Off");
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        await Task.Delay(1000);
        Assert.Empty(lines);
    }

    [Fact]
    public void ThePlayerStateDrivesTheWatch()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Noctis.sln")) && !Directory.Exists(Path.Combine(root, "src", "Noctis")))
            root = Path.GetDirectoryName(root)!;
        var vm = File.ReadAllText(Path.Combine(root, "src", "Noctis", "ViewModels", "MainWindowViewModel.cs")).Replace("\r\n", "\n");
        Assert.Contains("e.PropertyName == nameof(PlayerViewModel.State))\n                Services.GcWatch.SetPlaying(Player.IsPlaying);", vm);
        // Noctis's own collections say who asked.
        var trim = File.ReadAllText(Path.Combine(root, "src", "Noctis.Core", "Services", "MemoryTrim.cs"));
        Assert.Contains("GcWatch.Asking(\"MemoryTrim.Compact\");\n            GC.Collect(", trim.Replace("\r\n", "\n"));
        Assert.Contains("GcWatch.Asking(\"MemoryTrim.BackgroundCollect\");\n            GC.Collect(", trim.Replace("\r\n", "\n"));
    }
}

[CollectionDefinition("GcWatch", DisableParallelization = true)]
public class GcWatchCollection;
