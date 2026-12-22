using System.Diagnostics.Tracing;
using System.Globalization;
using System.Runtime;
using System.Text;

namespace Noctis.Services;

/// <summary>
/// One session-log line per gen2 collection while music plays: what started it, why the runtime
/// went all the way to gen2, how full the PC's memory was, the fragmentation it found and how long
/// it stopped the app. The audio cut-offs of 12-16 were blocking compacting gen2s of 140-264 ms
/// against ~100 ms of audio queued at the device (GaplessEngine.RenderStall), and nothing said what
/// set them off: <see cref="GCMemoryInfo"/> has no reason or type. Those come from the runtime's own
/// events (Microsoft-Windows-DotNETRuntime, GC keyword, Informational): GCStart_V2 Reason/Type,
/// GCPerHeapHistory_V3 CondemnReasons0/1 (why gen2, e.g. high_mem), GCGlobalHeapHistory_V4
/// MemoryPressure/PauseMode/GlobalMechanisms (bit 1 = compacted), GCEnd_V1.
///
/// The listener runs only while music plays (<see cref="SetPlaying"/>): about 20 events reach it per
/// collection, each allocated by the runtime's dispatcher, and the app runs ~1 gen0 a second.
/// Events arrive on the runtime's EventPipe dispatcher thread after the collection, never inside it,
/// so nothing here can hold a GC up; the callback only copies numbers into fields, and the line is
/// put together and written on the thread pool (session-log writes take a lock and a file write).
///
/// Fragmentation before, heap before/after and the pauses come from the collection's own
/// <see cref="GCMemoryInfo"/> (GenerationInfo[].FragmentationBeforeBytes is recorded by the GC when
/// it starts), read once GCEnd arrives and matched by index; if another gen2 of the same kind has
/// already replaced it the line says "info=missed" and keeps only the event fields.
/// </summary>
public sealed class GcWatch : EventListener
{
    private const string RuntimeSourceName = "Microsoft-Windows-DotNETRuntime";
    private const EventKeywords GcKeyword = (EventKeywords)0x1;
    // Event ids of the runtime's GC events (ClrEtwAll.man; checked on .NET 10.0.16).
    internal const int GcStartId = 1, GcEndId = 2, PerHeapHistoryId = 204, GlobalHeapHistoryId = 205;

    private static readonly object Gate = new();
    private static GcWatch? _shared;

    // Last GC.Collect a Noctis caller announced (see Asking): who, and the GC count before it.
    private static string? _askCaller;
    private static long _askCount = -1;

    private readonly Action<string> _sink;
    private EventSource? _runtime;
    private bool _wanted;

    // The gen2 in flight. Touched only by the dispatcher thread (OnEventWritten).
    private Gen2Record _pending;
    private bool _hasPending;
    private ulong _historyThread; // OS thread of the gen2's GlobalHeapHistory, its PerHeapHistory follows on it
    private readonly System.Collections.Concurrent.ConcurrentQueue<(Gen2Record record, Gen2Memory? memory)> _done = new();
    private int _draining;

    private static volatile bool _wantPlaying;
    private static int _applyQueued;

    /// <summary>
    /// The app's watch: on while music plays. Applied on the thread pool (the first start of the
    /// runtime's event session took 5.5 ms in the probe, later switches 0.4 ms), always to the
    /// latest state, so a quick play/pause cannot leave it in the wrong one.
    /// </summary>
    public static void SetPlaying(bool playing)
    {
        _wantPlaying = playing;
        if (Interlocked.Exchange(ref _applyQueued, 1) == 0)
            ThreadPool.QueueUserWorkItem(static _ => ApplyPlaying(), (object?)null, preferLocal: false);
    }

    private static void ApplyPlaying()
    {
        Volatile.Write(ref _applyQueued, 0);
        try
        {
            lock (Gate)
            {
                var playing = _wantPlaying;
                if (!playing && _shared is null) return;
                _shared ??= new GcWatch(static line => DebugLog.Write("GC", line));
                _shared.Watch(playing);
            }
        }
        catch
        {
            // Diagnostic only: a runtime without event support keeps playing without it.
        }
    }

    /// <summary>
    /// Called by Noctis code right before its own GC.Collect, so the line can say who asked
    /// ("askedBy=MemoryTrim.Compact"). Two field writes; safe from any thread.
    /// </summary>
    public static void Asking(string caller)
    {
        // Count first: TakeAsker reads the caller, then the count.
        Volatile.Write(ref _askCount, GC.CollectionCount(0));
        Volatile.Write(ref _askCaller, caller);
    }

