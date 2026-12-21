using System.Runtime;
using System.Runtime.InteropServices;

namespace Noctis.Services;

/// <summary>
/// Gives memory back after a burst of large garbage, without ever pausing the app for it.
///
/// The startup pipeline (library parse, tag reads during the scan, artwork
/// backfill) leaves hundreds of MB of dead Large Object Heap arrays behind —
/// measured at 236 MB of unrooted byte[] on a 7k-track library, most of them
/// embedded cover files TagLib had materialised. Nothing allocates afterwards, so
/// the GC has no reason to run a gen2 and the memory stays committed for the whole
/// session: that is the "Noctis sits at 500+ MB doing nothing" report.
///
/// The trim is a background gen2 (the dead objects are freed while every thread keeps
/// running), and on Windows, once the app is in the background and idle, a working-set
/// trim that hands its physical pages back to the OS. It never asks for a blocking
/// collection: one suspends every managed thread, the audio render thread and the UI
/// thread that takes a Play click included. The compacting trim this replaced paused
/// 306 ms on a 575 MB harness heap, and a press landing in it waited 345 ms for audio
/// (11-27). See <see cref="BackgroundCollect"/> for why even the background request is
/// made in <see cref="GCLatencyMode.SustainedLowLatency"/>.
///
/// Requests are debounced: every producer (startup, a scan, a backfill) calls
/// <see cref="RequestAfterIdle(string)"/> when it finishes, and the collection runs once
/// <see cref="Quiet"/> has passed since the last request, so overlapping producers
/// pay for one collection, after all of them are done.
/// </summary>
public static class MemoryTrim
{
    /// <summary>How long after the last request the trim runs.</summary>
    public static TimeSpan Quiet { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>Set by the app: true while music plays.</summary>
    public static Func<bool>? IsAudioPlaying { get; set; }

    /// <summary>
    /// Test seam: what runs when the quiet period elapses, given whether the working set is
    /// trimmed after the background collection. Null = the real trim.
    /// </summary>
    internal static Action<bool>? Collector { get; set; }

    private static readonly object Gate = new();
    private static int _pending;
    private static string _reason = "";
    private static bool _playing;
    private static int _lowLatencyHolds; // background collections in flight (see BackgroundCollect)
    // Low latency kept after playback stops until the idle trim has run (see SetAudioPlaying).
    private static bool _holdAfterStop;
    private static bool _deferred;       // a working-set trim is owed (desktop)
    private static GCLatencyMode _restoreMode = GCLatencyMode.Interactive;
    private static bool? _appInBackground; // null: the host does not report it (server, phone)
    private static long _idleSince = Environment.TickCount64;

    /// <summary>
    /// Below this much allocated (live and dead) the collection is skipped: there is little to give
    /// back, and on a small heap the runtime runs a requested non-blocking gen2 as a blocking one
    /// anyway (harness 11-28: heaps of ~1-25 MB, 3-5 of 6 requests became full blocking gen2s of up
    /// to 11.5 ms, even in SustainedLowLatency; from 53 MB on, 6 of 6 stayed background, 0.1-0.3 ms).
    /// </summary>
    internal const long MinHeapToCollect = 64L * 1024 * 1024;

    /// <summary>Whether a heap of <paramref name="allocatedBytes"/> is worth a collection. Pure; internal for tests.</summary>
    internal static bool ShouldCollect(long allocatedBytes) => allocatedBytes >= MinHeapToCollect;

    /// <summary>How long playback must have been stopped or paused before the working set is trimmed.</summary>
    public static TimeSpan LongIdle { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Test seam: the clock idle time is measured on (milliseconds).</summary>
    internal static Func<long> Now { get; set; } = () => Environment.TickCount64;

    /// <summary>
    /// Set by the desktop app: true while nothing of it is on screen (main window hidden or
    /// minimized and no mini player). The working-set trim only runs then, see
    /// <see cref="MayTrimWorkingSet"/>.
    /// </summary>
    public static void SetAppInBackground(bool inBackground)
    {
        bool owed;
        lock (Gate)
        {
            _appInBackground = inBackground;
            owed = inBackground && _deferred && !_playing;
        }
        if (owed) RequestAfterIdle("app in the background (deferred trim)", LongIdle + Quiet);
    }

    /// <summary>Test seam: back to a host that never reported its windows.</summary>
    internal static void ForgetAppState()
    {
        lock (Gate)
        {
            _appInBackground = null;
            _deferred = false;
            _holdAfterStop = false;
            _compactWanted = false;
            _longIdleOwed = false;
            ApplyLatencyModeLocked();
        }
    }

    /// <summary>
    /// Whether the working set is trimmed after the background collection: Windows hosts that
    /// report their windows (the desktop), with nothing playing, the whole app in the
    /// background and playback idle for <see cref="LongIdle"/>. The trim suspends no thread
    /// (harness: the call took 57-107 ms on the trimming thread, a gen1 right after it paused
    /// 0.9 ms), but pages touched later fault back in, so it is kept away from playback and
    /// from a window on screen. Pure; internal for tests.
    /// </summary>
    internal static bool MayTrimWorkingSet(bool playing, bool? appInBackground, long idleMs, TimeSpan longIdle) =>
        !playing && appInBackground == true && idleMs >= longIdle.TotalMilliseconds;

    /// <summary>
    /// Whether the one compacting collection of an idle stretch may run: nothing playing and
    /// playback stopped or paused for <paramref name="longIdle"/>, so no track tail can still be
    /// sounding. Unlike the working-set trim the window may be on screen: a paused, visible app
    /// is the usual state after a listening session, and nothing else gives back the heap that
    /// SustainedLowLatency let fragment while music played (see <see cref="CompactWhenSilent"/>).
    /// Desktop only (hosts that report their windows): the server and the phone never ask.
    /// Pure; internal for tests.
    /// </summary>
    internal static bool MayCompact(bool playing, bool? appInBackground, long idleMs, TimeSpan longIdle) =>
        !playing && appInBackground is not null && idleMs >= longIdle.TotalMilliseconds;

    /// <summary>Test seam: replaces the blocking compacting collection.</summary>
    internal static Action? Compactor { get; set; }

    /// <summary>
    /// Raised by the idle trim when playback has been idle for <see cref="LongIdle"/> (the same
    /// moment the compacting collection may run), before it collects: caches kept for the next
    /// track (the audio engine's PCM rings) let go, so an idle app holds none of them.
    /// </summary>
    public static event Action? PlaybackLongIdle;

    /// <summary>
    /// Raised (trim thread) after an idle trim ran a collection: what the collection let go of
    /// outside the managed heap can be given back now (GitHub #286: the GPU cache's share of a
    /// page that is gone). Not raised for a trim put off while music plays.
    /// </summary>
    public static event Action? Collected;

    /// <summary>Test seam: runs right before the final playing check of <see cref="CompactWhenSilent"/>
    /// (a resume landing while the background collection ran).</summary>
    internal static Action? BeforeCompactCheck { get; set; }

    private static bool _compactedThisIdle; // one compacting collection per idle stretch (guarded by Gate)
    private static bool _compactWanted; // a large release asked for one more (guarded by Gate)
    private static bool _longIdleOwed;  // a stop's trim a minute on has not run yet (guarded by Gate)

    /// <summary>
    /// As <see cref="RequestAfterIdle(string)"/>, after a large release (a view of tens of MB let
    /// go): the background collection frees it but gives no memory back, and the compaction is
    /// otherwise skipped when the heap left is small, or already ran in this idle stretch. This
    /// one compacts when it may (<see cref="MayCompact"/>, <see cref="WorthCompacting"/>). 12-01, the
    /// Settings view let go: private bytes 483 MB unchanged 3 min later, 402 MB after a compacting
    /// collection.
    /// </summary>
    public static void RequestCompactAfterIdle(string reason)
    {
        lock (Gate) _compactWanted = true;
        RequestAfterIdle(reason);
    }

    /// <summary>Test seam: whether a compaction asked for by <see cref="RequestCompactAfterIdle"/> is owed.</summary>
    internal static bool CompactWantedForTests
    {
        get { lock (Gate) return _compactWanted; }
    }

    /// <summary>
    /// Called by the app on every playback state change. While music plays the GC runs in
    /// <see cref="GCLatencyMode.SustainedLowLatency"/>: gen2 collections it starts on its own
    /// (allocation budget, GC.AddMemoryPressure from decoded covers) stay background ones
    /// instead of blocking compacting ones. The 11-27 "audio cut off" was one 760 ms blocking
    /// gen2 (gcs=1/1/1) that froze the render thread far past the 100 ms device buffer; a
    /// headless probe (270 MB fragmented heap, ArtworkCache-style AddMemoryPressure churn)
    /// gave a 281-309 ms blocking compacting gen2 in Interactive and none in
    /// SustainedLowLatency, the heap ending at the same 270 MB. Low system memory still gets
    /// full blocking collections from the runtime. When playback stops the previous mode
    /// comes back (on the desktop once the idle trim a minute later has run, see
    /// <see cref="CompactWhenSilent"/>), and the idle trim is asked for.
    /// </summary>
    public static void SetAudioPlaying(bool playing)
    {
        var runDeferred = false;
        lock (Gate)
        {
            if (_playing == playing) return;
            _playing = playing;
            if (!playing)
            {
                _idleSince = Now();
                runDeferred = _deferred;
                _compactedThisIdle = false;
                // On the desktop the mode stays low latency until the idle trim a minute on: back
                // in Interactive, the runtime compacted the fragmented heap on its own right after
                // a pause (blocking gen2 of 207 ms on a 172 MB heap, 2 s after Pause, 11-29), the
                // moment a quick resume is most likely. The idle compaction does that work once,
                // at a known time, and puts the mode back.
                _holdAfterStop = _appInBackground is not null;
            }
            else
            {
                _holdAfterStop = false;
            }
            ApplyLatencyModeLocked();
        }
        // Not right away: the working-set trim and the compacting collection need playback idle
        // for LongIdle, and are checked again when it fires. Quiet on top so the timer never
        // lands a clock tick short of it.
        bool desktop;
        lock (Gate)
        {
            desktop = _appInBackground is not null;
            _longIdleOwed = !playing && (runDeferred || desktop);
        }
        if (!playing && (runDeferred || desktop))
            RequestAfterIdle(runDeferred ? "playback stopped (deferred trim)" : "playback stopped", LongIdle + Quiet);
    }

    // SustainedLowLatency while music plays or a trim's background collection is in flight,
    // the mode the app had otherwise.
    private static void ApplyLatencyModeLocked()
    {
        try
        {
            var current = GCSettings.LatencyMode;
            if (_playing || _lowLatencyHolds > 0 || _holdAfterStop)
            {
                if (current == GCLatencyMode.SustainedLowLatency) return;
                _restoreMode = current;
                GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            }
            else if (current == GCLatencyMode.SustainedLowLatency)
            {
                GCSettings.LatencyMode = _restoreMode;
            }
        }
        catch
        {
            // Best effort: a runtime without concurrent GC keeps its mode.
        }
    }

    private static bool AudioPlaying => IsAudioPlaying?.Invoke() == true || Volatile.Read(ref _playing);

    public static void RequestAfterIdle(string reason) => RequestAfterIdle(reason, Quiet);

    /// <summary>As <see cref="RequestAfterIdle(string)"/>, waiting <paramref name="after"/> (at least <see cref="Quiet"/>).</summary>
    public static void RequestAfterIdle(string reason, TimeSpan after)
    {
        if (after < Quiet) after = Quiet;
        int ticket;
        lock (Gate)
        {
            ticket = ++_pending;
            _reason = reason;
        }
        _ = Task.Delay(after).ContinueWith(_ =>
        {
            lock (Gate)
            {
                if (ticket != _pending) return; // a later request restarted the quiet period
            }
            Run();
        }, TaskScheduler.Default);
    }

    private static void Run()
    {
        try
        {
            // Checked when the quiet period ends, not when the trim was asked for: playback
            // may have started since.
            bool trimWorkingSet;
            lock (Gate)
            {
                trimWorkingSet = MayTrimWorkingSet(AudioPlaying, _appInBackground, Now() - _idleSince, LongIdle);
                // Owed until such a moment (SetAudioPlaying, SetAppInBackground); only hosts
                // that report their windows ever get one.
                _deferred = !trimWorkingSet && _appInBackground is not null;
            }
            if (Collector is { } custom)
            {
                custom(trimWorkingSet);
                if (Compactor != null) CompactWhenSilent();
                ReleaseHoldIfIdle();
                AskAgainAtLongIdle();
                return;
            }
            bool longIdle;
            lock (Gate) longIdle = !AudioPlaying && Now() - _idleSince >= LongIdle.TotalMilliseconds;
            if (longIdle) PlaybackLongIdle?.Invoke();
            var before = GC.GetTotalMemory(false);
            string line;
            bool playingNow;
            lock (Gate) playingNow = AudioPlaying;
            if (playingNow)
            {
                // Not while music plays: the runtime runs its own background gen2s, and a
                // requested one still came out blocking now and then (49 ms gen2 on an 88 MB heap
                // during playback, 11-29). The trim is asked for again when playback stops.
                line = $"trim after {_reason}: managed {before / 1048576} MB, deferred while playing";
            }
            else if (ShouldCollect(before))
            {
                var collected = BackgroundCollect(TimeSpan.FromSeconds(5));
                var after = GC.GetTotalMemory(false);
                line = $"trim after {_reason}: managed {before / 1048576} MB -> {after / 1048576} MB, background collection" +
                       (collected ? "" : " (still running)");
            }
            else
            {
                line = $"trim after {_reason}: managed {before / 1048576} MB, too little to collect";
            }
            // Before the working-set trim, so the pages it frees are among those handed back.
            bool compactWanted;
            lock (Gate) compactWanted = _compactWanted;
            if ((compactWanted || ShouldCollect(GC.GetTotalMemory(false))) && CompactWhenSilent() is { } compacted)
                line += "; " + compacted;
            ReleaseHoldIfIdle();
            if (!playingNow)
            {
                try { Collected?.Invoke(); } catch { /* a listener's failure is not the trim's */ }
            }
            if (trimWorkingSet && OperatingSystem.IsWindows())
            {
                // Checked again: the collection took a moment, and a resume may have come in.
                lock (Gate)
                    trimWorkingSet = MayTrimWorkingSet(AudioPlaying, _appInBackground, Now() - _idleSince, LongIdle);
                if (trimWorkingSet)
                {
                    var wsBefore = Environment.WorkingSet;
                    SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
                    line += $", working set {wsBefore / 1048576} MB -> {Environment.WorkingSet / 1048576} MB";
                }
                else
                {
                    lock (Gate) _deferred = true;
                }
            }
            DebugLog.Write("Memory", line);
            AskAgainAtLongIdle();
        }
        catch
        {
            // A trim is best effort; never let it surface.
        }
    }

    /// <summary>
    /// One request is pending at a time, the latest: a short one made inside the minute after
    /// playback stopped (the Settings view let go, a scan) took the place of the stop's request
    /// for the minute, ran too early for the compaction, the low-latency mode put back and the
    /// owed working-set trim, and nothing asked again (12-01 Settings release). On the desktop,
    /// with playback still stopped short of <see cref="LongIdle"/>, the minute is asked for again.
    /// </summary>
    private static void AskAgainAtLongIdle()
    {
        long wait;
        lock (Gate)
        {
            if (!_longIdleOwed) return;
            wait = (long)LongIdle.TotalMilliseconds - (Now() - _idleSince);
            if (AudioPlaying || wait <= 0)
            {
                // Playing again (the next stop asks anew), or this run was the minute's.
                _longIdleOwed = false;
                return;
            }
        }
        RequestAfterIdle("playback stopped (asked again)", TimeSpan.FromMilliseconds(wait) + Quiet);
    }

    /// <summary>
    /// One blocking, compacting gen2 (large object heap included) per idle stretch, only while
    /// <see cref="MayCompact"/> holds. While music plays the GC runs in SustainedLowLatency, which
    /// turns the runtime's own "gen2 too fragmented" collections into background ones that never
    /// compact (dotnet/runtime gc/plan_phase.cpp), and the large object heap is never compacted
    /// unless asked: after a session the heap stays as large as playback left it (lead 11-29:
    /// 1,355 MB still held a minute after pausing). Compacting is the only way back, and it
    /// suspends every thread, so it runs where that cannot be heard: playback stopped or paused
    /// for a minute. The check is made under <see cref="Gate"/> right before the collection, after
    /// the background collection that precedes it (which can take seconds): a resume in between
    /// skips it. A Play pressed during the collection only starts that much later; no audio is
    /// due yet. Returns the log line, or null when it did not run.
    /// </summary>
    /// <summary>
    /// Free space inside the heap below which the compaction is skipped: it suspends every thread
    /// for about 1.3 ms per live MB (357 ms on a 275 MB heap, 11-29) and gave back 32 MB of private
    /// memory when the heap was 24 MB fragmented. The runtime still compacts on its own later if
    /// it judges the heap fragmented once the mode is back to normal.
    /// </summary>
    internal const long MinFragmentationToCompact = 64L * 1024 * 1024;

    /// <summary>Pure; internal for tests.</summary>
    internal static bool WorthCompacting(long fragmentedBytes) => fragmentedBytes >= MinFragmentationToCompact;

    // The idle trim has run with playback idle for LongIdle: the mode goes back to what it was.
    private static void ReleaseHoldIfIdle()
    {
        lock (Gate)
        {
            if (!_holdAfterStop || AudioPlaying || Now() - _idleSince < LongIdle.TotalMilliseconds) return;
            _holdAfterStop = false;
            ApplyLatencyModeLocked();
        }
    }

    /// <summary>Test seam: whether the low-latency mode is still held after a stop.</summary>
    internal static bool HoldingAfterStop
    {
        get { lock (Gate) return _holdAfterStop; }
    }

    internal static string? CompactWhenSilent()
    {
        BeforeCompactCheck?.Invoke();
        lock (Gate)
        {
            var wanted = _compactWanted;
            if ((_compactedThisIdle && !wanted) || !MayCompact(AudioPlaying, _appInBackground, Now() - _idleSince, LongIdle)) return null;
            _compactedThisIdle = true;
            _compactWanted = false;
            _holdAfterStop = false;
            ApplyLatencyModeLocked();
            if (Compactor is { } custom)
            {
                custom();
                return "compacting collection (test seam)";
            }
            var before = GC.GetGCMemoryInfo();
            if (!WorthCompacting(before.FragmentedBytes))
                return $"no compacting collection: {before.FragmentedBytes / 1048576} MB fragmented, heap {before.HeapSizeBytes / 1048576} MB";
            var pauseBefore = GC.GetTotalPauseDuration();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GcWatch.Asking("MemoryTrim.Compact");
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            var after = GC.GetGCMemoryInfo();
            return $"compacting collection after {(Now() - _idleSince) / 1000} s idle: heap {before.HeapSizeBytes / 1048576} MB -> " +
                   $"{after.HeapSizeBytes / 1048576} MB, committed {before.TotalCommittedBytes / 1048576} MB -> " +
                   $"{after.TotalCommittedBytes / 1048576} MB, pause {(GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds:0} ms";
        }
    }

    /// <summary>
    /// A non-blocking gen2, requested in <see cref="GCLatencyMode.SustainedLowLatency"/> and held
    /// there until it ends (or <paramref name="timeout"/>). "blocking: false" alone is only a
    /// wish: in Interactive the runtime turned 4 of 48 such requests into full blocking gen2s of
    /// 392-841 ms (harness 11-27, 575 MB fragmented heap), the size of the owner's 760 ms cut;
    /// in SustainedLowLatency 0 of 42 did (36 lone, 6 overlapping a running background GC),
    /// worst pause 11.2 ms. Returns whether the collection was seen to finish.
    /// </summary>
    /// <summary>Background collections this class asked for. For tests.</summary>
    internal static int RequestedCollections;

    internal static bool BackgroundCollect(TimeSpan timeout)
    {
        Interlocked.Increment(ref RequestedCollections);
        lock (Gate)
        {
            _lowLatencyHolds++;
            ApplyLatencyModeLocked();
        }
        try
        {
            var index = GC.GetGCMemoryInfo(GCKind.Background).Index;
            // No compaction, and no LOH CompactOnce: that would ride along on the next blocking
            // gen2, which is exactly the pause this avoids.
            GcWatch.Asking("MemoryTrim.BackgroundCollect");
            GC.Collect(2, GCCollectionMode.Forced, blocking: false, compacting: false);
            var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
            while (GC.GetGCMemoryInfo(GCKind.Background).Index == index)
            {
                if (Environment.TickCount64 > deadline) return false;
                Thread.Sleep(20);
            }
            return true;
        }
        finally
        {
            lock (Gate)
            {
                _lowLatencyHolds--;
                ApplyLatencyModeLocked();
            }
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint minimum, nint maximum);
}