    internal GcWatch(Action<string> sink) => _sink = sink;

    internal void Watch(bool on)
    {
        lock (Gate)
        {
            if (_wanted == on) return;
            _wanted = on;
            if (_runtime is null) return; // OnEventSourceCreated enables it when the source shows up
            if (on) EnableEvents(_runtime, EventLevel.Informational, GcKeyword);
            else DisableEvents(_runtime);
        }
    }

    protected override void OnEventSourceCreated(EventSource eventSource)
    {
        // Runs from the base constructor too, before _sink is set. No Gate here: the runtime calls
        // this under its own listeners lock, and Watch takes that lock (EnableEvents) under Gate.
        // A Watch racing this only enables twice, which is harmless.
        if (eventSource.Name != RuntimeSourceName) return;
        Volatile.Write(ref _runtime, eventSource);
        if (Volatile.Read(ref _wanted)) EnableEvents(eventSource, EventLevel.Informational, GcKeyword);
    }

    protected override void OnEventWritten(EventWrittenEventArgs e)
    {
        try
        {
            switch (e.EventId)
            {
                case GcStartId:
                    if (Field(e, "Depth") != 2) return;
                    _pending = new Gen2Record
                    {
                        Count = Field(e, "Count"),
                        Reason = (int)Field(e, "Reason"),
                        Type = (int)Field(e, "Type"),
                        StartTicks = e.TimeStamp.Ticks,
                        MemoryPressure = -1,
                        PauseMode = -1,
                    };
                    _pending.AskedBy = TakeAsker(_pending.Count, _pending.Reason);
                    _hasPending = true;
                    _historyThread = 0;
                    break;
                case GlobalHeapHistoryId:
                    if (_hasPending && Field(e, "CondemnedGeneration") == 2)
                    {
                        _pending.MemoryPressure = (int)Field(e, "MemoryPressure");
                        _pending.PauseMode = (int)Field(e, "PauseMode");
                        _pending.Mechanisms = Field(e, "GlobalMechanisms");
                        _pending.HasHistory = true;
                        _historyThread = (ulong)e.OSThreadId;
                    }
                    else if ((ulong)e.OSThreadId == _historyThread)
                    {
                        _historyThread = 0;
                    }
                    break;
                case PerHeapHistoryId:
                    if (_hasPending && _historyThread != 0 && (ulong)e.OSThreadId == _historyThread)
                    {
                        _pending.Condemn0 |= (uint)Field(e, "CondemnReasons0");
                        _pending.Condemn1 |= (uint)Field(e, "CondemnReasons1");
                    }
                    break;
                case GcEndId:
                    if (!_hasPending || Field(e, "Depth") != 2 || Field(e, "Count") != _pending.Count) return;
                    _hasPending = false;
                    _historyThread = 0;
                    var done = _pending;
                    done.EndTicks = e.TimeStamp.Ticks;
                    // Read here, once per gen2 (a few hundred bytes): on the thread pool a quick
                    // next gen2 of the same kind could already have replaced it.
                    var info = GC.GetGCMemoryInfo(done.Type == 1 ? GCKind.Background : GCKind.FullBlocking);
                    _done.Enqueue((done, info.Index == done.Count ? FromInfo(info) : null));
                    if (Interlocked.Exchange(ref _draining, 1) == 0)
                        ThreadPool.UnsafeQueueUserWorkItem(static self => self.Drain(), this, preferLocal: false);
                    break;
            }
        }
        catch
        {
            // A payload the runtime shaped differently must never surface on its dispatcher.
        }
    }

    private static long Field(EventWrittenEventArgs e, string name)
    {
        var names = e.PayloadNames;
        var payload = e.Payload;
        if (names is null || payload is null) return -1;
        for (var i = 0; i < names.Count && i < payload.Count; i++)
            if (string.Equals(names[i], name, StringComparison.Ordinal))
                return payload[i] is { } v ? Convert.ToInt64(v, CultureInfo.InvariantCulture) : -1;
        return -1;
    }

    /// <summary>What the events said about one gen2. Plain numbers; internal for tests.</summary>
    internal struct Gen2Record
    {
        public long Count;
        public int Reason;
        public int Type;
        public long StartTicks, EndTicks;
        public bool HasHistory;
        public int MemoryPressure;
        public int PauseMode;
        public long Mechanisms;
        public uint Condemn0, Condemn1;
        public string? AskedBy;
    }

    /// <summary>What the collection's <see cref="GCMemoryInfo"/> said. Internal for tests.</summary>
    internal readonly record struct Gen2Memory(
        double[] PausesMs, long FragBeforeBytes, long HeapBeforeBytes, long HeapAfterBytes,
        long PromotedBytes, bool Compacted, long MemoryLoadBytes, long HighLoadBytes, long TotalMemoryBytes);

    // One drain at a time, so the lines keep the collections' order.
    private void Drain()
    {
        while (true)
        {
            while (_done.TryDequeue(out var item))
            {
                try { _sink(Gen2Line(item.record, item.memory, GCSettings.LatencyMode)); }
                catch { /* diagnostic only */ }
            }
            Volatile.Write(ref _draining, 0);
            if (_done.IsEmpty || Interlocked.Exchange(ref _draining, 1) != 0) return;
        }
    }

    internal static Gen2Memory FromInfo(GCMemoryInfo info)
    {
        var pauses = new double[info.PauseDurations.Length];
        var n = 0;
        foreach (var p in info.PauseDurations)
            if (p > TimeSpan.Zero) pauses[n++] = p.TotalMilliseconds;
        Array.Resize(ref pauses, n);
        long fragBefore = 0, sizeBefore = 0;
        foreach (var g in info.GenerationInfo)
        {
            fragBefore += g.FragmentationBeforeBytes;
            sizeBefore += g.SizeBeforeBytes;
        }
        return new Gen2Memory(pauses, fragBefore, sizeBefore, info.HeapSizeBytes, info.PromotedBytes,
            info.Compacted, info.MemoryLoadBytes, info.HighMemoryLoadThresholdBytes, info.TotalAvailableMemoryBytes);
    }

    /// <summary>
    /// The caller tagged by <see cref="Asking"/> when this induced gen2 followed it, else null. Taken
    /// once: GC.AddMemoryPressure also starts collections with reason InducedNotForced (probe 12-16),
    /// and one landing right after a tagged collection must not borrow its name.
    /// </summary>
    private static string? TakeAsker(long gcIndex, int reason)
    {
        if (!IsInduced(reason)) return null;
        var caller = Volatile.Read(ref _askCaller);
        var count = Volatile.Read(ref _askCount);
        // The collection asked for is the next one or, if others slipped in, one of the next few.
        if (caller is null || count < 0 || gcIndex <= count || gcIndex > count + 4) return null;
        return Interlocked.CompareExchange(ref _askCaller, null, caller) == caller ? caller : null;
    }

    internal static bool IsInduced(int reason) => reason is 1 or 7 or 10 or 17;

    private static readonly string[] ReasonNames =
    [
        "AllocSmall", "Induced", "LowMemory", "Empty", "AllocLarge", "OutOfSpaceSOH", "OutOfSpaceLOH",
        "InducedNotForced", "GCStress", "LowMemoryBlocking", "InducedCompacting", "LowMemoryHost",
        "PMFullGC", "LowMemoryHostBlocking", "BGCTuningSOH", "BGCTuningLOH", "BGCStepping", "InducedAggressive",
    ];

    // gc_condemn_reason_condition (dotnet/runtime src/coreclr/gc/gcrecord.h), one bit each in CondemnReasons1.
    private static readonly string[] ConditionNames =
    [
        "induced_fullgc", "expand_fullgc", "high_mem", "very_high_mem", "low_ephemeral", "low_card",
        "eph_high_frag", "max_high_frag", "max_high_frag_e", "max_high_frag_m", "max_high_frag_vm",
        "max_gen1", "before_oom", "gen2_too_small", "induced_noforce", "before_bgc", "almost_max_alloc",
        "avoid_unproductive", "pm_induced_fullgc", "pm_alloc_loh", "gen1_in_pm", "limit_before_oom",
        "limit_loh_frag", "limit_loh_reclaim", "servo_initial", "servo_ngc", "servo_bgc", "servo_postpone",
        "stress_mix", "stress", "aggressive",
    ];

    internal static string ReasonName(int reason) =>
        reason >= 0 && reason < ReasonNames.Length ? ReasonNames[reason] : "reason" + reason.ToString(CultureInfo.InvariantCulture);

    internal static string TypeName(int type) => type switch
    {
        0 => "blocking",
        1 => "background",
        2 => "foreground",
        _ => "type" + type.ToString(CultureInfo.InvariantCulture),
    };

    /// <summary>The set bits of CondemnReasons1 by name, "|"-joined; "none" when empty.</summary>
    internal static string Conditions(uint bits)
    {
        if (bits == 0) return "none";
        var sb = new StringBuilder();
        for (var i = 0; i < 32; i++)
        {
            if ((bits & (1u << i)) == 0) continue;
            if (sb.Length > 0) sb.Append('|');
            sb.Append(i < ConditionNames.Length ? ConditionNames[i] : "bit" + i.ToString(CultureInfo.InvariantCulture));
        }
        return sb.ToString();
    }

    /// <summary>
    /// The line. Pure; internal for tests. Example:
    /// "gen2 blocking compacting, gcIndex=812, at=14:02:11.408, reason=AllocSmall, why=max_high_frag_m, budgetGen=1, pauseMs=212.4,
    /// memLoad=93% (14.8 of 15.9 GB, high from 90%), fragBeforeMB=181, heapMB=402->233, promotedMB=231.0,
    /// latency=SustainedLowLatency"
    /// </summary>
    internal static string Gen2Line(Gen2Record r, Gen2Memory? m, GCLatencyMode latency)
    {
        var ic = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(256);
        var compacted = m?.Compacted ?? (r.HasHistory && (r.Mechanisms & 2) != 0);
        sb.Append("gen2 ").Append(TypeName(r.Type));
        if (r.Type != 1) sb.Append(compacted ? " compacting" : " sweeping");
        sb.Append(", gcIndex=").Append(r.Count.ToString(ic));
        // When it started, to the millisecond: the session log's own stamp is the write, in seconds.
        sb.Append(", at=").Append(new DateTime(r.StartTicks, DateTimeKind.Utc).ToLocalTime().ToString("HH:mm:ss.fff", ic));
        sb.Append(", reason=").Append(ReasonName(r.Reason));
        if (IsInduced(r.Reason)) sb.Append(", askedBy=").Append(r.AskedBy ?? "not tagged");
        if (r.HasHistory)
        {
            sb.Append(", why=").Append(Conditions(r.Condemn1));
            // gc_condemn_reason_gen: 2 bits each, initial (0), final per heap (1), alloc budget (2).
            sb.Append(", budgetGen=").Append(((r.Condemn0 >> 4) & 3).ToString(ic));
            sb.Append(", condemn=0x").Append(r.Condemn0.ToString("X", ic)).Append("/0x").Append(r.Condemn1.ToString("X", ic));
        }
        else
        {
            sb.Append(", why=unknown");
        }
        var tookMs = (r.EndTicks - r.StartTicks) / (double)TimeSpan.TicksPerMillisecond;
        if (m is { } mem)
        {
            sb.Append(r.Type == 1 ? ", pausesMs=" : ", pauseMs=");
            for (var i = 0; i < mem.PausesMs.Length; i++)
            {
                if (i > 0) sb.Append('+');
                sb.Append(mem.PausesMs[i].ToString("F1", ic));
            }
            if (mem.PausesMs.Length == 0) sb.Append('0');
            if (r.Type == 1) sb.Append(", tookMs=").Append(tookMs.ToString("F0", ic));
            if (mem.TotalMemoryBytes > 0)
            {
                sb.Append(", memLoad=").Append((mem.MemoryLoadBytes * 100 / mem.TotalMemoryBytes).ToString(ic))
                  .Append("% (").Append((mem.MemoryLoadBytes / 1073741824.0).ToString("F1", ic))
                  .Append(" of ").Append((mem.TotalMemoryBytes / 1073741824.0).ToString("F1", ic))
                  .Append(" GB, high from ").Append((mem.HighLoadBytes * 100 / mem.TotalMemoryBytes).ToString(ic)).Append("%)");
            }
            sb.Append(", fragBeforeMB=").Append((mem.FragBeforeBytes / 1048576).ToString(ic));
            sb.Append(", heapMB=").Append((mem.HeapBeforeBytes / 1048576).ToString(ic))
              .Append("->").Append((mem.HeapAfterBytes / 1048576).ToString(ic));
            sb.Append(", promotedMB=").Append((mem.PromotedBytes / 1048576.0).ToString("F1", ic));
        }
        else
        {
            // The collection's own reading was already replaced by a later one of the same kind.
            sb.Append(", tookMs=").Append(tookMs.ToString("F0", ic));
            if (r.MemoryPressure >= 0) sb.Append(", memLoad=").Append(r.MemoryPressure.ToString(ic)).Append('%');
            sb.Append(", info=missed");
        }
        if (r.PauseMode >= 0) sb.Append(", latency=").Append(((GCLatencyMode)r.PauseMode).ToString());
        else sb.Append(", latency=").Append(latency.ToString()).Append(" (now)");
        return sb.ToString();
    }
}
