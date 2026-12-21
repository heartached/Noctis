using System.Diagnostics;
using System.Runtime.InteropServices;
using Noctis.Models;
using LibVLCSharp.Shared;

namespace Noctis.Services;

/// <summary>
/// LibVLC-based implementation of IAudioPlayer.
/// Manages a single LibVLC instance and MediaPlayer for the application lifetime.
///
/// Threading rules:
///   - VLC fires EndReached/EncounteredError on its own internal thread.
///   - You MUST NOT call Play/Stop/Pause from inside those handlers (deadlock).
///   - All VLC state-changing calls go through ThreadPool to avoid blocking UI.
///   - A SemaphoreSlim serializes Play/Stop to prevent overlapping operations.
/// </summary>
public class VlcAudioPlayer : IAudioPlayer, IOpenFileHolder
{
    private const int SeekThrottleMs = 50;
    // A backward seek to the very start desyncs LibVLC's mmdevice/WASAPI output
    // clock on files with encoder-delay priming (start_time != 0), producing a
    // permanent "playback too late → flushing buffers" stutter that never
    // recovers. Seeks landing at/under this threshold are served by a clean
    // track restart instead of an in-place seek. See Seek() for details.
    private const long StartSeekRestartThresholdMs = 1000;
    // Writing _player.Time = Length makes VLC hit EOF and fire EndReached, which
    // advances/stops the track — so dragging the seek slider to the far right and
    // back would leave nothing playing. Hold every manual seek this far short of
    // the end so the track keeps playing and a drag-back resumes audio. Scaled
    // down for very short clips (see Seek()).
    private const long EndSeekGuardMs = 1000;
    // Brief volume fade-in after an in-place seek so the buffer-flush discontinuity
    // (audible as a click on every platform) is masked. This long, on the seek worker.
    private const int SeekFadeMs = 20;
    // Step size for FadePlayerVolumeFadeIn — fine enough that a 20ms seek fade still
    // gets several steps.
    private const int FadeInStepMs = 4;
    // Track-start fade-in on the native output (macOS/Linux) to mask the cold-device
    // clip — the first buffers are dropped while the audio device spins up.
    private const int TrackStartFadeMs = 40;
    // ── Volume application (default, non-OS-session path) ──
    // With the gapless engine (Windows, Linux) none of the ramp below runs: the level goes
    // straight to the engine's per-sample output stage (TryApplyLevelPerSample). The ramp
    // serves LibVLC's own outputs only: VLC's Windows session with the engine off, and the
    // player volume on macOS.
    // Raw per-pixel slider writes go to player.Volume, which --aout=mmdevice
    // applies via the Windows audio session (ISimpleAudioVolume). Each session
    // change is ramped by the OS over ~10-20ms; hammering it every few ms during
    // a drag interrupts that ramp repeatedly → audible static (confirmed in the
    // diag log: a continuous stream of "mmdevice: simple volume changed" during
    // the drag). The fix: never write raw per-pixel. A ramp worker instead slews
    // the applied volume toward the latest slider value in small, evenly-paced
    // steps — a smooth continuous gain that follows the drag in real time, the
    // same way the crossfade already applies stepped volume cleanly.
    //   NOCTIS_VOL_RAMP_TICK — ms between steps (default 4; the worker raises the
    //                          Windows timer resolution so this is honored)
    //   NOCTIS_VOL_RAMP_STEP — max step per tick, in 0.1% amplitude units (default 5)
    // The level is applied to the Windows session as a FLOAT (sub-percent
    // resolution, click-free) so high-volume steps stop being coarse; non-Windows
    // / COM failure falls back to LibVLC's integer 0–100 player volume.
    // _applyingVolume breaks a reentrance loop: setting _player.Volume can fire
    // MediaPlayer.VolumeChanged, which (if observed) re-enters the public Volume
    // setter — Interlocked.CompareExchange guards every direct write.
    //
    // Legacy A/B: NOCTIS_VOL_SETTLE>0 restores the old settle-debounce (applies
    // on release, not real-time) for comparison; default 0 uses the ramp.
    private readonly int _volumeSettleMs =
        int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_VOL_SETTLE"), out var vs) && vs >= 0
            ? vs : 0;
    // Tick interval and max step are tuned together to keep the amplitude slew
    // (step per tick) under the Windows session-volume crackle threshold. Driving
    // the OS session faster than ~600–900 per-mille/sec produces audible
    // static/zipper; 10 per-mille every 16ms (~625/sec) is the fastest rate that
    // stays click-free while still tracking the slider in real time. Verified by
    // ear: STEP 10 clean, 15 faint crackle, 20 heavy static. Don't lower the tick
    // or raise the step without re-testing — it reintroduces the crackle.
    private readonly int _volumeRampTickMs =
        int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_VOL_RAMP_TICK"), out var rt) && rt >= 1
            ? rt : 16;
    // Max step per tick in per-mille (0.1%) of the 0–1000 amplitude level scale.
    private readonly int _volumeRampMaxStep =
        int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_VOL_RAMP_STEP"), out var rs) && rs >= 1
            ? rs : 10;
    private const int VolumeDeadband = 1;
    private const int EndReachedGraceMs = 1200;
    private const int FadeStepMs = 35;
    private const int StandbyWarmupTimeoutMs = 650;
    private const int StandbyWarmupPollMs = 25;
    private const int DeferredCleanupDelayMs = 1000;
    // Gapless end-alignment: the handoff arrives ~0.5s before the outgoing input
    // ends (GaplessHandoffLeadSeconds); the pre-rolled standby is resumed only when
    // the outgoing is within UnpauseLead of its end (or has ended), so the seam is
    // neither a silence hole (resume too late) nor an overlap of both tracks on the
    // shared session (resume too early). The timeout caps the wait so a stalled
    // outgoing input can't wedge the handoff. Grace-deadline safety: EndReached
    // arms only when the outgoing actually ends, and the align loop exits within
    // one poll of that — so the armed window is at most unpause + standby warmup
    // (≤ StandbyWarmupTimeoutMs), well inside EndReachedGraceMs before the swap
    // clears it (see ResetEndReachedPending after the player swap).
    private const int GaplessEndAlignTimeoutMs = 800;
    private const int GaplessEndAlignPollMs = 10;
    private const int GaplessUnpauseLeadMs = 40;
    private const int PlayerVolumeReassertWindowMs = 2000;
    private const int PlayerVolumeReassertTickMs = 50;
    private const double DualFadeHeadroom = 0.88;
    // AutoMix no-silence handoff: the incoming track fades in from this fraction of the
    // user level (not silence), so there's no audible gap the moment the outgoing stops.
    private const double NoSilenceFadeInFloor = 0.35;
    // AutoMix overlap blend: while both tracks play, the shared session sits at this
    // fraction of the user level so their summed loudness (~+3 dB for two sources) stays
    // near the user's level instead of jumping. The incoming then rises back to full once
    // the outgoing stops. One shared control moves (no per-stream fade) → no thrash/stutter.
    private const double OverlapBlendLevel = 0.7;

    private readonly LibVLC _libVlc;
    private MediaPlayer _player;
    private MediaPlayer _standbyPlayer;

    // Where the user's volume goes instead of LibVLC's abrupt float_mixer gain. With the
    // gapless engine (Windows, Linux): the engine's own output stage
    // (GaplessSink.LevelControl), per sample and at once — every slider value is written
    // straight through, and the engine's Windows session stays at 100 %
    // (SessionVolumeReset). Engine off on Windows (LibVLC renders natively, no stage of
    // ours): VLC's OS audio session (_osSessionVolume), fed by the paced ramp below,
    // because big session steps crackle. When non-null, LibVLC's own volume is pinned at
    // 100 and only used as the transient fade layer for crossfades. Null on macOS / COM
    // failure → the LibVLC player-volume ramp. Set by WireGaplessEngine and
    // RebuildOutputModeLocked as the engine comes and goes.
    private volatile IOutputLevel? _sessionVolume;
    // Windows, LibVLC's own output only (see above); null elsewhere and on the WASAPI test path.
    private readonly WindowsSessionVolume? _osSessionVolume;

    // Experimental Windows-only per-sample-gain output (NOCTIS_WASAPI=1, off by
    // default). When non-null it OWNS volume — applied click-free at any drag
    // speed — LibVLC's audio is routed here via SetAudioCallbacks, LibVLC's own
    // volume is pinned at unity, and _sessionVolume is forced null. See
    // WasapiGainOutput for why the stepped gain paths can't be both instant and
    // silent. The callback delegates must be held for the player's lifetime or
    // the GC collects them and LibVLC calls into freed memory.
    private readonly WasapiGainOutput? _wasapiOut;

    // Windows: silent WASAPI render stream that keeps the audio engine and the
    // endpoint warm, so LibVLC's mmdevice output never opens its stream against
    // a cold device — the cold open desyncs the output clock into the permanent
    // "playback too late → flushing buffers" stutter on the FIRST play after
    // launch (confirmed by reporter: keeping any other audio app open fully
    // suppresses it). macOS/Linux use VlcSilenceKeepAlive instead (default-on only
    // in the Linux AppImage, opt-in elsewhere); null on NOCTIS_KEEPALIVE=0 / init
    // failure, or when that one isn't enabled.
    // See WasapiSilenceKeepAlive / VlcSilenceKeepAlive for the idle-park design.
    private readonly IAudioKeepAlive? _keepAlive;
    private MediaPlayer.LibVLCAudioPlayCb? _audioPlayCb;
    private MediaPlayer.LibVLCAudioPauseCb? _audioPauseCb;
    private MediaPlayer.LibVLCAudioResumeCb? _audioResumeCb;
    private MediaPlayer.LibVLCAudioFlushCb? _audioFlushCb;
    private MediaPlayer.LibVLCAudioDrainCb? _audioDrainCb;

    // ── True-gapless splice engine (NOCTIS_GAPLESS_ENGINE=1, Windows) ──
    // VLC 3 cannot do gapless: every input tears down and recreates its aout
    // stream, and two players can never be sample-aligned (independent clocks,
    // no latency feedback) — measured: a fully pre-rolled, end-aligned dual-
    // player handoff still gaps, because resume must decode the first frame
    // and cold-open a brand-new WASAPI stream. The engine instead has BOTH
    // players deliver S16N via amem into per-track segments spliced back-to-
    // back in ONE persistent shared-mode stream (GaplessSink) — the boundary
    // is crossed inside a single render read, zero inserted samples. Callbacks
    // are per-player closures (sender discrimination: the staging player's
    // transport events must never drive the shared stream) and are rooted in
    // these arrays for the players' lifetime (LibVLCSharp does not root them).
    // Slot = index into _enginePlayers, FIXED to the player objects while the
    // _player/_standbyPlayer roles swap around them.
    private bool _gaplessEngine;
    private GaplessSink? _gaplessSink;
    // --demux=avformat is in force: LibVLC then zeroes a LAME-tagged MP3's first ~27 ms
    // and keeps its encoder padding, so such files open on the native MP3 demuxer
    // instead (see ApplyMp3Demux).
    private readonly bool _avformatDemux;
    // Media opened on the native MP3 demuxer, whose in-place seeks lose the gapless end
    // trim (and land seconds off on VBR); Seek() reopens them at the position instead
    // (see ApplyMp3Demux).
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Media, object> _seekReopensMedia = new();
    private readonly MediaPlayer[] _enginePlayers = new MediaPlayer[2];
    private readonly GaplessTrackSegment?[] _engineSegments = new GaplessTrackSegment?[2];
    // ReplayGain attenuation renders per segment on the engine (EngineSegmentGain):
    // each slot's newest segment with the input it carries, and that input's tags
    // once read.
    private readonly Tuple<GaplessTrackSegment, string>?[] _engineRgInput = new Tuple<GaplessTrackSegment, string>?[2];
    private readonly Tuple<string, double?, double?>?[] _engineRgTags = new Tuple<string, double?, double?>?[2];
    private readonly long[] _enginePendingBaseMs = new long[2];
    // Diagnostics: expected pts of the next amem block per slot (µs); 0 = head
    // block pending. A jump between consecutive blocks means VLC dropped audio
    // upstream and the hole is butt-spliced into the ring.
    private readonly long[] _engineExpectedPts = new long[2];
    // Exact seek landing on fixed-block FLAC (see EngineSeekTrimFrames): per slot, the input's
    // block size (0 = not such a file) and the position its next head block must start at
    // (-1 = nothing to trim).
    private readonly int[] _engineSeekBlockFrames = new int[2];
    private readonly long[] _engineHeadCutBaseMs = { -1, -1 };
    // The same in Exclusive Mode (see ExclusiveSeekTrim), and whether LibVLC converts the playing
    // track's rate for the exclusive sink (set per track by PrepareExclusiveOutputFor).
    private readonly ExclusiveSeekTrim _exclusiveSeekTrim = new();
    private volatile bool _exclusiveRateConverted;
    // Per slot: the upmix matrix spreading a stereo input on a multichannel engine (decoder
    // thread only), rebuilt when the segment or Settings → Upmix changes.
    private readonly (GaplessTrackSegment? Seg, UpmixMode Mode, UpmixSampleProvider.Spreader? Spreader)[] _engineSpread =
        new (GaplessTrackSegment?, UpmixMode, UpmixSampleProvider.Spreader?)[2];
    private long _enginePtsGapCount;   // every PtsGap this session (the log line is rate-limited)
    private long _lastPtsGapLogTick;   // Environment.TickCount64 of the last PtsGap line
    // VLC clock date (µs) of the slot's pause callback; 0 = not paused. A pause moves
    // VLC's input clock on by its length, so blocks after the resume are stamped that
    // much later — not a hole (EngineResume carries the expected pts across it).
    private readonly long[] _enginePauseDate = new long[2];

    // Adaptive input read-ahead (NoteInputGap / ApplyReadAhead). For a local file VLC
    // keeps only file-caching worth of audio decoded ahead of its clock — the demuxer
    // sleeps once it is that far in front — so a disk stall longer than the window
    // empties the sink however deep the ring is, and everything read late is dropped
    // ("buffer too late", ES_OUT_SET_PCR "called too late"). Field log 2026-09-23: a
    // hard-disk library under heavy I/O from other processes stalled 3.6–8 s and the
    // 1 s window lost the audio. Once such a stall is seen, media opened for the rest of
    // the session read further ahead (EQ changes are heard that much later — the cost of
    // the margin, paid only by sessions that needed it). Written on libvlc's aout thread,
    // read on the play path.
    private int _baseCachingMs = DefaultCachingMs;
    private int _adaptiveCachingMs = DefaultCachingMs;
    internal const int DefaultCachingMs = 1000;
    internal const int MaxReadAheadMs = 8000;         // GaplessTrackSegment rings hold 15 s
    internal const int MinStallForReadAheadMs = 1000; // below the window itself: ordinary jitter
    internal const int IgnoreStallAboveMs = 30_000;   // the whole process stopped (sleep), not the disk
    private FileStream? _engineInTap; // NOCTIS_ENGINE_TAP input-side capture (raw s16le)
    private readonly object _engineInTapLock = new();
    private int _engineInTapSinceFlush;
    private readonly MediaPlayer.LibVLCAudioPlayCb?[] _enginePlayCbs = new MediaPlayer.LibVLCAudioPlayCb?[2];
    private readonly MediaPlayer.LibVLCAudioPauseCb?[] _enginePauseCbs = new MediaPlayer.LibVLCAudioPauseCb?[2];
    private readonly MediaPlayer.LibVLCAudioResumeCb?[] _engineResumeCbs = new MediaPlayer.LibVLCAudioResumeCb?[2];
    private readonly MediaPlayer.LibVLCAudioFlushCb?[] _engineFlushCbs = new MediaPlayer.LibVLCAudioFlushCb?[2];
    private readonly MediaPlayer.LibVLCAudioDrainCb?[] _engineDrainCbs = new MediaPlayer.LibVLCAudioDrainCb?[2];
    private readonly MediaPlayer.LibVLCAudioSetupCb?[] _engineSetupCbs = new MediaPlayer.LibVLCAudioSetupCb?[2];
    private readonly MediaPlayer.LibVLCAudioCleanupCb?[] _engineCleanupCbs = new MediaPlayer.LibVLCAudioCleanupCb?[2];
    // Per slot: the head/tail trims of the slot's input at a given rate (encoder priming and
    // padding), re-applied when the input turns out to deliver at another rate than expected.
    private readonly Func<int, (int Lead, int Tail)>?[] _engineTrimsAt = new Func<int, (int Lead, int Tail)>?[2];
    private string? _engineStagedPath;

    /// <summary>
    /// The engine takes each input at the file's own rate and converts it itself (see
    /// GaplessRateStage): the players' audio format is set per input by EngineSetupFormat and
    /// they run VLC's "ugly" resampler, a pass-through at equal rates. False = the old path
    /// (VLC's speex converts every input to the engine rate), when libvlccore's variables
    /// could not be reached or NOCTIS_ENGINE_VLC_RESAMPLE=1 asks for it.
    /// </summary>
    private bool _engineNativeRate;

    // Settings-driven WASAPI exclusive output (Windows). When enabled, LibVLC's
    // decoded PCM is routed via the audio callbacks to an exclusive-mode sink
    // opened at the SOURCE sample rate (see PrepareExclusiveOutputFor). Like the
    // experimental _wasapiOut path this is single-stream: crossfade and
    // standby-prepare are gated off while enabled. The sink is created lazily
    // per track before Play and reused across tracks with the same rate; an
    // exclusive open failure falls back to a shared-mode sink + OutputModeChanged.
    private volatile bool _exclusiveModeEnabled;
    private volatile WasapiGainOutput? _exclusiveOut;
    private readonly object _exclusiveSinkLock = new();
    // Settings → Output → Output Device (Windows): the MMDevice endpoint id every
    // output path plays to — the exclusive sink, its shared fallback, the gapless
    // engine, VLC's own mmdevice aout, the keep-warm stream and the session-volume
    // resolver. Null = follow the Windows default. Set at construction from
    // OutputDeviceAtLaunch; changed at runtime via SetOutputDevice.
    private volatile string? _outputDeviceId;
    // Output mode the players are currently WIRED for (set by
    // RebuildOutputModeLocked). Lets queued SetExclusiveMode workers coalesce:
    // each executes against the latest desired mode and no-ops when the players
    // already match, so toggle spam collapses to the net transition instead of
    // replaying every flip as a full teardown/rebuild.
    private volatile bool _outputModeExclusiveBuilt;
    // Resume target of the most recent output-mode rebuild. Consulted only by a
    // back-to-back rebuild that lands while the previous rebuild's input is
    // still opening (IsPlaying false, Time 0), so the track resumes at the
    // position the user actually heard instead of restarting at 0:00.
    private long _rebuildResumeMs;
    private long _rebuildResumeTicks;

    private Media? _currentMedia;
    private Media? _standbyMedia;
    private string? _standbyPath;
    private long _standbyStartPositionMs = -1;
    private long _standbyPreparedTicksUtc;
    // Bumped each time PrepareNext stages a track on the standby player, so a deferred
    // cleanup can tell that the player it was queued for has been re-staged since.
    private long _standbyPrepareGeneration;
    private bool _standbyPrepared;
    // volatile: Dispose writes this from the UI thread while the volume-ramp worker, the
    // EQ queue, both fade loops and the seek worker read it in spin loops with no barrier.
    // The other shutdown flags in this class (_positionTickActive, _seekWorkerActive) are
    // already volatile; this one was the outlier.
    private volatile bool _disposed;

    // ── VLC internal-log diagnostics (gated by env NOCTIS_VLC_LOG=1) ──
    // Off by default and zero-cost. When enabled, LibVLC's OWN log (decoder,
    // audio-output / mmdevice underrun warnings, seek/flush messages) is
    // written to a file alongside our Playback markers, so the exact failure
    // at a stutter moment can be read directly instead of guessed at. Pure
    // instrumentation — it does not alter the playback path.
    // The file is written by one background thread (VlcDiagLineWriter): callers include
    // LibVLC's decoder/input threads (every VLC log line, SegHead/PtsGap from the amem
    // callback) and every Playback DebugLogger entry, and an AutoFlush write there blocked
    // for up to 2.7 s on a busy disk (lead, 11-29). Lines are stamped when they are logged.
    private VlcDiagLineWriter? _vlcDiagWriter;
    private long _vlcDiagStartTicks;

    // ── Dev-mode VLC log bridge (Settings → Developer Mode session log) ──
    // Mirrors LibVLC Warning/Error lines into DebugLog so in-app "Copy Logs"
    // captures audio-engine complaints without the NOCTIS_VLC_LOG env var.
    // The VLC log callback is subscribed only while Developer Mode is on.
    private bool _devBridgeAttached;
    private readonly object _devBridgeLock = new();
    // Per-shape rate limit for the bridged lines (see VlcLogCollapser).
    private readonly VlcLogCollapser _devBridgeCollapser = new();

    // Pre-error context ring. Whatever levels VLC emits land here in memory (no I/O)
    // and the last DevBridgeRingSize are flushed to the session log when an Error
    // arrives, recovering two things the plain bridge throws away: sub-second ordering
    // (the session log stamps only to the second, so a dropout cluster arrives
    // unordered) and the un-collapsed run of warnings before the error, which is what
    // separates a one-off from a spiral. NOTE: at the default verbosity VLC emits only
    // warnings and errors to the callback, so the Debug-level mmdevice underrun /
    // demux-timing chatter that would settle input-vs-output starvation still needs
    // NOCTIS_VLC_LOG=1 (which adds --verbose=2 at construction).
    private const int DevBridgeRingSize = 40;
    private const int DevBridgeContextCooldownSec = 60;
    private readonly string?[] _devBridgeRing = new string?[DevBridgeRingSize];
    private int _devBridgeRingNext;
    private long _devBridgeLastContextTicks;

    // ── Decoder wedge watch (always on; see DecoderWedgeDetector) ──
    // Only Error lines reach the handler at the default verbosity, so it costs nothing
    // while playback is healthy.
    private readonly object _decoderWedgeLock = new();
    private readonly DecoderWedgeDetector _decoderWedge = new();
    private string? _decoderWedgePath;
    private int _decoderWedgeAttempts;
    private long _decoderWedgeLastMs;
    // Files that wedged mpg123: opened on FFmpeg's MP3 decoder from then on (this session and
    // the next ones), which resyncs over damaged data instead of failing every frame after it.
    private readonly Mp3DecoderFallbackList _avcodecMp3Paths = new(DecoderFallbackListPathAtLaunch);
    // Files the forced avformat demuxer could not open on its own guess and the second open
    // could (see OpenWithoutForcedDemux), with the rung that opened them (SecondOpenAsMp3 or
    // SecondOpenOwnDemuxers): every later open of them this session goes straight there.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _demuxLiftedPaths = new(StringComparer.OrdinalIgnoreCase);
    private int _demuxDiagnosticsLeft = MaxDemuxDiagnostics;
    // The wedge's audible edges (Discord 11-03, a "crunch" at the damaged spot): the last
    // frame mpg123 decoded before failing comes from the damaged bytes, and the ring ran dry
    // on it mid-waveform. That frame is cut (one MP3 frame is 26 ms) and the audio before it
    // faded out; the reopened input starts with a fade-in instead of at full level.
    private const int DecoderDamageDropMs = 30;
    private const int DecoderDamageFadeMs = 20;
    private const int DecoderRecoveryFadeInMs = 20;
    // The zeros mpg123 writes for frames it cannot decode before it stops are cut too, so the
    // fade lands on the audio (up to this much; a run of real silence is no loss either).
    private const int DecoderDamageSilenceMs = 500;
    // A healthy decoder lands a block every few tens of ms (or waits on a full ring); one
    // that wrote nothing for this long while the errors came is the one that hit the damage.
    private const int DecoderWedgeWriterIdleMs = 200;
    // How often the watcher looks again for the stuck writer while the storm lasts.
    private const int DecoderDamagePollMs = 40;
    private string? _decoderRecoveryOpenPath;
    // The switch off the damaged input keeps what its ring still holds playing and queues the
    // reopened input behind it, instead of clearing the engine and opening cold (Discord,
    // Tangent, 11-05 on 1.6.7: "Gapless.ColdFallback" and an underrun of up to a second at
    // the damage). Set right before the reopen's Play(); PlayInternal takes it.
    private GaplessTrackSegment? _engineWarmReopenSegment;
    // Damaged runs found ahead of time in long MP3s (see Mp3FrameScan.FindDamage), by path,
    // with the file's size and write time when scanned. The play callback ends the input just
    // before one and the file reopens on FFmpeg's decoder just past it, before mpg123 ever
    // reaches the damage (see EngineCutBeforeDamage).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Bytes, long Ticks, Mp3FrameScan.Damage[] Runs)> _mp3Damage =
        new(StringComparer.FromComparison(Helpers.PathComparison.Comparison));
    // Set (by path) when the play callback ended the input before known damage, until the
    // reopened input begins: the old input's mpg123 may still run into the damage meanwhile,
    // and its error storm is not a wedge to recover from (harness 11-06: it was taken for one,
    // with no position, and the file restarted from 0:00).
    private string? _damageAheadReopenPath;
    // Junk inside the audio of MP3s too large to walk before the first sound
    // (JunkInsideAudioScanMaxBytes), found while they play: by path, with the file's size and
    // write time. Later opens serve the file without it; an input already open on the whole
    // file ends just before it and reopens past it (see EngineBeginSegment and ScanMp3Damage).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Bytes, long Ticks, Mp3Head Head)> _mp3Junk =
        new(StringComparer.FromComparison(Helpers.PathComparison.Comparison));
    // After a storm, act only once the audible position stands still while the errors keep
    // coming: the line names no player (the standby one may be preparing a file), and the
    // engine ring still plays out what was decoded before the damage. Harness: ~4 s of
    // buffered audio after the first error; a check after a fixed 600 ms saw it advancing.
    private const int DecoderWedgePollMs = 250;
    private const int DecoderWedgeWatchMs = 10_000;
    private long _decoderWedgeLastLineMs;
    private int _decoderWedgeWatching;

    // Serializes Play/Stop operations so rapid track switching
    // (e.g. spamming Next) doesn't overlap Stop+Play calls.
    private readonly SemaphoreSlim _playbackLock = new(1, 1);

    // Timer for polling position (100ms → 10Hz for smooth seek bar updates).
    // More reliable than VLC's PositionChanged event, which fires
    // inconsistently on some codecs (M4A/ALAC in particular).
    private readonly System.Timers.Timer _positionTimer;

    // Coalesce rapid seek requests so VLC isn't hammered by timeline scrubbing.
    private readonly object _seekGate = new();
    private long _latestSeekMs = -1;
    private int _seekWorkerActive;
    private long _lastAppliedSeekTicksUtc;

    // Volume write state.
    //   _applyingVolume:        0 = idle, 1 = a write is currently in progress.
    //                           Used by SetPlayerVolumeGuarded to skip reentrant writes
    //                           triggered by MediaPlayer.VolumeChanged → ViewModel → setter.
    //   _pendingVolumeTarget:   the most-recent target requested while throttled
    //                           (-1 = none pending).
    //   _volumeTrailingCts:     cancellation for the scheduled trailing write.
    //   _lastWrittenVolume:     deadband baseline (last value handed to the player).
    private int _applyingVolume;
    private volatile int _pendingVolumeTarget = -1;
    private int _lastWrittenVolume = -1;
    private CancellationTokenSource? _volumeTrailingCts;
    private readonly object _volumeWriteLock = new();
    private long _lastDualFadeTickMs;
    private int _slowDualFadeTicks;

    // Volume ramp engine (see NOCTIS_VOL_RAMP_*). Works in per-mille amplitude
    // units (0–1000 = level 0.0–1.0). _rampTargetMilli is the latest slider value;
    // a single worker eases _rampCurrentMilli toward it, applying each step as a
    // float session level (or integer player volume on the fallback path). -1 =
    // uninitialized: the first value snaps (no startup glide). Accessed only via
    // Volatile.Read/Write (not the `volatile` keyword, which warns on ref pass).
    private int _rampTargetMilli = -1;
    private int _rampCurrentMilli = -1;
    private int _rampWorkerActive;

    // EndReached can fire before the final output buffer is fully audible.
    // Keep lyrics/UI alive briefly, then raise TrackEnded once the grace window passes.
    private long _endReachedDeadlineTicksUtc;
    private long _endReachedSessionId;
    // Engine, per slot: VLC reported this slot's current input ended (EndReached, in either
    // role), so the drained check can tell an expected end from one VLC never announced.
    private readonly bool[] _engineEndAnnounced = new bool[2];
    // The session a VLC error was already reported for (OnError or the end check).
    private long _inputErrorReportedSession = -1;

    // VLC's _player.Length can return 0 after EndReached (media considered "finished").
    // Store the last known good value so end-of-track position updates always reach
    // the true duration — otherwise lyrics/UI stop updating early.
    private long _lastKnownLengthMs;

    // Counted lengths of VBR MP3s with no Xing/VBRI header, by path (0 = not such a file).
    // VLC's length for one is a bitrate guess (a 65-minute file read as 62:27), and every
    // seek is clamped to it, so the last minutes were out of reach (see CurrentLengthMs).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long FileBytes, long LengthMs)> _countedMp3Lengths =
        new(StringComparer.OrdinalIgnoreCase);

    // Track paused state ourselves because VLC's MediaPlayer
    // does not expose a reliable IsPaused property.
    private volatile bool _isPaused;

    // Seek() restarts the track for near-start seeks (see StartSeekRestartThresholdMs).
    // When that restart happens while paused, the new input must open paused too —
    // otherwise dragging the slider to the beginning while paused starts playback.
    private volatile bool _restartPausedRequest;

    // A file-release reopen (Release) opens the input at the heard position with
    // :start-time; on LibVLC's own output the clock reads 0 until the input is there,
    // which the timeline would show as a jump to 0:00 and back. Ticks of that session
    // below the position are held back until the deadline (ticks, UTC).
    private long _reopenFloorSession = -1;
    private long _reopenFloorMs;
    private long _reopenFloorUntilTicks;

    private long _playbackSessionId;
    private long _lastPlayStartTicksUtc;

    // Equalizer state. The UI-facing parametric EQ is mapped onto LibVLC's
    // 10-band graphic equalizer upstream (see ParametricEqMath); this class
    // only ever receives the resolved 10 amp values + preamp.
    private readonly object _equalizerLock = new();
    private Equalizer? _equalizer;
    private bool _advancedEqEnabled;
    private float[] _advancedEqBands = new float[10];
    private float _advancedEqPreamp;
    private long _advancedEqRequestVersion;
    private long _advancedEqAppliedVersion;
    private int _advancedEqApplyQueued;

    // Normalization state
    private bool _normalizationEnabled;

    // Crossfade state
    /// <summary>Whether Song Transitions is switched on in Settings. Configuration only.</summary>
    private bool _crossfadeEnabled;

    /// <summary>
    /// True only while a transition fade is actually ramping the volume. The volume
    /// setters park on this so a user slider move can't fight the ramp.
    ///
    /// This used to be <see cref="_crossfadeEnabled"/>, which conflated "the feature is
    /// configured" with "a fade is running": ApplyAudioSettings arms _crossfadeEnabled
    /// from ~9 settings handlers, so simply switching Song Transitions on while a track
    /// was loaded latched the guard true and every subsequent volume write was silently
    /// swallowed until the next PlayInternal — the slider moved and nothing happened.
    /// </summary>
    private volatile bool _transitionInFlight;
    private int _crossfadeDurationMs = 6000;
    private AutoMixFadeCurve _crossfadeFadeCurve = AutoMixFadeCurve.SmoothEase;
    // When false (AutoMix's no-silence handoff), the outgoing track is NOT faded out
    // early — it plays until the caller triggers the handoff near its end, then a short
    // click-safe dip hands straight to the incoming, which fades in. Eliminates the
    // mid-transition dead air of the fade-out → fade-in sequence.
    private volatile bool _crossfadeFadeOut = true;
    // When true (AutoMix), both tracks play simultaneously through the crossover (overlap
    // blend) instead of one-at-a-time. The shared session level dips through the blend and
    // rises on the incoming. Session path only.
    private volatile bool _crossfadeOverlap;

    // Gapless state: with a prepared standby and no crossfade, track changes
    // hand off to the standby player instantly at full volume.
    private volatile bool _gaplessEnabled = true;

    // Pending seek — applied inside PlayInternal after _player.Play() to avoid race
    private long _pendingSeekMs = -1;
    private long _playRequestGeneration; // see Play(): a superseded queued Play() is skipped
    private long _lastSeekRestartTick = long.MinValue / 2; // see Seek(): a burst after a restart restarts too
    private const int SeekBurstRestartMs = 400;

    // Skip cancellation — cancelled when a new Play() is requested so any
    // in-progress fade or parse aborts immediately for instant track switching.
    private CancellationTokenSource _skipCts = new();

    // Open cancellation — PlayInternal's header parse waits on this, and only a newer
    // Play(), Stop() or Dispose cancels it. Pause, Seek and CancelPreparedNext (every
    // queue edit) cancel _skipCts; while the parse waited on that, one of them landing
    // mid-open aborted the new track after the session bump but before the old one was
    // stopped: the old song played on under the new title (silence on the engine).
    private CancellationTokenSource _openCts = new();

    public event EventHandler? TrackEnded;
    public event EventHandler<TimeSpan>? PositionChanged;
    public event EventHandler<string>? PlaybackError;
    public event EventHandler<TimeSpan>? DurationResolved;
    public event EventHandler<string>? OutputModeChanged;

    public VlcAudioPlayer()
    {
        // Bind the Core Audio MMDeviceEnumerator CLSID to NAudio's coclass FIRST,
        // before the session-volume / keep-alive / WASAPI paths activate it. NAudio
        // (WasapiGainOutput, exclusive + per-sample output) requires its own coclass
        // cast to succeed; if anything else binds the CLSID first, NAudio's sinks
        // throw and LibVLC ends up with no audio output at all. See CoreAudioComInterop.
        if (OperatingSystem.IsWindows())
            CoreAudioComInterop.EnsureInitialized();

        try
        {
            // On macOS the VideoLAN.LibVLC.Mac NuGet has shifting layouts between
            // versions, so point the loader at the libvlc the .app bundles (or,
            // for unbundled runs, an installed VLC.app / Homebrew) directly so
            // playback works regardless of any package restore. libvlc also needs to find
            // its plugins folder, which it cannot locate on its own when loaded
            // from outside an .app bundle — set VLC_PLUGIN_PATH explicitly.
            var macLibPath = TryFindMacLibVlcPath();
            if (macLibPath != null)
            {
                // Plugins live beside the dylibs (homebrew-style lib/plugins) or as
                // a sibling of lib/ (VLC.app and our bundled Contents/MacOS/libvlc
                // layout both use MacOS/{lib,plugins}) — probe both shapes.
                var pluginsPath = Path.Combine(macLibPath, "plugins");
                if (!Directory.Exists(pluginsPath))
                    pluginsPath = Path.GetFullPath(Path.Combine(macLibPath, "..", "plugins"));
                if (Directory.Exists(pluginsPath) && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("VLC_PLUGIN_PATH")))
                {
                    // libvlc reads VLC_PLUGIN_PATH via libc getenv(), and on Unix
                    // .NET's Environment.SetEnvironmentVariable does not always
                    // reach the C `environ` array that getenv() consults. Call
                    // setenv() directly so libvlc actually sees the path.
                    SetUnixEnv("VLC_PLUGIN_PATH", pluginsPath);
                }
                Core.Initialize(macLibPath);
            }
            else
            {
                // Linux system libvlc: let the runtime-only package (libvlc.so.5)
                // load too, not just the -dev symlink default probing needs (P25).
                if (OperatingSystem.IsLinux())
                    RegisterLinuxLibVlcSonameFallback();
                Core.Initialize();
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException
                                   || ex is System.IO.FileNotFoundException
                                   || ex is VLCException)
        {
            // libvlc native library missing. Re-throw with a platform-tailored
            // message so users see what to install.
            throw new InvalidOperationException(BuildLibVlcMissingMessage(), ex);
        }

        // Audio-optimized flags for high-quality music playback:
        //   --audio-resampler=speex : Use Speex resampler (high quality, universally available)
        //   --speex-resampler-quality=10 : Maximum quality resampling (0=fast, 10=best)
        //   --no-video/spu        : skip video & subtitle pipelines entirely
        //   --no-audio-time-stretch: disable time-stretching that degrades quality
        //   --demux=avformat      : Force FFmpeg avformat demuxer for all audio files.
        //                           VLC's native MP3 demuxer performs a linear scan for
        //                           VBR MP3 files without a Xing/LAME seek index, causing
        //                           audible seek stutter on those tracks. FFmpeg reads the
        //                           Xing header and builds an O(1) seek table on open,
        //                           fixing per-song variation in seek quality. Also needed
        //                           for AAC/M4A Lossless seek smoothness.
        //                           NOT forced on Linux system-libvlc installs: distros
        //                           split VLC's plugins into packages (Arch ships avformat
        //                           only in the optional vlc-plugin-ffmpeg package), and
        //                           forcing a demux module that isn't installed makes EVERY
        //                           media open fail with "VLC is unable to open the MRL"
        //                           even though the file exists (issue #26). The AppImage
        //                           bundles the full plugin set and re-enables the flag via
        //                           NOCTIS_BUNDLED_VLC=1 (see ShouldForceAvformatDemux).
        //   --aout=mmdevice: WASAPI shared-mode output, VLC's modern Windows
        //   backend. Replaces the legacy --aout=directsound path, whose
        //   DirectSound emulation underran on high-latency endpoints
        //   (Bluetooth A2DP, some USB DACs) and produced the audible stutter
        //   reported in issues #1 and #3. mmdevice also auto-follows the
        //   Windows default-device change (e.g. plugging in headphones) and
        //   runs a smaller output buffer, so EQ slider moves take effect
        //   faster.
        //
        //   CAVEAT (verify by ear on real BT / USB-DAC hardware): mmdevice
        //   routes volume writes through ISimpleAudioVolume::SetMasterVolume,
        //   which historically fired a session-volume event producing an
        //   audible click/static on continuous slider drag — the reason an
        //   earlier build moved off WASAPI. If that artifact regresses,
        //   switch this back to --aout=directsound.
        //
        // NOTE on caching: VLC's 300ms default file-caching is fine for wired
        // output (near-zero endpoint latency) but too shallow for Bluetooth
        // A2DP. AirPods et al. add ~150-300ms of their own pipeline latency, so
        // a 300ms decode buffer runs dry between refills the moment any disk-read
        // jitter, GC pause, or track-change cost lands — mmdevice's WASAPI clock
        // then spirals into the permanent "playback too late -> flushing buffers"
        // stutter, dropping the first seconds of the track and stuttering
        // throughout. Reported as Bluetooth-only (wired is unaffected), which is
        // the signature of output-side starvation. The fix is to keep the
        // decoder further ahead so the output can't starve: deepen the input
        // caching to a Bluetooth-safe depth (VideoLAN's own BT recommendation).
        // This is purely a read-ahead margin — for local files VLC starts output
        // once primed rather than waiting out the whole window, so wired
        // track-start/seek and every other path are unchanged. --clock-jitter
        // stays at the 5000ms default; the seek-stutter fix remains
        // --demux=avformat (O(1) seek index, independent of caching).
        //   NOCTIS_CACHING overrides the depth in ms for A/B testing on real
        //   hardware (e.g. NOCTIS_CACHING=300 restores the old default).
        var cachingMs =
            int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_CACHING"), out var cm) && cm >= 0
                ? cm : DefaultCachingMs;
        _baseCachingMs = _adaptiveCachingMs = cachingMs;

        var vlcDiag = string.Equals(
            Environment.GetEnvironmentVariable("NOCTIS_VLC_LOG"), "1", StringComparison.Ordinal);

        var vlcArgs = new List<string>
        {
            "--no-video",
            "--no-osd",
            "--no-spu",
            "--input-repeat=0",
            "--no-audio-time-stretch",
            $"--file-caching={cachingMs}",
            $"--disc-caching={cachingMs}",
            $"--live-caching={cachingMs}",
            $"--network-caching={cachingMs}",
        };
        // See the --demux=avformat note above: only forced where the avformat
        // plugin is guaranteed to exist (Windows/macOS payloads bundle it; the
        // Linux AppImage's AppRun sets NOCTIS_BUNDLED_VLC=1). Plain Linux
        // system-libvlc installs keep VLC's native demuxers so a split plugin
        // set still plays.
        _avformatDemux = ShouldForceAvformatDemux(
            OperatingSystem.IsLinux(),
            Environment.GetEnvironmentVariable("NOCTIS_BUNDLED_VLC"));
        if (_avformatDemux)
            vlcArgs.Add("--demux=avformat");
        // See ShouldForceSpeexResampler: Linux needs it as much as Windows.
        if (ShouldForceSpeexResampler(OperatingSystem.IsWindows(), OperatingSystem.IsLinux()))
        {
            vlcArgs.Add("--audio-resampler=speex");
            vlcArgs.Add("--speex-resampler-quality=10");
        }
        // mmdevice is Windows-only.
        if (OperatingSystem.IsWindows())
        {
            // Settings → Output → Output Device: the endpoint VLC's own aout opens on.
            // An instance-level arg (inherited by every aout open) is the only reliable
            // way to pin it from launch; runtime changes ride SetOutputDevice instead.
            // Only a connected pin: VLC's mmdevice opens an unplugged endpoint by id
            // (GetDevice succeeds for it) and then fails to start instead of falling
            // back to the default.
            _outputDeviceId = NormalizeOutputDeviceId(OutputDeviceAtLaunch);
            if (_outputDeviceId != null && AudioOutputDeviceCatalog.Exists(_outputDeviceId))
                vlcArgs.Add($"--mmdevice-audio-device={_outputDeviceId}");
            // Diagnostic override: NOCTIS_AOUT lets us A/B the Windows audio
            // output module on real hardware without recompiling. On Bluetooth
            // (AirPods etc.) mmdevice's WASAPI clock can spiral into a permanent
            // "playback too late → flushing buffers" stutter; directsound /
            // waveout use different timing models. Defaults to mmdevice.
            var aoutOverride = Environment.GetEnvironmentVariable("NOCTIS_AOUT");
            var aout = NullWavePlayer.SilentMode ? "dummy"
                : string.IsNullOrWhiteSpace(aoutOverride) ? "mmdevice" : aoutOverride.Trim();
            vlcArgs.Add($"--aout={aout}");
        }
        else if (NullWavePlayer.SilentMode)
        {
            // NOCTIS_AOUT=dummy is also the silent test mode on macOS/Linux: no audio device at all.
            vlcArgs.Add("--aout=dummy");
        }

        // Verbose generation so LibVLC actually emits debug-level audio-output
        // (underrun / "playback too late" / flush) lines for the diag capture.
        if (vlcDiag)
            vlcArgs.Add("--verbose=2");

        HeadphoneSurroundActive = HeadphoneSurroundAtLaunch;
        if (StereoModeArg(HeadphoneSurroundActive) is { } stereoMode)
            vlcArgs.Add(stereoMode);
        // Multichannel output needs a multichannel output, Headphone surround a stereo one to
        // binauralize into: Headphone surround wins (it is the more specific choice, for headphones).
        MultichannelOutputActive = OperatingSystem.IsWindows() && MultichannelLayout.EnabledAtLaunch && !HeadphoneSurroundActive;
        DebugLogger.Info(DebugLogger.Category.Playback, "Audio.Setting",
            $"headphoneSurround={HeadphoneSurroundActive}, multichannel={MultichannelOutputActive} (saved {MultichannelLayout.EnabledAtLaunch})");

        // Diagnostic: append arbitrary space-separated LibVLC args so output
        // modules / clock / time-stretch settings can be A/B-tested on real
        // hardware without recompiling (e.g. "--audio-time-stretch" to test
        // whether tempo-stretch rides out Bluetooth clock drift instead of
        // dropping buffers). Appended last, so these override defaults above.
        var extraArgs = Environment.GetEnvironmentVariable("NOCTIS_VLC_EXTRA");
        if (!string.IsNullOrWhiteSpace(extraArgs))
        {
            foreach (var tok in extraArgs.Split(' ',
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                vlcArgs.Add(tok);
        }

        // libvlc's plugins cache: without it every bundled plugin DLL stays loaded (see
        // VlcPluginCache). Rebuilt by libvlc itself on the start that finds it missing/stale.
        var pluginsDir = VlcPluginCache.BundledPluginsDirectory();
        string? pluginsFingerprint = null;
        var pluginCacheStartedUtc = DateTime.UtcNow;
        if (pluginsDir != null)
        {
            try
            {
                pluginsFingerprint = VlcPluginCache.Fingerprint(pluginsDir);
                if (VlcPluginCache.NeedsRebuild(pluginsDir, pluginsFingerprint))
                    vlcArgs.Add(VlcPluginCache.ResetArg);
                else
                    pluginsFingerprint = null; // up to date: nothing to record afterwards
            }
            catch { pluginsFingerprint = null; }
        }

        _libVlc = new LibVLC(vlcArgs.ToArray());

        if (pluginsDir != null && pluginsFingerprint != null)
        {
            var built = VlcPluginCache.RecordBuilt(pluginsDir, pluginsFingerprint, pluginCacheStartedUtc);
            DebugLog.Write("Playback", $"libvlc plugins cache rebuilt: {(built ? "saved" : "not saved (folder not writable?)")}");
        }

        // Identify our audio session as "Noctis" in the Windows Volume Mixer
        // (and as the network user agent) instead of LibVLC's default
        // "VLC media player (LibVLC x.y.z)".
        try
        {
            _libVlc.SetUserAgent("Noctis", "Noctis");
            _libVlc.SetAppId("com.heartached.noctis", "1.0", "noctis");
        }
        catch { /* cosmetic only — never block playback on naming */ }

        try { _libVlc.Log += OnVlcLogForDecoderWedge; }
        catch { /* recovery is best-effort; never block playback on it */ }
        try { _libVlc.Log += OnVlcLogForResampler; }
        catch { /* unknown resampler: no delay correction off Windows */ }

        if (vlcDiag)
        {
            TryEnableVlcDiagnostics();
            // Self-document the effective audio config so the diag log proves
            // which build/settings produced the captured stutter (e.g. confirms
            // the deeper caching is actually live). Mirrored into the diag via
            // OnDebugEntryForDiag, which is now subscribed.
            DebugLogger.Info(DebugLogger.Category.Playback, "VLC.Config",
                $"args={string.Join(' ', vlcArgs)}");
        }

        // Dev-mode bridge: attach now if Developer Mode was already on at
        // startup, and follow later toggles for the player's lifetime.
        DebugLog.VlcBridgeChanged += OnVlcBridgeChanged;
        OnVlcBridgeChanged();

        _player = new MediaPlayer(_libVlc);
        _standbyPlayer = new MediaPlayer(_libVlc);
        ApplyOutputDeviceTo(_player);
        ApplyOutputDeviceTo(_standbyPlayer);

        // Experimental: route audio through a custom WASAPI sink that applies
        // volume as a per-sample interpolated gain (click-free at any drag speed).
        // SetAudioCallbacks disables LibVLC's own output, so EQ/ReplayGain — both
        // applied upstream of the callback — stay baked into the PCM we receive,
        // and LibVLC's volume is pinned at unity. Single stream only: crossfade
        // and standby-prepare are gated off on this path (see PlayInternal /
        // PrepareNext). On any failure we fall through to the OS-session path.
        WasapiGainOutput? wasapi = null;
        if (OperatingSystem.IsWindows() &&
            Environment.GetEnvironmentVariable("NOCTIS_WASAPI") == "1")
        {
            wasapi = WasapiGainOutput.TryCreate(_outputDeviceId, MultichannelOutputActive);
            if (wasapi != null)
            {
                _audioPlayCb = AudioPlay;
                _audioPauseCb = AudioPause;
                _audioResumeCb = AudioResume;
                _audioFlushCb = AudioFlush;
                _audioDrainCb = AudioDrain;
                try
                {
                    // Order matters: register the amem callbacks first, then pin the
                    // output rate/channels. VLC 3.x's amem ignores the format string
                    // and always delivers S16N — the sink's input chain matches.
                    _player.SetAudioCallbacks(_audioPlayCb, _audioPauseCb, _audioResumeCb, _audioFlushCb, _audioDrainCb);
                    _player.SetAudioFormat("S16N", (uint)wasapi.SampleRate, (uint)wasapi.Channels);
                    _callbackChannels = wasapi.Channels;
                    _player.Volume = 100;
                    WasapiGainOutput.Diag($"VlcAudioPlayer wired callbacks: S16N {wasapi.SampleRate}Hz {wasapi.Channels}ch");
                }
                catch (Exception ex)
                {
                    WasapiGainOutput.Diag($"VlcAudioPlayer wiring FAILED: {ex.GetType().Name}: {ex.Message}");
                    _callbackChannels = 0;
                    try { wasapi.Dispose(); } catch { }
                    wasapi = null;
                    // The delegate fields are deliberately NOT nulled here.
                    // SetAudioCallbacks has already handed libvlc the native thunks for
                    // this MediaPlayer, and LibVLCSharp does not root them (see the class
                    // comment above). Dropping our only references would make them
                    // collectable while libvlc still holds the function pointers, so the
                    // next amem callback would call freed memory. Dropping the sink is
                    // enough — AudioPlay no-ops when ActiveCallbackSink is null.
                }
            }
        }
        _wasapiOut = wasapi;
        ApplyMuteToOwner(); // the sink now owns mute; VLC must be unmuted behind it

        // With LibVLC's own output (the engine off), volume is driven through VLC's
        // Windows audio session as a FLOAT level via a fine click-free ramp (see the
        // NOCTIS_VOL_RAMP_* notes above); WireGaplessEngine below moves it into the
        // engine's output stage when the engine runs. When
        // active, LibVLC's own integer volume is pinned at 100 and used only as
        // the transient fade layer for crossfades. Null on non-Windows / COM
        // failure → fall back to the integer player-volume ramp.
        // NOCTIS_OSVOL=0 forces the integer fallback for A/B testing. Skipped
        // entirely when the WASAPI sink owns volume.
        _osSessionVolume = _wasapiOut != null || Environment.GetEnvironmentVariable("NOCTIS_OSVOL") == "0"
            ? null
            : WindowsSessionVolume.TryCreate();
        _sessionVolume = _osSessionVolume;
        if (_osSessionVolume != null)
        {
            _osSessionVolume.SetDevice(_outputDeviceId);
            try { _player.Volume = 100; } catch { }
            try { _standbyPlayer.Volume = 100; } catch { }
        }

        // Splice-engine wiring (dev-gated). Fixed format at the device mix
        // rate: VLC resamples upstream (as the Windows mixer would anyway), so
        // every segment arrives sink-format and the splice is pure
        // concatenation. Volume stays on the OS session — the sink's stream
        // lives in the same process session the existing machinery drives.
        // Default ON (Windows): an env-var opt-in dies silently when the app is
        // launched from Explorer (no terminal environment), which reads as "the
        // fix does nothing". NOCTIS_GAPLESS_ENGINE=0 is the escape hatch; sink
        // creation failure still falls back to the classic path automatically.
        // Linux too (GitHub #127): there the per-track LibVLC outputs opened a new
        // PulseAudio stream at every track change — a gap on every boundary and a
        // cut-off tail on Bluetooth. The sink renders into one pulse stream instead;
        // no pulse server (or libpulse-simple) falls back the same way.
        WireGaplessEngine();

        // Start the keep-alive immediately: construction happens at app launch,
        // which is exactly the window before the reported first-play stutter.
        // Windows uses a silent WASAPI stream; macOS/Linux use a silent looping
        // LibVLC player (see VlcSilenceKeepAlive) — both keep the device warm so
        // the first Play() / every transition opens against a running endpoint.
        // Silent test mode (NOCTIS_AOUT=dummy) opens no device, so it has nothing to warm.
        // The pause probe keeps the Linux loop running through a long pause, so
        // Resume() never uncorks against a suspended sink (GitHub #70).
        _keepAlive = NullWavePlayer.SilentMode ? null
            : OperatingSystem.IsWindows()
                ? WasapiSilenceKeepAlive.TryStart(_outputDeviceId)
                : VlcSilenceKeepAlive.TryStart(_libVlc, () => _isPaused);
        if (NullWavePlayer.SilentMode)
        {
            const string silentMode = "NOCTIS_AOUT=dummy: engine renders to a null output, VLC --aout=dummy, " +
                                      "keep-alive and WASAPI sinks off";
            DebugLogger.Warn(DebugLogger.Category.Playback, "Audio.SilentMode", silentMode);
            // Written to the session log directly too: this runs at launch, before the
            // settings turn Developer Mode (and with it the Playback mirror) on.
            DebugLog.Write("Playback", $"Warn: Audio.SilentMode | {silentMode}");
        }

        AttachPlayerEvents(_player);
        AttachPlayerEvents(_standbyPlayer);

        _positionTimer = new System.Timers.Timer(100);
        _positionTimer.Elapsed += OnPositionTimerElapsed;
        _positionTimer.AutoReset = true;
    }

    /// <summary>
    /// Opens the splice engine's sink and wires both players to it. At construction, and again
    /// when a rebuild returns to shared output (see RebuildOutputModeLocked): Exclusive Mode
    /// switched on and off once used to leave the engine off until the app restarted, and every
    /// track change after that went through the two-player handoff (loopback on the device:
    /// 90 and 122 ms of silence at the seams of one recording cut into three files).
    /// </summary>
    private void WireGaplessEngine()
    {
        _gaplessEngine = IsGaplessEnginePlatform(OperatingSystem.IsWindows(), OperatingSystem.IsLinux()) &&
                         _wasapiOut == null &&
                         Environment.GetEnvironmentVariable("NOCTIS_GAPLESS_ENGINE") != "0";
        if (!_gaplessEngine)
            return;
        _gaplessSink = GaplessSink.TryCreate(_outputDeviceId, MultichannelOutputActive);
        if (_gaplessSink == null)
        {
            _gaplessEngine = false;
            return;
        }
        _enginePlayers[0] = _player;
        _enginePlayers[1] = _standbyPlayer;
        // Per-slot state of the players (and the sink) this wiring replaces.
        _engineStagedPath = null;
        Interlocked.Exchange(ref _engineWarmReopenSegment, null);
        for (var slot = 0; slot < 2; slot++)
        {
            Volatile.Write(ref _engineSegments[slot], null);
            _engineRgInput[slot] = null;
            _engineRgTags[slot] = null;
            _enginePendingBaseMs[slot] = 0;
            _engineExpectedPts[slot] = 0;
            _engineSpread[slot] = default;
            _enginePauseDate[slot] = 0;
        }
        try
        {
            // Each player's own resampler choice (VlcObjectVars): "ugly" is a pass-through at
            // equal rates, so VLC adds no delay and holds nothing back at an input's end.
            _engineNativeRate = Environment.GetEnvironmentVariable("NOCTIS_ENGINE_VLC_RESAMPLE") != "1" &&
                                VlcObjectVars.TrySetString(_enginePlayers[0].NativeReference, "audio-resampler", PassThroughResampler) &&
                                VlcObjectVars.TrySetString(_enginePlayers[1].NativeReference, "audio-resampler", PassThroughResampler);
            if (!_engineNativeRate)
                VlcObjectVars.TrySetString(_enginePlayers[0].NativeReference, "audio-resampler", QualityResampler);
            for (var slot = 0; slot < 2; slot++)
            {
                var s = slot;
                // Kept across a re-wire: libvlc may still hold the thunks of the players the
                // rebuild replaced (their disposal is deferred), and a collected delegate
                // there is a call into freed memory.
                _enginePlayCbs[s] ??= (data, samples, count, pts) => EnginePlay(s, samples, count, pts);
                _enginePauseCbs[s] ??= (data, pts) => EnginePause(s, pts);
                _engineResumeCbs[s] ??= (data, pts) => EngineResume(s, pts);
                _engineFlushCbs[s] ??= (data, pts) => EngineFlush(s);
                _engineDrainCbs[s] ??= data => EngineDrain(s);
                _engineSetupCbs[s] ??= (ref IntPtr opaque, ref IntPtr format, ref uint rate, ref uint channels) =>
                    EngineSetupFormat(s, ref rate, ref channels);
                _engineCleanupCbs[s] ??= _ => { };
                _enginePlayers[s].SetAudioCallbacks(
                    _enginePlayCbs[s]!, _enginePauseCbs[s]!, _engineResumeCbs[s]!,
                    _engineFlushCbs[s]!, _engineDrainCbs[s]!);
                if (_engineNativeRate)
                    _enginePlayers[s].SetAudioFormatCallback(_engineSetupCbs[s]!, _engineCleanupCbs[s]!);
                else
                    _enginePlayers[s].SetAudioFormat("S16N", (uint)_gaplessSink.SampleRate, (uint)_gaplessSink.Channels);
                _enginePlayers[s].Volume = 100;
            }
            // The user's volume moves into the engine's output stage (all paths that drive
            // _sessionVolume — slider, fades, reasserts — now reach it), at the current level.
            _sessionVolume = _gaplessSink.LevelControl;
            ReapplySessionVolume();
            DebugLogger.Info(
                DebugLogger.Category.Playback,
                "GaplessEngine.Wired",
                $"rate={_gaplessSink.SampleRate}, channels={_gaplessSink.Channels}, inputRate={(_engineNativeRate ? "per track" : "engine")}");
            DebugLog.Write("Audio", _engineNativeRate
                ? "engine: inputs at their own rate, converted by the engine"
                : "engine: VLC converts inputs to the engine rate");
            // NOCTIS_ENGINE_TAP: also capture what VLC DELIVERS (pre-ring),
            // so render-side glitches can be attributed upstream vs ours.
            // Raw s16le at sink rate/channels — headerless survives kill.
            if (_engineInTap == null && !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NOCTIS_ENGINE_TAP")))
            {
                try
                {
                    _engineInTap = new FileStream(
                        Path.Combine(Path.GetTempPath(), "noctis-engine-in-tap.raw"),
                        FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16);
                }
                catch { /* diagnostic only */ }
            }
        }
        catch (Exception ex)
        {
            // Delegates deliberately NOT nulled (see the _audioPlayCb note):
            // libvlc may already hold thunks. Dropping the sink is enough —
            // EnginePlay no-ops when _gaplessSink is null.
            DebugLogger.Warn(DebugLogger.Category.Playback, "GaplessEngine.WireFailed", ex.Message);
            _sessionVolume = _osSessionVolume;
            try { _gaplessSink.Dispose(); } catch { }
            _gaplessSink = null;
            _gaplessEngine = false;
        }
    }

    // ── Properties ──────────────────────────────────────────────

    public PlaybackState State
    {
        get
        {
            if (_disposed) return PlaybackState.Stopped;
            if (_player.IsPlaying) return PlaybackState.Playing;
            if (_isPaused) return PlaybackState.Paused;
            return PlaybackState.Stopped;
        }
    }

    public TimeSpan Duration
    {
        get
        {
            if (_disposed) return TimeSpan.Zero;
            var len = CurrentLengthMs();
            if (_gaplessEngine)
            {
                // The ring knows more than VLC's length estimate (see EngineReportedLengthMs).
                var seg = Volatile.Read(ref _engineSegments[EngineSlotOf(_player)]);
                if (seg != null && !seg.Abandoned)
                {
                    var deliveredMs = seg.PositionMs + (long)seg.BufferedSamples * 1000 / (seg.SampleRate * seg.Channels);
                    len = EngineReportedLengthMs(len, seg.EndOfStream, deliveredMs);
                }
            }
            return len > 0 ? TimeSpan.FromMilliseconds(len) : TimeSpan.Zero;
        }
    }

    public TimeSpan Position
    {
        get
        {
            if (_disposed) return TimeSpan.Zero;
            var time = _player.Time;
            if (time <= 0) return TimeSpan.Zero;
            return TimeSpan.FromMilliseconds(time);
        }
    }

    /// <summary>
    /// Engine path: the reported position is the sink segment's consumed-frame count,
    /// i.e. how far WasapiOut has been FED — the output buffer's worth of audio is
    /// still ahead of the speaker. The legacy VLC path reports VLC's own clock,
    /// which already accounts for its output latency.
    /// </summary>
    public TimeSpan OutputLatency =>
        _gaplessEngine && _gaplessSink is { } sink
            ? TimeSpan.FromMilliseconds(sink.CurrentOutputLatencyMs)
            : TimeSpan.Zero;

    public long CurrentSessionId => Interlocked.Read(ref _playbackSessionId);

    // Store the user-facing volume (0–100) separately from VLC's internal volume,
    // because we apply a logarithmic curve to make low volumes audible.
    private int _userVolume = 75;
    private int _volumeAdjust;

    // User's mute intent, tracked separately from _player.Mute: on PulseAudio /
    // PipeWire the OS can restore a muted state onto a freshly created stream
    // (stream-restore entries are per-app, and older builds' keep-alive stream
    // recorded itself muted there), so _player.Mute can read true when the user
    // never muted. PlayInternal re-asserts this intent on every play.
    private bool _userMuted;

    // ── ReplayGain ──
    // Linear multiplier applied on top of the curved VLC volume so RG-aware
    // playback can attenuate or boost without changing the user's slider.
    // 1.0 = bypass. Updated by ApplyReplayGain().
    private double _replayGainScalar = 1.0;
    private string? _currentMediaPath;
    // Music video audio: the song file behind the clip in _currentMediaPath (null for a
    // plain play). Internal restarts keep it, and ApplyReplayGain borrows its tags.
    private string? _currentFallbackPath;
    private string _rgMode = "Off";
    private double _rgPreampDb = 0.0;

    public string? CurrentMediaPath => _currentMediaPath;

    public int Volume
    {
        get => _userVolume;
        set
        {
            if (_disposed) return;
            _userVolume = Math.Clamp(value, 0, 100);
            if (_transitionInFlight && _currentMedia != null)
                return;

            var target = ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100));
            target = ApplyReplayGainScalar(target);
            ScheduleVolumeWrite(target);
        }
    }

    public int VolumeAdjust
    {
        get => _volumeAdjust;
        set
        {
            _volumeAdjust = Math.Clamp(value, -100, 100);
            if (_transitionInFlight && _currentMedia != null)
                return;

            // Re-apply volume with the new adjustment
            var effective = Math.Clamp(_userVolume + _volumeAdjust, 0, 100);
            var target = ApplyVolumeCurve(effective);
            target = ApplyReplayGainScalar(target);
            ScheduleVolumeWrite(target);
        }
    }

    public long PendingSeekMs
    {
        get => _pendingSeekMs;
        set => _pendingSeekMs = value;
    }

    /// <summary>
    /// True while a guarded write to _player.Volume is in progress. Exposed so the
    /// ViewModel can ignore its own MediaPlayer.VolumeChanged echo and avoid the
    /// reentrance feedback loop (VLC → ViewModel → setter → VLC → …).
    /// </summary>
    public bool IsApplyingVolume => Volatile.Read(ref _applyingVolume) == 1;

    /// <summary>
    /// Applies the final volume to VLC immediately, bypassing the throttle.
    /// Call on drag-end / pointer-release so the exact target is applied. Clears
    /// any pending trailing write and resets the throttle deadline so subsequent
    /// drag motion isn't held up by the just-applied write's cooldown.
    /// </summary>
    public void CommitVolume()
    {
        if (_disposed) return;
        if (_transitionInFlight && _currentMedia != null)
            return;

        // WASAPI sink path: the sink already tracks the live target per-sample, so
        // a drag-release commit is just a final target set (no throttle to flush).
        if (ActiveCallbackSink is { } commitSink)
        {
            commitSink.SetGainTarget(WasapiGainLevel());
            return;
        }

        var target = ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100));
        target = ApplyReplayGainScalar(target);

        // Legacy A/B path (integer player volume only): flush exact final now.
        if (_sessionVolume == null && _volumeSettleMs > 0)
        {
            lock (_volumeWriteLock)
            {
                _volumeTrailingCts?.Cancel();
                _volumeTrailingCts?.Dispose();
                _volumeTrailingCts = null;
                _pendingVolumeTarget = -1;
                SetPlayerVolumeGuarded(_player, target);
                _lastWrittenVolume = target;
            }
            return;
        }

        // Drag released — set the exact final target; the ramp converges to it.
        if (TryApplyLevelPerSample(CurvedVolumeToLevelMilli(target))) return;
        Volatile.Write(ref _rampTargetMilli, CurvedVolumeToLevelMilli(target));
        EnsureVolumeRampWorker();
    }

    public bool IsMuted
    {
        // On a sink path LibVLC is deliberately left unmuted (see ApplyMuteToOwner), so
        // the user's intent is the truth there; the native path can read the player.
        get => !_disposed && (SinkOwnsMute ? _userMuted : _player.Mute);
        set
        {
            if (_disposed) return;
            _userMuted = value;
            ApplyMuteToOwner();
        }
    }

    /// <summary>True when a post-buffer stage — the gapless engine's gate or a WASAPI
    /// callback sink's gain — applies the user's mute, so LibVLC must stay unmuted.</summary>
    private bool SinkOwnsMute => ActiveCallbackSink != null || (_gaplessEngine && _gaplessSink != null);

    /// <summary>
    /// Routes the user's mute to whatever currently renders the audio. Discord "Mute
    /// button unresponsive on Windows" (2026-08-17): the gapless engine stages seconds of
    /// PCM ahead of the device, and LibVLC's mute is software gain applied BEFORE that
    /// ring, so it was heard ~2 s late — and unmute ~2 s late again, the ring being full
    /// of zeros by then. Post-buffer owners (engine gate, sink gain) mute within the
    /// device buffer instead, and on those paths VLC is kept unmuted so the ring never
    /// fills with silence. The native output path (macOS/Linux, or Windows with the
    /// engine off) still mutes the player itself. Idempotent — also called whenever the
    /// owner changes (sink opened/closed, engine disabled).
    /// </summary>
    private void ApplyMuteToOwner()
    {
        if (_disposed) return;
        var muted = _userMuted;
        var callbackSink = ActiveCallbackSink;
        var engineOwns = callbackSink == null && _gaplessEngine && _gaplessSink != null;

        if (_gaplessSink is { } engineSink)
            engineSink.IsMuted = muted && engineOwns;

        if (callbackSink != null || engineOwns)
        {
            callbackSink?.SetGainTarget(WasapiGainLevel()); // 0 while muted
            ClearVlcMute();
            return;
        }

        try
        {
            if (_player.Mute != muted) _player.Mute = muted;
            if (_standbyPrepared && _standbyPlayer.Mute != muted) _standbyPlayer.Mute = muted;
        }
        catch { /* player transitioning */ }
    }

    /// <summary>LibVLC must never software-mute on a sink path: its zeros would sit in the staged ring.</summary>
    private void ClearVlcMute()
    {
        try
        {
            if (_player.Mute) _player.Mute = false;
            if (_standbyPrepared && _standbyPlayer.Mute) _standbyPlayer.Mute = false;
        }
        catch { /* player transitioning */ }
    }

    /// <summary>
    /// Applies a perceptual curve so that low volume levels remain audible
    /// and the full range feels smooth and consistent.
    /// Uses x^0.5 (square root) — gentler than the old x^0.4 curve,
    /// producing smaller VLC jumps per slider unit and fewer audible
    /// discontinuities during drag.
    /// </summary>
    private static int ApplyVolumeCurve(int userVolume)
    {
        if (userVolume <= 0) return 0;
        if (userVolume >= 100) return 100;

        double normalized = userVolume / 100.0;
        double curved = Math.Pow(normalized, 0.5);
        return (int)Math.Round(curved * 100);
    }

    /// <summary>
    /// Wraps every write to a MediaPlayer.Volume with a one-shot Interlocked guard so
    /// the ViewModel's MediaPlayer.VolumeChanged callback can't reenter the public
    /// Volume setter and chain rapid writes. Concurrent reentrant calls fall through
    /// silently — the outer call is the one that actually writes. Returns false when
    /// the write was dropped by the guard.
    /// </summary>
    private bool SetPlayerVolumeGuarded(MediaPlayer player, int value)
    {
        var clamped = Math.Clamp(value, 0, 100);
        if (Interlocked.CompareExchange(ref _applyingVolume, 1, 0) != 0)
            return false; // reentrant write from VolumeChanged echo — drop it
        try { player.Volume = clamped; }
        catch { /* player disposed / transitioning */ }
        finally { Interlocked.Exchange(ref _applyingVolume, 0); }
        return true;
    }

    /// <summary>
    /// A volume write that must not be lost. The guard above drops concurrent
    /// writers silently — correct for VolumeChanged echoes, but the handoff writes
    /// that un-park a standby player from its parked volume 0 are contended at
    /// exactly that moment (ramp ticks, the metadata-save VolumeAdjust write), and
    /// a dropped un-park leaves the entire next track silent until a manual skip
    /// rebuilds the session. Waits out the other writer instead; a property write
    /// holds the guard for microseconds. Never called from a VolumeChanged frame,
    /// so it cannot wait on its own thread.
    /// </summary>
    private void SetPlayerVolumeInsistent(MediaPlayer player, int value)
    {
        for (var tries = 0; tries < 50; tries++)
        {
            if (SetPlayerVolumeGuarded(player, value)) return;
            Thread.Sleep(1);
        }
        DebugLogger.Warn(DebugLogger.Category.Playback, "Volume.GuardContended",
            $"insistent volume write still dropped after 50 retries; value={value}");
    }

    private void ScheduleVolumeWrite(int target)
    {
        target = Math.Clamp(target, 0, 100);
        if (_disposed) return;

        // WASAPI sink path: hand the target straight to the sink, which interpolates
        // the gain per-sample (click-free at any speed). No ramp worker needed.
        if (ActiveCallbackSink is { } sink)
        {
            sink.SetGainTarget(WasapiGainLevel());
            return;
        }

        // Legacy A/B path (integer player volume only): settle-debounce.
        if (_sessionVolume == null && _volumeSettleMs > 0)
        {
            ScheduleSettleDebounce(target);
            return;
        }

        // The engine's output stage slews each value per sample itself: no ramp.
        if (TryApplyLevelPerSample(CurvedVolumeToLevelMilli(target))) return;

        // Default: fine click-free ramp toward the latest target.
        Volatile.Write(ref _rampTargetMilli, CurvedVolumeToLevelMilli(target));
        EnsureVolumeRampWorker();
    }

    /// <summary>
    /// Writes <paramref name="milli"/> straight to a level that slews per sample (the engine's
    /// output stage), heard within that stage's ~15 ms slew plus the device buffer. The ramp
    /// state follows, so a worker still running from before the engine was wired converges at
    /// once and every fade starts from the true level. False when the level is the Windows
    /// session or LibVLC's player volume: those keep the paced ramp.
    /// </summary>
    private bool TryApplyLevelPerSample(int milli)
    {
        if (_sessionVolume is not { AppliesPerSample: true } stage) return false;
        milli = Math.Clamp(milli, 0, 1000);
        Volatile.Write(ref _rampTargetMilli, milli);
        stage.SetLevel(milli / 1000.0);
        Volatile.Write(ref _rampCurrentMilli, milli);
        return true;
    }

    // Legacy settle-debounce: never writes mid-drag; the value lands once the
    // slider holds still for _volumeSettleMs (or on release via CommitVolume).
    // Integer player-volume path only — kept for NOCTIS_VOL_SETTLE>0 A/B testing.
    private void ScheduleSettleDebounce(int target)
    {
        lock (_volumeWriteLock)
        {
            if (_disposed) return;

            // Deadband: skip if nothing changed from the last value handed to VLC.
            if (_lastWrittenVolume >= 0 && Math.Abs(target - _lastWrittenVolume) < VolumeDeadband)
            {
                _pendingVolumeTarget = target; // CommitVolume will still flush
                return;
            }

            _pendingVolumeTarget = target;
            _volumeTrailingCts?.Cancel();
            _volumeTrailingCts?.Dispose();
            var cts = new CancellationTokenSource();
            _volumeTrailingCts = cts;

            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(_volumeSettleMs, cts.Token).ConfigureAwait(false);
                }
                catch (TaskCanceledException) { return; }

                lock (_volumeWriteLock)
                {
                    if (_disposed || cts.IsCancellationRequested) return;
                    var pending = _pendingVolumeTarget;
                    if (pending < 0) return;
                    if (_lastWrittenVolume >= 0 && Math.Abs(pending - _lastWrittenVolume) < VolumeDeadband)
                        return;
                    _pendingVolumeTarget = -1;
                    SetPlayerVolumeGuarded(_player, pending);
                    _lastWrittenVolume = pending;
                }
            });
        }
    }

    /// <summary>
    /// Map a curved VLC volume (0–100) to the session amplitude level in per-mille
    /// (0–1000). mmdevice applies VLC's volume to the session cubically
    /// (amplitude = (vol/100)³), so reproducing that taper makes driving the
    /// session directly sound identical to the old player-volume path — just at
    /// float resolution. Stepping the ramp in this amplitude domain also gives
    /// uniform, click-free increments across the whole range.
    /// </summary>
    private static int CurvedVolumeToLevelMilli(int curvedVolume)
    {
        var amp = Math.Pow(Math.Clamp(curvedVolume, 0, 100) / 100.0, 3.0);
        return Math.Clamp((int)Math.Round(amp * 1000.0), 0, 1000);
    }

    // Inverse of the mmdevice cubic taper: the LibVLC player volume (0–100) whose open
    // sets the shared session to the given amplitude-milli (0–1000). Used to start the
    // overlap's incoming player matched to the current session so its open doesn't blip.
    private static int MilliToPlayerVolume(int milli) =>
        (int)Math.Round(Math.Cbrt(Math.Clamp(milli, 0, 1000) / 1000.0) * 100.0);

    /// <summary>
    /// Apply one ramp level (0–1000 per-mille amplitude). On Windows this is a
    /// float write to the OS audio session (sub-percent resolution, click-free);
    /// otherwise it falls back to LibVLC's integer 0–100 player volume (which
    /// mmdevice re-cubes), recovered via the inverse cube root.
    /// </summary>
    private void ApplyRampLevel(int milli)
    {
        milli = Math.Clamp(milli, 0, 1000);
        if (_sessionVolume != null)
        {
            if (!_sessionVolume.SetLevel(milli / 1000.0))
                NoteSessionWriteFailed(milli, "ramp");
        }
        else
        {
            var vol = (int)Math.Round(Math.Cbrt(milli / 1000.0) * 100.0);
            SetPlayerVolumeGuarded(_player, vol);
        }
    }

    private long _lastSessionWriteFailLogTick;

    /// <summary>
    /// Rate-limited (1/s) trace of a session-level write that did not land while audio
    /// plays: the "volume slider does nothing" case. Idle failures stay quiet: no session
    /// exists until an output opens, and the track-start reassert applies the level then.
    /// </summary>
    private void NoteSessionWriteFailed(int milli, string origin)
    {
        if (!DebugLogger.IsEnabled) return;
        var now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastSessionWriteFailLogTick) < 1000 || !_player.IsPlaying) return;
        Volatile.Write(ref _lastSessionWriteFailLogTick, now);
        DebugLogger.Warn(DebugLogger.Category.Playback, "Volume.SessionWriteFailed",
            $"origin={origin}, milli={milli}, heldActive={_sessionVolume?.HoldsActiveSession}");
    }

    /// <summary>
    /// Drives the click-free real-time volume ramp. A single worker eases
    /// _rampCurrentMilli toward the latest slider value (_rampTargetMilli),
    /// applying each step via <see cref="ApplyRampLevel"/>. Steps are proportional
    /// (fast on big jumps) but capped at _volumeRampMaxStep and floored at a fine
    /// minimum, so motion stays responsive while the final approach is smooth.
    /// Exits once converged; the next slider move re-arms it.
    /// </summary>
    private void EnsureVolumeRampWorker()
    {
        if (_disposed) return;
        if (Interlocked.CompareExchange(ref _rampWorkerActive, 1, 0) != 0)
            return;

        _ = Task.Run(async () =>
        {
            // Raise the Windows timer resolution for the duration of the ramp so
            // the short ramp tick is honored (default scheduler granularity is
            // ~15.6ms, which would otherwise jitter the steps). Released when we
            // converge.
            var raisedTimer = TryBeginHighResTimer();
            try
            {
                while (!_disposed)
                {
                    var target = Volatile.Read(ref _rampTargetMilli);
                    if (target < 0) break;

                    var current = Volatile.Read(ref _rampCurrentMilli);
                    if (current < 0)
                    {
                        // First value ever: snap (no glide up from 0 at startup).
                        ApplyRampLevel(target);
                        Volatile.Write(ref _rampCurrentMilli, target);
                        continue;
                    }

                    if (current == target) break; // converged

                    var delta = target - current;
                    var dist = Math.Abs(delta);
                    var step = Math.Max(2, (int)Math.Round(dist * 0.35));
                    step = Math.Min(step, _volumeRampMaxStep);
                    step = Math.Min(step, dist);
                    var next = current + (delta > 0 ? step : -step);

                    ApplyRampLevel(next);
                    Volatile.Write(ref _rampCurrentMilli, next);

                    if (next == Volatile.Read(ref _rampTargetMilli)) break;

                    try { await Task.Delay(_volumeRampTickMs).ConfigureAwait(false); }
                    catch { break; }
                }
            }
            finally
            {
                if (raisedTimer) TryEndHighResTimer();
                Interlocked.Exchange(ref _rampWorkerActive, 0);
                // A target set after our last read (or between the converge check
                // and clearing the flag) must still be served.
                if (!_disposed)
                {
                    var t = Volatile.Read(ref _rampTargetMilli);
                    if (t >= 0 && t != Volatile.Read(ref _rampCurrentMilli))
                        EnsureVolumeRampWorker();
                }
            }
        });
    }

    // Windows multimedia timer resolution. timeBeginPeriod(1) drops the system
    // timer granularity from ~15.6ms to ~1ms so the ramp's short Task.Delay ticks
    // are honored (finer steps → click-free). Paired with timeEndPeriod while the
    // ramp is active. No-op / safe on non-Windows.
    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint NativeTimeBeginPeriod(uint uMilliseconds);

    [System.Runtime.InteropServices.DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint NativeTimeEndPeriod(uint uMilliseconds);

    private static bool TryBeginHighResTimer()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return NativeTimeBeginPeriod(1) == 0; }
        catch { return false; }
    }

    private static void TryEndHighResTimer()
    {
        try { NativeTimeEndPeriod(1); }
        catch { /* nothing to release */ }
    }

    private void FadePlayerVolumeBlocking(int fromVolume, int toVolume, int durationMs, CancellationToken cancel = default)
    {
        if (_disposed) return;

        fromVolume = Math.Clamp(fromVolume, 0, 100);
        toVolume = Math.Clamp(toVolume, 0, 100);
        durationMs = Math.Max(0, durationMs);

        if (durationMs == 0 || fromVolume == toVolume)
        {
            SetPlayerVolumeGuarded(_player, toVolume);
            return;
        }

        var steps = Math.Max(1, durationMs / FadeStepMs);
        var sleepMs = Math.Max(1, durationMs / steps);

        for (var i = 1; i <= steps; i++)
        {
            if (_disposed || cancel.IsCancellationRequested)
            {
                SetPlayerVolumeGuarded(_player, toVolume);
                return;
            }
            var progress = (double)i / steps;
            var eased = AutoMixFadeMath.SmoothFadeProgress(progress);
            var next = (int)Math.Round(fromVolume + ((toVolume - fromVolume) * eased));
            SetPlayerVolumeGuarded(_player, next);

            if (i < steps)
                Thread.Sleep(sleepMs);
        }
    }

    /// <summary>
    /// Fades the player volume from silence up to <paramref name="toVolume"/> over
    /// <paramref name="durationMs"/>, masking an audio-output discontinuity (the
    /// click after an in-place seek, or the cold-device drop at track start). Stops
    /// stepping the instant a Play() swaps the track (<paramref name="expectedMedia"/>
    /// no longer current) so it can never fight PlayInternal's own ramp for the
    /// incoming track. Uses fine ~4ms steps — distinct from
    /// <see cref="FadePlayerVolumeBlocking"/>, whose 35ms crossfade steps are far too
    /// coarse for a sub-frame fade. Native / per-player volume path only.
    ///
    /// The landing write is insistent and happens on EVERY exit path including the
    /// bail — see <see cref="RunVolumeFadeIn"/> for why.
    /// </summary>
    private void FadePlayerVolumeFadeIn(int toVolume, int durationMs, Media? expectedMedia)
    {
        RunVolumeFadeIn(
            toVolume,
            durationMs,
            FadeInStepMs,
            () => !_disposed && ReferenceEquals(_currentMedia, expectedMedia),
            v => SetPlayerVolumeGuarded(_player, v),
            v => { if (!_disposed) SetPlayerVolumeInsistent(_player, v); },
            () => Thread.Sleep(FadeInStepMs));
    }

    /// <summary>
    /// The step schedule of <see cref="FadePlayerVolumeFadeIn"/>, with the player
    /// writes injected so the landing guarantee is testable without LibVLC.
    ///
    /// On the native path (macOS/Linux — no OS-session handle, no callback sink)
    /// this fade is what un-parks MediaPlayer.Volume from the 0 its caller just
    /// wrote. <see cref="SchedulePlayerVolumeReassert"/> now backstops a lost
    /// landing, but only within its post-track-start window and at its coarse
    /// tick — a run that ends below <paramref name="toVolume"/> still leaves the
    /// track quiet (or, if it stopped before its first step, silent) until the
    /// net catches it, and before the net existed it lasted until the user forced
    /// a new track. That is the "plays but no audio, skip forward then back and
    /// it works" report: PlayInternal recomputes the volume from
    /// GetTargetVlcVolume() on the next track, which heals it.
    ///
    /// Two ways the old loop ended low, both fixed here:
    ///   * it bailed with a bare return, stranding the player at the partial step it
    ///     had reached (0 when the very first check failed). A seek worker racing a
    ///     track change hits exactly this: the worker parks the volume, the media
    ///     reference then changes under it, and the fade that was supposed to give
    ///     the volume back walks away. Landing on <paramref name="toVolume"/> is safe
    ///     even when an incoming track's own fade is in flight — both call sites now
    ///     target GetTargetVlcVolume(), so the two are converging on the same value.
    ///   * its final step used the droppable guarded write, which returns false and
    ///     writes nothing under contention (a ramp tick, the metadata VolumeAdjust
    ///     write). That left the player one step short — and while the post-seek
    ///     restore was read live off MediaPlayer.Volume, each short run became the
    ///     next seek's ceiling, so scrubbing ratcheted the volume down to nothing.
    /// </summary>
    /// <param name="shouldContinue">False once the track swapped or we are disposing.</param>
    /// <param name="step">Droppable guarded write, for the intermediate steps.</param>
    /// <param name="land">Insistent write; must not be lost.</param>
    public static void RunVolumeFadeIn(
        int toVolume, int durationMs, int stepMs,
        Func<bool> shouldContinue, Action<int> step, Action<int> land, Action sleep)
    {
        var steps = Math.Max(1, durationMs / Math.Max(1, stepMs));

        for (var i = 1; i < steps; i++)
        {
            if (!shouldContinue())
            {
                land(toVolume);
                return;
            }
            step(toVolume * i / steps);
            sleep();
        }

        // The target itself never rides a droppable write.
        land(toVolume);
    }

    /// <summary>
    /// Click-free volume fade rode on the OS audio session (ISimpleAudioVolume),
    /// stepped in the amplitude-milli domain (0–1000). The OS ramps each step
    /// sample-accurately, so this never produces the float_mixer "block gain"
    /// crackle that stepping MediaPlayer.Volume causes. Session path only — the
    /// caller guarantees _sessionVolume != null and that exactly ONE stream is
    /// audible (so there's no shared-session collision). Lands on toMilli even if
    /// cancelled, and syncs the slider ramp baseline so a later drag glides true.
    /// </summary>
    private void FadeSessionLevelBlocking(int fromMilli, int toMilli, int durationMs, CancellationToken cancel)
    {
        var sv = _sessionVolume;
        if (sv == null) return;
        fromMilli = Math.Clamp(fromMilli, 0, 1000);
        toMilli = Math.Clamp(toMilli, 0, 1000);
        durationMs = Math.Max(0, durationMs);

        if (durationMs == 0 || fromMilli == toMilli)
        {
            sv.SetLevel(toMilli / 1000.0);
            Volatile.Write(ref _rampCurrentMilli, toMilli);
            return;
        }

        var steps = Math.Max(1, durationMs / FadeStepMs);
        var sleepMs = Math.Max(1, durationMs / steps);
        for (var i = 1; i <= steps; i++)
        {
            if (_disposed || cancel.IsCancellationRequested)
            {
                sv.SetLevel(toMilli / 1000.0);
                Volatile.Write(ref _rampCurrentMilli, toMilli);
                return;
            }
            var eased = AutoMixFadeMath.SmoothFadeProgress((double)i / steps);
            var milli = (int)Math.Round(fromMilli + ((toMilli - fromMilli) * eased));
            sv.SetLevel(milli / 1000.0);
            Volatile.Write(ref _rampCurrentMilli, milli);
            if (i < steps)
                Thread.Sleep(sleepMs);
        }
    }

    public void SetAdvancedEqualizer(bool enabled, float[] bands, float preampDb)
    {
        if (_disposed) return;

        lock (_equalizerLock)
        {
            _advancedEqEnabled = enabled;
            _advancedEqPreamp = Math.Clamp(preampDb, -20f, 20f);
            if (bands is { Length: 10 })
            {
                for (var i = 0; i < 10; i++)
                    _advancedEqBands[i] = Math.Clamp(bands[i], -12f, 12f);
            }
        }

        Interlocked.Increment(ref _advancedEqRequestVersion);
        QueueAdvancedEqualizerApply();
    }

    private void QueueAdvancedEqualizerApply()
    {
        if (Interlocked.Exchange(ref _advancedEqApplyQueued, 1) == 0)
            _ = Task.Run(ProcessAdvancedEqualizerQueue);
    }

    private void ProcessAdvancedEqualizerQueue()
    {
        try
        {
            while (!_disposed)
            {
                var version = Interlocked.Read(ref _advancedEqRequestVersion);
                try
                {
                    ApplyAdvancedEqualizerSnapshot(version);
                }
                catch (Exception ex)
                {
                    // Count a failed apply as consumed: retrying the same snapshot
                    // throws the same way, and the finally-requeue below then
                    // respawned this task in a tight loop (~10K faulted tasks/s
                    // when SetEqualizer(null) NRE'd) until memory ran out. Log
                    // and wait for a genuinely new request instead.
                    DebugLogger.Error(DebugLogger.Category.Playback, "EQ.Apply", ex.Message);
                }
                Interlocked.Exchange(ref _advancedEqAppliedVersion, version);

                if (Interlocked.Read(ref _advancedEqRequestVersion) == version)
                    break;
            }
        }
        finally
        {
            Interlocked.Exchange(ref _advancedEqApplyQueued, 0);
            if (!_disposed && Interlocked.Read(ref _advancedEqAppliedVersion) != Interlocked.Read(ref _advancedEqRequestVersion))
                QueueAdvancedEqualizerApply();
        }
    }

    /// <summary>
    /// A curve that leaves the signal untouched: every band and the preamp at 0 dB
    /// (within the 0.05 dB the UI can express). Such a curve is bypassed entirely
    /// rather than routed through VLC's equalizer — see the apply path below.
    /// </summary>
    private static bool IsFlatCurve(float[] bands, float preamp)
    {
        if (Math.Abs(preamp) >= 0.05f) return false;
        for (var i = 0; i < bands.Length; i++)
            if (Math.Abs(bands[i]) >= 0.05f) return false;
        return true;
    }

    /// <summary>
    /// True only when the equalizer actually alters the signal. The master toggle
    /// alone is not enough: the default "Flat" preset is applied as a true bypass,
    /// so an enabled-but-flat EQ changes nothing and must not count as DSP.
    /// </summary>
    public bool EqualizerActive
    {
        get
        {
            lock (_equalizerLock)
                return _advancedEqEnabled && !IsFlatCurve(_advancedEqBands, _advancedEqPreamp);
        }
    }

    private void ApplyAdvancedEqualizerSnapshot(long capturedVersion = long.MinValue)
    {
        bool enabled;
        float[] bands;
        float preamp;

        lock (_equalizerLock)
        {
            enabled = _advancedEqEnabled;
            bands = (float[])_advancedEqBands.Clone();
            preamp = _advancedEqPreamp;
        }

        // A flat curve (every band 0 dB and 0 preamp — e.g. the default "Flat"
        // preset, which has no UI "off" switch) is applied as a true bypass via
        // the UnsetEqualizer branch below rather than routed through VLC's
        // equalizer. VLC's EQ filter scales its input by EQZ_IN_FACTOR (0.25 =
        // −12 dB) and relies on the preamp for make-up, so a flat curve at
        // preamp 0 plays ~12 dB under native (the "quieter than other players"
        // reports); bypassing keeps Flat at unity. Non-flat curves carry
        // ParametricEqMath.VlcEqUnityPreampDb (or the preset's own preamp) as
        // the make-up instead.
        var isFlat = IsFlatCurve(bands, preamp);
        string eqMode;

        if (enabled && !isFlat)
        {
            eqMode = "set";
            lock (_equalizerLock)
            {
                // Avoid rebuilding the native EQ every slider tick.
                _equalizer ??= new Equalizer();
                _equalizer.SetPreamp(Math.Clamp(preamp, -20f, 20f));
                for (uint i = 0; i < 10; i++)
                    _equalizer.SetAmp(bands[i], i);

                if (_player != null)
                    _player.SetEqualizer(_equalizer);

                // Skip the standby player update while newer EQ requests are still
                // pending (i.e. the user is actively dragging a slider). The
                // standby is silent until end-of-track crossfade, so it doesn't
                // need real-time updates — and skipping it halves the per-iteration
                // cost of the apply loop, which is the dominant source of slider
                // lag. The next loop iteration (or the final converged one) will
                // sync standby once the version stabilises.
                if (_standbyPrepared)
                {
                    var pendingNewer = capturedVersion != long.MinValue &&
                        Interlocked.Read(ref _advancedEqRequestVersion) != capturedVersion;
                    if (!pendingNewer)
                        _standbyPlayer.SetEqualizer(_equalizer);
                }
            }
        }
        else
        {
            lock (_equalizerLock)
            {
                // Removing "equalizer" from a LIVE output's filter chain forces
                // an output restart — an audible ~1s dropout (VLC's FilterCallback
                // only restarts when the audio-filter string CHANGES). So while a
                // track is playing with a filter engaged, neutralize it to a
                // unity-flat curve instead of unsetting: mathematically transparent
                // (out = 4·(0.25·x + 0) = x), same level as true bypass, no restart.
                // The filter is genuinely removed the next time a flat/disabled
                // curve lands while nothing is playing (e.g. app start).
                if (_equalizer != null && _player is { IsPlaying: true })
                {
                    eqMode = "neutral";
                    _equalizer.SetPreamp(ParametricEqMath.VlcEqUnityPreampDb);
                    for (uint i = 0; i < 10; i++)
                        _equalizer.SetAmp(0f, i);
                    _player.SetEqualizer(_equalizer);
                    if (_standbyPrepared)
                        _standbyPlayer.SetEqualizer(_equalizer);
                }
                else
                {
                    // UnsetEqualizer, not SetEqualizer(null): LibVLCSharp dereferences
                    // the argument unconditionally, so the null form throws NRE on
                    // every call — which the apply queue then retried forever (see
                    // ProcessAdvancedEqualizerQueue).
                    eqMode = "unset";
                    if (_player != null)
                        _player.UnsetEqualizer();
                    if (_standbyPrepared)
                        _standbyPlayer.UnsetEqualizer();
                    _equalizer?.Dispose();
                    _equalizer = null;
                }
            }
        }

        // Branch changes only: a slider drag re-runs "set" every tick. The transitions are
        // what matters for EQ-change dropouts ("unset" restarts the output's filter chain).
        if (!string.Equals(eqMode, _lastEqApplyMode, StringComparison.Ordinal))
        {
            _lastEqApplyMode = eqMode;
            DebugLogger.Info(DebugLogger.Category.Playback, "EQ.Applied",
                $"mode={eqMode}, playing={_player is { IsPlaying: true }}, standbyPrepared={_standbyPrepared}, version={capturedVersion}");
        }
    }

    private string? _lastEqApplyMode;

    public void SetNormalization(bool enabled)
    {
        if (_disposed) return;
        if (enabled != _normalizationEnabled)
            DebugLogger.Info(DebugLogger.Category.Playback, "Audio.Setting", $"normalization={enabled}");
        _normalizationEnabled = enabled;
        // Normalization is applied per-track via VLC audio filters.
        // The flag is stored here and applied in PlayInternal when creating new media.
    }

    public bool ExclusiveModeActive => _exclusiveOut is { IsExclusive: true };

    /// <inheritdoc />
    public bool ExclusiveRateConverted => _exclusiveOut is { IsExclusive: true, RateConverted: true };

    /// <summary>The Settings › Audio status line for an exclusive sink: the format the device
    /// gets, and, when the device does not take the source's rate, that LibVLC converts it.</summary>
    internal static string ExclusiveNotice(WasapiGainOutput sink) =>
        sink.RateConverted
            ? $"Exclusive output active: {sink.SampleRate / 1000.0:0.#} kHz / {sink.FormatLabel}, converted from " +
              $"{sink.RequestedSampleRate / 1000.0:0.#} kHz (the device does not take {sink.RequestedSampleRate / 1000.0:0.#} kHz exclusively)"
            : $"Exclusive output active: {sink.SampleRate / 1000.0:0.#} kHz / {sink.FormatLabel}";

    /// <summary>
    /// Settings → Audio → Headphone surround as saved when Noctis started. Program.Main
    /// sets it before the player is built (see <see cref="StereoModeArg"/>).</summary>
    public static bool HeadphoneSurroundAtLaunch { get; set; }

    /// <summary>
    /// Settings → Output → Output Device as saved when Noctis started (MMDevice
    /// endpoint id, empty/null = Windows default). Program.Main sets it before the
    /// player is built: the LibVLC instance arg and every sink the constructor opens
    /// need it up front. Runtime changes go through <see cref="SetOutputDevice"/>.
    /// </summary>
    public static string? OutputDeviceAtLaunch { get; set; }

    /// <summary>
    /// Where the MP3 files that needed FFmpeg's decoder are remembered across restarts
    /// (<see cref="Mp3DecoderFallbackList"/>). Program.Main sets it before the player is built;
    /// null (tests) keeps the list in memory.
    /// </summary>
    public static string? DecoderFallbackListPathAtLaunch { get; set; }

    /// <summary>Settings › Reset Everything: no file is remembered as needing FFmpeg's MP3 decoder.</summary>
    internal void ForgetDecoderFallbacks() => _avcodecMp3Paths.Clear();

    /// <inheritdoc />
    public bool HeadphoneSurroundActive { get; }

    /// <inheritdoc />
    public bool MultichannelOutputActive { get; }

    /// <summary>The first audio track's channel count of a parsed Media (0 = unknown); media read
    /// through callbacks, which is never parsed, from what its input read (DSD, trimmed
    /// AAC/Opus/Vorbis, a file served through a .NET stream).</summary>
    internal static int SourceChannelsOf(Media media)
    {
        try
        {
            if (DsdPcmInput.TryGetFormat(media, out _, out var dsdChannels)) return dsdChannels;
            if (ContainerTrimInput.TryGetChannels(media, out var trimChannels)) return trimChannels;
            if (LongPathInput.TryGetFormat(media, out _, out var streamChannels)) return streamChannels;
            foreach (var t in media.Tracks)
                if (t.TrackType == TrackType.Audio) return (int)t.Data.Audio.Channels;
        }
        catch { /* unknown */ }
        return 0;
    }

    /// <summary>The rate LibVLC decodes a media at (0 = unknown): the first audio track's of a
    /// parsed Media; DSD, trimmed AAC/Opus/Vorbis and stream media, which are never parsed, from
    /// what their inputs read.</summary>
    internal static int SourceRateOf(Media media)
    {
        try
        {
            if (DsdPcmInput.TryGetFormat(media, out var dsdRate, out _)) return dsdRate;
            if (ContainerTrimInput.TryGetRate(media, out var trimRate)) return trimRate;
            if (LongPathInput.TryGetFormat(media, out var streamRate, out _)) return streamRate;
            foreach (var t in media.Tracks)
                if (t.TrackType == TrackType.Audio) return (int)t.Data.Audio.Rate;
        }
        catch { /* unknown */ }
        return 0;
    }

    /// <summary>
    /// The players are wired into an NAudio chain with a <see cref="BeatTapProvider"/>:
    /// the gapless engine's sink, the exclusive-mode callbacks (whose sink, exclusive or
    /// shared fallback, is tapped) or the experimental NOCTIS_WASAPI sink. False on the
    /// classic path — LibVLC's own output to the system mixer — which is what Windows
    /// shared mode plays through once an output-mode rebuild (an Exclusive Mode toggle,
    /// also the one a persisted "on" makes at startup) has retired the engine, or when the
    /// engine sink never opened. Nothing taps the meters there; the side feed must.
    /// </summary>
    public bool OutputTapsMeters =>
        !_disposed && OutputTapsMetersFor(_wasapiOut != null, _outputModeExclusiveBuilt,
            Volatile.Read(ref _gaplessEngine) && _gaplessSink != null);

    internal static bool OutputTapsMetersFor(bool wasapiSink, bool exclusiveBuilt, bool engineLive)
        => wasapiSink || exclusiveBuilt || engineLive;

    public string OutputDescription
    {
        get
        {
            // The pinned device (Settings → Output Device), when one is set and alive.
            var device = AudioOutputDeviceCatalog.NameOf(_outputDeviceId);
            var suffix = string.IsNullOrEmpty(device) ? "" : $" ({device})";
            if (_exclusiveModeEnabled && _exclusiveOut is { } sink)
            {
                // Name the endpoint the sink actually opened (a missing pin falls back
                // to the default, DeviceId null).
                if (sink.DeviceId == null) suffix = "";
                return sink.IsExclusive
                    ? $"WASAPI Exclusive{suffix}, {sink.SampleRate / 1000.0:0.#} kHz / {sink.FormatLabel}" +
                      (sink.RateConverted ? $" (converted from {sink.RequestedSampleRate / 1000.0:0.#} kHz)" : "")
                    : $"WASAPI Shared{suffix}, {sink.SampleRate / 1000.0:0.#} kHz (exclusive unavailable)";
            }
            if (_exclusiveModeEnabled)
                return "WASAPI Exclusive (engages on play)";
            if (_wasapiOut != null)
                return $"WASAPI Shared{suffix}, {_wasapiOut.SampleRate / 1000.0:0.#} kHz";
            if (OperatingSystem.IsWindows())
                return $"WASAPI Shared{suffix} (system mixer)";
            if (OperatingSystem.IsMacOS())
                return "CoreAudio (shared)";
            return "System output (shared)";
        }
    }

    /// <summary>
    /// The device the sound comes out of, by the system's name for it (Discord 12-10: "is it the
    /// speakers or the USB DAC?"). Windows: the device chosen in Settings while it is plugged
    /// in, else the Windows default. Linux and macOS: the device VLC's own output reports,
    /// which it only knows once something has played.
    /// </summary>
    public string? OutputDeviceName
    {
        get
        {
            if (_disposed) return null;
            if (OperatingSystem.IsWindows())
                return AudioOutputDeviceCatalog.NameOf(_outputDeviceId) ?? AudioOutputDeviceCatalog.NameOfDefault();
            try
            {
                var player = _player;
                return PickVlcOutputDeviceName(player.OutputDevice,
                    player.AudioOutputDeviceEnum.Select(d => (d.DeviceIdentifier, d.Description)));
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[VlcAudioPlayer] output device name failed: {ex.Message}");
                return null;
            }
        }
    }

    /// <summary>The description VLC lists for the device id it is playing on; null while VLC
    /// has no device yet (nothing played) or lists none under that id.</summary>
    internal static string? PickVlcOutputDeviceName(string? currentId, IEnumerable<(string? Id, string? Description)> devices)
    {
        if (string.IsNullOrWhiteSpace(currentId)) return null;
        foreach (var (id, description) in devices)
            if (string.Equals(id, currentId, StringComparison.Ordinal))
                return string.IsNullOrWhiteSpace(description) ? null : description.Trim();
        return null;
    }

    public double ReplayGainAppliedDb =>
        Math.Abs(_replayGainScalar - 1.0) < 0.0001 ? 0.0 : 20.0 * Math.Log10(_replayGainScalar);

    // ── Exclusive Mode paused ──
    // The device could not be opened in exclusive mode, or it went away mid-track: the
    // session falls back to shared output, but the user's saved choice stays on (an
    // unplugged DAC must not lose it). While paused, the "on" that every ApplyAudioSettings
    // re-sends is ignored; turning the setting off clears the pause, so off and on again
    // retries, and so does the next launch (the flag is per session).
    private volatile bool _exclusivePaused;

    /// <inheritdoc />
    public bool ExclusiveModePaused => _exclusivePaused;

    /// <summary>Whether a SetExclusiveMode request goes ahead: "off" always does and clears
    /// the pause; "on" is held while paused. Internal for tests.</summary>
    internal static bool ExclusiveRequestAllowed(bool enabled, ref bool paused)
    {
        if (!enabled)
        {
            paused = false;
            return true;
        }
        return !paused;
    }

    private void PauseExclusiveMode()
    {
        _exclusivePaused = true;
        _exclusiveModeEnabled = false;
    }

    public void SetExclusiveMode(bool enabled)
    {
        if (_disposed) return;
        if (!OperatingSystem.IsWindows()) enabled = false;
        // The experimental NOCTIS_WASAPI sink already owns the audio callbacks.
        if (_wasapiOut != null) return;
        var paused = _exclusivePaused;
        var allowed = ExclusiveRequestAllowed(enabled, ref paused);
        _exclusivePaused = paused;
        if (!allowed)
        {
            DebugLogger.Info(DebugLogger.Category.Playback, "Exclusive.PausedIgnored", "on request held until off and on again");
            return;
        }
        if (_exclusiveModeEnabled == enabled) return;
        _exclusiveModeEnabled = enabled;

        // Switching output mechanisms requires fresh MediaPlayer instances:
        // libvlc's audio callbacks cannot be unregistered once set, so the old
        // players are torn down and rebuilt under the playback lock. The current
        // track resumes at its position afterwards.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { _playbackLock.Wait(); }
            catch (ObjectDisposedException) { return; }

            try
            {
                if (!_disposed)
                {
                    // Coalesce queued toggles: spam queues one worker per flip and
                    // each used to replay its stale flip as a full teardown/rebuild
                    // (field repro 08-16: 8 rebuilds in 1.2s whipsawed the
                    // keep-alive into a wedged client that then blocked the next
                    // exclusive open with DEVICE_IN_USE, and the rebuild chain
                    // dropped the playing track). Execute against the LATEST
                    // desired mode; workers whose flip is already built no-op.
                    var desired = _exclusiveModeEnabled;
                    if (desired != _outputModeExclusiveBuilt)
                        RebuildOutputModeLocked(desired);
                }
            }
            catch (Exception ex)
            {
                DebugLogger.Warn(DebugLogger.Category.Playback, "Exclusive.SwitchFailed", ex.Message);
            }
            finally
            {
                _playbackLock.Release();
            }
        });
    }

    /// <summary>
    /// Pin every output path to the given MMDevice endpoint id (Settings → Output →
    /// Output Device). Null/empty follows the Windows default again. The gapless
    /// engine's sink and the keep-warm stream retarget themselves; the session-volume
    /// resolver re-pins; the exclusive sink and VLC's own aout move via a queued
    /// rebuild (the SetExclusiveMode machinery — callback players cannot re-target
    /// their stream, they are torn down and the track resumes on the new endpoint).
    /// No-op on non-Windows.
    /// </summary>
    public void SetOutputDevice(string? deviceId)
    {
        if (_disposed) return;
        if (!OperatingSystem.IsWindows()) deviceId = null;
        deviceId = NormalizeOutputDeviceId(deviceId);
        if (string.Equals(deviceId, _outputDeviceId, StringComparison.Ordinal)) return;
        _outputDeviceId = deviceId;
        DebugLogger.Info(DebugLogger.Category.Playback, "Audio.Setting",
            $"outputDevice={(deviceId == null ? "default" : deviceId)}");

        // Self-retargeting sinks.
        _gaplessSink?.SetDevice(deviceId);
        _keepAlive?.SetDevice(deviceId);
        _osSessionVolume?.SetDevice(deviceId);

        if (_outputModeExclusiveBuilt)
        {
            // Callback players hold the (exclusive or shared-fallback) sink; drop it so
            // the rebuild reopens on the new endpoint, then resume the track there.
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { _playbackLock.Wait(); }
                catch (ObjectDisposedException) { return; }
                try
                {
                    if (_disposed || !_outputModeExclusiveBuilt) return;
                    lock (_exclusiveSinkLock)
                    {
                        try { _exclusiveOut?.Dispose(); } catch { }
                        _exclusiveOut = null;
                    }
                    RebuildOutputModeLocked(_exclusiveModeEnabled);
                }
                catch (Exception ex)
                {
                    DebugLogger.Warn(DebugLogger.Category.Playback, "Audio.DeviceSwitchFailed", ex.Message);
                }
                finally
                {
                    _playbackLock.Release();
                }
            });
        }
        else
        {
            // Classic path: a live aout moves immediately, a future one inherits the
            // module var set below (fresh players get it in RebuildOutputModeLocked).
            ApplyOutputDeviceTo(_player);
            ApplyOutputDeviceTo(_standbyPlayer);
        }
    }

    private static string? NormalizeOutputDeviceId(string? deviceId) =>
        string.IsNullOrEmpty(deviceId) ? null : deviceId.Trim();

    // ── The recap story's clip players (RecapMusic.Vlc.cs) ──

    /// <summary>This player's LibVLC, for the recap story's own clip players (null once disposed).
    /// The one instance the process may have: a second LibVLC fights over the audio device.</summary>
    internal LibVLC? SideLibVlc => _disposed ? null : _libVlc;

    /// <summary>Settings › Output Device as applied (null: the Windows default).</summary>
    internal string? OutputDeviceId => _outputDeviceId;

    /// <summary>A volume (0-100) as the output level 0-1 this player renders it at: the same curve
    /// and taper as every output path (without the playing track's ReplayGain).</summary>
    internal static float LevelForVolume(int volume) =>
        CurvedVolumeToLevelMilli(ApplyVolumeCurve(Math.Clamp(volume, 0, 100))) / 1000f;

    /// <summary>
    /// Pins a MediaPlayer to the selected output device. The module-name call stores
    /// <c>mmdevice-audio-device</c> on the player (inherited by every aout it opens —
    /// VLC 3.x's mmdevice reads it at output start and falls back to the default
    /// endpoint when the id no longer resolves); the module-less call moves a LIVE
    /// aout straight away. Both take "" as the explicit "default device" marker.
    /// Called on every player creation (ctor, RebuildOutputModeLocked) and on device
    /// changes; each call is harmless when the pin already matches.
    /// </summary>
    private void ApplyOutputDeviceTo(MediaPlayer player)
    {
        if (!OperatingSystem.IsWindows() || NullWavePlayer.SilentMode) return;
        // A disconnected pin plays to the default ("") rather than to a dead endpoint.
        var pin = _outputDeviceId;
        var id = pin != null && AudioOutputDeviceCatalog.Exists(pin) ? pin : "";
        try
        {
            player.SetOutputDevice(id, "mmdevice"); // every future aout open on this player
            player.SetOutputDevice(id);             // a live aout, right now
        }
        catch (Exception ex)
        {
            // The aout API exists since VLC 2.2; failures here are inert (default
            // device) — never block playback over the pin.
            DebugLogger.Warn(DebugLogger.Category.Playback, "Audio.OutputDevicePinFailed",
                $"{ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Tear down both MediaPlayers and recreate them wired for the requested
    /// output mode. Must be called under _playbackLock on a worker thread.
    /// <paramref name="resumeTrack"/> is false only for the no-output-at-all
    /// failure rebuild inside PrepareExclusiveOutputFor, which runs mid-
    /// PlayInternal and must not nest another resume.
    /// </summary>
    private void RebuildOutputModeLocked(bool exclusive, bool resumeTrack = true)
    {
        // The splice engine's callbacks die with the rebuilt players; disable it so
        // segment bookkeeping can't run against players that no longer deliver PCM —
        // that would render silence forever. A rebuild to shared output wires it to
        // the fresh players again below.
        if (_gaplessEngine)
        {
            _gaplessEngine = false;
            // The volume leaves the engine's stage with it: the exclusive sink owns it, or
            // VLC's session if the engine cannot be wired again below.
            _sessionVolume = _osSessionVolume;
            EngineClearAll();
            try { _gaplessSink?.Dispose(); } catch { }
            _gaplessSink = null;
            DebugLogger.Warn(DebugLogger.Category.Playback, "GaplessEngine.Disabled", "output mode rebuilt");
            ApplyMuteToOwner(); // mute moves back to the player (or the exclusive sink)
            ApplyPlaybackRateToOwner(); // and so does the playback speed
        }

        // Loaded media counts as active even when IsPlaying is still false:
        // VLC opens the input ASYNCHRONOUSLY, so a rebuild landing right after
        // a previous rebuild's resume (or any fresh Play) sees IsPlaying false
        // for the first few hundred ms. The old `IsPlaying || _isPaused` check
        // dropped the track there — toggle spam ended with playback dead
        // (field repro 08-16: rebuild #2 ran 157ms after #1, resuming=False
        // cascade, state=Stopped).
        var wasActive = _currentMedia != null;
        var opening = wasActive && !_player.IsPlaying && !_isPaused;
        // Captured before the reset below: a PAUSED track must come back paused.
        // The unconditional PlayInternal used to resume audible playback while
        // the UI still said paused (field report: pause → toggle exclusive
        // on/off → track plays).
        var wasPaused = _isPaused;
        var resumePath = _currentMediaPath;
        var resumeFallback = _currentFallbackPath;
        long resumeMs = 0;
        if (wasActive)
        {
            try { resumeMs = Math.Max(0, _player.Time); } catch { }
            // Still-opening input reads Time 0 — resume where the previous
            // rebuild aimed instead of restarting at 0:00. Recency-gated so a
            // stale target can never teleport an unrelated later rebuild.
            if (resumeMs <= 0 && opening &&
                Environment.TickCount64 - Volatile.Read(ref _rebuildResumeTicks) < 10000)
                resumeMs = Volatile.Read(ref _rebuildResumeMs);
        }

        ResetEndReachedPending();
        lock (_seekGate) { _latestSeekMs = -1; }
        _positionTimer.Stop();
        DrainPositionTimerCallback();
        DrainSeekWorker();
        ReleasePreparedNext();
        try { _player.Stop(); } catch { }
        var oldMedia = _currentMedia;
        _currentMedia = null;
        oldMedia?.Dispose();
        _isPaused = false;

        DetachPlayerEvents(_player);
        DetachPlayerEvents(_standbyPlayer);
        // Deferred disposal: UI property getters (State/Duration/Position) and any
        // straggler VLC thread read _player without a lock, so freeing the handle
        // here could still be a use-after-free. Swap the field first; reclaim the
        // old instances once no reader can plausibly still hold them.
        DisposePlayerDeferred(_player);
        DisposePlayerDeferred(_standbyPlayer);

        _player = new MediaPlayer(_libVlc);
        _standbyPlayer = new MediaPlayer(_libVlc);
        // The exclusive-mode callbacks are wired below on the fresh players; the
        // device pin applies to both modes, classic mmdevice included.
        ApplyOutputDeviceTo(_player);
        ApplyOutputDeviceTo(_standbyPlayer);
        AttachPlayerEvents(_player);
        AttachPlayerEvents(_standbyPlayer);

        if (exclusive)
        {
            _audioPlayCb ??= AudioPlay;
            _audioPauseCb ??= AudioPause;
            _audioResumeCb ??= AudioResume;
            _audioFlushCb ??= AudioFlush;
            _audioDrainCb ??= AudioDrain;
            // NOT SetAudioFormatCallback: VLC 3.x's amem module hard-rejects any
            // format but "S16N" from the dynamic setup callback (strcmp in
            // amem.c Start) — writing "FL32" there makes the aout fail entirely
            // (dead silence). The fixed-format API works, but its format string
            // is equally ignored (amem always outputs S16N); only the
            // rate/channels vars matter, pinned per track before Play
            // (PrepareExclusiveOutputFor). This provisional value only covers
            // the window until the first Play.
            _player.SetAudioCallbacks(_audioPlayCb, _audioPauseCb, _audioResumeCb, _audioFlushCb, _audioDrainCb);
            try { _player.SetAudioFormat("S16N", 44100, 2); _callbackChannels = 2; }
            catch { _callbackChannels = 0; }
            try { _player.Volume = 100; } catch { }
            // The silent keep-warm stream is pointless while we hold the endpoint
            // exclusively, and some drivers dislike the concurrent shared stream.
            _keepAlive?.SetSuspended(true);
            // The setup callback reports the negotiated format once audio flows.
            OutputModeChanged?.Invoke(this, "Exclusive mode enabled");
        }
        else
        {
            lock (_exclusiveSinkLock)
            {
                _exclusiveOut?.Dispose();
                _exclusiveOut = null;
            }
            // Shared output again: the engine comes back with it, on the fresh players.
            WireGaplessEngine();
            ApplyMuteToOwner(); // exclusive sink gone: the engine gate or the player owns mute again
            ApplyPlaybackRateToOwner();
            _keepAlive?.SetSuspended(false);
            if (_sessionVolume != null)
            {
                try { _player.Volume = 100; } catch { }
                try { _standbyPlayer.Volume = 100; } catch { }
            }
            OutputModeChanged?.Invoke(this, "Shared output (system mixer)");
        }

        _outputModeExclusiveBuilt = exclusive;
        DebugLogger.Info(DebugLogger.Category.Playback, "Exclusive.ModeSwitched",
            $"exclusive={exclusive}, resuming={resumeTrack && wasActive}");

        if (resumeTrack && wasActive && !string.IsNullOrEmpty(resumePath) && File.Exists(resumePath))
        {
            Interlocked.Exchange(ref _pendingSeekMs, resumeMs > 1000 ? resumeMs : -1);
            Volatile.Write(ref _rebuildResumeMs, resumeMs);
            Volatile.Write(ref _rebuildResumeTicks, Environment.TickCount64);
            // :start-paused + :start-time (the drag-to-start/Previous mechanism):
            // the input reopens ON the resume frame but paused, so the mode
            // switch never turns a paused track into audible playback.
            PlayInternal(resumePath, startPaused: wasPaused, fallbackPath: resumeFallback);
        }
    }

    /// <summary>
    /// The source format an exclusive stream opens at for <paramref name="media"/>: its first audio
    /// track's rate and channels from the pre-parse; media read through callbacks is never
    /// pre-parsed, so DSD tells its own PCM format and a file served through a .NET stream the
    /// format read from it; 44.1 kHz stereo when nothing says. Internal for tests.
    /// </summary>
    internal static (int Rate, int Channels) ExclusiveSourceFormat(Media media)
    {
        int rate = 44100, channels = 2;
        foreach (var t in media.Tracks)
        {
            if (t.TrackType != TrackType.Audio) continue;
            if (t.Data.Audio.Rate > 0) rate = (int)t.Data.Audio.Rate;
            if (t.Data.Audio.Channels > 0) channels = (int)t.Data.Audio.Channels;
            break;
        }
        // DSD media is never parsed (callback input); its PCM format is ours to tell.
        if (DsdPcmInput.TryGetFormat(media, out var dsdRate, out var dsdChannels))
            (rate, channels) = (dsdRate, dsdChannels);
        // A long path read through a stream, or an MP3 served from its first frame: read here.
        else if (LongPathInput.TryGetFormat(media, out var streamRate, out var streamChannels))
            (rate, channels) = (streamRate, streamChannels > 0 ? streamChannels : channels);
        return (rate, channels);
    }

    /// <summary>
    /// Exclusive mode, per track before Play: open (or reuse) the sink at the
    /// track's source rate and pin LibVLC's output format to it. On an exclusive
    /// open failure falls back to a shared-mode sink so playback continues,
    /// raising OutputModeChanged either way.
    ///
    /// This deliberately does NOT use libvlc's dynamic format callback: VLC 3.x's
    /// amem module hard-rejects any format but "S16N" from that callback
    /// (strcmp in amem.c Start — "TODO: amem-format"). The fixed-format API is
    /// used instead for its rate/channels vars, which ARE read at each aout
    /// start; the sample format is always S16N regardless (16-bit sources stay
    /// bit-perfect; >16-bit content is truncated upstream by VLC 3.x — a hard
    /// LibVLC limitation). The track's rate comes from the already-parsed Media.
    /// </summary>
    /// <summary>The resampler an Exclusive Mode player uses: the pass-through one when the sink
    /// runs at the decoder's rate, speex when LibVLC has to convert. Pure; internal for tests.</summary>
    internal static string ExclusiveResampler(int decoderRate, int sinkRate) =>
        decoderRate == sinkRate ? PassThroughResampler : QualityResampler;

    // Exclusive multichannel layouts ("device|rate|channels") a device refused this session.
    private readonly HashSet<string> _exclusiveLayoutRejected = new(StringComparer.Ordinal);

    private void PrepareExclusiveOutputFor(Media media)
    {
        try
        {
            var (rate, channels) = ExclusiveSourceFormat(media);
            var decoderRate = rate;
            // amem delivers the wrong amount of audio from 262144 Hz up (see AmemRate), so a
            // 352.8/384 kHz source opens the device at 176.4/192 kHz and VLC resamples 2:1.
            // The sink renders at most stereo (LibVLC downmixes to what we pin below), or with
            // Multichannel output on a 4–8 channel source at its own count when the device takes it.
            rate = AmemRate.Fit(Math.Max(rate, 8000));
            channels = MultichannelOutputActive && MultichannelLayout.IsSupported(channels)
                ? channels : Math.Clamp(channels, 1, 2);

            string? notice = null;
            int sinkRate, sinkChannels;

            // The endpoint to open: the pinned device while it is connected, else the
            // Windows default (an unplugged pin still gets exclusive output there, and
            // the next track moves back once it returns).
            var pin = _outputDeviceId;
            var target = AudioOutputDeviceCatalog.Exists(pin) ? pin : null;
            // A layout this device already refused exclusively goes straight to stereo, so the
            // next 5.1 track does not close the open stereo stream just to fail again.
            var layoutKey = $"{target}|{rate}|{channels}";
            if (channels > 2 && _exclusiveLayoutRejected.Contains(layoutKey)) channels = 2;

            lock (_exclusiveSinkLock)
            {
                // Reuse the open device stream when the format matches; otherwise
                // close it (rate change, a device re-pin from Settings, or a shared
                // fallback that can retry exclusive now that the device may be free).
                // A sink already running at a rate the device took in place of another one
                // (RateConverted) is reused for a source at that rate, and the reverse.
                if (_exclusiveOut != null &&
                    (!_exclusiveOut.IsExclusive ||
                     (_exclusiveOut.SampleRate != rate && _exclusiveOut.RequestedSampleRate != rate) ||
                     _exclusiveOut.Channels != channels ||
                     !string.Equals(_exclusiveOut.DeviceId, target, StringComparison.Ordinal)))
                {
                    _exclusiveOut.Dispose();
                    _exclusiveOut = null;
                }

                if (_exclusiveOut == null)
                {
                    var sink = WasapiGainOutput.TryCreateExclusive(rate, channels, target, out var reason);
                    if (sink == null && channels > 2)
                    {
                        // The device does not take this layout exclusively: stay bit-perfect in
                        // stereo (LibVLC downmixes) rather than leave exclusive mode.
                        DebugLogger.Info(DebugLogger.Category.Playback, "Exclusive.MultichannelRejected",
                            $"channels={channels}, rate={rate}, reason={reason}");
                        _exclusiveLayoutRejected.Add(layoutKey);
                        channels = 2;
                        sink = WasapiGainOutput.TryCreateExclusive(rate, channels, target, out reason);
                    }
                    if (sink != null)
                    {
                        notice = ExclusiveNotice(sink);
                    }
                    else
                    {
                        sink = WasapiGainOutput.TryCreate(target, MultichannelOutputActive);
                        // Read as an error before: it said what failed but not that
                        // playback is fine, nor that the next track retries exclusive
                        // (the reuse check above drops a shared fallback sink).
                        notice = $"Playing through the shared system mixer ({reason}). " +
                                 "Audio is unaffected; exclusive output is retried when the next track starts.";
                    }

                    if (sink == null)
                    {
                        // No usable output at all. amem *succeeded*, so VLC reports
                        // nothing and AudioPlay silently drops every buffer: the clock
                        // runs, the position bar and lyrics advance, and there is no
                        // sound and no message. Turn exclusive mode off and rebuild on
                        // LibVLC's own mmdevice output so the user gets audio back, and
                        // say why.
                        DebugLogger.Warn(DebugLogger.Category.Playback, "Exclusive.SetupFailed",
                            "no WASAPI output available");
                        PauseExclusiveMode();
                        RebuildOutputModeLocked(false, resumeTrack: false);
                        OutputModeChanged?.Invoke(this,
                            "No audio output could be opened in exclusive mode. " +
                            "Exclusive Mode was turned off and playback moved back to the shared system mixer.");
                        return;
                    }

                    _exclusiveOut = sink;
                    // Sets the sink's gain (0 while muted) and clears any VLC-side mute.
                    ApplyMuteToOwner();

                    // A device that disappears mid-track (USB DAC unplugged, Bluetooth
                    // drop, default device switched) otherwise leaves this sink wedged
                    // forever. Fall back to shared output instead of going silent.
                    sink.Faulted += OnExclusiveSinkFaulted;
                }
                else if (_exclusiveOut.IsExclusive && _exclusiveOut.RequestedSampleRate != rate)
                {
                    // Reused for a source at another rate: say what this track gets.
                    _exclusiveOut.RequestedSampleRate = rate;
                    notice = ExclusiveNotice(_exclusiveOut);
                }

                sinkRate = _exclusiveOut.SampleRate;
                sinkChannels = _exclusiveOut.Channels;

                // RebuildOutputModeLocked parks the silent keep-warm stream on the
                // assumption the endpoint is held exclusively. When the exclusive open
                // failed and we fell back to a shared sink, nothing un-parked it, so the
                // cold-device protection stayed off for the rest of the session.
                _keepAlive?.SetSuspended(_exclusiveOut.IsExclusive);
            }

            // The format string is IGNORED by VLC 3.x's amem ("TODO: amem-format"
            // — it always outputs S16N); only the rate/channels vars are read.
            // "S16N" is passed so the call documents what actually flows.
            //
            // AudioPlay sizes its Marshal.Copy from the channel count VLC was told to
            // deliver, not from whatever sink happens to be installed: the sink is
            // assigned above, before this call, and this call is inside the method-wide
            // try below. If it threw after a 1ch → 2ch sink swap, VLC would keep sending
            // mono blocks while AudioPlay read twice the block length — the same
            // over-read that produced the 0x80131506 exclusive-mode crash.
            try
            {
                _player.SetAudioFormat("S16N", (uint)sinkRate, (uint)sinkChannels);
                _callbackChannels = sinkChannels;
                // At the source's own rate nothing is converted: the pass-through resampler, as on
                // the engine. The instance's speex sat in the chain even then, 128 frames of delay
                // that put a seek's first block off the codec's block boundary (12-13 harness).
                _exclusiveRateConverted = sinkRate != decoderRate;
                VlcObjectVars.TrySetString(_player.NativeReference, "audio-resampler", ExclusiveResampler(decoderRate, sinkRate));
            }
            catch (Exception ex)
            {
                // The format was not pinned, so nothing can be said about the block
                // layout VLC will deliver. Drop the sink: AudioPlay no-ops when
                // ActiveCallbackSink is null, which is silence rather than an over-read
                // on libvlc's aout thread.
                DebugLogger.Error(DebugLogger.Category.Playback, "Exclusive.FormatFailed",
                    $"{ex.GetType().Name}: {ex.Message}");
                _callbackChannels = 0;
                lock (_exclusiveSinkLock)
                {
                    try { _exclusiveOut?.Dispose(); } catch { }
                    _exclusiveOut = null;
                }
                throw;
            }

            if (notice != null)
            {
                DebugLogger.Info(DebugLogger.Category.Playback, "Exclusive.Setup", notice);
                OutputModeChanged?.Invoke(this, notice);
            }
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "Exclusive.SetupFailed", ex.Message);
        }
    }

    /// <summary>
    /// Channel count last accepted by <c>SetAudioFormat</c>, i.e. what libvlc's amem is
    /// actually delivering. 0 when no format is pinned. Read on libvlc's aout thread.
    /// </summary>
    private volatile int _callbackChannels;

    /// <summary>
    /// Raised on NAudio's thread when the exclusive endpoint goes away. Drops exclusive
    /// mode and re-opens on the current default device; without this the sink's buffer
    /// never drains again and every LibVLC audio callback stalls for two seconds.
    /// </summary>
    private void OnExclusiveSinkFaulted(WasapiGainOutput sink)
    {
        if (_disposed) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (_disposed || !ReferenceEquals(_exclusiveOut, sink)) return;
                DebugLogger.Warn(DebugLogger.Category.Playback, "Exclusive.DeviceLost",
                    "output device disappeared; falling back to shared output");
                PauseExclusiveMode();
                if (!_playbackLock.Wait(2000)) return;
                try { RebuildOutputModeLocked(false); }
                finally { _playbackLock.Release(); }
                OutputModeChanged?.Invoke(this,
                    "Audio device disconnected. Switched back to shared output.");
            }
            catch (Exception ex)
            {
                DebugLogger.Warn(DebugLogger.Category.Playback, "Exclusive.RecoverFailed", ex.Message);
            }
        });
    }

    public void ApplyReplayGain(string mode, double preampDb)
    {
        if (_disposed) return;
        _rgMode = string.IsNullOrWhiteSpace(mode) ? "Off" : mode;
        _rgPreampDb = preampDb;
        // Splice engine: re-level the playing and staged segments, each from its own
        // track's tags (the session below then carries only a boost).
        EngineApplyReplayGain();

        // Mode "Off" — bypass.
        if (string.Equals(_rgMode, "Off", StringComparison.OrdinalIgnoreCase))
        {
            if (Math.Abs(_replayGainScalar - 1.0) > 0.0001)
            {
                _replayGainScalar = 1.0;
                ReapplyVolume();
            }
            LogReplayGain(null, null, null);
            return;
        }

        // Need a loaded track to read RG tags from.
        if (string.IsNullOrEmpty(_currentMediaPath) || !File.Exists(_currentMediaPath))
        {
            _replayGainScalar = 1.0;
            ReapplyVolume();
            LogReplayGain(null, null, null);
            return;
        }

        var (track, album) = ReadReplayGainTagsCached(_currentMediaPath);
        // Music video audio: a clip without tags of its own borrows the song file's
        // (usually the same master), so it doesn't jump against RG'd neighbours.
        var borrowFrom = _currentFallbackPath;
        if (BorrowsReplayGain((track, album), borrowFrom))
            (track, album) = ReadBorrowedReplayGainTagsCached(borrowFrom!);
        _replayGainScalar = ReplayGainScalarFor(track, album);
        ReapplyVolume();
        LogReplayGain(_currentMediaPath, track, album);
    }

    public void ReloadReplayGainTags()
    {
        if (_disposed) return;
        lock (_rgCacheLock)
        {
            _rgCachePath = null;
            _rgBorrowCachePath = null;
        }
        ApplyReplayGain(_rgMode, _rgPreampDb);
    }

    /// <summary>Amplitude scalar for a track's RG tags under the current mode and
    /// pre-amp; 1 = bypass.</summary>
    private double ReplayGainScalarFor(double? track, double? album)
    {
        double? gain = _rgMode.ToLowerInvariant() switch
        {
            "track" => track,
            "album" => album ?? track,
            "auto" => album ?? track,
            _ => null,
        };

        // No tag present — bypass rather than guess.
        if (gain == null)
            return 1.0;
        // Clamp combined gain to a sane window so a corrupt tag can't blow speakers.
        var totalDb = Math.Clamp(gain.Value + _rgPreampDb, -30.0, 12.0);
        return Math.Pow(10.0, totalDb / 20.0);
    }

    /// <summary>
    /// ReplayGain attenuation for the input feeding this engine slot. The OS session
    /// is ONE post-mix level, and PlayInternal re-reads RG for the incoming track at
    /// the splice — the queue advances ~0.5 s before the audible boundary, and a
    /// crossfade tail renders for seconds after it — so on the session the outgoing
    /// played its last stretch at the incoming track's level. Rendered on the
    /// segment it is sample-locked to its own track. A boost stays on the session
    /// (ApplyReplayGainScalar): boosted PCM could exceed full scale.
    /// </summary>
    private float EngineSegmentGain(int slot, string path)
    {
        if (string.Equals(_rgMode, "Off", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(path))
            return 1f;
        var tags = Volatile.Read(ref _engineRgTags[slot]);
        if (tags == null || !string.Equals(tags.Item1, path, StringComparison.OrdinalIgnoreCase))
        {
            // Read lazily: with RG off no track pays a tag read.
            var (track, album) = File.Exists(path) ? ReadReplayGainTagsCached(path) : (null, null);
            tags = Tuple.Create(path, track, album);
            Volatile.Write(ref _engineRgTags[slot], tags);
        }
        return (float)Math.Min(1.0, ReplayGainScalarFor(tags.Item2, tags.Item3));
    }

    // A ReplayGain setting changed: every live segment takes its new level (slewed).
    private void EngineApplyReplayGain()
    {
        if (!_gaplessEngine) return;
        for (var slot = 0; slot < _engineRgInput.Length; slot++)
        {
            if (Volatile.Read(ref _engineRgInput[slot]) is { } input)
                input.Item1.Gain = EngineSegmentGain(slot, input.Item2);
        }
    }

    private string? _lastRgLogLine;
    private long _lastRgLogTick;

    /// <summary>
    /// "ReplayGain.Applied" when the outcome changes. ApplyReplayGain re-runs from ~9
    /// settings handlers and at every track start with the same result, and once per
    /// tick while the pre-amp slider drags: identical lines are dropped, the rest are
    /// rate-limited to one per 250 ms.
    /// </summary>
    private void LogReplayGain(string? path, double? trackDb, double? albumDb)
    {
        if (!DebugLogger.IsEnabled) return;
        var line = $"mode={_rgMode}, file={(path == null ? "-" : Path.GetFileName(path))}, " +
                   $"trackDb={trackDb?.ToString("0.00") ?? "none"}, albumDb={albumDb?.ToString("0.00") ?? "none"}, " +
                   $"preampDb={_rgPreampDb:0.0}, appliedDb={ReplayGainAppliedDb:0.00}";
        var now = Environment.TickCount64;
        if (line == _lastRgLogLine || now - _lastRgLogTick < 250) return;
        _lastRgLogLine = line;
        _lastRgLogTick = now;
        DebugLogger.Info(DebugLogger.Category.Playback, "ReplayGain.Applied", line);
    }

    /// <summary>Re-issue the current curved volume × RG scalar so the next
    /// audible sample reflects an updated <see cref="_replayGainScalar"/>.</summary>
    private void ReapplyVolume()
    {
        if (_transitionInFlight && _currentMedia != null) return;
        var target = ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100));
        target = ApplyReplayGainScalar(target);
        ScheduleVolumeWrite(target);
    }

    private int ApplyReplayGainScalar(int curvedVolume)
    {
        // Splice engine: the attenuation renders per segment (EngineSegmentGain).
        var scalar = _gaplessEngine && _gaplessSink != null
            ? Math.Max(1.0, _replayGainScalar)
            : _replayGainScalar;
        if (Math.Abs(scalar - 1.0) < 0.0001) return curvedVolume;
        // _replayGainScalar is an AMPLITUDE ratio (10^(dB/20)), but every consumer
        // of this value is mapped to amplitude through the mmdevice cubic taper
        // afterwards (CurvedVolumeToLevelMilli / WasapiGainLevel cube ÷100, the
        // player-volume paths are re-cubed by the aout) — multiplying it in here
        // raw meant the cube applied scalar³: every ReplayGain dB landed ×3, so a
        // −8.4 dB loudness tag wrote the session to 0.055 (mixer row "5") instead
        // of 0.38. Fold in the CUBE ROOT so the taper yields exactly scalar×.
        var scaled = (int)Math.Round(curvedVolume * Math.Cbrt(scalar));
        return Math.Clamp(scaled, 0, 100);
    }

    // Cached ReplayGain tags for the currently loaded file. The values only change when
    // the track changes, but ApplyReplayGain is called from ~9 settings handlers and,
    // worse, once per tick while dragging the ReplayGain pre-amp slider — each call was
    // a blocking TagLib open+parse of the playing file on the UI thread, which on a
    // NAS/removable-drive library stalled the whole window.
    private readonly object _rgCacheLock = new();
    private string? _rgCachePath;
    private (double? track, double? album) _rgCacheValue;

    private (double? track, double? album) ReadReplayGainTagsCached(string filePath)
    {
        lock (_rgCacheLock)
        {
            if (string.Equals(_rgCachePath, filePath, StringComparison.OrdinalIgnoreCase))
                return _rgCacheValue;
        }

        var parsed = ReadReplayGainTags(filePath);

        lock (_rgCacheLock)
        {
            _rgCachePath = filePath;
            _rgCacheValue = parsed;
        }
        return parsed;
    }

    // Music video audio: the song file's tags, borrowed while its clip plays. A slot of
    // its own, so the clip's read above stays cached too (the pre-amp drag calls per tick).
    private string? _rgBorrowCachePath;
    private (double? track, double? album) _rgBorrowCacheValue;

    private (double? track, double? album) ReadBorrowedReplayGainTagsCached(string filePath)
    {
        lock (_rgCacheLock)
        {
            if (string.Equals(_rgBorrowCachePath, filePath, StringComparison.OrdinalIgnoreCase))
                return _rgBorrowCacheValue;
        }

        var parsed = ReadReplayGainTags(filePath);

        lock (_rgCacheLock)
        {
            _rgBorrowCachePath = filePath;
            _rgBorrowCacheValue = parsed;
        }
        return parsed;
    }

    /// <summary>Music video audio: true when the playing clip has no ReplayGain tags of its
    /// own and <paramref name="songFile"/> (the song behind it) should lend its tags.</summary>
    /// <remarks>Internal for tests (InternalsVisibleTo Noctis.Tests).</remarks>
    internal static bool BorrowsReplayGain((double? track, double? album) own, string? songFile) =>
        songFile != null && own.track == null && own.album == null;

    /// <summary>Read REPLAYGAIN_TRACK_GAIN / REPLAYGAIN_ALBUM_GAIN from a file
    /// via TagLib. Returns the parsed dB value (negative for attenuation).
    /// Internal for tests (InternalsVisibleTo Noctis.Tests).</summary>
    internal static (double? track, double? album) ReadReplayGainTags(string filePath)
    {
        // This runs on every track start and only wants two text values. The shared light reader
        // (the library's ReplayGain column reads the same values): a FLAC's comment block alone,
        // an MP4's freeform atoms from the moov without the cover, TagLib with lazy pictures for
        // the rest. TagLib on an MP4 materialised the cover even with lazy pictures: 182 MB of
        // large objects in a 5-minute skip session (11-29 trace).
        if (ReplayGainTags.ReadFile(filePath) is { } rg)
            return (rg.TrackGainDb, rg.AlbumGainDb);
        DebugLogger.Warn(DebugLogger.Category.Playback, "ReplayGain.TagReadFailed",
            $"unreadable now, file={Path.GetFileName(filePath)}");
        return (null, null);
    }

    public void SetCrossfade(bool enabled, int durationSeconds, AutoMixFadeCurve fadeCurve = AutoMixFadeCurve.SmoothEase, bool fadeOut = true, bool overlap = false)
    {
        if (_disposed) return;
        var durationMs = Math.Clamp(durationSeconds, 1, 12) * 1000;
        if (enabled != _crossfadeEnabled || durationMs != _crossfadeDurationMs || fadeCurve != _crossfadeFadeCurve ||
            fadeOut != _crossfadeFadeOut || overlap != _crossfadeOverlap)
            DebugLogger.Info(DebugLogger.Category.Playback, "Audio.Setting",
                $"crossfade enabled={enabled}, durationMs={durationMs}, curve={fadeCurve}, fadeOut={fadeOut}, overlap={overlap}");
        _crossfadeEnabled = enabled;
        _crossfadeDurationMs = durationMs;
        _crossfadeFadeCurve = fadeCurve;
        _crossfadeFadeOut = fadeOut;
        _crossfadeOverlap = overlap;
    }

    // ── Fade on play / pause (GitHub #73) ──
    // Pause: ramp the audible level to silence, land the pause, then put the level
    // straight back (inaudible while paused) so every other path — the next Play(),
    // a slider move, the reassert nets, the crossfade's _rampCurrentMilli baseline —
    // still sees the user's level. Resume: dip to silence, un-pause, ramp back up.
    // Each output path rides its own click-free primitive: the OS session (Windows,
    // amplitude-milli), the callback sink's per-sample gain target, or the native
    // LibVLC player volume (macOS/Linux). Both run inside _playbackLock like the
    // crossfade, with _transitionInFlight parking the slider for the ramp.
    private volatile bool _playPauseFadeEnabled;
    private int _playPauseFadeMs = 300;

    public void SetPlayPauseFade(bool enabled, int durationMs)
    {
        if (_disposed) return;
        var fadeMs = Math.Clamp(durationMs, 50, 3000);
        if (enabled != _playPauseFadeEnabled || fadeMs != _playPauseFadeMs)
            DebugLogger.Info(DebugLogger.Category.Playback, "Audio.Setting",
                $"playPauseFade enabled={enabled}, durationMs={fadeMs}");
        _playPauseFadeEnabled = enabled;
        _playPauseFadeMs = fadeMs;
    }

    private bool PlayPauseFadeArmed => _playPauseFadeEnabled && !_userMuted && _playPauseFadeMs > 0;

    /// <summary>The user's level in the amplitude-milli domain — what the crossfade lands on.</summary>
    private int UserLevelMilli() => CurvedVolumeToLevelMilli(
        ApplyReplayGainScalar(ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100))));

    private void FadeOutBeforePause()
    {
        var ms = _playPauseFadeMs;
        _transitionInFlight = true;
        try
        {
            if (ActiveCallbackSink is { } sink)
                StepSinkGain(sink, WasapiGainLevel(), 0f, ms);
            else if (_sessionVolume != null)
            {
                var start = Volatile.Read(ref _rampCurrentMilli);
                if (start <= 0) start = UserLevelMilli();
                FadeSessionLevelBlocking(start, 0, ms, CancellationToken.None);
            }
            else
                FadePlayerVolumeBlocking(_player.Volume, 0, ms);
        }
        finally { _transitionInFlight = false; }
    }

    /// <summary>Puts the level back at the user's value while paused (nothing is audible).</summary>
    private void RestoreLevelWhilePaused()
    {
        if (ActiveCallbackSink is { } sink)
            sink.SetGainTarget(WasapiGainLevel());
        else if (_sessionVolume != null)
        {
            var milli = UserLevelMilli();
            _sessionVolume.SetLevel(milli / 1000.0);
            Volatile.Write(ref _rampCurrentMilli, milli);
        }
        else
            SetPlayerVolumeInsistent(_player, GetTargetVlcVolume());
    }

    /// <summary>Silences the output right before the un-pause so the fade-in starts from zero.</summary>
    private void DipLevelBeforeResume()
    {
        if (ActiveCallbackSink is { } sink)
            sink.SetGainTarget(0f);
        else if (_sessionVolume != null)
        {
            _sessionVolume.SetLevel(0);
            Volatile.Write(ref _rampCurrentMilli, 0);
        }
        else
            SetPlayerVolumeInsistent(_player, 0);
    }

    private void FadeInAfterResume()
    {
        var ms = _playPauseFadeMs;
        _transitionInFlight = true;
        try
        {
            if (ActiveCallbackSink is { } sink)
                StepSinkGain(sink, 0f, WasapiGainLevel(), ms);
            else if (_sessionVolume != null)
                FadeSessionLevelBlocking(0, UserLevelMilli(), ms, CancellationToken.None);
            else
            {
                var target = GetTargetVlcVolume();
                FadePlayerVolumeBlocking(0, target, ms);
                SetPlayerVolumeInsistent(_player, target); // the landing must not ride a droppable write
            }
        }
        finally { _transitionInFlight = false; }
    }

    /// <summary>Eases the callback sink's gain target between two levels; the sink
    /// interpolates per sample toward each step, so this stays click-free at any pace.</summary>
    private void StepSinkGain(WasapiGainOutput sink, float from, float to, int durationMs) =>
        RunSinkGainFade(from, to, durationMs, FadeStepMs, () => _disposed, () => _userMuted, sink.SetGainTarget, Thread.Sleep);

    /// <summary>
    /// The step schedule of <see cref="StepSinkGain"/>, with the sink injected so it is testable
    /// without a device. On a callback sink the gain IS the mute (see ApplyMuteToOwner), so a
    /// mute clicked while the fade runs ends it at 0: it used to be written once and then
    /// overwritten by the next step, the icon showing muted while the music played on (a
    /// resume fade-in on Exclusive Mode). Checked again after each write, which can race the
    /// click's own write of 0. Internal for tests.
    /// </summary>
    internal static void RunSinkGainFade(float from, float to, int durationMs, int stepMs,
        Func<bool> stop, Func<bool> muted, Action<float> set, Action<int> sleep)
    {
        var steps = Math.Max(1, durationMs / Math.Max(1, stepMs));
        var sleepMs = Math.Max(1, durationMs / steps);
        for (var i = 1; i <= steps; i++)
        {
            if (stop()) return;
            if (!muted())
            {
                var eased = AutoMixFadeMath.SmoothFadeProgress((double)i / steps);
                set((float)(from + ((to - from) * eased)));
            }
            if (muted())
            {
                set(0f);
                return;
            }
            if (i < steps) sleep(sleepMs);
        }
    }

    // ── Playback speed (podcast/audiobook island) ──
    private double _playbackRate = 1.0;
    private double _pitchRatio = 1.0;

    public void SetPlaybackRate(double rate)
    {
        if (_disposed) return;
        var clamped = TempoStretchProvider.ClampRate(rate);
        if (clamped != Volatile.Read(ref _playbackRate))
            DebugLogger.Info(DebugLogger.Category.Playback, "Audio.Setting",
                $"rate={clamped:0.##}, pitchRatio={Volatile.Read(ref _pitchRatio):0.###}, engine={_gaplessEngine}");
        Volatile.Write(ref _playbackRate, clamped);
        ApplyPlaybackRateToOwner();
    }

    /// <summary>Pitch shift (engine only). Applied with the rate so both reach the sink together.</summary>
    public void SetPitchSemitones(double semitones)
    {
        if (_disposed) return;
        var ratio = PitchShiftProvider.RatioFromSemitones(semitones);
        if (ratio != Volatile.Read(ref _pitchRatio))
            DebugLogger.Info(DebugLogger.Category.Playback, "Audio.Setting",
                $"pitch semitones={semitones:0.#}, ratio={ratio:0.###}, rate={Volatile.Read(ref _playbackRate):0.##}, engine={_gaplessEngine}");
        Volatile.Write(ref _pitchRatio, ratio);
        ApplyPlaybackRateToOwner();
    }

    /// <summary>Speaker-fill upmix for multi-channel devices; a live engine sink is rebuilt in place.</summary>
    public void SetUpmixMode(string mode)
    {
        if (_disposed) return;
        var parsed = GaplessSink.ParseUpmixMode(mode);
        if (GaplessSink.UpmixMode == parsed) return;
        GaplessSink.UpmixMode = parsed;
        DebugLogger.Info(DebugLogger.Category.Playback, "Upmix.Mode", parsed.ToString());
        _gaplessSink?.RequestRebuild();
    }

    // ── Mono Audio / Balance / sleep fade (ChannelMixProvider) ──
    // The stage sits in the engine sink (Windows, Linux) and in the WASAPI callback sinks;
    // Exclusive Mode's sink runs it with mono/balance bypassed. LibVLC's own output (macOS,
    // and the classic path after an output-mode rebuild disabled the engine) has no sample
    // stage of ours: mono/balance are unavailable there, and the fade rides the volume.

    /// <summary>True while an output with the sample stage is rendering.</summary>
    private bool SampleStageActive => (_gaplessEngine && _gaplessSink != null) || ActiveCallbackSink != null;

    public bool ChannelMixAvailable =>
        !_disposed && !_exclusiveModeEnabled &&
        ((_gaplessEngine && _gaplessSink != null) || _wasapiOut != null);

    public void SetChannelMix(bool mono, double balance)
    {
        if (_disposed) return;
        var mix = ChannelMixSettings.Shared;
        var b = Math.Clamp(balance, -1.0, 1.0);
        if (mix.Mono == mono && mix.Balance == (float)b) return;
        mix.SetChannelMix(mono, b);
        DebugLogger.Info(DebugLogger.Category.Playback, "Audio.Setting",
            $"channelMix mono={mono}, balance={b:0.00}, available={ChannelMixAvailable}");
    }

    public void SetPlaybackFadeGain(double gain, int rampMs)
    {
        if (_disposed) return;
        var g = double.IsFinite(gain) ? Math.Clamp(gain, 0.0, 1.0) : 1.0;
        ChannelMixSettings.Shared.SetFadeGain(g, rampMs);
        if (SampleStageActive) return;
        // No sample stage: scale the level the classic path carries. The user's volume
        // setting itself is untouched; g = 1 puts the user's level back.
        try
        {
            if (_sessionVolume != null)
                _sessionVolume.SetLevel(UserLevelMilli() / 1000.0 * g);
            else
                SetPlayerVolumeInsistent(_player, (int)Math.Round(GetTargetVlcVolume() * g));
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "PlaybackFade.Failed", ex.Message);
        }
    }

    /// <summary>The sleep fade has already taken the output to silence: a pause then needs
    /// no play/pause fade of its own (it would only delay the pause, inaudibly).</summary>
    private bool PlaybackFadeSilenced => ChannelMixSettings.Shared.FadeGainTarget <= 0.001f;

    /// <summary>
    /// Engine: the speed is a pitch-preserving stretch in the sink's render path
    /// (LibVLC stays at 1× — it was started with --no-audio-time-stretch, so its
    /// own rate change would shift pitch). Other outputs: LibVLC's rate, which is
    /// pitch-preserving only because those media are opened with
    /// ":audio-time-stretch" (see the AddOption sites). Re-applied whenever the
    /// output owner changes, like mute.
    /// </summary>
    public bool SupportsPitch => _gaplessEngine && _gaplessSink != null;

    private void ApplyPlaybackRateToOwner()
    {
        var rate = Volatile.Read(ref _playbackRate);
        if (_gaplessEngine && _gaplessSink is { } sink)
        {
            sink.Provider.PlaybackRate = rate;
            sink.Provider.PitchRatio = Volatile.Read(ref _pitchRatio);
            try { _player.SetRate(1f); } catch { }
            try { _standbyPlayer.SetRate(1f); } catch { }
            return;
        }
        try { _player.SetRate((float)rate); } catch { }
        try { _standbyPlayer.SetRate((float)rate); } catch { }
    }

    public void SetGapless(bool enabled)
    {
        if (_disposed) return;
        if (enabled != _gaplessEnabled)
            DebugLogger.Info(DebugLogger.Category.Playback, "Audio.Setting", $"gapless={enabled}");
        _gaplessEnabled = enabled;
    }

    /// <summary>
    /// Remote streams are staged only on the splice engine: its boundary is the sink's
    /// segment queue, while the classic standby handoff and crossfade helpers take local
    /// files only (PlayInternal gates them on !isPathless).
    /// </summary>
    public bool PreparesRemoteStreams => _gaplessEngine && !_exclusiveModeEnabled;

    /// <summary>
    /// The WASAPI callback sinks (Exclusive Mode, NOCTIS_WASAPI) are single-stream: PrepareNext
    /// stages nothing there. Their 1 s queue bridges the early cold open instead: the old
    /// track's tail is already queued when the next file opens behind it (exclusive harness
    /// 11-29 on a real endpoint: nothing lost, the queue empty 12-16 ms at each seam).
    /// </summary>
    public bool CanStageNext => _wasapiOut == null && !_exclusiveModeEnabled;

    /// <inheritdoc />
    public bool IsNextStaged(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !Volatile.Read(ref _standbyPrepared)) return false;
        string path;
        try { path = IsRemoteStreamPath(filePath) ? filePath : Path.GetFullPath(filePath); }
        catch { return false; }
        return string.Equals(Volatile.Read(ref _standbyPath), path, StringComparison.OrdinalIgnoreCase);
    }

    public void PrepareNext(string filePath, long startPositionMs = -1)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath))
            return;
        // A media-server URL never passes File.Exists: open it as a location and parse
        // it over the network, like PlayInternal does. Never logged verbatim (LogName).
        var isRemote = IsRemoteStreamPath(filePath);
        if (isRemote ? !PreparesRemoteStreams : !File.Exists(filePath))
            return;

        // The WASAPI callback sinks are single-stream: standby warmup would play
        // the second player through LibVLC's own output, bypassing the sink. Skip.
        if (_wasapiOut != null || _exclusiveModeEnabled)
            return;

        var normalizedPath = isRemote ? filePath : Path.GetFullPath(filePath);
        if (_standbyPrepared &&
            string.Equals(_standbyPath, normalizedPath, StringComparison.OrdinalIgnoreCase) &&
            _standbyStartPositionMs == startPositionMs)
            return;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            var prepareStart = Environment.TickCount64;
            DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.DualPrepareStart", $"path={LogName(normalizedPath)}, startMs={startPositionMs}");

            if (_disposed || _currentMedia == null)
                return;

            // Parse OUTSIDE _playbackLock: the wait can block up to 8 s on slow media
            // (NAS, spun-down HDD) and every other playback entry point queues behind
            // the lock, so holding it here made Next/Resume/Stop wait out the parse.
            // The skip token aborts the wait so a user skip isn't held up either.
            CancellationToken cancel;
            try { cancel = _skipCts.Token; }
            catch (ObjectDisposedException) { return; }
            // _skipCts is re-armed only by the next Play(): after a pause/seek it
            // stays CANCELLED for the rest of the track, so a prepare STARTING
            // after that point captured a stale cancellation and aborted before
            // parsing — silently killing the gapless/AutoMix standby for the
            // upcoming transition (log signature: DualPrepareStart with no
            // DualPrepared, then the cold-open fallback at the seam). The token
            // models "a skip superseded THIS prepare"; a cancellation that
            // predates the prepare doesn't. Late supersedes are still handled by
            // the under-lock re-validation and the caller's CancelPreparedNext.
            if (cancel.IsCancellationRequested)
                cancel = CancellationToken.None;

            Media media;
            Func<int, int> mp3TailTrimFrames;
            bool onAvcodec;
            try
            {
                media = (isRemote ? null : DsdPcmInput.TryCreateMedia(_libVlc, normalizedPath))
                        ?? (isRemote ? null : TryCreateTrimMedia(normalizedPath))
                        ?? (isRemote ? new Media(_libVlc, normalizedPath, FromType.FromLocation) : CreateLocalMedia(normalizedPath));
                if (!isRemote)
                    ApplyReadAhead(media);
                mp3TailTrimFrames = ApplyMp3Demux(media, normalizedPath, startPositionMs);
                onAvcodec = ApplyMp3DecoderFallback(media, normalizedPath);
                CountMp3Length(normalizedPath);
                // Off the engine the playback-speed button is LibVLC's rate; only
                // media opened with time-stretch keep their pitch at ≠ 1×.
                if (!_gaplessEngine)
                    media.AddOption(":audio-time-stretch");
            }
            catch (Exception ex)
            {
                DebugLogger.Warn(DebugLogger.Category.Playback, "AutoMix.DualPrepareFailed", ex.Message);
                return;
            }

            try
            {
                if (_normalizationEnabled)
                {
                    media.AddOption(":audio-replay-gain-mode=track");
                    media.AddOption(":audio-replay-gain-preamp=0.0");
                    media.AddOption(":audio-replay-gain-default=-7.0");
                }

                var parseTask = IsCallbackMedia(media)
                    ? Task.FromResult(MediaParsedStatus.Done) // see DsdPcmInput.IsDsdMedia
                    : media.Parse(isRemote ? MediaParseOptions.ParseNetwork : MediaParseOptions.ParseLocal, timeout: 8000);
                bool parsed;
                try
                {
                    parsed = parseTask.Wait(8000, cancel) && parseTask.Result == MediaParsedStatus.Done;
                }
                catch (OperationCanceledException)
                {
                    // Superseded by a skip/track change while parsing.
                    DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.DualPrepareCancelled", "parse superseded by skip");
                    media.Dispose();
                    return;
                }
                // The same second rung as PlayInternal's (see ShouldReopenWithoutForcedDemux), so a
                // file the forced demuxer refuses prepares the way it plays. Music video clips keep
                // their own rule below (a clip without audio is left to the Play path's fallback).
                if (!isRemote && parseTask.IsCompleted && !IsVideoContainerPath(normalizedPath) &&
                    ShouldReopenWithoutForcedDemux(_avformatDemux, IsDemuxLifted(normalizedPath), IsCallbackMedia(media),
                        parseTask.Result, parsed && HasAudioTrack(media)))
                {
                    var reopened = OpenWithoutForcedDemux(normalizedPath, cancel, out var reopenStatus, out var reopenCancelled, out var reopenRung);
                    if (reopenCancelled)
                    {
                        DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.DualPrepareCancelled", "parse superseded by skip");
                        media.Dispose();
                        return;
                    }
                    DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.DualPrepareReopened",
                        $"path={LogName(normalizedPath)}, parse={parseTask.Result}, secondOpen={(reopened != null ? "Done" : reopenStatus)}, as={SecondOpenName(reopenRung)}");
                    if (reopened != null)
                    {
                        media.Dispose();
                        media = reopened;
                        if (_normalizationEnabled)
                        {
                            media.AddOption(":audio-replay-gain-mode=track");
                            media.AddOption(":audio-replay-gain-preamp=0.0");
                            media.AddOption(":audio-replay-gain-default=-7.0");
                        }
                        onAvcodec = ApplyMp3DecoderFallback(media, normalizedPath);
                        mp3TailTrimFrames = SecondOpenMp3Trim(normalizedPath, reopenRung);
                        parsed = true;
                    }
                }
                if (!parsed)
                {
                    media.Dispose();
                    DebugLogger.Warn(DebugLogger.Category.Playback, "AutoMix.DualPrepareFailed",
                        $"path={LogName(normalizedPath)}, parse={(parseTask.IsCompleted ? parseTask.Result : MediaParsedStatus.Timeout)}");
                    return;
                }
                // Music video audio: a clip with no audio stream is not staged, so the
                // handoff takes the Play path, which falls back to the song file.
                if (IsVideoContainerPath(normalizedPath) && !HasAudioTrack(media))
                {
                    media.Dispose();
                    DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.DualPrepareSkipped", $"path={LogName(normalizedPath)}, no audio stream");
                    return;
                }
            }
            catch (Exception ex)
            {
                media.Dispose();
                DebugLogger.Warn(DebugLogger.Category.Playback, "AutoMix.DualPrepareFailed", ex.Message);
                return;
            }

            WaitForStandbyInputEnd(cancel);

            var staged = false;
            try { _playbackLock.Wait(); }
            catch (ObjectDisposedException) { media.Dispose(); return; }

            try
            {
                // Re-validate under the lock — a Play/Stop or a duplicate prepare may
                // have superseded this parse while it ran unlocked.
                var duplicate = _standbyPrepared &&
                    string.Equals(_standbyPath, normalizedPath, StringComparison.OrdinalIgnoreCase) &&
                    _standbyStartPositionMs == startPositionMs;
                if (_disposed || _currentMedia == null || cancel.IsCancellationRequested || duplicate)
                {
                    if (!_disposed && !duplicate)
                        DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.DualPrepareCancelled", "superseded before store");
                    media.Dispose();
                    return;
                }

                // Reuses the standby: also takes over a tail it may still carry.
                ReleasePreparedNext(reuseStandby: true);

                _standbyMedia = media;
                _standbyPath = normalizedPath;
                _standbyStartPositionMs = startPositionMs;
                Interlocked.Exchange(ref _standbyPreparedTicksUtc, DateTime.UtcNow.Ticks);
                Interlocked.Increment(ref _standbyPrepareGeneration);
                _standbyPrepared = true;
                if (!isRemote) WarmNextFile(normalizedPath);
                // Gapless (no crossfade) pre-rolls the standby below: park it at
                // the session-open level on EVERY path, never 0 — the paused
                // pre-roll itself is what keeps the standby silent.
                //  * Shared Windows session: a 0 that lands on (or is cached into)
                //    the session silences the CURRENT track, the exact failure mode
                //    of the old handoff zeroing (see QueueInactivePlayerCleanup).
                //  * Per-player path (macOS/Linux): a parked 0 makes the whole next
                //    track hang on the handoff's single un-park write — and that
                //    write is silently lost when the long-idle standby has no live
                //    aout (libvlc_audio_set_volume returns -1; LibVLCSharp discards
                //    it). Pulse then opens the stream at the server's stream-restore
                //    level for the app, which the handoff's outgoing zeroing just
                //    taught 0 → the whole track plays silent (f7uh, Fedora 44 /
                //    PipeWire, v1.4.4). Parked at the open level, a lost un-park is
                //    merely stale by a few seconds of slider motion.
                // Crossfade / parse-only prepares keep the parked 0: their handoff
                // starts the incoming at 0 by design and fades it in live.
                var preRoll = !_gaplessEngine && _gaplessEnabled && !_crossfadeEnabled;
                // Insistent when pre-rolling: ReleasePreparedNext just cached a 0
                // into the stopped standby, and if this re-park write is dropped by
                // the one-shot guard (ramp tick / VolumeAdjust write in flight) the
                // pre-roll opens its aout with cached 0 → shared session zeroed →
                // current track silenced. Parse-only prepares keep the droppable
                // write (their cached 0 is the intended park). Engine mode: amem
                // player volume is a software gain on the PCM — pin at 100.
                if (_gaplessEngine)
                    SetPlayerVolumeInsistent(_standbyPlayer, 100);
                else if (preRoll)
                    SetPlayerVolumeInsistent(_standbyPlayer, GetSessionOpenVolume());
                else
                    SetPlayerVolumeGuarded(_standbyPlayer, 0);
                _standbyPlayer.Mute = _player.Mute;

                // Under the lock — see PlayInternal: a captured equalizer reference
                // used outside the lock races the snapshot path's Dispose.
                lock (_equalizerLock)
                {
                    if (_advancedEqEnabled && _equalizer != null)
                        _standbyPlayer.SetEqualizer(_equalizer);
                }

                if (_gaplessEngine)
                {
                    // Splice-engine staging: start decoding the next track NOW.
                    // Its PCM lands in its own segment queued behind the active
                    // one; the decoder free-runs ~2s ahead then back-pressures on
                    // the ring, and the sink crosses the boundary sample-adjacent
                    // when the active segment drains. No :start-paused (a paused
                    // input decodes nothing — VLC 3 source-verified), no volume
                    // dance (the OS session owns the sink's stream).
                    _engineStagedPath = normalizedPath;
                    EngineBeginSegment(_standbyPlayer, Math.Max(0, startPositionMs), normalizedPath,
                        EngineTrims(media, mp3TailTrimFrames), onAvcodec, SourceChannelsOf(media), SourceRateOf(media));
                    _standbyPlayer.Play(media);
                    if (startPositionMs > 0)
                    {
                        try { _standbyPlayer.Time = startPositionMs; } catch { /* input not up yet */ }
                    }
                    DebugLogger.Info(DebugLogger.Category.Playback, "GaplessEngine.Staged", $"path={LogName(normalizedPath)}");
                }
                else if (preRoll)
                {
                    // Pre-roll: open the standby input now, paused on its first
                    // frame (the same :start-paused primitive the paused-restart
                    // path relies on to never become audible). This warms the
                    // demuxer ~8s ahead so the gapless handoff resumes instead of
                    // parsing; the residual seam is the aout cold-open (see the
                    // splice engine above for the real fix).
                    media.AddOption(":start-paused");
                    _standbyPlayer.Play(media);
                    if (startPositionMs > 0)
                    {
                        // Best-effort while the input is still opening; the handoff
                        // re-applies the offset as a silent paused seek.
                        try { _standbyPlayer.Time = startPositionMs; } catch { /* input not up yet */ }
                    }
                }

                DebugLogger.Info(
                    DebugLogger.Category.Playback,
                    "AutoMix.DualPrepared",
                    $"path={LogName(normalizedPath)}, startMs={startPositionMs}, preRoll={preRoll}, elapsedMs={Environment.TickCount64 - prepareStart}");
                staged = true;
            }
            catch (Exception ex)
            {
                DebugLogger.Warn(DebugLogger.Category.Playback, "AutoMix.DualPrepareFailed", ex.Message);
                ReleasePreparedNext();
            }
            finally
            {
                _playbackLock.Release();
            }
            // The view model hands a short song off as soon as its successor is staged.
            if (staged) TickPositionSoon();
        });
    }

    /// <summary>The longest a prepare waits for the standby's last song to finish decoding.</summary>
    internal const int StandbyInputEndWaitMs = 1500;

    /// <summary>
    /// Engine: a run of very short songs stages the next one right after the last splice,
    /// while the standby player's own song (staged a moment before, maybe not even audible
    /// yet) can still be finishing its input: VLC marks the end of stream ~100 ms after the
    /// last block (harness 11-19, 0.2 s WAV). Reusing the player then abandons that segment
    /// and the whole song is skipped. Waits, off the lock, until it has ended (bounded).
    /// </summary>
    private void WaitForStandbyInputEnd(CancellationToken cancel)
    {
        if (!_gaplessEngine) return;
        var deadline = Environment.TickCount64 + StandbyInputEndWaitMs;
        var waited = false;
        while (!_disposed && !cancel.IsCancellationRequested && Environment.TickCount64 < deadline)
        {
            var seg = Volatile.Read(ref _engineSegments[EngineSlotOf(_standbyPlayer)]);
            if (!StandbyInputStillRunning(seg, Volatile.Read(ref _standbyPrepared),
                    _gaplessSink?.Provider.IsCrossfading == true))
                break;
            waited = true;
            Thread.Sleep(5);
        }
        if (waited)
            DebugLogger.Info(DebugLogger.Category.Playback, "GaplessEngine.StandbyInputWait",
                $"ms={StandbyInputEndWaitMs - Math.Max(0, deadline - Environment.TickCount64)}");
    }

    /// <summary>
    /// Whether the standby's segment is an outgoing song still taking input: not a staged
    /// song being replaced (that one is meant to go), not a crossfade's fading tail, not
    /// ended or abandoned. Pure; internal for tests.
    /// </summary>
    internal static bool StandbyInputStillRunning(GaplessTrackSegment? segment, bool standbyPrepared, bool crossfading) =>
        segment != null && !standbyPrepared && !crossfading && !segment.EndOfStream && !segment.Abandoned;

    /// <summary>One position tick now, off the timer thread (the 100 ms timer may be most of a short song).</summary>
    private void TickPositionSoon() =>
        ThreadPool.QueueUserWorkItem(_ => OnPositionTimerElapsed(null, null!));

    public void CancelPreparedNext()
    {
        if (_disposed) return;
        CancelSkipCts();

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { _playbackLock.Wait(); }
            catch (ObjectDisposedException) { return; }

            try
            {
                if (_standbyPrepared)
                    DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.Cancelled", "inactive player stopped");
                ReleasePreparedNext();
                WarmNextFile(null);
            }
            finally
            {
                _playbackLock.Release();
            }
        });
    }

    // ── Playback control ────────────────────────────────────────

    /// <summary>
    /// True when the path is a remote http(s) stream (media-server track) rather
    /// than a local file. Remote streams open with FromType.FromLocation and parse
    /// over the network; off the splice engine they never use the standby/crossfade
    /// machinery (which is built around normalized local paths and pre-parsed local
    /// media). Stream URLs can embed auth tokens, so they must never be logged or
    /// shown verbatim.
    /// </summary>
    internal static bool IsRemoteStreamPath(string path) =>
        path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>An audio-CD track path (<c>cdda:///D:/#3</c>); see <see cref="AudioCd.AudioCdPaths"/>.</summary>
    internal static bool IsAudioCdPath(string path) => AudioCd.AudioCdPaths.IsAudioCdPath(path);

    /// <summary>Paths that are not files: no File.Exists, no Path.GetFullPath, no standby pre-roll.</summary>
    // Seeks into a part of the file the disk has not read yet wait on the disk (hard-disk
    // libraries: up to 722 ms of silence per timeline click, 11-19). See PlaybackFileWarmer.
    // Swapped with _nextFileWarmer when the staged song starts (under _playbackLock); a seek
    // reading the old one for StartNow only starts a read that is done or about to stop.
    private PlaybackFileWarmer _fileWarmer = new();

    // The staged next song's file, read while the current one plays: when that song starts
    // (an album played through) its file is already in the cache, so a timeline click in
    // its first second does not wait on the disk either. Becomes _fileWarmer then.
    private PlaybackFileWarmer _nextFileWarmer = new(startDelayMs: 0);

    /// <summary>Under <c>_playbackLock</c>.</summary>
    private void WarmPlayingFile(string filePath)
    {
        var path = IsPathlessMedia(filePath) ? null : filePath;
        if (path != null && _nextFileWarmer.IsWarming(path))
            (_fileWarmer, _nextFileWarmer) = (_nextFileWarmer, _fileWarmer);
        _nextFileWarmer.Warm(null);
        _fileWarmer.Warm(path);
    }

    /// <summary>Under <c>_playbackLock</c>. Null stops it.</summary>
    private void WarmNextFile(string? filePath)
        => _nextFileWarmer.Warm(filePath == null || IsPathlessMedia(filePath) ? null : filePath);

    internal static bool IsPathlessMedia(string path) => IsRemoteStreamPath(path) || IsAudioCdPath(path);

    /// <summary>
    /// libvlc opens the whole disc from <c>cdda:///D:/</c> and picks the track through
    /// the <c>cdda-track</c> option (the same option its own sub-items carry), so the
    /// track number travels as a media option rather than in the MRL.
    /// </summary>
    internal static Media CreateAudioCdMedia(LibVLC libVlc, string path)
    {
        if (!AudioCd.AudioCdPaths.TryParseTrackPath(path, out var discMrl, out var trackNumber))
            throw new ArgumentException("Not an audio-CD track path.", nameof(path));
        var media = new Media(libVlc, discMrl, FromType.FromLocation);
        media.AddOption($":cdda-track={trackNumber}");
        return media;
    }

    /// <summary>Music video audio: a file extension the clip finder accepts (see
    /// <see cref="Helpers.MusicVideoLocator.Extensions"/>).</summary>
    internal static bool IsVideoContainerPath(string path) =>
        Helpers.MusicVideoLocator.Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>Music video audio: a clip that failed to parse, or parsed without an audio
    /// stream, plays the song file instead.</summary>
    internal static bool ShouldPlayFallback(bool parsed, bool hasAudioTrack) => !parsed || !hasAudioTrack;

    private static bool HasAudioTrack(Media media)
    {
        foreach (var t in media.Tracks)
            if (t.TrackType == TrackType.Audio) return true;
        return false;
    }

    public bool SourceExists(string filePath) =>
        !string.IsNullOrWhiteSpace(filePath) && (IsPathlessMedia(filePath) || File.Exists(filePath));

    public void Play(string filePath) => Play(filePath, null);

    public void Play(string filePath, string? fallbackPath)
    {
        if (_disposed || string.IsNullOrWhiteSpace(filePath)) return;

        var exists = IsPathlessMedia(filePath) || File.Exists(filePath);
        // Music video audio: a clip deleted since it was found plays the song file.
        if (!exists && fallbackPath != null)
        {
            filePath = fallbackPath;
            fallbackPath = null;
            exists = IsPathlessMedia(filePath) || File.Exists(filePath);
        }

        if (!exists)
        {
            PlaybackError?.Invoke(this, $"File not found: {filePath}");
            return;
        }

        DebugLogger.Info(DebugLogger.Category.Playback, "VLC.Play",
            $"path={(IsRemoteStreamPath(filePath) ? "<remote stream>" : IsAudioCdPath(filePath) ? filePath : Path.GetFileName(filePath))}");
        var warmUntil = _keepAlive?.WakeForPlayback() ?? 0;
        _currentMediaPath = filePath;
        _currentFallbackPath = fallbackPath;
        // This track supersedes one still opening: abort its header parse so the
        // worker below (queued behind it on the lock) isn't held up for up to 8 s.
        CancelOpenCts();

        // Capture on the calling thread so a competing Play() queued right after
        // cannot consume a restart-paused request meant for this call.
        var startPaused = _restartPausedRequest;
        _restartPausedRequest = false;
        // The start position too: two Play()s queued back to back (a burst of seeks that
        // each restart the input) used to share the one field, so the first worker opened at
        // the second one's position and the second at 0 (harness 11-29: three seeks 50 ms
        // apart near the end of a track, playback went back to 0:00).
        var startMs = Interlocked.Exchange(ref _pendingSeekMs, -1);
        var generation = Interlocked.Increment(ref _playRequestGeneration);

        // All heavy work on ThreadPool, serialized by the lock.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { _playbackLock.Wait(); }
            catch (ObjectDisposedException) { return; } // Dispose() ran after the _disposed check above

            try
            {
                // First play after the Linux keep-alive parked (GitHub #70): hold the real
                // stream until the restarted loop has woken the device. Under the lock so
                // a Stop/Pause queued after this Play still lands after it; a paused open
                // renders nothing, so it doesn't wait.
                var holdMs = startPaused ? 0 : VlcSilenceKeepAlive.RemainingWarmUpMs(warmUntil, Environment.TickCount64);
                if (holdMs > 0)
                {
                    DebugLogger.Info(DebugLogger.Category.Playback, "KeepAlive.WarmUpHold", $"holdMs={holdMs}");
                    Thread.Sleep(holdMs);
                    if (_disposed) return;
                }
                // A newer Play() is queued behind this one: opening this input would only be
                // heard for as long as that one takes to open (harness 11-29: a burst of three
                // seeks after the end played the middle target for ~0.6 s before the last).
                if (generation != Interlocked.Read(ref _playRequestGeneration))
                {
                    DebugLogger.Info(DebugLogger.Category.Playback, "VLC.Play.Superseded", $"path={LogName(filePath)}");
                    return;
                }
                Interlocked.Exchange(ref _pendingSeekMs, startMs);
                PlayInternal(filePath, startPaused, fallbackPath);
            }
            finally
            {
                _playbackLock.Release();
            }
        });
    }

    // A media path as log lines show it: the file name, never a full local path, and
    // never a media-server URL (those carry auth tokens). Same form as the VLC.Play line.
    private static string LogName(string path) =>
        IsRemoteStreamPath(path) ? "<remote stream>" : IsAudioCdPath(path) ? path : Path.GetFileName(path);

    /// <summary>
    /// Core playback logic. Must be called under _playbackLock on a ThreadPool thread.
    ///
    /// Sequence:
    ///   1. Create new Media + parse header while current playback can continue
    ///   2. Stop current playback (synchronous, VLC releases all buffers)
    ///   3. Dispose old Media (safe now that VLC isn't reading it)
    ///   4. Start playback
    ///
    /// Parsing is critical for M4A/ALAC. Without it, VLC may not detect
    /// the AAC/ALAC codec inside the MP4 container, causing silent playback
    /// or immediate EndReached.
    /// </summary>
    private void PlayInternal(string filePath, bool startPaused = false, string? fallbackPath = null)
    {
        try
        {
            // Cancel any in-progress fade/parse from a previous PlayInternal call
            // so rapid Next/Previous skips respond instantly.
            var sessionId = Interlocked.Increment(ref _playbackSessionId);
            _positionTimer.Stop();
            var oldCts = _skipCts;
            _skipCts = new CancellationTokenSource();
            oldCts.Cancel();
            oldCts.Dispose();
            var cancel = _skipCts.Token;
            var oldOpenCts = _openCts;
            _openCts = new CancellationTokenSource();
            oldOpenCts.Cancel();
            oldOpenCts.Dispose();
            var openCancel = _openCts.Token;

            ResetEndReachedPending();
            lock (_seekGate) { _latestSeekMs = -1; }
            Interlocked.Exchange(ref _lastKnownLengthMs, 0);

            // Any transition belonging to the previous track is superseded by this one.
            // Clearing here bounds a latched guard to a single track even if a fade
            // worker faults or is cancelled before reaching its own clear.
            _transitionInFlight = false;

            // Re-apply ReplayGain for the new track (tag read does file IO, so it
            // runs here on the worker, before the target volume is computed). If
            // the mode is "Off" this is a no-op and _replayGainScalar stays 1.0.
            _currentMediaPath = filePath;
            _currentFallbackPath = fallbackPath;
            WarmPlayingFile(filePath);
            if (!string.Equals(_rgMode, "Off", StringComparison.OrdinalIgnoreCase))
                ApplyReplayGain(_rgMode, _rgPreampDb);

            var hadPreviousMedia = _currentMedia != null;
            var targetVolume = GetTargetVlcVolume();
            var isRemote = IsRemoteStreamPath(filePath);
            var isCd = IsAudioCdPath(filePath);
            // Neither a stream nor a disc track is a file: the standby/crossfade helpers
            // compare Path.GetFullPath-normalized local paths and PrepareNext never
            // stages them for those, so both take the plain open path. The one exception
            // is a stream staged on the splice engine (see the splice below).
            var isPathless = isRemote || isCd;
            // Crossfade needs two simultaneous streams; the WASAPI callback sinks
            // are single-stream, so disable the transition fade on those paths.
            var canTransitionFade = _crossfadeEnabled && hadPreviousMedia && !IsMuted &&
                                    _wasapiOut == null && !_exclusiveModeEnabled && !_gaplessEngine &&
                                    !startPaused && !isPathless;
            var fadeOutMs = canTransitionFade && _player.IsPlaying
                ? Math.Clamp(_crossfadeDurationMs / 2, 100, 6000)
                : 0;
            var fadeInMs = canTransitionFade
                ? Math.Clamp(_crossfadeDurationMs - fadeOutMs, 100, 12000)
                : 0;

            if (canTransitionFade)
            {
                // Windows OS-session path: both players share ONE volume control, so a
                // true overlap collides on it (the transition stutter). Use the click-free
                // sequential fade instead. On the per-player path (non-Windows / OSVOL off)
                // the two volumes are independent, so the dual-stream overlap works.
                // The in-flight flag is armed here (the only place a transition actually
                // begins) and cleared on every exit path below.
                _transitionInFlight = true;
                var crossfadeStarted = _sessionVolume != null
                    ? (_crossfadeOverlap
                        ? TryStartOverlapFade(filePath, sessionId, cancel)
                        : TryStartSequentialFade(filePath, sessionId, cancel))
                    : TryStartPreparedAutoMix(filePath, targetVolume, sessionId, cancel, instantHandoff: false);
                if (crossfadeStarted)
                {
                    Interlocked.Exchange(ref _pendingSeekMs, -1);
                    return;
                }
                // The transition didn't start — fall through to the normal open path,
                // which must not run with the volume guard armed.
                _transitionInFlight = false;
            }

            // True-gapless splice engine: the next track was staged into the
            // sink by PrepareNext — its PCM is already queued sample-adjacent
            // behind the active segment, so the audible boundary needs NOTHING
            // from us. This "track change" is pure bookkeeping: swap the player
            // roles and let the outgoing segment play its tail out of the ring.
            // A remote stream qualifies too: PrepareNext stages URLs on the engine,
            // keyed by the URL itself (not a file path).
            if (_gaplessEngine && !startPaused && !isCd && hadPreviousMedia &&
                _engineStagedPath != null && _standbyMedia != null &&
                string.Equals(_engineStagedPath, isRemote ? filePath : Path.GetFullPath(filePath), StringComparison.OrdinalIgnoreCase))
            {
                // Bookkeeping-only is valid ONLY when the outgoing input already hit
                // EOF (decode-ahead). Taken mid-track (transition-mode advance at
                // fadeStart, manual Next inside the staging window) the deferred
                // Stop() below fires a flush on a LIVE segment: the ring is cleared
                // but the segment never finishes, so the provider waits on it
                // forever — permanent silence with a frozen timeline. Cut a live
                // outgoing segment over to the staged one instead (Abandon also
                // unblocks its writer before that Stop joins the decoder).
                var outgoingSeg = Volatile.Read(ref _engineSegments[EngineSlotOf(_player)]);
                // Transition-mode advance (Crossfade / AutoMix): the queue moved on
                // fade-length seconds BEFORE the outgoing's end, so a plain cut here
                // dropped that tail dead — "the last 5 seconds skip" (Discord, 08-19).
                // The engine is single-stream, so the blend is rendered by the sink
                // itself: the outgoing keeps decoding into its ring as a fading tail
                // mixed under the staged track. Cleanup of its player waits it out.
                var engineFadeMs = 0;
                if (_crossfadeEnabled && outgoingSeg != null && !outgoingSeg.IsFinished &&
                    _gaplessSink is { } fadeSink)
                {
                    var wantMs = Math.Clamp(_crossfadeDurationMs, 250, 12000);
                    if (fadeSink.Provider.BeginCrossfade(wantMs, _crossfadeFadeCurve))
                        engineFadeMs = wantMs;
                }
                if (engineFadeMs == 0 && outgoingSeg != null && !outgoingSeg.EndOfStream)
                    outgoingSeg.Abandon();
                var outgoingPlayer = _player;
                var outgoingMedia = _currentMedia;
                _player = _standbyPlayer;
                _currentMedia = _standbyMedia;
                _standbyPlayer = outgoingPlayer;
                _standbyMedia = null;
                _standbyPath = null;
                _engineStagedPath = null;
                // Its input paused on the full ring while staged (see HoldStagedInput): it goes
                // on now, with the seconds its ring holds still ahead of the speaker.
                if (_engineHeldStandby != null)
                {
                    if (ReferenceEquals(_engineHeldStandby, _player))
                    {
                        try { _player.SetPause(false); } catch { /* transitional state */ }
                        DebugLogger.Info(DebugLogger.Category.Playback, "GaplessEngine.StagedResumed", $"path={LogName(filePath)}");
                    }
                    _engineHeldStandby = null;
                }
                _standbyStartPositionMs = -1;
                Interlocked.Exchange(ref _standbyPreparedTicksUtc, 0);
                _standbyPrepared = false;
                ResetEndReachedPending();
                _transitionInFlight = false;
                _isPaused = false;
                // A pause parks the sink (the ring holds seconds); a play through
                // the splice path must un-park it or the new track renders into a
                // paused stream — silence with a moving timeline.
                _gaplessSink?.Resume();
                Interlocked.Exchange(ref _pendingSeekMs, -1);
                StartPositionTimer();
                DebugLogger.Info(DebugLogger.Category.Playback, "GaplessEngine.Spliced",
                    $"path={LogName(filePath)}, crossfadeMs={engineFadeMs}");
                // Outgoing input already hit EOF (decode-ahead) — the deferred
                // Stop() cannot block on a writer, and its segment keeps playing
                // from the ring untouched. A crossfading tail must keep its decoder
                // alive for the whole fade, so the stop waits that long extra.
                QueueInactivePlayerCleanup(_standbyPlayer, outgoingMedia, sessionId,
                    extraDelayMs: engineFadeMs > 0 ? engineFadeMs + 500 : 0);
                // A short song stages its successor at once (the view model, on this tick).
                TickPositionSoon();
                return;
            }
            var warmReopen = false;
            if (_gaplessEngine)
            {
                // The reopen off damaged MP3 data (see ReopenPastDamage): the ended segment
                // keeps playing and the reopened input queues behind it.
                if (Interlocked.Exchange(ref _engineWarmReopenSegment, null) is { } kept && !kept.Abandoned &&
                    _gaplessSink is { } warmSink && ReferenceEquals(warmSink.Provider.ActiveSegment, kept))
                {
                    warmSink.Provider.ClearPending();
                    warmReopen = true;
                    DebugLogger.Info(DebugLogger.Category.Playback, "Decoder.WarmReopen",
                        $"bufferedMs={kept.BufferedSamples / Math.Max(1, kept.Channels) * 1000L / kept.SampleRate}, atMs={Interlocked.Read(ref _pendingSeekMs)}");
                }
                else
                {
                    // Manual skip / fresh play on the engine: drop everything queued
                    // (also unblocks writers before the Stop below joins decoders).
                    EngineClearAll();
                }
            }

            // Gapless: no crossfade, but the next track was prepared on the
            // standby player — hand off to it instantly at full volume instead
            // of the audible stop/parse/start path.
            if (!canTransitionFade && !startPaused && !isPathless && _gaplessEnabled && hadPreviousMedia && !_standbyPrepared && !warmReopen)
            {
                // No standby to hand off to — the audible cold open below is the
                // seam. Logged so a "gapless still gaps" report can be tied to a
                // dead prepare (see AutoMix.DualPrepareCancelled) from the log.
                DebugLogger.Info(DebugLogger.Category.Playback, "Gapless.ColdFallback", "no prepared standby");
            }
            if (!canTransitionFade && !startPaused && !isPathless && _gaplessEnabled && _standbyPrepared && hadPreviousMedia &&
                TryStartPreparedAutoMix(filePath, targetVolume, sessionId, cancel, instantHandoff: true))
            {
                Interlocked.Exchange(ref _pendingSeekMs, -1);
                return;
            }

            if (!canTransitionFade && _standbyPrepared)
                ReleasePreparedNext();

            // 1. Create and parse the new media before fading/stopping the old one.
            // This keeps AutoMix transitions clean: the next track is already picked
            // and decoder-ready before the audible handoff starts.
            // Remote media-server streams are locations, not paths, and their
            // headers must be parsed over the network.
            var media = isCd
                ? CreateAudioCdMedia(_libVlc, filePath)
                // DSD: decoded to PCM here, LibVLC 3 has no DSD decoder (see DsdPcmInput).
                : (isRemote ? null : DsdPcmInput.TryCreateMedia(_libVlc, filePath))
                  // AAC / Opus / Vorbis encoder trims: served without them, the engine trims (see ContainerGaplessInfo).
                  ?? (isRemote || fallbackPath != null ? null : TryCreateTrimMedia(filePath))
                  ?? (isRemote ? new Media(_libVlc, filePath, FromType.FromLocation) : CreateLocalMedia(filePath));
            if (!isCd && !isRemote)
                ApplyReadAhead(media);
            // Off the engine the playback-speed button is LibVLC's rate; only media
            // opened with time-stretch keep their pitch at ≠ 1× (scaletempo is a
            // pass-through at 1×, and it is VLC's own default filter).
            if (!_gaplessEngine)
                media.AddOption(":audio-time-stretch");
            // The MP3 demuxer the play will use is chosen before the pre-parse (as PrepareNext
            // does), so the parse checks that one: a LAME MP3 from its start plays on VLC's own
            // demuxer, and avformat's guess (see ShouldReopenWithoutForcedDemux) must not fail
            // it there. A seek landing during the parse opens it at that position all the same.
            var mp3TailTrimFrames = isPathless ? NoMp3Trim : ApplyMp3Demux(media, filePath, Interlocked.Read(ref _pendingSeekMs));

            // Parse the file header synchronously. This reads container
            // metadata (codec, sample rate, duration, channel layout).
            // Without this, M4A/ALAC/AAC can fail to decode.
            // Waits on the open token, not the skip token: a pause, seek or queue
            // edit landing mid-parse must not abort the track being opened.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(openCancel);
            cts.CancelAfter(8000);
            var parseStarted = Stopwatch.GetTimestamp();
            var parseTask = IsCallbackMedia(media)
                ? Task.FromResult(MediaParsedStatus.Done) // see DsdPcmInput.IsDsdMedia
                : media.Parse(isRemote ? MediaParseOptions.ParseNetwork : MediaParseOptions.ParseLocal, timeout: 8000);
            var clipParseTimedOut = false;
            try
            {
                parseTask.Wait(cts.Token);
            }
            catch (OperationCanceledException) when (openCancel.IsCancellationRequested)
            {
                // Superseded by a newer Play() or a Stop() — abort cleanly
                DebugLogger.Info(DebugLogger.Category.Playback, "VLC.Play.Aborted",
                    $"session={sessionId}, reason=parseCancelled, path={LogName(filePath)}");
                media.Dispose();
                return;
            }
            catch (OperationCanceledException) when (fallbackPath != null)
            {
                // Music video audio: a clip whose parse hangs falls back like a broken one.
                clipParseTimedOut = true;
            }

            var parseResult = clipParseTimedOut ? MediaParsedStatus.Timeout : parseTask.Result;
            // Music video audio: a clip that won't open or has no audio stream plays the
            // song file instead of skipping the song. Decided here on the worker, with the
            // song file getting its own parse budget and its own ReplayGain.
            if (fallbackPath != null &&
                ShouldPlayFallback(parseResult == MediaParsedStatus.Done,
                    parseResult == MediaParsedStatus.Done && HasAudioTrack(media)))
            {
                DebugLogger.Info(DebugLogger.Category.Playback, "MusicVideoAudio.Fallback",
                    $"clip={LogName(filePath)}, parse={parseResult}");
                media.Dispose();
                filePath = fallbackPath;
                fallbackPath = null;
                _currentMediaPath = filePath;
                _currentFallbackPath = null;
                WarmPlayingFile(filePath);
                if (!string.Equals(_rgMode, "Off", StringComparison.OrdinalIgnoreCase))
                    ApplyReplayGain(_rgMode, _rgPreampDb);
                targetVolume = GetTargetVlcVolume();

                media = DsdPcmInput.TryCreateMedia(_libVlc, filePath) ?? TryCreateTrimMedia(filePath)
                    ?? CreateLocalMedia(filePath);
                ApplyReadAhead(media);
                if (!_gaplessEngine)
                    media.AddOption(":audio-time-stretch");
                mp3TailTrimFrames = ApplyMp3Demux(media, filePath, Interlocked.Read(ref _pendingSeekMs));
                using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                fallbackCts.CancelAfter(8000);
                parseStarted = Stopwatch.GetTimestamp();
                parseTask = IsCallbackMedia(media)
                    ? Task.FromResult(MediaParsedStatus.Done)
                    : media.Parse(MediaParseOptions.ParseLocal, timeout: 8000);
                try
                {
                    parseTask.Wait(fallbackCts.Token);
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    media.Dispose();
                    return;
                }
                parseResult = parseTask.Result;
            }
            // A local file the forced avformat demuxer could not open, or opened as something
            // with no audio in it: open it once more on VLC's own demuxers before giving up on it.
            if (!isPathless && fallbackPath == null &&
                ShouldReopenWithoutForcedDemux(_avformatDemux, IsDemuxLifted(filePath), IsCallbackMedia(media),
                    parseResult, parseResult == MediaParsedStatus.Done && HasAudioTrack(media)))
            {
                var firstMs = (long)Stopwatch.GetElapsedTime(parseStarted).TotalMilliseconds;
                var reopenStarted = Stopwatch.GetTimestamp();
                var reopened = OpenWithoutForcedDemux(filePath, openCancel, out var reopenStatus, out var reopenCancelled, out var reopenRung);
                if (reopenCancelled)
                {
                    DebugLogger.Info(DebugLogger.Category.Playback, "VLC.Play.Aborted",
                        $"session={sessionId}, reason=parseCancelled, path={LogName(filePath)}");
                    media.Dispose();
                    return;
                }
                var reopenMs = (long)Stopwatch.GetElapsedTime(reopenStarted).TotalMilliseconds;
                LogParseNotDone(filePath, parseResult, firstMs, reopened != null
                    ? $"plays on {SecondOpenName(reopenRung)} (parsed in {reopenMs} ms)"
                    : $"second open: parse={(reopenStatus == MediaParsedStatus.Done ? "Done, no audio stream" : reopenStatus)}");
                LogForcedDemuxDiagnosticsLater(filePath);
                if (reopened != null)
                {
                    media.Dispose();
                    media = reopened;
                    parseResult = MediaParsedStatus.Done;
                    mp3TailTrimFrames = SecondOpenMp3Trim(filePath, reopenRung);
                }
                else if (parseResult == MediaParsedStatus.Failed)
                {
                    media.Dispose();
                    PlaybackError?.Invoke(this, ParseFailedError(filePath));
                    return;
                }
            }
            if (parseResult != MediaParsedStatus.Done)
            {
                // Parsing failed or timed out — file may be corrupted. Stream URLs
                // can embed auth tokens, so never echo them into the error surface.
                media.Dispose();
                if (!isPathless)
                    LogParseNotDone(filePath, parseResult, (long)Stopwatch.GetElapsedTime(parseStarted).TotalMilliseconds);
                PlaybackError?.Invoke(this, isRemote
                    ? "Could not open the remote stream. Check the server connection."
                    : ParseFailedError(filePath));
                return;
            }

            // 2. Stop current playback — synchronous when off VLC's event thread.
            // After EndReached, IsPlaying is already false, but VLC can still be
            // holding the ended media. Stop whenever media exists so sequential
            // queue playback starts the next item from a clean player state.
            if (_currentMedia != null || _player.IsPlaying || _isPaused)
            {
                if (fadeOutMs > 0)
                    FadePlayerVolumeBlocking(_player.Volume, 0, fadeOutMs, cancel);

                _player.Stop();
                // The old input's EndReached runs on its input thread, which Stop() joins, so
                // nothing it armed can land after this. One landing while this track was being
                // parsed read the NEW session id and would end this track 1.2 s in.
                ResetEndReachedPending();
            }

            // 3. Dispose old media AFTER stop so VLC isn't reading from it
            var oldMedia = _currentMedia;
            _currentMedia = media;
            oldMedia?.Dispose();
            _isPaused = false;

            // 4. Apply loudness normalization via ReplayGain tags (static per-track).
            //    IMPORTANT: The previous implementation used VLC's "normvol" audio
            //    filter, which is a real-time AGC (automatic gain control). It analyzes
            //    a sliding window of audio buffers and adjusts gain dynamically — this
            //    causes audible "pumping" on music with high dynamic range (e.g. beat
            //    drops). ReplayGain reads pre-computed loudness metadata from the file
            //    and applies a fixed gain offset for the entire track — no real-time
            //    volume fluctuation.
            if (_normalizationEnabled)
            {
                _currentMedia.AddOption(":audio-replay-gain-mode=track");
                _currentMedia.AddOption(":audio-replay-gain-preamp=0.0");
                _currentMedia.AddOption(":audio-replay-gain-default=-7.0");
            }

            // Restart requested while paused (drag-to-start / Previous): open the
            // new input paused on its first frame so the restart never becomes
            // audible playback.
            if (startPaused)
                _currentMedia.AddOption(":start-paused");

            // Start position (restore-resume / per-track start time / ended-seek
            // restart): open the demuxer AT the position via :start-time instead
            // of seeking after Play(). Play-from-0 + in-place SetTime fired a
            // post-open seek on every restored play, and on VLC 3's WASAPI aout an
            // in-place seek can wedge the output clock permanently ~600ms late
            // ("playback too late" → up-sampling → "buffer too late: dropped",
            // once per second until the aout is rebuilt) — the hi-res 96k→48k
            // field report. Opening at the position never flushes, so that trigger
            // disappears (and the engine's ring never holds pre-seek frames).
            var pendingMs = Interlocked.Exchange(ref _pendingSeekMs, -1);
            if (pendingMs > 0)
                _currentMedia.AddOption(FormattableString.Invariant($":start-time={pendingMs / 1000.0:0.###}"));
            var onAvcodec = ApplyMp3DecoderFallback(_currentMedia, filePath);
            if (!isPathless) CountMp3Length(filePath);

            // Exclusive mode: open/reuse the device sink at this track's source
            // rate and pin the output format before the aout starts.
            if (_exclusiveModeEnabled && _wasapiOut == null && OperatingSystem.IsWindows())
            {
                PrepareExclusiveOutputFor(_currentMedia);
                // No output at all: it turned Exclusive Mode off and rebuilt the players on
                // shared output (resumeTrack: false, it must not nest a resume), which
                // disposed this Media with them. Open the same track once more on the
                // rebuilt players, at the same start position and paused state. Exclusive
                // Mode is off now, so the reopen cannot come back here.
                if (_currentMedia == null && !_exclusiveModeEnabled)
                {
                    DebugLogger.Info(DebugLogger.Category.Playback, "VLC.Play.Reopen",
                        $"session={sessionId}, reason=exclusiveFallback, path={LogName(filePath)}");
                    Interlocked.Exchange(ref _pendingSeekMs, pendingMs);
                    PlayInternal(filePath, startPaused, fallbackPath);
                    return;
                }
                // A head block at an open position is cut like one after a seek (ExclusiveSeekTrim).
                _exclusiveSeekTrim.Open(FlacSeekTrimEnabled ? FlacFixedBlockFrames(filePath) : 0, _exclusiveRateConverted, pendingMs);
            }

            // 5. Start playback
            if (_gaplessEngine)
            {
                // Seed the segment base with the start position (restore-resume,
                // per-track start time, ended-restart): the engine's position is
                // sink-derived (base + consumed), and only Seek() used to set
                // _enginePendingBaseMs. Started mid-track with base 0, audio
                // played from the saved position while the timeline counted up
                // from 0:00 (and a later pause persisted that bogus position).
                // EngineBeginSegment stores the base in both the segment and
                // _enginePendingBaseMs, so an input-open flush re-bases to the
                // same value the :start-time open actually begins at.
                EngineBeginSegment(_player, Math.Max(0, pendingMs), filePath, EngineTrims(_currentMedia, mp3TailTrimFrames), onAvcodec,
                    SourceChannelsOf(_currentMedia), SourceRateOf(_currentMedia));
                // Pause parks the sink; a fresh play must un-park it (pause → pick
                // a new track otherwise renders into a paused stream: silence with
                // a moving timeline, track after track). Paused restarts stay
                // parked — Resume() un-parks when the user actually resumes.
                if (!startPaused)
                    _gaplessSink?.Resume();
            }
            Interlocked.Exchange(ref _lastPlayStartTicksUtc, DateTime.UtcNow.Ticks);
            _player.Play(_currentMedia);
            if (startPaused)
                _isPaused = true; // input opens paused (:start-paused) — keep reported state in sync

            // Re-apply volume curve and equalizer after starting new media
            if (fadeInMs > 0)
            {
                // Single-player approximation of crossfade: fade out old track, then fade in new one.
                // NOT to targetVolume: on the OS-session path _player.Volume IS the shared
                // mmdevice session and targetVolume is 100 there, so the incoming track would
                // swell to FULL session volume and only snap down to the slider level when the
                // reassert below lands. Fade to the session-open equivalent of the user's level
                // instead (on non-session paths GetSessionOpenVolume == targetVolume already).
                SetPlayerVolumeGuarded(_player, 0);
                FadePlayerVolumeBlocking(0, GetSessionOpenVolume(), fadeInMs, cancel);
            }
            else if (ActiveCallbackSink != null || _gaplessEngine)
            {
                // Callback sink (Exclusive Mode / WASAPI gain / splice engine): the sink owns gain.
                // _player.Volume must stay pinned at 100 so libVLC's software mixer does
                // not scale the PCM before it reaches amem — GainSampleProvider then
                // applies the user level once. This branch has to come *before* the
                // _sessionVolume check: on Windows _sessionVolume is non-null by default,
                // so the session branch below used to win and wrote the user's level here
                // too, attenuating twice (~-5 dB extra at slider 30) and making the
                // "bit-perfect" claim false at any level under 100.
                SetPlayerVolumeGuarded(_player, 100);
            }
            else if (_sessionVolume != null)
            {
                // Windows mmdevice: _player.Volume IS the OS session, so setting it to
                // 100 (targetVolume) opens the new track's session at full volume — the
                // "volume blips to full for ~1s on track change" bug, because the float
                // reassert below only catches up once the new session appears. Open it
                // at the user's current level instead (the same trick the crossfade uses
                // to start a player without an open-blip); the reassert then refines to
                // the exact float.
                var milli = Volatile.Read(ref _rampCurrentMilli);
                if (milli < 0)
                    milli = CurvedVolumeToLevelMilli(
                        ApplyReplayGainScalar(ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100))));
                SetPlayerVolumeGuarded(_player, MilliToPlayerVolume(milli));
            }
            else
            {
                // Native output (macOS/Linux): the audio device opens cold and drops the
                // first buffers — the clipped track start. Fade in from silence across
                // the warmup so the onset isn't an abrupt cut. Bails if the track changes.
                SetPlayerVolumeGuarded(_player, 0);
                FadePlayerVolumeFadeIn(targetVolume, TrackStartFadeMs, _currentMedia);
            }
            _transitionInFlight = false;

            // SetEqualizer stays under the lock: the snapshot path can Dispose the
            // shared equalizer concurrently, so a reference captured then used
            // outside the lock could be freed mid-call (native use-after-free).
            lock (_equalizerLock)
            {
                if (_advancedEqEnabled && _equalizer != null)
                    _player.SetEqualizer(_equalizer);
            }

            // 6. Start position timer and fire initial duration update after brief delay
            // (paused restarts leave it stopped, exactly like Pause() does)
            if (!startPaused)
                StartPositionTimer();

            // The new output session opens at 100% — push the user level onto it
            // as soon as it appears so there's no full-volume blip on track start.
            ScheduleSessionVolumeReassert(sessionId);
            ScheduleMuteIntentReassert(sessionId);

            // Poll for accurate duration shortly after playback starts
            // VLC may not report accurate duration until decoding begins
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(150);
                if (!_disposed && sessionId == CurrentSessionId && _player.IsPlaying)
                {
                    var len = CurrentLengthMs();
                    if (len > 0)
                    {
                        var dur = TimeSpan.FromMilliseconds(len);
                        DurationResolved?.Invoke(this, dur);
                    }
                }
            });
        }
        catch (Exception ex)
        {
            PlaybackError?.Invoke(this, $"Playback error: {ex.Message}");
        }
    }

    /// <summary>
    /// Start the prepared standby player and swap it in. With
    /// <paramref name="instantHandoff"/> false this is the AutoMix crossfade
    /// (standby fades in while the outgoing player fades out); with true it is
    /// the gapless handoff — the standby starts at full volume immediately and
    /// the (ended) outgoing player is silenced, no fade.
    /// </summary>
    private bool TryStartPreparedAutoMix(string filePath, int targetVolume, long sessionId, CancellationToken cancel, bool instantHandoff)
    {
        var normalizedPath = IsPathlessMedia(filePath) ? filePath : Path.GetFullPath(filePath);
        if (!_standbyPrepared ||
            _standbyMedia == null ||
            string.IsNullOrWhiteSpace(_standbyPath) ||
            !string.Equals(_standbyPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.FallbackSinglePlayer", $"path={Path.GetFileName(filePath)}");
            return false;
        }

        try
        {
            ResetEndReachedPending();
            // Cancel any in-flight slider trailing write so it can't fire mid-crossfade
            // and fight the fade's direct _player.Volume writes.
            lock (_volumeWriteLock)
            {
                _volumeTrailingCts?.Cancel();
                _volumeTrailingCts?.Dispose();
                _volumeTrailingCts = null;
                _pendingVolumeTarget = -1;
            }
            // Park the volume ramp so it can't fight the crossfade's direct fades.
            Volatile.Write(ref _rampTargetMilli, Volatile.Read(ref _rampCurrentMilli));

            // Gapless handoff starts the incoming track at the user's current level
            // right away; the crossfade starts it silent and fades it in. Opening at
            // the level (not full) is what stops the OS-session path from blipping to
            // 100% on every track change — see GetSessionOpenVolume. Insistent: a
            // non-pre-rolled standby is parked at 0 from PrepareNext, so this write
            // getting dropped by the guard means the whole incoming track opens
            // silent (a pre-rolled one is parked at the session-open level, where a
            // dropped write is merely stale by a few seconds of slider motion).
            SetPlayerVolumeInsistent(_standbyPlayer, instantHandoff ? GetSessionOpenVolume() : 0);
            _standbyPlayer.Mute = _player.Mute;

            var preparedAgeMs = (DateTime.UtcNow.Ticks - Interlocked.Read(ref _standbyPreparedTicksUtc)) / TimeSpan.TicksPerMillisecond;

            DebugLogger.Info(
                DebugLogger.Category.Playback,
                instantHandoff ? "Gapless.DualStarted" : "AutoMix.DualStarted",
                $"path={Path.GetFileName(filePath)}, durationMs={_crossfadeDurationMs}, curve={_crossfadeFadeCurve}, preparedAgeMs={preparedAgeMs}");

            var startMs = Math.Max(_standbyStartPositionMs, Interlocked.Read(ref _pendingSeekMs));
            var standbyPreRolled = IsStandbyPreRolled();

            // Pre-rolled standby is parked on its first frame: apply any start
            // offset as a silent paused seek before it resumes (both the instant
            // handoff and the crossfade variant resume it below).
            if (standbyPreRolled && startMs > 0)
            {
                try { _standbyPlayer.Time = startMs; } catch { /* input still opening */ }
            }

            if (instantHandoff && standbyPreRolled)
            {
                // Let the outgoing input play its real tail out before resuming.
                // Resuming a warm pipeline is what keeps the seam small; the old
                // cold Play() here took longer than the handoff lead and left
                // 100-400ms of recorded silence between tracks. Resuming without
                // the wait is just as wrong: the incoming would overlay the
                // outgoing's final ~0.5s (one shared session — both audible).
                WaitForOutgoingTrackEnd(cancel);
                if (cancel.IsCancellationRequested || _disposed)
                {
                    ReleasePreparedNext();
                    return false;
                }
            }

            Interlocked.Exchange(ref _lastPlayStartTicksUtc, DateTime.UtcNow.Ticks);
            StartOrResumeStandby(standbyPreRolled);

            if (!standbyPreRolled && startMs > 0)
                _standbyPlayer.Time = startMs;

            if (!WaitForStandbyPlaybackReady(_standbyPlayer, sessionId, cancel, out var warmupElapsedMs))
            {
                DebugLogger.Warn(
                    DebugLogger.Category.Playback,
                    "AutoMix.FallbackSinglePlayer",
                    $"standby not ready; warmupElapsedMs={warmupElapsedMs}");
                ReleasePreparedNext();
                return false;
            }

            DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.DualWarmupReady", $"elapsedMs={warmupElapsedMs}, state={_standbyPlayer.State}");

            if (instantHandoff)
            {
                // The outgoing track is at (or within a beat of) its end —
                // silence it so the incoming audio is the only thing audible.
                // Per-player path ONLY: on Windows mmdevice both players share
                // ONE volume control (the process audio session), so zeroing the
                // outgoing here also zeroes the just-started incoming — and when
                // the incoming's aout hasn't opened yet, its finalVolume write
                // below is cached inside VLC instead of hitting the session,
                // which then sits at 0 until the reassert lands: the intermittent
                // clipped start of the next track. The outgoing is at its end and
                // deferred cleanup Stop()s it, so skipping the zero is inaudible.
                if (_sessionVolume == null)
                    SetPlayerVolumeGuarded(_player, 0);
            }
            else
            {
                FadeDualPlayerVolumesBlocking(
                    _player,
                    _standbyPlayer,
                    _player.Volume,
                    targetVolume,
                    _crossfadeDurationMs,
                    _crossfadeFadeCurve,
                    cancel);
            }

            // Open level (not full) so the swapped-in player doesn't re-blip the
            // OS session to 100% before the reassert lands — see GetSessionOpenVolume.
            var finalVolume = GetSessionOpenVolume();
            if (cancel.IsCancellationRequested || _disposed)
            {
                SetPlayerVolumeInsistent(_player, finalVolume);
                // Cancel may have no follow-up Play(): disarm the transition guard so
                // the volume setters aren't swallowed until the next track change.
                _transitionInFlight = false;
                ReleasePreparedNext();
                return true;
            }

            var outgoingPlayer = _player;
            var outgoingMedia = _currentMedia;
            _player = _standbyPlayer;
            SetPlayerVolumeInsistent(_player, finalVolume);
            _currentMedia = _standbyMedia;
            _standbyPlayer = outgoingPlayer;
            _standbyMedia = null;
            _standbyPath = null;
            _standbyStartPositionMs = -1;
            Interlocked.Exchange(ref _standbyPreparedTicksUtc, 0);
            _standbyPrepared = false;
            // The outgoing track can hit its real end during warmup/fade (gapless hands
            // off ~0.3 s before the end) and arm the grace deadline with the incoming
            // session's id — clear it post-swap like the sequential/overlap paths do,
            // or TrackEnded fires 1.2 s in and double-advances the queue.
            ResetEndReachedPending();

            // Crossfade just wrote finalVolume directly to _player.Volume — sync
            // the throttle deadband baseline so the next slider write isn't
            // erroneously suppressed (or accepted) by a stale _lastWrittenVolume.
            lock (_volumeWriteLock)
            {
                _volumeTrailingCts?.Cancel();
                _volumeTrailingCts?.Dispose();
                _volumeTrailingCts = null;
                _pendingVolumeTarget = -1;
                _lastWrittenVolume = finalVolume;
            }

            _transitionInFlight = false;
            _isPaused = false;
            StartPositionTimer();

            // Restore the user level on the session after the crossfade (the fade
            // drove the session volume up to full as the incoming track came in).
            ScheduleSessionVolumeReassert(sessionId);
            ScheduleMuteIntentReassert(sessionId);

            DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.PlayerSwapCommitted", $"session={sessionId}");
            QueueInactivePlayerCleanup(_standbyPlayer, outgoingMedia, sessionId);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(150);
                if (!_disposed && sessionId == CurrentSessionId && _player.IsPlaying)
                {
                    var len = CurrentLengthMs();
                    if (len > 0)
                        DurationResolved?.Invoke(this, TimeSpan.FromMilliseconds(len));
                }
            });

            return true;
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "AutoMix.FallbackSinglePlayer", ex.Message);
            ReleasePreparedNext();
            return false;
        }
    }

    /// <summary>
    /// Windows OS-session crossfade — a click-free SEQUENTIAL fade. On mmdevice both
    /// MediaPlayers share ONE volume control (the process audio session), so a true
    /// overlap is impossible: driving both at once collides on that single control,
    /// which is the source of the transition stutter. Instead this fades the outgoing
    /// out, hands off to the pre-decoded standby (opened at volume 0 so its session
    /// starts silent — no blip), then fades the incoming in. Only one stream is ever
    /// audible, and both fades ride the OS session level (sample-accurate, click-free).
    /// Caller guarantees a prepared standby for filePath and _sessionVolume != null;
    /// returns false (uncommitted) when the standby isn't usable so the caller can fall
    /// back to the single-player path.
    /// </summary>
    private bool TryStartSequentialFade(string filePath, long sessionId, CancellationToken cancel)
    {
        var normalizedPath = Path.GetFullPath(filePath);
        if (_sessionVolume is not { } sessionVolume ||
            !_standbyPrepared || _standbyMedia == null ||
            string.IsNullOrWhiteSpace(_standbyPath) ||
            !string.Equals(_standbyPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            DebugLogger.Info(DebugLogger.Category.Playback, "Crossfade.FallbackSinglePlayer", $"path={Path.GetFileName(filePath)}");
            return false;
        }

        try
        {
            ResetEndReachedPending();
            // Park the slider ramp + any trailing write so they can't fight the fade.
            lock (_volumeWriteLock)
            {
                _volumeTrailingCts?.Cancel();
                _volumeTrailingCts?.Dispose();
                _volumeTrailingCts = null;
                _pendingVolumeTarget = -1;
            }
            Volatile.Write(ref _rampTargetMilli, Volatile.Read(ref _rampCurrentMilli));

            var userMilli = CurvedVolumeToLevelMilli(
                ApplyReplayGainScalar(ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100))));
            var startMilli = Math.Clamp(Volatile.Read(ref _rampCurrentMilli), 0, 1000);
            if (startMilli <= 0) startMilli = userMilli;
            int fadeOutMs, fadeInMs;
            if (_crossfadeFadeOut)
            {
                // Crossfade: split the duration into a fade-out then a fade-in (brief dip).
                fadeOutMs = Math.Clamp(_crossfadeDurationMs / 2, 100, 6000);
                fadeInMs = Math.Clamp(_crossfadeDurationMs - fadeOutMs, 100, 12000);
            }
            else
            {
                // AutoMix no-silence handoff: the caller already held the outgoing track
                // until it was nearly over, so only a short click-safe dip is needed before
                // the swap; the incoming then fades in over the full duration. No dead air.
                fadeOutMs = 150;
                fadeInMs = Math.Clamp(_crossfadeDurationMs, 100, 12000);
            }

            DebugLogger.Info(DebugLogger.Category.Playback, "Crossfade.SeqStart",
                $"path={Path.GetFileName(filePath)}, durationMs={_crossfadeDurationMs}, fadeOut={_crossfadeFadeOut}, fadeOutMs={fadeOutMs}, fadeInMs={fadeInMs}");

            // 1. Fade the outgoing out via the OS session (only it is audible → no collision).
            FadeSessionLevelBlocking(startMilli, 0, fadeOutMs, cancel);
            if (_disposed || cancel.IsCancellationRequested)
            {
                sessionVolume.SetLevel(userMilli / 1000.0); // a new Play() cancelled us; restore + let it take over
                // The cancel may come from pause/seek/settings with NO follow-up Play():
                // resync the ramp baseline to the restore (the cancelled fade left it at 0,
                // which the seek duck would later "restore" as silence) and disarm the
                // transition guard so the volume setters aren't swallowed until next track.
                Volatile.Write(ref _rampCurrentMilli, userMilli);
                _transitionInFlight = false;
                ReleasePreparedNext();
                return true;
            }

            // 2. Stop the outgoing, start the pre-decoded standby. Force its volume to 0
            //    first so LibVLC opens the new session silent (no full-volume blip).
            var outgoingPlayer = _player;
            var outgoingMedia = _currentMedia;

            try { _standbyPlayer.Volume = 0; } catch { }
            _standbyPlayer.Mute = _player.Mute;
            Interlocked.Exchange(ref _lastPlayStartTicksUtc, DateTime.UtcNow.Ticks);
            _standbyPlayer.Play(_standbyMedia);
            var seekMs = Math.Max(_standbyStartPositionMs, Interlocked.Read(ref _pendingSeekMs));
            if (seekMs > 0) _standbyPlayer.Time = seekMs;

            if (!WaitForStandbyPlaybackReady(_standbyPlayer, sessionId, cancel, out var warmupMs))
            {
                DebugLogger.Warn(DebugLogger.Category.Playback, "Crossfade.FallbackSinglePlayer", $"standby not ready; warmupMs={warmupMs}");
                try { _standbyPlayer.Stop(); } catch { }
                sessionVolume.SetLevel(userMilli / 1000.0);
                ReleasePreparedNext();
                return false;
            }

            // 3. Swap → the standby becomes the active player.
            _player = _standbyPlayer;
            _currentMedia = _standbyMedia;
            _standbyPlayer = outgoingPlayer;
            _standbyMedia = null;
            _standbyPath = null;
            _standbyStartPositionMs = -1;
            Interlocked.Exchange(ref _standbyPreparedTicksUtc, 0);
            _standbyPrepared = false;
            _isPaused = false;
            ResetEndReachedPending();

            // AutoMix's no-silence handoff fades the incoming in from an audible floor
            // (not silence) so there's no dead-air gap when the outgoing stops; plain
            // Crossfade keeps its intentional from-zero dip.
            var fadeInFromMilli = _crossfadeFadeOut ? 0 : (int)Math.Round(userMilli * NoSilenceFadeInFloor);

            // The incoming opened its own OS session — drop the outgoing's dead one and
            // wait (briefly) until the new session is controllable so the fade-in applies.
            // It plays silent (player volume 0) during this poll, so there's nothing to hear yet.
            sessionVolume.Invalidate();
            for (var waited = 0; waited < 400 && !sessionVolume.SetLevel(fadeInFromMilli / 1000.0); waited += 10)
            {
                if (_disposed || cancel.IsCancellationRequested) break;
                Thread.Sleep(10);
            }

            // Carry the EQ onto the now-active player. When engaged, the standby was
            // already prepped with this equalizer before Play, so this only syncs
            // values (same filter string → no output restart). When flat/bypassed,
            // Unset is a no-op on the now-filterless player (AutoMix cleanup no
            // longer plants a flat equalizer) — kept as a safety net so a stale
            // curve can never survive a swap.
            // Under the lock — see PlayInternal: a captured equalizer reference
            // used outside the lock races the snapshot path's Dispose.
            lock (_equalizerLock)
            {
                if (_advancedEqEnabled && _equalizer != null)
                    _player.SetEqualizer(_equalizer);
                else
                    _player.UnsetEqualizer();
            }

            StartPositionTimer();
            DebugLogger.Info(DebugLogger.Category.Playback, "Crossfade.SeqSwap", $"session={sessionId}, warmupMs={warmupMs}");

            // 4. Fade the incoming in via the OS session (from the audible floor for the
            //    no-silence handoff, from zero for plain Crossfade).
            FadeSessionLevelBlocking(fadeInFromMilli, userMilli, fadeInMs, cancel);

            _transitionInFlight = false;
            lock (_volumeWriteLock)
            {
                _lastWrittenVolume = ApplyReplayGainScalar(ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100)));
            }

            // Re-assert in case the session resolved late, then tear down the outgoing.
            ScheduleSessionVolumeReassert(sessionId);
            ScheduleMuteIntentReassert(sessionId);
            QueueInactivePlayerCleanup(_standbyPlayer, outgoingMedia, sessionId);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(150);
                if (!_disposed && sessionId == CurrentSessionId && _player.IsPlaying)
                {
                    var len = CurrentLengthMs();
                    if (len > 0)
                        DurationResolved?.Invoke(this, TimeSpan.FromMilliseconds(len));
                }
            });

            return true;
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "Crossfade.FallbackSinglePlayer", ex.Message);
            ReleasePreparedNext();
            return false;
        }
    }

    /// <summary>
    /// AutoMix overlap blend (Windows OS-session path). Both tracks play simultaneously
    /// through the crossover: the incoming starts ALONGSIDE the still-playing outgoing and
    /// both sit at <see cref="OverlapBlendLevel"/> of the user level (so their summed
    /// loudness stays steady); after the blend window the outgoing is stopped and the
    /// incoming rises back to full. Only the single shared session level moves — a handful
    /// of click-free OS-ramp writes, NOT the per-stream volume storm that collides and
    /// stutters. Caller guarantees a prepared standby for filePath and _sessionVolume != null;
    /// returns false (uncommitted) when the standby isn't usable so the caller can fall back.
    /// </summary>
    private bool TryStartOverlapFade(string filePath, long sessionId, CancellationToken cancel)
    {
        var normalizedPath = Path.GetFullPath(filePath);
        if (_sessionVolume is not { } sessionVolume ||
            !_standbyPrepared || _standbyMedia == null ||
            string.IsNullOrWhiteSpace(_standbyPath) ||
            !string.Equals(_standbyPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            DebugLogger.Info(DebugLogger.Category.Playback, "Crossfade.FallbackSinglePlayer", $"path={Path.GetFileName(filePath)}");
            return false;
        }

        try
        {
            ResetEndReachedPending();
            lock (_volumeWriteLock)
            {
                _volumeTrailingCts?.Cancel();
                _volumeTrailingCts?.Dispose();
                _volumeTrailingCts = null;
                _pendingVolumeTarget = -1;
            }
            Volatile.Write(ref _rampTargetMilli, Volatile.Read(ref _rampCurrentMilli));

            var userMilli = CurvedVolumeToLevelMilli(
                ApplyReplayGainScalar(ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100))));
            var blendMilli = Math.Clamp((int)Math.Round(userMilli * OverlapBlendLevel), 1, 1000);
            var holdMs = Math.Clamp(_crossfadeDurationMs, 800, 6000);
            var riseMs = Math.Clamp(_crossfadeDurationMs / 2, 600, 3000);

            DebugLogger.Info(DebugLogger.Category.Playback, "Crossfade.OverlapStart",
                $"path={Path.GetFileName(filePath)}, holdMs={holdMs}, riseMs={riseMs}, blendMilli={blendMilli}");

            var outgoingPlayer = _player;
            var outgoingMedia = _currentMedia;

            // 1. Start the incoming ALONGSIDE the outgoing, opened at the blend level so its
            //    session open ducks the shared volume to the blend (no +3 dB summed jump).
            //    Both are now audible together — the overlap.
            try { _standbyPlayer.Volume = MilliToPlayerVolume(blendMilli); } catch { }
            _standbyPlayer.Mute = _player.Mute;
            Interlocked.Exchange(ref _lastPlayStartTicksUtc, DateTime.UtcNow.Ticks);
            _standbyPlayer.Play(_standbyMedia);
            var seekMs = Math.Max(_standbyStartPositionMs, Interlocked.Read(ref _pendingSeekMs));
            if (seekMs > 0) _standbyPlayer.Time = seekMs;

            if (!WaitForStandbyPlaybackReady(_standbyPlayer, sessionId, cancel, out var warmupMs))
            {
                DebugLogger.Warn(DebugLogger.Category.Playback, "Crossfade.FallbackSinglePlayer", $"standby not ready; warmupMs={warmupMs}");
                try { _standbyPlayer.Stop(); } catch { }
                sessionVolume.SetLevel(userMilli / 1000.0);
                ReleasePreparedNext();
                return false;
            }
            // Pin the shared session exactly at the blend level (corrects the open's cubic).
            sessionVolume.SetLevel(blendMilli / 1000.0);
            Volatile.Write(ref _rampCurrentMilli, blendMilli);
            DebugLogger.Info(DebugLogger.Category.Playback, "Crossfade.OverlapBoth", $"warmupMs={warmupMs}");

            // 2. Hold the blend while BOTH play (the audible overlap). Cancellable.
            for (var waited = 0; waited < holdMs; waited += 50)
            {
                if (_disposed || cancel.IsCancellationRequested)
                {
                    sessionVolume.SetLevel(userMilli / 1000.0);
                    // Cancel may have no follow-up Play(): resync the ramp baseline
                    // (parked at blendMilli above) and disarm the transition guard.
                    Volatile.Write(ref _rampCurrentMilli, userMilli);
                    _transitionInFlight = false;
                    ReleasePreparedNext();
                    return true;
                }
                Thread.Sleep(50);
            }

            // 3. Stop the outgoing (it's been heard through its ending) and swap → the
            //    incoming is now the active player, still at the blend level.
            try { outgoingPlayer.Stop(); } catch { }
            _player = _standbyPlayer;
            _currentMedia = _standbyMedia;
            _standbyPlayer = outgoingPlayer;
            _standbyMedia = null;
            _standbyPath = null;
            _standbyStartPositionMs = -1;
            Interlocked.Exchange(ref _standbyPreparedTicksUtc, 0);
            _standbyPrepared = false;
            _isPaused = false;
            ResetEndReachedPending();

            // Engaged: value-only sync (standby was prepped with this equalizer).
            // Flat: no-op safety Unset on a filterless player; see the SeqSwap note.
            // Under the lock — a captured reference used outside it races the
            // snapshot path's Dispose (native use-after-free).
            lock (_equalizerLock)
            {
                if (_advancedEqEnabled && _equalizer != null)
                    _player.SetEqualizer(_equalizer);
                else
                    _player.UnsetEqualizer();
            }

            StartPositionTimer();
            DebugLogger.Info(DebugLogger.Category.Playback, "Crossfade.OverlapSwap", $"session={sessionId}");

            // 4. Rise the incoming back to the full user level.
            FadeSessionLevelBlocking(blendMilli, userMilli, riseMs, cancel);

            _transitionInFlight = false;
            lock (_volumeWriteLock)
            {
                _lastWrittenVolume = ApplyReplayGainScalar(ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100)));
            }

            ScheduleSessionVolumeReassert(sessionId);
            ScheduleMuteIntentReassert(sessionId);
            QueueInactivePlayerCleanup(_standbyPlayer, outgoingMedia, sessionId);

            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(150);
                if (!_disposed && sessionId == CurrentSessionId && _player.IsPlaying)
                {
                    var len = CurrentLengthMs();
                    if (len > 0)
                        DurationResolved?.Invoke(this, TimeSpan.FromMilliseconds(len));
                }
            });

            return true;
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "Crossfade.FallbackSinglePlayer", ex.Message);
            ReleasePreparedNext();
            return false;
        }
    }

    private bool WaitForStandbyPlaybackReady(MediaPlayer standby, long sessionId, CancellationToken cancel, out long elapsedMs)
    {
        var start = Environment.TickCount64;
        var deadline = start + StandbyWarmupTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (_disposed || cancel.IsCancellationRequested || sessionId != CurrentSessionId)
            {
                elapsedMs = Environment.TickCount64 - start;
                return false;
            }

            try
            {
                if (standby.IsPlaying)
                {
                    elapsedMs = Environment.TickCount64 - start;
                    return true;
                }

                // A pre-rolled input opens paused on its first frame (:start-paused).
                // A resume issued while it was still Opening can be dropped by the
                // input thread, so re-nudge here each poll until it actually plays.
                if (standby.State == VLCState.Paused)
                    standby.SetPause(false);
            }
            catch
            {
                elapsedMs = Environment.TickCount64 - start;
                return false;
            }

            Thread.Sleep(StandbyWarmupPollMs);
        }

        elapsedMs = Environment.TickCount64 - start;
        return false;
    }

    // A pre-rolled standby has a live input: Opening/Buffering while it spins up,
    // Paused once :start-paused parks it on the first frame. (Playing would mean
    // the park failed and it is already audible — resume semantics are still the
    // right ones there.) A merely parsed standby is NothingSpecial/Stopped.
    private bool IsStandbyPreRolled()
    {
        try
        {
            return _standbyPlayer.State
                is VLCState.Opening or VLCState.Buffering or VLCState.Paused or VLCState.Playing;
        }
        catch
        {
            return false;
        }
    }

    // Start the prepared standby, or resume it when it was pre-rolled. A pre-rolled
    // input must NOT go through Play(media): set_media tears the warm pipeline down
    // and re-opens it cold — the exact seam the pre-roll exists to avoid. SetPause
    // on a still-opening input can be dropped; WaitForStandbyPlaybackReady re-nudges
    // a Paused standby every poll until it actually plays.
    private void StartOrResumeStandby(bool preRolled)
    {
        if (preRolled)
        {
            try { _standbyPlayer.SetPause(false); } catch { /* transitional state */ }
            return;
        }
        if (_standbyMedia != null) // callers validate; guard for the compiler + races
            _standbyPlayer.Play(_standbyMedia);
    }

    // Gapless end-alignment: hold the handoff until the outgoing input has actually
    // ended (or is within GaplessUnpauseLeadMs of it). The outgoing's audio-output
    // tail drains for roughly as long as the resumed standby takes to reach the
    // device, so unpausing at input end lands the two streams close to back-to-back.
    // Exits early on skip/stop (cancel), on any non-Playing state (Ended, or a user
    // pause landing in the final half-second), and on the safety timeout so a
    // stalled input can't wedge the handoff. Runs under _playbackLock like the
    // blocking crossfade fades that precede it on the other paths.
    private void WaitForOutgoingTrackEnd(CancellationToken cancel)
    {
        var start = Environment.TickCount64;
        var deadline = start + GaplessEndAlignTimeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (_disposed || cancel.IsCancellationRequested)
                return;

            try
            {
                if (_player.State != VLCState.Playing)
                    break;

                var len = CurrentLengthMs();
                if (len <= 0)
                    len = Interlocked.Read(ref _lastKnownLengthMs);
                var time = _player.Time;
                if (len > 0 && time >= 0 && len - time <= GaplessUnpauseLeadMs)
                    break;
            }
            catch
            {
                break; // player in a transitional state — hand off now
            }

            Thread.Sleep(GaplessEndAlignPollMs);
        }

        DebugLogger.Info(
            DebugLogger.Category.Playback,
            "Gapless.EndAligned",
            $"waitedMs={Environment.TickCount64 - start}");
    }

    private void QueueInactivePlayerCleanup(MediaPlayer inactivePlayer, Media? inactiveMedia, long sessionId, int extraDelayMs = 0)
    {
        var prepareGeneration = Interlocked.Read(ref _standbyPrepareGeneration);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            var cleanupStart = Environment.TickCount64;
            try
            {
                Thread.Sleep(DeferredCleanupDelayMs + Math.Max(0, extraDelayMs));
                if (_disposed) return;
                DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.CleanupStart", $"session={sessionId}");

                // An output rebuild (Exclusive Mode switched, device lost) replaced the players
                // while this waited: the rebuild stopped this one and queued its disposal. It is
                // no engine slot any more, and EngineSlotOf reads an unknown player as slot 1,
                // so the steps below would abandon the NEW standby's segment (its staged next
                // track) and stop a player on its way out. Only the old media is retired.
                if (!ReferenceEquals(inactivePlayer, _player) && !ReferenceEquals(inactivePlayer, _standbyPlayer))
                {
                    try { inactiveMedia?.Dispose(); }
                    catch (Exception ex) { DebugLogger.Warn(DebugLogger.Category.Playback, "AutoMix.CleanupStep", $"Dispose: {ex.GetType().Name}"); }
                    DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.CleanupSkippedReplacedPlayer",
                        $"session={sessionId}, elapsedMs={Environment.TickCount64 - cleanupStart}");
                    return;
                }

                // A track shorter than the view model's prepare lead plus this delay has its
                // successor staged on THIS player before the cleanup runs (PrepareNext reuses
                // the standby and stops the old input itself). Stopping it here then killed
                // the staged track: silence at the next boundary on the engine (GitHub #127
                // harness: the staged track went silent half a second in), a cold open on the
                // classic path. Only the old media is retired then.
                if (CleanupTargetRestaged(ReferenceEquals(inactivePlayer, _standbyPlayer),
                        ReferenceEquals(inactivePlayer, _player), _standbyPrepared,
                        prepareGeneration, Interlocked.Read(ref _standbyPrepareGeneration)))
                {
                    try { inactiveMedia?.Dispose(); }
                    catch (Exception ex) { DebugLogger.Warn(DebugLogger.Category.Playback, "AutoMix.CleanupStep", $"Dispose: {ex.GetType().Name}"); }
                    DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.CleanupKeptRestaged",
                        $"session={sessionId}, elapsedMs={Environment.TickCount64 - cleanupStart}");
                    return;
                }

                // CRITICAL: do NOT zero this player's Volume on the OS-session path. On
                // Windows mmdevice MediaPlayer.Volume IS the shared process audio session
                // (ISimpleAudioVolume), so silencing the outgoing player here also silenced
                // the now-active track — and the throw below left the session stuck at 0 for
                // the rest of the track (decoder kept running → "plays but no audio"). Only
                // pre-silence on the legacy per-player path; Stop() tears down this player's
                // own stream silently either way. Each step is isolated so a single failure
                // can't skip the media Dispose (a leak) or the volume re-assert.
                if (_sessionVolume == null)
                {
                    try { SetPlayerVolumeGuarded(inactivePlayer, 0); } catch { /* legacy per-player path */ }
                }
                // Engine: a still-live segment on this player must be finished before
                // Stop() — the stop's flush clears the ring without ending the
                // segment and the provider would wait on it forever. EOS'd segments
                // are immune (EngineFlush ignores the teardown flush; the tail plays
                // out of the ring untouched).
                if (_gaplessEngine)
                {
                    try
                    {
                        var liveSeg = Volatile.Read(ref _engineSegments[EngineSlotOf(inactivePlayer)]);
                        if (liveSeg != null && !liveSeg.EndOfStream)
                            liveSeg.Abandon();
                    }
                    catch { /* engine not wired for this player */ }
                }
                try { inactivePlayer.Stop(); }
                catch (Exception ex) { DebugLogger.Warn(DebugLogger.Category.Playback, "AutoMix.CleanupStep", $"Stop: {ex.GetType().Name}: {ex.Message}"); }
                // Clear any leftover curve with UnsetEqualizer (safe on a stopped
                // player — the old SetEqualizer(null) NRE was LibVLCSharp null
                // marshaling, not player state). Do NOT plant a flat Equalizer
                // here: it left "equalizer" in this player's filter chain, and
                // stripping it at the next swap (UnsetEqualizer on the by-then
                // LIVE incoming player) restarted its output — the split-second
                // cut at the start of the next track. A stopped player has no
                // output, so unsetting here is inaudible and the reused player
                // starts filterless.
                try { inactivePlayer.UnsetEqualizer(); }
                catch (Exception ex) { DebugLogger.Warn(DebugLogger.Category.Playback, "AutoMix.CleanupStep", $"UnsetEqualizer: {ex.GetType().Name}"); }
                try { inactiveMedia?.Dispose(); }
                catch (Exception ex) { DebugLogger.Warn(DebugLogger.Category.Playback, "AutoMix.CleanupStep", $"Dispose: {ex.GetType().Name}"); }

                // Belt-and-suspenders: ensure the shared session carries the user's level
                // for whatever is actually playing now, regardless of what teardown touched.
                ReapplySessionVolume();

                DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.CleanupEnd", $"session={sessionId}, elapsedMs={Environment.TickCount64 - cleanupStart}");
            }
            catch (Exception ex)
            {
                DebugLogger.Warn(DebugLogger.Category.Playback, "AutoMix.CleanupFailed", $"{ex.GetType().Name}: {ex.Message}");
            }
        });
    }

    private void FadeDualPlayerVolumesBlocking(
        MediaPlayer outgoing,
        MediaPlayer incoming,
        int outgoingStartVolume,
        int incomingTargetVolume,
        int durationMs,
        AutoMixFadeCurve fadeCurve,
        CancellationToken cancel)
    {
        outgoingStartVolume = Math.Clamp(outgoingStartVolume, 0, 100);
        incomingTargetVolume = Math.Clamp(incomingTargetVolume, 0, 100);
        durationMs = Math.Max(0, durationMs);

        if (durationMs == 0)
        {
            SetPlayerVolumeGuarded(outgoing, 0);
            SetPlayerVolumeGuarded(incoming, incomingTargetVolume);
            return;
        }

        var steps = Math.Max(1, durationMs / FadeStepMs);
        var sleepMs = Math.Max(1, durationMs / steps);
        var fadeStart = Environment.TickCount64;
        Interlocked.Exchange(ref _lastDualFadeTickMs, fadeStart);
        Interlocked.Exchange(ref _slowDualFadeTicks, 0);
        DebugLogger.Info(DebugLogger.Category.Playback, "AutoMix.FadeStart", $"durationMs={durationMs}, steps={steps}, sleepMs={sleepMs}, curve={fadeCurve}");

        for (var i = 1; i <= steps; i++)
        {
            if (_disposed || cancel.IsCancellationRequested)
            {
                return;
            }

            var progress = (double)i / steps;
            var (outFactor, inFactor) = AutoMixFadeMath.GetFadeFactors(progress, fadeCurve);
            incomingTargetVolume = GetTargetVlcVolume();
            var headroom = 1.0 - ((1.0 - DualFadeHeadroom) * Math.Sin(Math.PI * progress));
            SetPlayerVolumeGuarded(outgoing, (int)Math.Round(outgoingStartVolume * outFactor * headroom));
            SetPlayerVolumeGuarded(incoming, (int)Math.Round(incomingTargetVolume * inFactor * headroom));

            var now = Environment.TickCount64;
            var lastTick = Interlocked.Exchange(ref _lastDualFadeTickMs, now);
            if (lastTick > 0 && now - lastTick > sleepMs + 25)
                Interlocked.Increment(ref _slowDualFadeTicks);

            if (i < steps)
                Thread.Sleep(sleepMs);
        }

        DebugLogger.Info(
            DebugLogger.Category.Playback,
            "AutoMix.FadeEnd",
            $"elapsedMs={Environment.TickCount64 - fadeStart}, slowTicks={Interlocked.CompareExchange(ref _slowDualFadeTicks, 0, 0)}");
    }

    // The steady LibVLC volume for the active player. With OS-session volume the
    // user level lives on the session, so LibVLC stays at full (100) and only
    // moves as the transient crossfade fade layer; otherwise it carries the
    // curved + ReplayGain-scaled user level directly.
    private int GetTargetVlcVolume() =>
        _sessionVolume != null || _wasapiOut != null || _exclusiveModeEnabled
            ? 100
            : ApplyReplayGainScalar(ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100)));

    // The LibVLC player volume to open a NEW output session at WITHOUT an audible
    // blip. On the Windows OS-session path MediaPlayer.Volume IS the mmdevice
    // session, so opening at GetTargetVlcVolume() (100) starts the incoming track's
    // session at FULL volume; the async reassert then has to drag it down to the
    // user level — heard as the next track blipping loud then dropping (and racy,
    // because during a handoff two sessions are active and the reassert can resolve
    // the wrong one first). Map the user's current level back through the mmdevice
    // cubic instead, exactly as the single-player PlayInternal path does; the
    // reassert then only refines to the precise float. Non-session paths keep the
    // curved user volume (there GetTargetVlcVolume already returns it).
    private int GetSessionOpenVolume()
    {
        if (_sessionVolume == null)
            return GetTargetVlcVolume();
        var milli = Volatile.Read(ref _rampCurrentMilli);
        if (milli < 0)
            milli = CurvedVolumeToLevelMilli(
                ApplyReplayGainScalar(ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100))));
        return MilliToPlayerVolume(milli);
    }

    // Current user volume as a 0..1 amplitude for the WASAPI sinks: the perceptual
    // curve (with the ReplayGain scalar folded in, matching the session path)
    // cubed to the same taper the OS-session path used, so all paths sound
    // identical at a given slider position.
    // Mute is folded in: on the callback-sink paths the sink's per-sample gain IS the
    // mute (see ApplyMuteToOwner), so every re-apply — volume drag, commit, sink
    // (re)open, exclusive fallback — keeps a muted player muted.
    private float WasapiGainLevel() => _userMuted
        ? 0f
        : CurvedVolumeToLevelMilli(ApplyReplayGainScalar(ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100)))) / 1000f;

    // The callback sink currently receiving LibVLC's decoded PCM: the
    // experimental env-gated one, or the settings-driven exclusive-mode one.
    private WasapiGainOutput? ActiveCallbackSink => _wasapiOut ?? _exclusiveOut;

    // ── WASAPI output callbacks (experimental gain path + exclusive mode) ──
    // LibVLC delivers decoded S16N PCM here (EQ already applied upstream); we
    // forward it to the sink, which applies the user's volume per-sample. These
    // run on LibVLC's audio thread — they must never throw.
    // count is FRAMES of 16-bit samples (VLC 3.x amem outputs S16N only) —
    // 2 bytes per sample. Reading ×4 here over-read past VLC's native block
    // and killed the process with a fatal AV once the read crossed an
    // unmapped page (the 0x80131506 exclusive-mode crash).
    private long _audioPlayCallCount;
    private void AudioPlay(IntPtr data, IntPtr samples, uint count, long pts)
    {
        // Runs on libvlc's aout thread. Anything that escapes here kills the process,
        // so the size arithmetic and the Rent are inside the try as well — they were
        // outside it, and both can throw (checked overflow, OutOfMemory).
        byte[]? buf = null;
        var bytes = 0;
        try
        {
            var sink = ActiveCallbackSink;
            if (sink == null) return;

            // Size from the channel count SetAudioFormat pinned, NOT from the sink's:
            // the sink is installed before the format is pinned, so after a
            // 1ch → 2ch swap whose SetAudioFormat failed, VLC is still delivering
            // mono blocks while sink.Channels reads 2 — a 2× over-read off the end of
            // libvlc's buffer, which is exactly the 0x80131506 exclusive-mode crash.
            var channels = _callbackChannels;
            if (channels <= 0) return;

            bytes = checked((int)count * channels * 2);
            if (Interlocked.Increment(ref _audioPlayCallCount) <= 3)
                WasapiGainOutput.Diag($"AudioPlay #{_audioPlayCallCount}: count(frames)={count} -> {bytes}B, pts={pts}");

            buf = System.Buffers.ArrayPool<byte>.Shared.Rent(bytes);
            System.Runtime.InteropServices.Marshal.Copy(samples, buf, 0, bytes);
            // The first block after a seek on fixed-block FLAC/ALAC starts at the block boundary
            // before the target: the frames ahead of it are cut (see ExclusiveSeekTrim).
            var cut = _exclusiveSeekTrim.CutFrames(sink.SampleRate, count);
            if (cut > 0)
            {
                var drop = cut * channels * 2;
                bytes -= drop;
                Buffer.BlockCopy(buf, drop, buf, 0, bytes);
            }
            // Multichannel: amem hands over VLC's channel order, WASAPI expects Windows' one.
            if (channels > 2)
                MultichannelLayout.ToWaveOrder(MemoryMarshal.Cast<byte, short>(buf.AsSpan(0, bytes)), channels);
            sink.Write(buf, bytes);
        }
        catch (Exception ex)
        {
            if (_audioPlayCallCount <= 5) WasapiGainOutput.Diag($"AudioPlay threw: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (buf != null) System.Buffers.ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private void AudioPause(IntPtr data, long pts) => ActiveCallbackSink?.Pause();
    private void AudioResume(IntPtr data, long pts) => ActiveCallbackSink?.Resume();
    private void AudioFlush(IntPtr data, long pts)
    {
        _exclusiveSeekTrim.Flushed();
        ActiveCallbackSink?.Flush();
    }
    private void AudioDrain(IntPtr data) => ActiveCallbackSink?.Drain();

    // ── Splice-engine callbacks (per-player closures; libvlc threads — never throw) ──

    private void EnginePlay(int slot, IntPtr samples, uint count, long pts)
    {
        try
        {
            var seg = Volatile.Read(ref _engineSegments[slot]);
            var sink = _gaplessSink;
            if (seg == null || sink == null || count == 0)
                return;
            // count is FRAMES; S16N interleaved → samples = frames × channels.
            var sampleCount = checked((int)count * sink.Channels);
            var buf = System.Buffers.ArrayPool<short>.Shared.Rent(sampleCount);
            try
            {
                Marshal.Copy(samples, buf, 0, sampleCount);

                // Diagnostics: a pts jump between consecutive blocks = VLC
                // dropped/skipped audio upstream; the legacy aout re-times over
                // such holes, the splice ring butt-joins them. Head blocks log
                // their peak so decoder warm-up garble is visible in the field.
                var expectedPts = _engineExpectedPts[slot];
                if (expectedPts > 0 && Math.Abs(pts - expectedPts) > 20_000)
                {
                    var gapMs = (pts - expectedPts) / 1000.0;
                    // Rate-limited like Underrun (one line per 250 ms carrying the running
                    // count): a gap on every block logged ~10 lines a second (Discord, Ardhito
                    // 10-08), enough to push everything else out of the 500-line session log.
                    var gaps = Interlocked.Increment(ref _enginePtsGapCount);
                    var now = Environment.TickCount64;
                    if (now - Interlocked.Read(ref _lastPtsGapLogTick) >= 250)
                    {
                        Interlocked.Exchange(ref _lastPtsGapLogTick, now);
                        DebugLogger.Warn(DebugLogger.Category.Playback, "GaplessEngine.PtsGap",
                            $"slot={slot}, gapMs={gapMs:0.#}, frames={count}, count={gaps}");
                    }
                    // A forward hole is VLC having dropped late audio because the input
                    // stalled longer than the read-ahead window; widen it for what follows.
                    NoteInputGap(gapMs);
                }
                if (expectedPts == 0)
                {
                    var peak = 0;
                    for (var i = 0; i < sampleCount; i++)
                    {
                        var v = Math.Abs((int)buf[i]);
                        if (v > peak) peak = v;
                    }
                    DebugLogger.Info(DebugLogger.Category.Playback, "GaplessEngine.SegHead",
                        $"slot={slot}, pts={pts}, frames={count}, peak={peak}");
                }
                _engineExpectedPts[slot] = pts + (long)count * 1_000_000 / seg.SampleRate;

                // The first block after a seek (or an open at a position) starts at the block
                // boundary before the target: drop the frames ahead of it, so the audio starts
                // at the target the segment's position already names.
                if (expectedPts == 0)
                {
                    var cutBaseMs = Interlocked.Exchange(ref _engineHeadCutBaseMs[slot], -1);
                    var cut = cutBaseMs > 0
                        ? EngineSeekTrimFrames(cutBaseMs, seg.SampleRate, (int)count, _engineSeekBlockFrames[slot], seg.UpstreamResampler)
                        : 0;
                    if (cut > 0)
                    {
                        var drop = cut * sink.Channels;
                        Array.Copy(buf, drop, buf, 0, sampleCount - drop);
                        sampleCount -= drop;
                        DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Info, "GaplessEngine.SeekTrim",
                            $"slot={slot}, targetMs={cutBaseMs}, cutFrames={cut}, blockFrames={count}");
                    }
                }

                if (_engineInTap is { } inTap)
                {
                    try
                    {
                        lock (_engineInTapLock)
                        {
                            inTap.Write(System.Runtime.InteropServices.MemoryMarshal.AsBytes(
                                buf.AsSpan(0, sampleCount)));
                            _engineInTapSinceFlush += sampleCount;
                            if (_engineInTapSinceFlush >= seg.SampleRate)
                            {
                                inTap.Flush();
                                _engineInTapSinceFlush = 0;
                            }
                        }
                    }
                    catch { /* diagnostic only */ }
                }

                // Multichannel engine: VLC's channel order → Windows' (MultichannelLayout), and a
                // stereo input, which VLC delivers on FL/FR only, spread by Settings → Upmix.
                if (sink.Channels > 2)
                    EngineToSpeakerLayout(slot, seg, buf.AsSpan(0, sampleCount), sink);

                // Junk ahead in a file opened whole (see ScanMp3Damage): on either decoder the
                // input ends right before it and the file reopens past it without it, so the
                // demuxer never chews it.
                if (seg.JunkAhead is { } junk && !LongPathInput.HasCuts(_currentMedia) &&
                    EngineCutBeforeDamage(slot, seg, junk, buf, sampleCount, sink.Channels, seg.SampleRate, isJunk: true))
                    return;

                // Damaged data ahead (see ScanMp3Damage): on mpg123 the input ends right before
                // it; FFmpeg's decoder plays through it and what it decodes from it is dropped.
                if (seg.DamageAhead is { } damage &&
                    (seg.DecodesThroughDamage
                        ? EngineDropDamagedBlock(seg, damage, buf.AsSpan(0, sampleCount), sink.Channels, seg.SampleRate)
                        : EngineCutBeforeDamage(slot, seg, damage, buf, sampleCount, sink.Channels, seg.SampleRate)))
                    return;

                // Blocks when the ring is full (back-pressures this player's
                // decoder); returns false when abandoned or timed out — the block
                // is dropped (and traced, rate-limited).
                if (!seg.Write(buf.AsSpan(0, sampleCount)))
                    NoteEngineWriteDropped(slot, seg);
                else if (seg.UnreadAndNearlyFull(seg.SampleRate * seg.Channels * EngineStandbyHoldFreeSeconds))
                    HoldStagedInput(slot, seg);
            }
            finally
            {
                System.Buffers.ArrayPool<short>.Shared.Return(buf);
            }
        }
        catch (Exception ex)
        {
            // libvlc decoder thread: never throw.
            try { NoteEnginePlayThrew(slot, ex); } catch { }
        }
    }

    /// <summary>Libvlc decoder thread: one multichannel engine block from amem order into the
    /// sink's speaker order, upmixing a stereo input when Settings → Upmix asks for it.</summary>
    private void EngineToSpeakerLayout(int slot, GaplessTrackSegment seg, Span<short> block, GaplessSink sink)
    {
        MultichannelLayout.ToWaveOrder(block, sink.Channels);
        if (!seg.StereoSource) return;
        var mode = GaplessSink.UpmixMode;
        if (mode == UpmixMode.Off) return;
        var spread = _engineSpread[slot];
        if (!ReferenceEquals(spread.Seg, seg) || spread.Mode != mode || spread.Spreader == null)
        {
            spread = (seg, mode, new UpmixSampleProvider.Spreader(seg.SampleRate, sink.Channels, mode));
            _engineSpread[slot] = spread;
        }
        spread.Spreader!.SpreadFrontsInPlace(block);
    }

    /// <summary>
    /// Libvlc decoder thread. When this block of the playing input reaches a damaged run found
    /// ahead of time, writes only what comes before it, ends the segment with a fade (its ring
    /// keeps playing) and reopens the file just past the damage behind it, so mpg123 never
    /// decodes the damaged bytes: no junk, no wedge, no wait for the error storm. True when it
    /// took the block.
    /// </summary>
    private bool EngineCutBeforeDamage(int slot, GaplessTrackSegment seg, Mp3FrameScan.Damage[] damage,
        short[] buf, int sampleCount, int channels, int sampleRate, bool isJunk = false)
    {
        if (_isPaused || slot != EngineSlotOf(_player) || seg.EndOfStream || seg.Abandoned) return false;
        var writeEndMs = seg.WriteEndMs;
        var keep = DamageCutFrames(writeEndMs, sampleCount / channels, sampleRate, damage, out var run);
        if (keep < 0) return false;
        var path = _currentMediaPath;
        if (string.IsNullOrEmpty(path) || !ReferenceEquals(Volatile.Read(ref _engineSegments[slot]), seg)) return false;
        if (keep > 0) seg.Write(buf.AsSpan(0, keep * channels));
        seg.EndWithFade(sampleRate * DecoderDamageFadeMs / 1000);
        Volatile.Write(ref _damageAheadReopenPath, path);
        var sessionId = CurrentSessionId;
        DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Info, isJunk ? "Decoder.JunkAhead" : "Decoder.DamageAhead",
            $"cutMs={run.CutMs}, resumeMs={run.ResumeMs}, writeEndMs={writeEndMs}, bufferedMs={seg.BufferedSamples / channels * 1000L / sampleRate}");
        ThreadPool.QueueUserWorkItem(_ =>
        {
            if (_disposed || sessionId != CurrentSessionId) return;
            DebugLog.Write("Audio", isJunk
                ? $"Junk in the MP3 ahead at {TimeSpan.FromMilliseconds(run.CutMs):h\\:mm\\:ss}; continuing past it without it — {LogName(path)}"
                : $"Damaged MP3 data ahead at {TimeSpan.FromMilliseconds(run.CutMs):h\\:mm\\:ss}; " +
                  $"continuing past it on the FFmpeg decoder — {LogName(path)}");
            ReopenPastDamage(path, run.ResumeMs, seg, toFfmpegDecoder: !isJunk);
        });
        return true;
    }

    // What FFmpeg's decoder makes of damaged MP3 data (harness 11-06, Tangent's file at 31:14:
    // 3 blocks clipped at full scale right after the junk bytes, peaks 1.8x and levels up to
    // 3.5x the music's just before; the bit reservoir of the frames after the damage points
    // into it). Looked for only this close to a damaged run found ahead of time; outside one
    // nothing is dropped.
    private const int DamageJunkBeforeMs = 50;
    private const int DamageJunkAfterMs = 400;
    private const float DamageJunkPeak = 0.97f;
    private const float DamageJunkRatio = 1.5f;

    /// <summary>
    /// Libvlc decoder thread, an input on FFmpeg's decoder. A block near a known damaged run
    /// that is decoded junk (see IsDecodedJunk) is dropped with a short fade either side
    /// instead of written; any other block only updates the recent level. True when dropped.
    /// </summary>
    private bool EngineDropDamagedBlock(GaplessTrackSegment seg, Mp3FrameScan.Damage[] damage,
        ReadOnlySpan<short> block, int channels, int sampleRate)
    {
        if (block.Length < channels) return false;
        long sumSq = 0;
        var peak = 0;
        foreach (var v in block)
        {
            sumSq += v * v;
            peak = Math.Max(peak, Math.Abs((int)v));
        }
        var rms = (float)(Math.Sqrt((double)sumSq / block.Length) / 32768d);
        var blockPeak = peak / 32768f;
        var writeEndMs = seg.WriteEndMs;
        var blockEndMs = writeEndMs + (long)(block.Length / channels) * 1000 / sampleRate;
        if (!NearDamage(writeEndMs, blockEndMs, damage))
        {
            // ~0.5 s memory at 26 ms blocks.
            seg.RecentRms = seg.RecentRms <= 0 ? rms : seg.RecentRms + (rms - seg.RecentRms) * 0.05f;
            seg.RecentPeak = seg.RecentPeak <= 0 ? blockPeak : seg.RecentPeak + (blockPeak - seg.RecentPeak) * 0.05f;
            return false;
        }
        if (!IsDecodedJunk(blockPeak, rms, seg.RecentPeak, seg.RecentRms)) return false;
        DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Info, "Decoder.DamageDropped",
            $"writeEndMs={writeEndMs}, peak={peak}, rms={rms * 32768:0}, recentPeak={seg.RecentPeak * 32768:0}, recentRms={seg.RecentRms * 32768:0}");
        seg.DropBlock(sampleRate * DecoderDamageFadeMs / 1000);
        return true;
    }

    /// <summary>A block [writeEndMs, blockEndMs) lies near a damaged run. Pure; internal for tests.</summary>
    internal static bool NearDamage(long writeEndMs, long blockEndMs, Mp3FrameScan.Damage[] damage)
    {
        foreach (var d in damage)
            if (blockEndMs > d.CutMs - DamageJunkBeforeMs && writeEndMs < d.ResumeMs + DamageJunkAfterMs)
                return true;
        return false;
    }

    /// <summary>
    /// A decoded block is junk: clipped at full scale and far above the music just before it,
    /// in peak or in level (a loud passage reaches full scale too, but not out of nowhere).
    /// Unknown recent levels (a fresh input) never make junk. Pure; internal for tests.
    /// </summary>
    internal static bool IsDecodedJunk(float peak, float rms, float recentPeak, float recentRms) =>
        peak >= DamageJunkPeak && recentPeak > 0 && recentRms > 0 &&
        (peak >= recentPeak * DamageJunkRatio || rms >= recentRms * DamageJunkRatio);

    /// <summary>
    /// Frames of a block starting at <paramref name="writeEndMs"/> to keep before the first
    /// damaged run whose cut falls inside it; -1 when none does (a block that starts past a cut,
    /// as after a seek beyond it, keeps playing). Pure; internal for tests.
    /// </summary>
    internal static int DamageCutFrames(long writeEndMs, int blockFrames, int sampleRate, Mp3FrameScan.Damage[] damage,
        out Mp3FrameScan.Damage run)
    {
        run = default;
        var blockEndMs = writeEndMs + (long)blockFrames * 1000 / sampleRate;
        foreach (var d in damage)
        {
            if (d.CutMs < writeEndMs || d.CutMs >= blockEndMs) continue;
            run = d;
            return (int)Math.Min(blockFrames, (d.CutMs - writeEndMs) * sampleRate / 1000);
        }
        return -1;
    }

    /// <summary>
    /// Reopens the playing file at <paramref name="atMs"/> on FFmpeg's MP3 decoder (the
    /// Seek.Restart mechanism). With <paramref name="keep"/> (the damaged input's segment) its
    /// ring plays out and the reopened input is queued behind it, so the switch is not a cold
    /// open. The file goes on the fallback list: it opens on FFmpeg's decoder from then on
    /// (not past junk, which the reopen leaves out of what it serves).
    /// </summary>
    private void ReopenPastDamage(string path, long atMs, GaplessTrackSegment? keep, bool toFfmpegDecoder = true)
    {
        if (toFfmpegDecoder) _avcodecMp3Paths.Add(path);
        Volatile.Write(ref _decoderRecoveryOpenPath, path);
        if (keep != null)
        {
            keep.EndWithFade(0); // already faded; nothing more from the stuck decoder
            Volatile.Write(ref _engineWarmReopenSegment, keep);
        }
        lock (_seekGate) { _latestSeekMs = -1; }
        _positionTimer.Stop();
        Interlocked.Exchange(ref _pendingSeekMs, atMs > 0 ? atMs : -1);
        // Paused in the moment between the cut and this: the reopened input waits paused too.
        _restartPausedRequest = _isPaused;
        Play(path, _currentFallbackPath);
    }

    // A staged next song decodes in real time about 2 s ahead of its own clock, and a block
    // waits at most 2 s on a full ring (GaplessTrackSegment.Write). Staged long before the seam
    // (field log 12-21, official 1.8.0: 137 s), its 20 s ring was full after ~18 s; from then on
    // every block timed out and was dropped while VLC dropped what had gone late meanwhile
    // (WriteDropped + PtsGap ~1.9 s + "buffer too late" every 2 s), so the listener got the first
    // 20 s of the song and then audio from far later in it, or its end. With this much of the
    // ring still free, its input is paused instead (VLC's clock with it) until the splice.
    private const int EngineStandbyHoldFreeSeconds = 5;
    private GaplessTrackSegment? _engineHoldSegment; // the staged segment a hold was asked for (once each)
    private MediaPlayer? _engineHeldStandby;        // the standby paused by that hold (_playbackLock)

    /// <summary>
    /// Libvlc decoder thread: the staged input's ring is nearly full and nothing reads it yet.
    /// Pauses the standby player, off this thread and under the playback lock, if it still
    /// carries that staged segment; the splice (PlayInternal) un-pauses it.
    /// </summary>
    private void HoldStagedInput(int slot, GaplessTrackSegment seg)
    {
        if (ReferenceEquals(Volatile.Read(ref _engineHoldSegment), seg)) return;
        Volatile.Write(ref _engineHoldSegment, seg);
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { _playbackLock.Wait(); }
            catch (ObjectDisposedException) { return; }
            try
            {
                if (_disposed || !_standbyPrepared || _engineStagedPath == null ||
                    EngineSlotOf(_standbyPlayer) != slot ||
                    !ReferenceEquals(Volatile.Read(ref _engineSegments[slot]), seg) ||
                    !seg.UnreadAndNearlyFull(seg.SampleRate * seg.Channels * EngineStandbyHoldFreeSeconds))
                    return;
                _standbyPlayer.SetPause(true);
                _engineHeldStandby = _standbyPlayer;
                DebugLogger.Info(DebugLogger.Category.Playback, "GaplessEngine.StagedHeld",
                    $"slot={slot}, bufferedMs={(long)seg.BufferedSamples * 1000 / Math.Max(1, seg.SampleRate * seg.Channels)}");
            }
            catch (Exception ex)
            {
                DebugLogger.Warn(DebugLogger.Category.Playback, "GaplessEngine.StagedHoldFailed", ex.Message);
            }
            finally
            {
                try { _playbackLock.Release(); } catch (ObjectDisposedException) { }
            }
        });
    }

    // Engine play-callback diagnostics. Both run on libvlc's decoder threads, so their
    // lines go through DebugLogger.LogOffThread and never block the decoder, and both
    // can fire per block, so they are rate-limited.
    private int _engineWriteDrops;
    private long _lastEngineWriteDropLogTick;
    private int _enginePlayThrows;

    private void NoteEngineWriteDropped(int slot, GaplessTrackSegment seg)
    {
        var drops = Interlocked.Increment(ref _engineWriteDrops);
        if (!DebugLogger.IsEnabled) return;
        var now = Environment.TickCount64;
        if (now - Volatile.Read(ref _lastEngineWriteDropLogTick) < 250) return;
        Volatile.Write(ref _lastEngineWriteDropLogTick, now);
        // Abandoned/EOS drops are the tail of a skip or stop. A timeout means the render
        // side stopped draining the ring for 2 s: decoded audio was lost.
        var reason = seg.Abandoned ? "abandoned" : seg.EndOfStream ? "eos" : "timeout";
        DebugLogger.LogOffThread(DebugLogger.Category.Playback,
            reason == "timeout" ? DebugLogger.Level.Warn : DebugLogger.Level.Info,
            "GaplessEngine.WriteDropped",
            $"slot={slot}, reason={reason}, bufferedSamples={seg.BufferedSamples}, drops={drops}");
    }

    // First 5, then every 100th: a callback that throws on every block would otherwise
    // log at the block rate.
    private void NoteEnginePlayThrew(int slot, Exception ex)
    {
        var count = Interlocked.Increment(ref _enginePlayThrows);
        if (!DebugLogger.IsEnabled || (count > 5 && count % 100 != 0)) return;
        DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Warn,
            "GaplessEngine.PlayCallbackThrew", $"slot={slot}, count={count}, {ex.GetType().Name}: {ex.Message}");
    }

    // VLC 3's speex resampler (--speex-resampler-quality=10) is not reset by a
    // seek flush: what it emits first afterwards is its pre-seek delay line
    // (128 frames at the lower of the source and output rates), ending in a
    // step into the new position that lands inside the 5 ms fade-in as a click
    // (silent-harness tap: 139 frames in at 44.1 kHz, 128 at 96 kHz, none at
    // 48 kHz where nothing resamples). 20 ms covers it for sources down to 8 kHz.
    private const int EngineSeekResamplerTailMs = 20;

    // VLC's resampler modules for the engine players (VlcObjectVars): a pass-through at
    // equal rates, and speex (the instance's choice) for the inputs VLC still converts.
    private const string PassThroughResampler = "ugly_resampler";
    private const string QualityResampler = VlcResamplerDelay.SpeexModule;

    /// <summary>
    /// libvlc's audio format callback for an engine player, on the decoder thread when an
    /// input's audio output starts: take the decoder's own rate (amem tops out at 192 kHz, see
    /// AmemRate; above it VLC halves with speex, the old behaviour for those files) and the
    /// engine's channel count, and size the slot's segment for that rate. A segment that already
    /// holds audio keeps its rate (a mid-stream format change): VLC converts to it then.
    /// </summary>
    private int EngineSetupFormat(int slot, ref uint rate, ref uint channels)
    {
        try
        {
            var sink = _gaplessSink;
            var decoderRate = (int)rate;
            var target = AmemRate.Fit(Math.Max(decoderRate, 8000));
            if (sink != null)
                channels = (uint)sink.Channels;
            var seg = Volatile.Read(ref _engineSegments[slot]);
            var fresh = seg is { HadAudio: false } && seg.TryReformat(target);
            if (seg != null && !fresh)
                target = seg.SampleRate; // already playing: VLC converts to the rate it has
            rate = (uint)target;
            var vlcConverts = target != decoderRate;
            if (seg != null) seg.UpstreamResampler = vlcConverts;
            if (fresh && _engineTrimsAt[slot] is { } trimsAt)
            {
                // Trims at the rate the input really delivers; and when VLC still converts,
                // its speex delay: dropped from the head, given back as silence at the end, so
                // the track keeps its length and place on the timeline.
                var (lead, tail) = trimsAt(target);
                var delay = vlcConverts ? VlcResamplerDelay.OutputFrames(decoderRate, target) : 0;
                seg!.LeadTrimFrames = lead + delay;
                seg.TailTrimFrames = tail;
                seg.TailPadFrames = delay;
            }
            VlcObjectVars.TrySetString(_enginePlayers[slot].NativeReference, "audio-resampler",
                vlcConverts ? QualityResampler : PassThroughResampler);
            DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Info, "GaplessEngine.InputFormat",
                $"slot={slot}, decoderRate={decoderRate}, rate={target}, channels={channels}, vlcConverts={vlcConverts}");
            return 0;
        }
        catch
        {
            return 0; // libvlc thread: never throw; amem then uses the values as they stand
        }
    }

    private void EngineFlush(int slot)
    {
        try
        {
            _engineExpectedPts[slot] = 0; // pts continuity ends at any flush
            var seg = Volatile.Read(ref _engineSegments[slot]);
            // VLC also flushes at input teardown AFTER drain; clearing then
            // would eat the un-played tail mid-splice. A drained segment is
            // final — ignore the flush.
            if (seg != null && !seg.EndOfStream)
            {
                var baseMs = Interlocked.Read(ref _enginePendingBaseMs[slot]);
                seg.Flush(baseMs, seg.UpstreamResampler ? seg.SampleRate * EngineSeekResamplerTailMs / 1000 : 0);
                Interlocked.Exchange(ref _engineHeadCutBaseMs[slot], baseMs > 0 ? baseMs : -1);
            }
        }
        catch { /* libvlc thread */ }
    }

    // A user pause is not an input stall: without these the first block after every
    // resume read as a PtsGap of the pause length and raised the session read-ahead.
    private void EnginePause(int slot, long date)
    {
        try { _enginePauseDate[slot] = date; }
        catch { /* libvlc thread */ }
    }

    private void EngineResume(int slot, long date)
    {
        try
        {
            _engineExpectedPts[slot] = ExpectedPtsAfterPause(_engineExpectedPts[slot], _enginePauseDate[slot], date);
            _enginePauseDate[slot] = 0;
        }
        catch { /* libvlc thread */ }
    }

    private void EngineDrain(int slot)
    {
        try
        {
            var seg = Volatile.Read(ref _engineSegments[slot]);
            seg?.MarkEndOfStream();
            // One line per input end: which signal marked the end of stream (this one, or the
            // EndReached / end-watchdog fallbacks) is otherwise invisible in a field log.
            DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Info, "GaplessEngine.Drain",
                $"slot={slot}, bufferedMs={(seg == null ? -1 : (long)seg.BufferedSamples * 1000 / Math.Max(1, seg.SampleRate * seg.Channels))}");
        }
        catch { /* libvlc thread */ }
    }

    private int EngineSlotOf(MediaPlayer player) =>
        ReferenceEquals(player, _enginePlayers[0]) ? 0 : 1;

    // The engine's audible tail segment for the CURRENT player while it is
    // still rendering. Non-null exactly when the input has outrun the speaker
    // (input EOF leads the audible end by the ring depth), which is when
    // end-of-track bookkeeping must follow the SINK, not VLC's clock.
    private GaplessTrackSegment? EngineActiveTailSegment()
    {
        if (!_gaplessEngine)
            return null;
        var seg = _gaplessSink?.Provider.ActiveSegment;
        return seg != null && seg.Source is int slot && slot == EngineSlotOf(_player) && !seg.IsFinished
            ? seg
            : null;
    }

    /// <summary>
    /// End-watchdog drain test for a player whose input VLC reports Ended: its
    /// OWN segment must have played out. Judging by the sink's active segment
    /// was wrong right after a splice into a short track that fully decoded
    /// while staged (its EndReached was ignored as inactive): the active segment
    /// is still the outgoing tail from the other slot, so the watchdog fired
    /// TrackEnded ~250 ms in and the short track was skipped.
    /// </summary>
    internal static bool EngineEndedInputDrained(GaplessTrackSegment? playerSegment)
    {
        if (playerSegment == null)
            return true;
        playerSegment.MarkEndOfStream(); // idempotent: input is done, no more samples
        return playerSegment.IsFinished;
    }

    // Encoder padding / the resampler tail run a few ms past the claimed length; that is not an
    // under-report.
    internal const int EngineLengthSlackMs = 250;
    // Kept ahead of what the ring holds while the input still decodes: above the view model's
    // 0.5 s handoff lead plus the ~1 s decode-ahead window, so the advance can never land
    // before the input's own end.
    internal const int EngineLengthUnderReportLeadMs = 2000;

    /// <summary>
    /// The length reported for the current input on the engine. VLC's length for an MP3 with no
    /// Xing/LAME header, or a concatenated / truncated file, is a bitrate estimate that can run
    /// seconds short (harness 10-10: a 10 s VBR MP3 reported 6.4 s). The view model advances the
    /// queue 0.5 s before the length it is told, and PlayInternal's splice then cuts a still-live
    /// outgoing segment over to the staged track — the last seconds of the track were never heard
    /// (the tap showed 4 s cut). The ring knows better than the estimate: once the input has
    /// delivered audio past the claimed length the end is at least that far plus a lead, and once
    /// the input hit EOF the delivered length IS the length. A plausible estimate is left alone.
    /// </summary>
    /// <summary>
    /// The current input's length: VLC's, unless the file is a headerless VBR MP3 whose frames
    /// were counted (see <see cref="CountMp3Length"/>). 0 stays 0: callers read it as "ended or
    /// not open yet".
    /// </summary>
    private long CurrentLengthMs()
    {
        var len = _player.Length;
        if (len <= 0) return len;
        return _currentMediaPath is { } path && _countedMp3Lengths.TryGetValue(path, out var counted) && counted.LengthMs > 0
            ? counted.LengthMs
            : len;
    }

    /// <summary>
    /// Counts the frames of a local MP3 off the calling thread (a long file is read end to end)
    /// and, if it is a headerless VBR file still playing, re-reports its true length.
    /// </summary>
    private void CountMp3Length(string path)
    {
        if (IsPathlessMedia(path) ||
            !string.Equals(Path.GetExtension(path), ".mp3", StringComparison.OrdinalIgnoreCase))
            return;
        long bytes;
        try { bytes = new FileInfo(path).Length; } catch { return; }
        ScanMp3Damage(path);
        if (_countedMp3Lengths.TryGetValue(path, out var known) && known.FileBytes == bytes)
            return;
        _ = Task.Run(() =>
        {
            var lengthMs = Mp3FrameScan.TryMeasureHeaderlessVbr(path, out var counted, out _)
                ? (long)counted.TotalMilliseconds
                : 0;
            _countedMp3Lengths[path] = (bytes, lengthMs);
            if (lengthMs <= 0) return;
            DebugLogger.Info(DebugLogger.Category.Playback, "Mp3.CountedLength",
                $"path={LogName(path)}, lengthMs={lengthMs}, vlcLengthMs={(_disposed ? -1 : _player.Length)}");
            if (!_disposed && string.Equals(_currentMediaPath, path, StringComparison.OrdinalIgnoreCase))
                DurationResolved?.Invoke(this, TimeSpan.FromMilliseconds(lengthMs));
        });
    }

    /// <summary>
    /// Looks for damaged data in a long local MP3 off the calling thread (see
    /// Mp3FrameScan.FindDamage; a song-length file costs a header read) and hands what it finds
    /// to the segments decoding that file. Remembered per file while its size and write time stay.
    /// </summary>
    /// <summary>Tests: how long the walk below waits before it starts (a slow disk's read).</summary>
    internal static int ScanMp3DamageDelayMsForTests;

    private void ScanMp3Damage(string path)
    {
        long bytes, ticks;
        try
        {
            var info = new FileInfo(path);
            bytes = info.Length;
            ticks = info.LastWriteTimeUtc.Ticks;
        }
        catch { return; }
        if (_mp3Damage.TryGetValue(path, out var known) && known.Bytes == bytes && known.Ticks == ticks)
            return;
        _mp3Damage[path] = (bytes, ticks, []); // one scan at a time per file
        _ = Task.Run(() =>
        {
            if (ScanMp3DamageDelayMsForTests > 0) Thread.Sleep(ScanMp3DamageDelayMsForTests);
            var started = Environment.TickCount64;
            // Junk inside the audio of a file too large to walk at open: found here, while it plays.
            var junk = bytes > JunkInsideAudioScanMaxBytes ? Mp3HeadOf(path, long.MaxValue) : default;
            if (junk.CutTimes is { Count: > 0 } junkTimes)
            {
                _mp3Junk[path] = (bytes, ticks, junk);
                var times = junkTimes.ToArray();
                DebugLogger.Info(DebugLogger.Category.Playback, "Mp3.JunkFound",
                    $"path={LogName(path)}, runs={times.Length}, scanMs={Environment.TickCount64 - started}, at={string.Join(";", times.Take(8).Select(r => $"{r.CutMs}-{r.ResumeMs}"))}");
                for (var slot = 0; slot < _engineRgInput.Length; slot++)
                    if (Volatile.Read(ref _engineRgInput[slot]) is { } playing &&
                        string.Equals(playing.Item2, path, Helpers.PathComparison.Comparison))
                        playing.Item1.JunkAhead = times;
                // A seek in the file still open whole reopens it, without the junk.
                if (_currentMedia is { } open && !LongPathInput.HasCuts(open) &&
                    string.Equals(_currentMediaPath, path, Helpers.PathComparison.Comparison))
                {
                    _seekReopensMedia.AddOrUpdate(open, junk);
                    // The input already sits at a run: its decoder got there before this walk
                    // ended (a cold file on a hard disk, junk in the first second, a seek just
                    // before it). mpg123 stopped there and the reopen on FFmpeg's decoder chews
                    // the junk: seconds of silence (harness 12-21: 3.9 s for 1 MB). The block
                    // check (EngineCutBeforeDamage) never sees it, no block comes. Reopen past it now.
                    if (Volatile.Read(ref _engineSegments[EngineSlotOf(_player)]) is { EndOfStream: false, Abandoned: false } atJunk &&
                        JunkRunAtWriteEnd(atJunk.WriteEndMs, atJunk.WriteIdleMs, times) is { } run)
                    {
                        atJunk.EndWithFade(atJunk.SampleRate * DecoderDamageFadeMs / 1000);
                        Volatile.Write(ref _damageAheadReopenPath, path);
                        DebugLogger.Info(DebugLogger.Category.Playback, "Decoder.JunkReached",
                            $"cutMs={run.CutMs}, resumeMs={run.ResumeMs}, writeEndMs={atJunk.WriteEndMs}, writeIdleMs={atJunk.WriteIdleMs}");
                        ReopenPastDamage(path, run.ResumeMs, atJunk, toFfmpegDecoder: false);
                    }
                }
            }
            var runs = Mp3FrameScan.FindDamage(path)
                // Junk is left out of what is served, not switched past on FFmpeg's decoder.
                .Where(d => junk.CutTimes is not { } cut || !cut.Any(j => d.CutMs <= j.ResumeMs && j.CutMs <= d.ResumeMs))
                .ToArray();
            _mp3Damage[path] = (bytes, ticks, runs);
            if (runs.Length == 0) return;
            // Every later play (this session and the next ones) opens it on FFmpeg's decoder,
            // which plays through the damage: no switch at each damaged run (each reopen has to
            // land before the ring runs dry; harness 11-06: 2 of 14 did not, 0.6 and 1.5 s silent).
            _avcodecMp3Paths.Add(path);
            DebugLogger.Info(DebugLogger.Category.Playback, "Mp3.DamageFound",
                $"path={LogName(path)}, runs={runs.Length}, scanMs={Environment.TickCount64 - started}, at={string.Join(";", runs.Take(8).Select(r => $"{r.CutMs}-{r.ResumeMs}"))}");
            for (var slot = 0; slot < _engineRgInput.Length; slot++)
                if (Volatile.Read(ref _engineRgInput[slot]) is { } input &&
                    string.Equals(input.Item2, path, Helpers.PathComparison.Comparison))
                    input.Item1.DamageAhead = runs;
        });
    }

    // How far either side of a run of junk a stalled input counts as at it (a block is ~26 ms).
    private const int JunkReachedLeadMs = 100;

    /// <summary>
    /// The run of junk an input's decoder has reached and is not getting past: its write end lies
    /// at the run (within the lead either side: VLC's timeline and the walk's differ by a frame
    /// or so, and FFmpeg's decoder writes a block of priming zeros first) and nothing lands (no
    /// block yet, or none for a wedge's idle time). Null when it is elsewhere or still writing.
    /// Pure; internal for tests.
    /// </summary>
    internal static Mp3FrameScan.Damage? JunkRunAtWriteEnd(long writeEndMs, long writeIdleMs, Mp3FrameScan.Damage[] runs)
    {
        if (writeIdleMs >= 0 && writeIdleMs < DecoderWedgeWriterIdleMs) return null;
        foreach (var r in runs)
            if (writeEndMs >= r.CutMs - JunkReachedLeadMs && writeEndMs < r.ResumeMs + JunkReachedLeadMs)
                return r;
        return null;
    }

    private Mp3FrameScan.Damage[]? KnownMp3Damage(string path) =>
        _mp3Damage.TryGetValue(path, out var known) && known.Runs.Length > 0 ? known.Runs : null;

    /// <summary>The junk found while the file played (see ScanMp3Damage), while its size and write time stay.</summary>
    private Mp3Head? KnownMp3Junk(string path)
    {
        if (!_mp3Junk.TryGetValue(path, out var known)) return null;
        try
        {
            var info = new FileInfo(path);
            return info.Length == known.Bytes && info.LastWriteTimeUtc.Ticks == known.Ticks ? known.Head : null;
        }
        catch { return null; }
    }

    /// <summary>
    /// Frames to cut from the head block after a seek to <paramref name="targetMs"/> on a
    /// fixed-block-size FLAC input. LibVLC's avformat FLAC demuxer resumes at the block holding
    /// the target, but then dropped that whole block as "buffer too late" (the clock is restarted
    /// after the seek's buffering): audio resumed at the NEXT block, 42-166 ms past the target
    /// while the timeline said the target (harness 11-29). With the delay option set on these
    /// inputs (EngineFlacSeekDesyncMs) the block is kept, so the head block starts at
    /// floor(target / B) * B, and target mod B frames are not the track's yet. Only for a full
    /// head block at the source rate; 0 otherwise. Pure; internal for tests.
    /// </summary>
    internal static int EngineSeekTrimFrames(long targetMs, int sampleRate, int headBlockFrames, int blockFrames, bool rateConverted)
    {
        if (targetMs <= 0 || blockFrames <= 0 || rateConverted || headBlockFrames != blockFrames)
            return 0;
        var targetFrames = targetMs * sampleRate / 1000;
        return (int)(targetFrames % blockFrames);
    }

    /// <summary>
    /// Shifts the dates LibVLC gives a fixed-block FLAC input's audio, by this much: the first
    /// block after a seek arrived 86-171 ms "late" against the restarted clock and was dropped
    /// (amem renders nothing by date, so the shift itself is inaudible). See EngineSeekTrimFrames.
    /// </summary>
    internal const int EngineFlacSeekDesyncMs = 500;

    /// <summary>The media option that delays an input's dates by <see cref="EngineFlacSeekDesyncMs"/>,
    /// for an input with a fixed block size (<paramref name="blockFrames"/> &gt; 0), else null.
    /// Pure; internal for tests.</summary>
    internal static string? FlacSeekDesyncOption(int blockFrames) =>
        blockFrames > 0 ? FormattableString.Invariant($":audio-desync={EngineFlacSeekDesyncMs}") : null;

    // The delay option and the head trim go together: one without the other lands a block off.
    // The engine cuts in EnginePlay, Exclusive Mode in AudioPlay (ExclusiveSeekTrim).
    private bool FlacSeekTrimEnabled =>
        (_gaplessEngine || _outputModeExclusiveBuilt) && Environment.GetEnvironmentVariable("NOCTIS_FLAC_SEEK_TRIM") != "0";

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Bytes, long Ticks, int Block)> _flacBlockFrames =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The fixed block size of a local FLAC file (STREAMINFO min == max) or of the
    /// ALAC track of an MP4 (its frame length), else 0.</summary>
    private int FlacFixedBlockFrames(string path)
    {
        try
        {
            if (IsPathlessMedia(path)) return 0;
            var ext = Path.GetExtension(path);
            var isFlac = ext.Equals(".flac", StringComparison.OrdinalIgnoreCase);
            var isMp4 = ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".alac", StringComparison.OrdinalIgnoreCase);
            if (!isFlac && !isMp4) return 0;
            var info = new FileInfo(path);
            if (!info.Exists) return 0;
            if (_flacBlockFrames.TryGetValue(path, out var known) && known.Bytes == info.Length && known.Ticks == info.LastWriteTimeUtc.Ticks)
                return known.Block;
            int block;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096))
                block = isFlac ? FlacFixedBlockFrames(fs) : Mp4AlacFrameLength(fs);
            _flacBlockFrames[path] = (info.Length, info.LastWriteTimeUtc.Ticks, block);
            return block;
        }
        catch { return 0; }
    }

    /// <summary>Reads STREAMINFO (after an ID3v2 tag, if any). Pure; internal for tests.</summary>
    internal static int FlacFixedBlockFrames(Stream s)
    {
        var head = new byte[10];
        if (s.Read(head, 0, 10) < 10) return 0;
        long start = 0;
        if (head[0] == (byte)'I' && head[1] == (byte)'D' && head[2] == (byte)'3')
            start = 10 + ((head[6] & 0x7F) << 21 | (head[7] & 0x7F) << 14 | (head[8] & 0x7F) << 7 | (head[9] & 0x7F));
        s.Seek(start, SeekOrigin.Begin);
        var b = new byte[12];
        if (s.Read(b, 0, 12) < 12) return 0;
        if (b[0] != (byte)'f' || b[1] != (byte)'L' || b[2] != (byte)'a' || b[3] != (byte)'C') return 0;
        if ((b[4] & 0x7F) != 0) return 0; // STREAMINFO comes first
        var min = b[8] << 8 | b[9];
        var max = b[10] << 8 | b[11];
        return min == max && min >= 16 ? min : 0;
    }

    /// <summary>
    /// The frame length of the ALAC track of an MP4 (the 36-byte 'alac' box inside the 'alac'
    /// sample entry: version/flags, then frameLength), else 0. Pure; internal for tests.
    /// </summary>
    internal static int Mp4AlacFrameLength(Stream s)
    {
        const int maxMoov = 64 << 20;
        // The moov without its cover (GitHub #270: the whole moov was read, cover included, at
        // every ALAC track start: 29.8 MB of large objects over 20 song changes). The 'alac'
        // sample entry lives in the track, never in a cover, so the same box is found. A moov
        // Mp4Moov cannot walk falls back to the whole-box read below.
        var compact = Mp4Moov.Read(s, maxMoov);
        if (compact != null) return AlacFrameLengthIn(compact.Box);
        long pos = 0;
        var len = s.Length;
        var hdr = new byte[16];
        while (pos + 8 <= len)
        {
            s.Position = pos;
            if (s.ReadAtLeast(hdr, 16, throwOnEndOfStream: false) < 8) return 0;
            long size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(hdr);
            var headerLen = 8;
            if (size == 1) { size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(hdr.AsSpan(8)); headerLen = 16; }
            else if (size == 0) size = len - pos;
            if (size < headerLen || pos + size > len) return 0;
            if (hdr.AsSpan(4, 4).SequenceEqual("moov"u8))
            {
                if (size > maxMoov) return 0;
                var moov = new byte[size];
                s.Position = pos;
                if (s.ReadAtLeast(moov, moov.Length, throwOnEndOfStream: false) < moov.Length) return 0;
                return AlacFrameLengthIn(moov);
            }
            pos += size;
        }
        return 0;
    }

    /// <summary>The frameLength of the first 36-byte 'alac' box in <paramref name="moov"/>, else 0.</summary>
    private static int AlacFrameLengthIn(ReadOnlySpan<byte> moov)
    {
        for (var i = 0; i + 16 <= moov.Length; i++)
            if (moov[i + 4] == (byte)'a' && moov[i + 5] == (byte)'l' && moov[i + 6] == (byte)'a' && moov[i + 7] == (byte)'c' &&
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(moov[i..]) == 36)
            {
                var frames = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(moov[(i + 12)..]);
                return frames is >= 16 and <= 65536 ? (int)frames : 0;
            }
        return 0;
    }

    internal static long EngineReportedLengthMs(long vlcLengthMs, bool inputEnded, long deliveredMs)
    {
        if (deliveredMs <= 0)
            return vlcLengthMs;
        if (inputEnded)
            return deliveredMs;
        // No length from VLC (the input is not open yet, or a FLAC whose header has no sample
        // count) is no estimate to correct. A song started at a position (resumed after a restart
        // at 19.8 s in the field log of 12-21) has that position as "delivered" before VLC knows
        // anything: position + lead read as the length told the view model the song ended 2 s
        // ahead, so it staged the next song at once, 137 s before the seam.
        if (vlcLengthMs <= 0)
            return vlcLengthMs;
        return deliveredMs > vlcLengthMs + EngineLengthSlackMs
            ? deliveredMs + EngineLengthUnderReportLeadMs
            : vlcLengthMs;
    }

    /// <summary>
    /// Open a fresh segment for this player's next input and queue it behind
    /// whatever the sink is rendering. Call BEFORE the player's Play().
    /// <paramref name="path"/> is the input it carries (its ReplayGain level).
    /// </summary>
    /// <param name="trimsAt">The input's head and tail trims (encoder priming/padding) in frames
    /// at a given rate; re-applied if the input delivers at another rate than expected.</param>
    /// <param name="sourceRate">The rate the input is expected to decode at (0 = unknown): the
    /// segment's rate on the per-track path (see _engineNativeRate), corrected by
    /// EngineSetupFormat once the decoder starts.</param>
    private void EngineBeginSegment(MediaPlayer player, long basePositionMs, string path,
        Func<int, (int Lead, int Tail)> trimsAt, bool decodesThroughDamage, int sourceChannels = 0, int sourceRate = 0)
    {
        var sink = _gaplessSink;
        if (sink == null) return;
        var slot = EngineSlotOf(player);
        Interlocked.Exchange(ref _enginePendingBaseMs[slot], Math.Max(0, basePositionMs));
        _engineExpectedPts[slot] = 0; // fresh input: next block is a head block
        _enginePauseDate[slot] = 0;
        Volatile.Write(ref _engineEndAnnounced[slot], false);
        _engineSeekBlockFrames[slot] = FlacSeekTrimEnabled ? FlacFixedBlockFrames(path) : 0;
        Interlocked.Exchange(ref _engineHeadCutBaseMs[slot], basePositionMs > 0 ? basePositionMs : -1);
        var rate = _engineNativeRate && sourceRate > 0 ? AmemRate.Fit(Math.Max(sourceRate, 8000)) : sink.SampleRate;
        RetireFinishedSegments(); // first, so the segment below can take a ring they free
        var seg = new GaplessTrackSegment(
            rate, sink.Channels, slot, capacitySeconds: 20, Math.Max(0, basePositionMs));
        seg.Gain = EngineSegmentGain(slot, path);
        var (leadTrimFrames, tailTrimFrames) = trimsAt(rate);
        seg.TailTrimFrames = tailTrimFrames;
        seg.LeadTrimFrames = leadTrimFrames;
        _engineTrimsAt[slot] = trimsAt;
        // Old path only (NOCTIS_ENGINE_VLC_RESAMPLE=1): VLC's speex converts to the engine rate.
        // On the per-track path VLC converts nothing (EngineSetupFormat says otherwise).
        seg.UpstreamResampler = !_engineNativeRate;
        seg.DamageAhead = KnownMp3Damage(path);
        seg.JunkAhead = KnownMp3Junk(path)?.CutTimes?.ToArray();
        seg.DecodesThroughDamage = decodesThroughDamage;
        seg.StereoSource = sink.Channels > 2 && sourceChannels is 1 or 2;
        if (ReferenceEquals(player, _player)) Volatile.Write(ref _damageAheadReopenPath, null);
        // The reopen after a decoder wedge: start on the music, faded in, not on priming zeros.
        if (ReferenceEquals(player, _player) &&
            string.Equals(Volatile.Read(ref _decoderRecoveryOpenPath), path, StringComparison.Ordinal))
        {
            Volatile.Write(ref _decoderRecoveryOpenPath, null);
            seg.DropLeadingSilence(rate * DecoderRecoveryFadeInMs / 1000);
        }
        Volatile.Write(ref _engineRgInput[slot], Tuple.Create(seg, path));
        var replaced = Interlocked.Exchange(ref _engineSegments[slot], seg);
        sink.Provider.Enqueue(seg);
        // The slot's previous input: its ring goes to the next segment once it can never sound
        // again (ended or abandoned, nothing left to play). One still playing out (a gapless
        // tail, a crossfade, the warm reopen's ring) keeps it and is looked at again next time.
        if (replaced != null && !replaced.RetireIfFinished())
        {
            lock (_engineRetirePending)
            {
                if (_engineRetirePending.Count >= MaxRetirePending) _engineRetirePending.RemoveAt(0);
                _engineRetirePending.Add(replaced);
            }
        }
    }

    /// <summary>Replaced segments that were still playing out when replaced (see EngineBeginSegment).</summary>
    private readonly List<GaplessTrackSegment> _engineRetirePending = new();
    private const int MaxRetirePending = 4;

    /// <summary>Hands the rings of replaced segments that have since played out to the pool.</summary>
    private void RetireFinishedSegments()
    {
        lock (_engineRetirePending)
            _engineRetirePending.RemoveAll(s => s.RetireIfFinished());
    }

    /// <summary>
    /// Opens a LAME-tagged MP3 the way it plays gapless (GitHub #127). Under the forced
    /// avformat demuxer LibVLC 3 decodes such a file without its Info frame: the first
    /// ~27 ms come out as zeros and the encoder padding stays on the end (harness 10-11,
    /// VLC 3.0.20 and 3.0.23 alike) — a 30-60 ms hole at every boundary even when the
    /// engine splices sample-exact. LibVLC's own MP3 demuxer hands mpg123 the Info frame,
    /// which then trims delay and padding exactly, so a file opened from its start goes
    /// through it. Opened at a position it stays on avformat, and Seek() reopens a native
    /// one at the position: the native demuxer seeks a VBR file by average bitrate,
    /// landing 1-3 s off (harness: 1.3 s at 90 s, 3 s at 30 s), and after any in-place
    /// seek mpg123 no longer trims the end (harness: a 32 ms hole at the next boundary).
    /// On avformat the engine cuts the padding itself. Returns the frames to cut from the
    /// end of the engine segment, at a given rate.
    /// </summary>
    private Func<int, int> ApplyMp3Demux(Media media, string path, long startMs)
    {
        var secondOpen = SecondOpenOf(path);
        if (!_avformatDemux || IsPathlessMedia(path) ||
            !string.Equals(Path.GetExtension(path), ".mp3", StringComparison.OrdinalIgnoreCase) ||
            secondOpen == SecondOpenOwnDemuxers ||
            !Mp3GaplessInfo.TryRead(path, out var info))
            return NoMp3Trim;
        // A file opened as MP3 by the second open stays on avformat (its own guess failed there).
        if (secondOpen != SecondOpenAsMp3 && UseNativeMp3Demux(_avformatDemux, hasGaplessInfo: true, startMs, info.FrameOffset))
        {
            media.AddOption(":demux=es");
            // An in-place seek would lose the end trim (and land seconds off on VBR):
            // Seek() reopens it at the position instead.
            _seekReopensMedia.AddOrUpdate(media, info);
            DebugLogger.Info(DebugLogger.Category.Playback, "Mp3.GaplessOpen",
                $"path={LogName(path)}, demux=es, vbr={info.Vbr}, delay={info.EncoderDelay}, padding={info.EncoderPadding}");
            return NoMp3Trim;
        }
        DebugLogger.Info(DebugLogger.Category.Playback, "Mp3.GaplessOpen",
            $"path={LogName(path)}, demux=avformat, startMs={startMs}, frameOffset={info.FrameOffset}, tailTrimFrames={info.TailTrimFrames(info.SampleRate)}@{info.SampleRate}");
        return _gaplessSink != null ? info.TailTrimFrames : NoMp3Trim;
    }

    private static readonly Func<int, int> NoMp3Trim = _ => 0;

    /// <summary>The start of the error for a local file that another program holds open without
    /// sharing it (Windows ERROR_SHARING_VIOLATION): LibVLC cannot open it, and the player names
    /// the cause instead of "can't be played" (see PlayerViewModel.DescribeUnplayableRun).</summary>
    internal const string FileInUseError = "File in use by another program: ";

    /// <summary>The error for a local file whose open failed: <see cref="FileInUseError"/> when
    /// another program holds it without sharing, else "Could not parse".</summary>
    private static string ParseFailedError(string path) =>
        (IsHeldWithoutSharing(path) ? FileInUseError : "Could not parse: ") + path;

    /// <summary>Whether another program holds <paramref name="path"/> open without read sharing
    /// (0x80070020): an open with every share mode allowed still fails.</summary>
    internal static bool IsHeldWithoutSharing(string path)
    {
        try
        {
            using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
            return false;
        }
        catch (IOException ex) when (ex.HResult == unchecked((int)0x80070020))
        {
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// One session-log line for a local file whose pre-parse did not finish: the parse status
    /// and time, and what the head of the file looks like. A report of a skipped song carried
    /// only "Could not parse" (Discord, 12-05): not whether it failed or timed out, nor
    /// whether its ID3 tag claims more bytes than the file has (the one shape that measured
    /// "Could not parse" on VLC 3.0.24, which then plays it on no demuxer either).
    /// </summary>
    private static void LogParseNotDone(string filePath, MediaParsedStatus status, long parseMs, string? reopen = null)
    {
        string head;
        try { head = DescribeFileHead(filePath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // The HRESULT tells a file another program holds open without sharing it
            // (0x80070020, which VLC cannot open either) from a missing or locked one.
            head = FormattableString.Invariant($"unreadable ({ex.GetType().Name} 0x{ex.HResult:X8})");
        }
        var parse =status == MediaParsedStatus.Done ? "Done, no audio stream" : status.ToString();
        DebugLog.Write("Playback", $"could not open {LogName(filePath)}: parse={parse} after {parseMs} ms, " +
                                   (reopen != null ? $"{reopen}, " : "") + head);
    }

    /// <summary>The media option that lifts the forced <c>--demux=avformat</c> for one media: VLC
    /// reads "demux" from the item's own options before the instance's (input.c InputSourceNew),
    /// and "any" lets every demuxer try by priority, VLC's MP3 one (es) first.</summary>
    internal const string LiftForcedDemuxOption = ":demux=any";

    private static string DemuxLiftKey(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return path;
        }
    }

    private bool IsDemuxLifted(string path) => _demuxLiftedPaths.ContainsKey(DemuxLiftKey(path));

    /// <summary>The media option that names the format to the forced avformat demuxer instead of
    /// letting FFmpeg guess it: "mp3" for the second open of a file named .mp3.</summary>
    internal const string ForceMp3FormatOption = ":avformat-format=mp3";

    // The rung of the second open that opened a file (see OpenWithoutForcedDemux).
    private const byte NoSecondOpen = 0xFF, SecondOpenOwnDemuxers = 0, SecondOpenAsMp3 = 1;

    private byte SecondOpenOf(string path) =>
        _demuxLiftedPaths.TryGetValue(DemuxLiftKey(path), out var rung) ? rung : NoSecondOpen;

    private static string SecondOpenName(byte rung) => rung == SecondOpenAsMp3 ? "avformat told it is MP3" : "VLC's own demuxers";

    /// <summary>The engine's MP3 tail trim for a file the second open opened: on avformat told
    /// it is MP3 the engine cuts the LAME padding (as ApplyMp3Demux does on avformat); VLC's own
    /// MP3 demuxer trims a LAME file itself.</summary>
    private Func<int, int> SecondOpenMp3Trim(string path, byte rung) =>
        rung == SecondOpenAsMp3 && _gaplessSink != null && Mp3GaplessInfo.TryRead(path, out var info)
            ? info.TailTrimFrames
            : NoMp3Trim;

    /// <summary>A local file's media: on VLC's own demuxers when the forced one failed on it
    /// this session (see <see cref="ShouldReopenWithoutForcedDemux"/>). A path LibVLC cannot open
    /// (too long, no 8.3 short form) is read through a .NET stream (<see cref="LongPathInput"/>).
    /// A raw AC-3, E-AC-3 or DTS stream named .mp3 gets its format named to avformat, and an MP3
    /// whose ID3 tag claims more bytes than the file has, or with junk before its audio, is served
    /// from its first audio frames (<see cref="Mp3HeadOf"/>).</summary>
    private Media CreateLocalMedia(string path)
    {
        var native = NativeFilePath.For(path);
        var head = Mp3HeadOf(path);
        if (head.Cuts == null && head.SurroundFormat == null && KnownMp3Junk(path) is { } known)
            head = known;
        Media media;
        if (head.ServeFrom > 0 || head.Cuts != null)
        {
            // An ID3 tag that claims more bytes than the file has, or junk before the audio:
            // served from the first run of frames; junk inside the audio is left out.
            media = LongPathInput.CreateMediaFrom(_libVlc, path, head.ServeFrom, head.Rate, head.Channels, head.Cuts);
            if (head.ServeFrom > 0)
                DebugLogger.Info(DebugLogger.Category.Playback, "Open.FromFirstFrames", $"path={LogName(path)}, audioAt={head.ServeFrom}");
            if (head.Cuts != null)
                DebugLogger.Info(DebugLogger.Category.Playback, "Open.JunkLeftOut",
                    $"path={LogName(path)}, runs={head.Cuts.Count}, at={string.Join(";", head.Cuts.Take(8).Select(c => $"{c.Start}+{c.Length}"))}");
        }
        else
        {
            media = NativeFilePath.NeedsStream(path, native)
                ? LongPathInput.CreateMedia(_libVlc, path)
                : new Media(_libVlc, native, FromType.FromPath);
        }
        if (_avformatDemux && head.SurroundFormat is { } surround)
        {
            media.AddOption(":avformat-format=" + surround);
            DebugLogger.Info(DebugLogger.Category.Playback, "Open.RawSurround", $"path={LogName(path)}, format={surround}");
        }
        else if (_avformatDemux && SecondOpenOf(path) is var secondOpen && secondOpen != NoSecondOpen)
        {
            media.AddOption(secondOpen == SecondOpenAsMp3 ? ForceMp3FormatOption : LiftForcedDemuxOption);
        }
        return media;
    }

    /// <summary>
    /// Whether a local file's pre-parse calls for a second open with the forced avformat demuxer
    /// lifted. Under it VLC lets FFmpeg guess the format from only the first 2261 bytes after
    /// the ID3 tag (avformat demux.c: vlc_stream_Peek 2048 + 213), and the guess can go wrong
    /// for a playable MP3 (harness 12-06, Mp3ProbeFormatHarnessTests): real LAME MP3s whose
    /// first frames score as high for H.263 as for MP3 tie and get no format at all
    /// ("couldn't guess format", parse Failed in ~15 ms: 22 of 6720 real-music openings); an
    /// ID3 tag whose size was written wrong is probed from inside the tag ("tiertexseq", which
    /// then fails to open); an AC-3 file named .mp3 is guessed as nothing; and a guess can win
    /// with no audio stream at all (VVC, JPEG, PNG: parse Done, nothing to play). The second open
    /// (<see cref="OpenWithoutForcedDemux"/>) opens every one of them. Not for a timeout (that is the disk, not the guess),
    /// nor for callback media (never pre-parsed). Pure; internal for tests.
    /// </summary>
    internal static bool ShouldReopenWithoutForcedDemux(bool avformatForced, bool alreadyLifted, bool callbackMedia,
        MediaParsedStatus status, bool hasAudioTrack) =>
        avformatForced && !alreadyLifted && !callbackMedia &&
        (status == MediaParsedStatus.Failed || (status == MediaParsedStatus.Done && !hasAudioTrack));

    /// <summary>
    /// The second rung of a local file's open (see <see cref="ShouldReopenWithoutForcedDemux"/>):
    /// the same file, without the first media's demux or start options, pre-parsed again. A file
    /// named .mp3 is first opened on avformat told it is MP3 (<see cref="ForceMp3FormatOption"/>),
    /// then with the forced demuxer lifted; any other file only the latter. On VLC's own MP3
    /// demuxer a VBR file without a Xing table seeks by an estimate (12-13, a 4-minute VBR file:
    /// seeks landed up to 1.1 s off, its length read 1:18), where avformat lands within a frame.
    /// Returns the media that parses with an audio stream (and remembers the file and the rung in
    /// <paramref name="rung"/>, so later opens and seeks go straight there), else null.
    /// <paramref name="cancelled"/>: a newer Play/Stop superseded the open meanwhile.
    /// </summary>
    private Media? OpenWithoutForcedDemux(string path, CancellationToken cancel, out MediaParsedStatus status, out bool cancelled, out byte rung)
    {
        cancelled = false;
        status = MediaParsedStatus.Skipped;
        var rungs = string.Equals(Path.GetExtension(path), ".mp3", StringComparison.OrdinalIgnoreCase)
            ? new[] { SecondOpenAsMp3, SecondOpenOwnDemuxers }
            : new[] { SecondOpenOwnDemuxers };
        foreach (var r in rungs)
        {
            rung = r;
            var media = new Media(_libVlc, NativeFilePath.For(path), FromType.FromPath);
            media.AddOption(r == SecondOpenAsMp3 ? ForceMp3FormatOption : LiftForcedDemuxOption);
            ApplyReadAhead(media);
            if (!_gaplessEngine)
                media.AddOption(":audio-time-stretch");
            try
            {
                var task = media.Parse(MediaParseOptions.ParseLocal, timeout: 8000);
                task.Wait(cancel);
                status = task.Result;
            }
            catch (OperationCanceledException)
            {
                media.Dispose();
                status = MediaParsedStatus.Skipped;
                cancelled = true;
                return null;
            }
            if (status == MediaParsedStatus.Done && HasAudioTrack(media))
            {
                _demuxLiftedPaths[DemuxLiftKey(path)] = r;
                return media;
            }
            media.Dispose();
        }
        rung = NoSecondOpen;
        return null;
    }

    private const int MaxDemuxDiagnostics = 5;

    /// <summary>
    /// VLC's own account of why the forced demuxer refused a file, written to the session log
    /// after the "could not open" line. The pre-parse that failed logged nothing at any level:
    /// VLC creates a pre-parse input quiet (input.c: OBJECT_FLAGS_QUIET), and FFmpeg's guess
    /// is a debug line besides. So the file is opened once more, off the playback path, on a
    /// separate verbose LibVLC with the app's demux flag and the dummy audio output (no device,
    /// never audible), and its avformat lines are kept. At most <see cref="MaxDemuxDiagnostics"/>
    /// per session.
    /// </summary>
    private void LogForcedDemuxDiagnosticsLater(string path)
    {
        if (Interlocked.Decrement(ref _demuxDiagnosticsLeft) < 0) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            string said;
            try
            {
                var lines = ProbeForcedDemux(path);
                said = lines.Count > 0 ? string.Join("; ", lines) : "nothing";
            }
            catch (Exception ex)
            {
                said = $"(probe failed: {ex.GetType().Name})";
            }
            DebugLog.Write("Playback", $"avformat on {LogName(path)}: {said}");
        });
    }

    /// <summary>Opens <paramref name="path"/> on a throwaway verbose LibVLC with avformat forced
    /// and the dummy audio output, and returns what the demuxers said (at most 6 lines, the path
    /// shortened to its file name). Not <c>--no-audio</c>: with it the input logged nothing at
    /// all (12-06). Internal for tests.</summary>
    internal static List<string> ProbeForcedDemux(string path)
    {
        var lines = new List<string>();
        using var lib = new LibVLC("--no-video", "--no-osd", "--no-spu", "--aout=dummy",
            "--demux=avformat", "--verbose=2");
        long lastLineTicks = Environment.TickCount64;
        lib.Log += (_, e) =>
        {
            Volatile.Write(ref lastLineTicks, Environment.TickCount64);
            if (!IsForcedDemuxLine(e.Module, e.Level, e.Message)) return;
            var msg = ShortenPaths(e.Message!, path);
            lock (lines) if (lines.Count < 6) lines.Add(msg);
        };
        using var media = new Media(lib, NativeFilePath.For(path), FromType.FromPath);
        using var mp = new MediaPlayer(lib);
        var done = new ManualResetEventSlim();
        mp.EncounteredError += (_, _) => done.Set();
        mp.Playing += (_, _) => done.Set();
        mp.EndReached += (_, _) => done.Set();
        mp.Play(media);
        done.Wait(3000);
        // LibVLCSharp raises Log on its own thread: the lines can land after EndReached
        // (12-06: none had arrived yet). Wait for them to go quiet, 2 s at most.
        var settle = Stopwatch.StartNew();
        while (Environment.TickCount64 - Volatile.Read(ref lastLineTicks) < 300 && settle.ElapsedMilliseconds < 2000)
            Thread.Sleep(20);
        mp.Stop();
        lock (lines) return [.. lines];
    }

    /// <summary>A VLC line with the file's path and any file:// MRL in it cut to the file name
    /// (session logs are shared in bug reports). Pure; internal for tests.</summary>
    internal static string ShortenPaths(string message, string path)
    {
        var name = LogName(path);
        message = message.Replace(path, name, StringComparison.OrdinalIgnoreCase);
        return System.Text.RegularExpressions.Regex.Replace(message, @"file://[^'""\s]*", name);
    }

    /// <summary>The VLC lines that say how the forced avformat demuxer took a file: FFmpeg's
    /// guess ("detected format: …" / "couldn't guess format", debug lines of the avcodec
    /// plugin, which carries avformat) and any error. Pure; internal for tests.</summary>
    internal static bool IsForcedDemuxLine(string? module, LogLevel level, string? message) =>
        message != null &&
        (level == LogLevel.Error ||
         (module is "avcodec" or "avformat" &&
          (message.StartsWith("detected format", StringComparison.Ordinal) ||
           message.StartsWith("couldn't guess format", StringComparison.Ordinal) ||
           level == LogLevel.Warning)));

    /// <summary>
    /// The FFmpeg demuxer for a raw AC-3, E-AC-3 or DTS stream, told by the first bytes after the
    /// ID3 tag (<paramref name="head"/>), else null. Such a file named .mp3 opened on nothing that
    /// plays it (12-13): FFmpeg's guess under the forced avformat demuxer takes AC-3 and E-AC-3
    /// for nothing and DTS for MP3, and VLC's own demuxers go by the name (AC-3 to the MP3
    /// decoder, E-AC-3 ended after one frame). An MP3 frame or tag never starts with these
    /// sync words. Pure; internal for tests.
    /// </summary>
    internal static string? RawSurroundFormat(ReadOnlySpan<byte> head)
    {
        if (head.Length < 6) return null;
        if (head[0] == 0x0B && head[1] == 0x77)
        {
            // bsid: up to 10 is AC-3, 11-16 E-AC-3 (ATSC A/52 annex E).
            var bsid = head[5] >> 3;
            return bsid <= 10 ? "ac3" : bsid <= 16 ? "eac3" : null;
        }
        // DTS core sync: 16-bit big- and little-endian, 14-bit big- and little-endian.
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(head) is
            0x7FFE8001 or 0xFE7F0180 or 0x1FFFE800 or 0xFF1F00E8 ? "dts" : null;
    }

    /// <summary>What the head of a local file named .mp3 says about opening it: a raw surround
    /// stream's format (<see cref="RawSurroundFormat(ReadOnlySpan{byte})"/>), or where to serve
    /// it from (0: as it is; -1: an ID3 tag that claims more bytes than the file has and no audio
    /// frames after it) with the rate and channels of the frames there, and the runs of junk
    /// inside the audio to leave out (<see cref="JunkInsideAudioScanMaxBytes"/>).</summary>
    internal readonly record struct Mp3Head(string? SurroundFormat, long ServeFrom, int Rate, int Channels,
        IReadOnlyList<Mp3FrameScan.ByteRun>? Cuts = null, IReadOnlyList<Mp3FrameScan.Damage>? CutTimes = null);

    // A run this long of frames of one format is audio, not a tag picture's bytes.
    private const int AudioStartChainFrames = 4;

    /// <summary>
    /// More than this between the ID3 tag and the first run of frames is junk the player skips
    /// (12-13 fuzz): FFmpeg's MP3 demuxer, which the player forces, chews junk that opens with a
    /// frame header at about 250 KB a second before the first sound (1 MB: 4.0 s of silence, 2 MB:
    /// 8.6 s; 256 KB: 0.17 s). Padding a tag editor leaves is far smaller (the 64 KB the gapless
    /// reader looks through).
    /// </summary>
    internal const int JunkBeforeAudioBytes = 64 * 1024;

    // How far past the tag the first run of frames is looked for: a file named .mp3 that holds
    // no Layer III frames at all (MP2, a misnamed AAC) is not read whole at every open.
    private const int JunkSearchBytes = 8 << 20;

    /// <summary>
    /// A local MP3 up to this size is walked frame by frame when it is opened, and runs of more
    /// than <see cref="JunkBeforeAudioBytes"/> of junk inside its audio are left out of what the
    /// demuxer is served (12-14, Mp3MidFileJunkTests, a 12 s CBR song with 1 MB of junk 5 s in):
    /// without a Xing frame mpg123 stopped at the junk, the reopen on FFmpeg's decoder seeked into
    /// it and FFmpeg's MP3 demuxer chewed it: 3.2 s of silence (about 9 s when the junk holds a frame
    /// header every 4 KB); with one, the song played but LibVLC counted the junk as 65 s of
    /// audio, and the position read 1:17 at the end. A song is read whole when it starts anyway
    /// (PlaybackFileWarmer), so the walk moves that read ahead of the demuxer's. A larger file
    /// is not read whole before the first sound: it is walked while it plays (ScanMp3Damage),
    /// and the input ends just before the junk and reopens past it without it.
    /// </summary>
    internal const long JunkInsideAudioScanMaxBytes = 24L << 20;

    /// <summary>The <see cref="Mp3Head"/> of a local file named .mp3; default for any other file
    /// or when it cannot be read. Junk inside the audio is looked for in a file of up to
    /// <paramref name="scanMaxBytes"/>. Internal for tests.</summary>
    internal static Mp3Head Mp3HeadOf(string path, long scanMaxBytes = JunkInsideAudioScanMaxBytes)
    {
        if (!string.Equals(Path.GetExtension(path), ".mp3", StringComparison.OrdinalIgnoreCase)) return default;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1, FileOptions.SequentialScan);
            var head = new byte[10];
            if (stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length) return default;
            long tag = 0;
            if (head[0] == (byte)'I' && head[1] == (byte)'D' && head[2] == (byte)'3')
            {
                tag = Mp3GaplessInfo.Id3v2TotalSize(head);
                if (tag >= stream.Length)
                {
                    // Skipped by every demuxer, the tag swallows the whole file ("Could not parse").
                    // The real tag ends somewhere before the first run of audio frames.
                    var start = Mp3FrameScan.FindFrameChain(stream, head.Length, AudioStartChainFrames, out var rate, out var channels);
                    return new Mp3Head(null, start, rate, channels);
                }
                if (tag + head.Length > stream.Length) return default;
                stream.Position = tag;
                if (stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length) return default;
            }
            if (RawSurroundFormat(head) is { } surround) return new Mp3Head(surround, 0, 0, 0);
            // Junk before the audio: served from the first run of frames when it is far in.
            var audio = Mp3FrameScan.FindFrameChain(stream, tag, AudioStartChainFrames, out var audioRate, out var audioChannels,
                blockBytes: JunkBeforeAudioBytes, searchBytes: JunkSearchBytes);
            if (audio < 0) return default;
            var serveFrom = audio - tag > JunkBeforeAudioBytes ? audio : 0;
            // Junk inside the audio: left out.
            var times = new List<Mp3FrameScan.Damage>();
            var cuts = stream.Length <= scanMaxBytes
                ? Mp3FrameScan.FindJunkRuns(stream, audio, JunkBeforeAudioBytes + 1, times)
                : [];
            return serveFrom > 0 || cuts.Count > 0
                ? new Mp3Head(null, serveFrom, audioRate, audioChannels, cuts.Count > 0 ? cuts : null, cuts.Count > 0 ? times : null)
                : default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return default;
        }
    }

    private const int FileHeadSyncSearchBytes = 64 * 1024;

    /// <summary>Reads the head of a local file for <see cref="DescribeFileHead(ReadOnlySpan{byte}, long, string)"/>.</summary>
    private static string DescribeFileHead(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 1, FileOptions.SequentialScan);
        var header = new byte[10];
        var got = stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false);
        long tag = got == header.Length && header[0] == (byte)'I' && header[1] == (byte)'D' && header[2] == (byte)'3'
            ? Mp3GaplessInfo.Id3v2TotalSize(header) : 0;
        var afterTag = Array.Empty<byte>();
        if (tag < stream.Length)
        {
            stream.Position = tag;
            afterTag = new byte[(int)Math.Min(FileHeadSyncSearchBytes, stream.Length - tag)];
            afterTag = afterTag[..stream.ReadAtLeast(afterTag, afterTag.Length, throwOnEndOfStream: false)];
        }
        return DescribeFileHead(afterTag, stream.Length, tag, Path.GetExtension(path));
    }

    /// <summary>
    /// "size=… B, ext=…, id3v2=… B, head=FFFB9064, mpegSync=+N": the file's size and
    /// extension, the leading ID3v2 tag's declared size (and whether it runs past the end of
    /// the file), the first bytes after it, and the offset of the first MPEG audio frame header
    /// after it (VLC's own check, es.c MpgaCheckSync) or none in the bytes looked at.
    /// <paramref name="afterTag"/> = the bytes after the tag. Pure; internal for tests.
    /// </summary>
    internal static string DescribeFileHead(ReadOnlySpan<byte> afterTag, long fileLength, long id3v2Size, string? extension)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"size={fileLength} B, ext={(string.IsNullOrEmpty(extension) ? "none" : extension.ToLowerInvariant())}");
        if (id3v2Size > 0)
        {
            sb.Append(System.Globalization.CultureInfo.InvariantCulture, $", id3v2={id3v2Size} B");
            if (id3v2Size >= fileLength)
                sb.Append(" (past the end of the file)");
        }
        else
        {
            sb.Append(", id3v2=none");
        }
        if (afterTag.Length > 0)
        {
            sb.Append(", head=").Append(Convert.ToHexString(afterTag[..Math.Min(4, afterTag.Length)]));
            var sync = -1;
            for (var i = 0; i + 4 <= afterTag.Length; i++)
            {
                if (IsMpegAudioHeader(afterTag[i..])) { sync = i; break; }
            }
            sb.Append(sync >= 0
                ? FormattableString.Invariant($", mpegSync=+{sync}")
                : FormattableString.Invariant($", mpegSync=none in {afterTag.Length} B"));
        }
        return sb.ToString();
    }

    // VLC 3.0.24 modules/demux/mpeg/es.c MpgaCheckSync: sync, version, layer, bitrate,
    // sample rate and emphasis valid.
    private static bool IsMpegAudioHeader(ReadOnlySpan<byte> p)
    {
        var h = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(p);
        return ((h >> 21) & 0x7FF) == 0x7FF && ((h >> 19) & 0x3) != 1 && ((h >> 17) & 0x3) != 0 &&
               ((h >> 12) & 0xF) != 0xF && ((h >> 10) & 0x3) != 0x3 && (h & 0x3) != 0x2;
    }

    /// <summary>
    /// An AAC (MP4), Opus or Vorbis file with encoder trims, served to LibVLC without them so the
    /// engine can trim them sample-exact (see ContainerGaplessInfo); null for any other file
    /// and whenever nothing would trim: off the engine, in exclusive mode, or without the
    /// forced avformat demuxer (the only one measured).
    /// </summary>
    private Media? TryCreateTrimMedia(string path) =>
        _gaplessEngine && _gaplessSink != null && !_exclusiveModeEnabled && _avformatDemux
            ? ContainerTrimInput.TryCreateMedia(_libVlc, path)
            : null;

    /// <summary>Media read through callbacks (DSD, trimmed AAC/Opus/Vorbis, a path too long for
    /// LibVLC): LibVLC 3 never pre-parses those.</summary>
    private static bool IsCallbackMedia(Media media) =>
        DsdPcmInput.IsDsdMedia(media) || ContainerTrimInput.IsTrimMedia(media) || LongPathInput.IsLongPathMedia(media);

    /// <summary>The engine's head and tail trims at a given rate: a trimmed AAC/Opus/Vorbis
    /// media's priming and padding plus an MP3's padding (<paramref name="mp3Tail"/>).</summary>
    private static Func<int, (int Lead, int Tail)> EngineTrims(Media media, Func<int, int> mp3Tail) =>
        rate =>
        {
            var (lead, tail) = ContainerTrimInput.TrimFrames(media, rate);
            return (lead, tail + mp3Tail(rate));
        };

    /// <summary>
    /// A file that wedged LibVLC's mpg123 decoder this session (see DecoderWedgeDetector)
    /// opens on FFmpeg's MP3 decoder instead, which skips damaged bytes and plays on
    /// (harness: the junk file plays straight through on it). ",any" keeps a libvlc
    /// without the avcodec plugin (plain Linux installs) playing on mpg123. True when applied.
    /// </summary>
    private bool ApplyMp3DecoderFallback(Media media, string path)
    {
        if (string.IsNullOrEmpty(path) || !_avcodecMp3Paths.Contains(path)) return false;
        media.AddOption(":codec=avcodec,any");
        DebugLogger.Info(DebugLogger.Category.Playback, "Mp3.DecoderFallback", $"path={LogName(path)}, codec=avcodec");
        return true;
    }

    internal enum DecoderWedgeAction { ReopenOnAvcodec, SkipAhead, GiveUp }

    /// <summary>
    /// What to do about the <paramref name="attempt"/>th wedge on one file (attempts reset
    /// after a minute without one). First reopen at the stuck position on FFmpeg's decoder,
    /// losing nothing; if it wedges again anyway (no avcodec plugin), seek past the damage,
    /// a little further each time, since a seek flushes the decoder; after that, give up on
    /// the file so the queue moves on instead of sitting silent. Pure; internal for tests.
    /// </summary>
    internal static DecoderWedgeAction ChooseDecoderWedgeAction(bool alreadyOnAvcodec, int attempt)
        => attempt >= 4 ? DecoderWedgeAction.GiveUp
            : alreadyOnAvcodec ? DecoderWedgeAction.SkipAhead
            : DecoderWedgeAction.ReopenOnAvcodec;

    /// <summary>How far past the stuck position the <paramref name="attempt"/>th skip lands. Pure.</summary>
    internal static long DecoderWedgeSkipMs(int attempt) => 1000L * Math.Max(1, attempt);

    // The resampler LibVLC put in the last input's chain ("ugly" on the engine's players, see
    // VlcObjectVars; "speex_resampler" elsewhere, or a fallback on a system LibVLC without that
    // plugin). Logged when it changes: the evidence of what VLC does to an input.
    private string? _vlcResamplerModule;

    // VLC thread: a field write only, never call into libvlc here.
    private void OnVlcLogForResampler(object? sender, LogEventArgs e)
    {
        try
        {
            if (e.Level != LogLevel.Debug || VlcResamplerDelay.ModuleFromLogLine(e.Message) is not { } module)
                return;
            if (Interlocked.Exchange(ref _vlcResamplerModule, module) != module)
                DebugLog.Write("Playback", $"audio resampler: {module}");
        }
        catch { /* an exception into native code kills the process */ }
    }

    // VLC thread: count only, never call into libvlc here.
    private void OnVlcLogForDecoderWedge(object? sender, LogEventArgs e)
    {
        try
        {
            if (_disposed || e.Level != LogLevel.Error || !DecoderWedgeDetector.IsWedgeLine(e.Module, e.Message))
                return;
            int errors;
            var now = Environment.TickCount64;
            Volatile.Write(ref _decoderWedgeLastLineMs, now);
            lock (_decoderWedgeLock)
            {
                if (!_decoderWedge.Accept(now)) return;
                errors = _decoderWedge.LastStormErrors;
            }
            // One watcher at a time; a storm that outlives it is reported again.
            if (Interlocked.CompareExchange(ref _decoderWedgeWatching, 1, 0) != 0) return;
            var sessionId = CurrentSessionId;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try { RecoverFromDecoderWedge(sessionId, errors); }
                catch (Exception ex)
                {
                    DebugLogger.Warn(DebugLogger.Category.Playback, "Decoder.WedgeRecovery.Threw", ex.Message);
                }
                finally { Volatile.Write(ref _decoderWedgeWatching, 0); }
            });
        }
        catch { /* an exception into native code kills the process */ }
    }

    /// <summary>
    /// The storm comes from the current player when its segment is the one playing and its
    /// writer went quiet while the errors came: then the newest audio in the ring is what
    /// mpg123 decoded from the damaged bytes. Cuts and fades it (see DecoderDamageDropMs) and
    /// returns the media position the damage starts at; -1 when the storm is not this
    /// segment's (a standby preparing, an input that already ended).
    /// </summary>
    private long TrimDamagedEngineTail(int errors, out GaplessTrackSegment? seg, out long runsDryMs)
    {
        seg = null;
        runsDryMs = -1;
        if (!_gaplessEngine || _gaplessSink is not { } sink || _isPaused) return -1;
        var active = Volatile.Read(ref _engineSegments[EngineSlotOf(_player)]);
        if (active == null || !ReferenceEquals(sink.Provider.ActiveSegment, active)) return -1;
        var idleMs = active.WriteIdleMs;
        if (idleMs < DecoderWedgeWriterIdleMs) return -1;
        var damageMs = active.TrimDamagedTail(
            active.SampleRate * DecoderDamageDropMs / 1000, active.SampleRate * DecoderDamageFadeMs / 1000,
            active.SampleRate * DecoderDamageSilenceMs / 1000);
        // An input that already ended has no damage point: handing it back with -1 reopened
        // the file at 0:00 (harness 11-06).
        if (damageMs < 0) return -1;
        seg = active;
        // Where the trimmed ring runs dry (the dropped zeros make it earlier than the damage).
        var heardMs = seg.PositionMs;
        runsDryMs = heardMs + seg.BufferedSamples / Math.Max(1, seg.Channels) * 1000L / seg.SampleRate;
        DebugLogger.Info(DebugLogger.Category.Playback, "Decoder.DamageTrimmed",
            $"errors={errors}, damageMs={damageMs}, runsDryMs={runsDryMs}, heardMs={heardMs}, writerIdleMs={idleMs}");
        return damageMs;
    }

    private void RecoverFromDecoderWedge(long sessionId, int errors)
    {
        if (DamageAheadReopenPending(errors)) return;
        var started = Environment.TickCount64;
        var prev = HeardPositionMs();
        var damageMs = TrimDamagedEngineTail(errors, out var damagedSeg, out _);
        var prevTick = started;
        long atMs;
        while (true)
        {
            if (damagedSeg != null)
            {
                // The damage point is known and the ring still holds what came before it:
                // reopen now, queued behind it (see ReopenPastDamage), not once it ran dry.
                atMs = damageMs;
                break;
            }
            Thread.Sleep(DecoderDamagePollMs);
            if (_disposed || sessionId != CurrentSessionId || _isPaused) return;
            var cur = HeardPositionMs();
            var now0 = Environment.TickCount64;
            if (now0 - Volatile.Read(ref _decoderWedgeLastLineMs) > 1000)
            {
                DebugLogger.Info(DebugLogger.Category.Playback, "Decoder.WedgeIgnored",
                    $"errors={errors}, reason=stormEnded, positionMs={cur}");
                return;
            }
            // The decoder may still have been landing frames between the errors when the storm
            // was counted (Discord 11-05, 1.6.7: no Decoder.DamageTrimmed, so the reopen waited
            // for the position to stand still, then opened cold): look again while it lasts.
            damageMs = TrimDamagedEngineTail(errors, out damagedSeg, out _);
            if (damagedSeg != null) continue;
            if (now0 - prevTick < DecoderWedgePollMs)
                continue; // the stand-still check keeps its own cadence
            if (cur - prev < DecoderWedgePollMs / 5)
            {
                atMs = cur;
                break;
            }
            prev = cur;
            prevTick = now0;
            if (now0 - started > DecoderWedgeWatchMs)
            {
                DebugLogger.Info(DebugLogger.Category.Playback, "Decoder.WedgeIgnored",
                    $"errors={errors}, reason=positionAdvancing, positionMs={cur}");
                return;
            }
        }
        var path = _currentMediaPath;
        if (string.IsNullOrEmpty(path) || DamageAheadReopenPending(errors)) return;

        int attempt;
        var now = Environment.TickCount64;
        lock (_decoderWedgeLock)
        {
            if (!string.Equals(_decoderWedgePath, path, StringComparison.Ordinal) || now - _decoderWedgeLastMs > 60_000)
            {
                _decoderWedgePath = path;
                _decoderWedgeAttempts = 0;
            }
            attempt = ++_decoderWedgeAttempts;
            _decoderWedgeLastMs = now;
        }
        var action = ChooseDecoderWedgeAction(_avcodecMp3Paths.Contains(path), attempt);
        var at = TimeSpan.FromMilliseconds(atMs);
        var summary = $"decoder=mpg123, errors={errors}, atMs={atMs}, attempt={attempt}, action={action}, path={LogName(path)}";
        DebugLogger.Warn(DebugLogger.Category.Playback, "Decoder.Wedged", summary);
        // The session log too: this is the line a user's Copy Logs has to show.
        DebugLog.Write("Audio", $"MP3 decoder stuck on damaged data at {at:h\\:mm\\:ss} ({errors} errors); {action switch
        {
            DecoderWedgeAction.ReopenOnAvcodec => "reopening the file there on the FFmpeg decoder",
            DecoderWedgeAction.SkipAhead => $"skipping {DecoderWedgeSkipMs(attempt) / 1000} s ahead",
            _ => "giving up on this track",
        }} — {LogName(path)}");

        switch (action)
        {
            case DecoderWedgeAction.ReopenOnAvcodec:
                ReopenPastDamage(path, atMs, damagedSeg);
                break;
            case DecoderWedgeAction.SkipAhead:
                Seek(TimeSpan.FromMilliseconds(atMs + DecoderWedgeSkipMs(attempt)));
                break;
            default:
                PlaybackError?.Invoke(this, $"The MP3 decoder kept failing on damaged data at {at:h\\:mm\\:ss}.");
                break;
        }
    }

    /// <summary>
    /// The storm is the input the play callback already ended before known damage (see
    /// EngineCutBeforeDamage), still decoding while its reopen is on the way: nothing to recover.
    /// </summary>
    private bool DamageAheadReopenPending(int errors)
    {
        if (Volatile.Read(ref _damageAheadReopenPath) is not { } path) return false;
        DebugLogger.Info(DebugLogger.Category.Playback, "Decoder.WedgeIgnored",
            $"errors={errors}, reason=damageAheadReopen, path={LogName(path)}");
        return true;
    }

    /// <summary>
    /// Manual/new playback on the engine: everything queued is stale. Abandon
    /// it all (also unblocks any writer BEFORE the callers' player.Stop() joins
    /// the decoder thread — a blocked Write there deadlocks the stop).
    /// </summary>
    private void EngineClearAll()
    {
        _engineStagedPath = null;
        try { _gaplessSink?.Provider.Clear(); } catch { }
    }

    /// <summary>
    /// Push the current user level onto the OS audio session. LibVLC recreates
    /// its session at full volume whenever the output (re)opens — a new track,
    /// a restart, a crossfade swap — so the session level must be re-asserted
    /// once the new session exists, or playback would jump to 100%. No-op when
    /// OS-session volume isn't in use. Returns true once a session was set.
    /// </summary>
    private bool ReapplySessionVolume()
    {
        // A callback sink (Exclusive Mode, its shared fallback) applies the volume itself; its
        // shared fallback sits in the engine's session, which must stay at 100 %.
        if (_sessionVolume == null || ActiveCallbackSink != null) return false;
        var target = ApplyReplayGainScalar(ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100)));
        var milli = CurvedVolumeToLevelMilli(target);
        var ok = _sessionVolume.SetLevel(milli / 1000.0);
        if (ok)
        {
            lock (_volumeWriteLock) { _lastWrittenVolume = target; }
            // The session level was set outside the ramp (output reopen) — sync
            // the ramp's current so a later drag glides from the true level.
            Volatile.Write(ref _rampCurrentMilli, milli);
        }
        return ok;
    }

    /// <summary>
    /// Re-assert the session level as soon as the new output session appears,
    /// retrying briefly so the full-volume window after (re)open is inaudible.
    /// Runs on a worker; safe no-op when OS-session volume isn't used.
    /// </summary>
    // Native-output counterpart to ScheduleSessionVolumeReassert: on PulseAudio /
    // PipeWire a new stream can open with a restored mute from the app's
    // stream-restore entry (poisoned by older builds' keep-alive stream, which
    // recorded itself muted under the shared app identity), and VLC only syncs
    // that state back a moment after the stream connects. Poll briefly and
    // overwrite any mute that contradicts the user's intent; the corrective
    // write also heals the OS-side restore entry for future streams.
    private void ScheduleMuteIntentReassert(long sessionId)
    {
        // Sink paths keep VLC unmuted on purpose — re-asserting _userMuted onto the
        // player there would recreate the buffered-mute lag this fixes.
        if (_sessionVolume != null || SinkOwnsMute) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            for (var waited = 0; waited < 2000; waited += 50)
            {
                if (_disposed || sessionId != CurrentSessionId) return;
                try
                {
                    if (_player.Mute != _userMuted)
                        _player.Mute = _userMuted;
                }
                catch { /* player transitioning */ }
                Thread.Sleep(50);
            }
        });
    }

    private void ScheduleSessionVolumeReassert(long sessionId)
    {
        // Gated on the callback sink as well as the session handle. When exclusive mode
        // falls back to the shared NAudio sink, _sessionVolume is still non-null, so this
        // kept driving the process session on top of the sink's own gain — a third
        // attenuation stacked on the two in PlayInternal.
        if (ActiveCallbackSink != null) return;
        if (_sessionVolume == null)
        {
            // No OS-session handle (macOS/Linux): the same lost-open-volume failure
            // exists on the per-player path, so run its own verify loop instead of
            // silently skipping the net.
            SchedulePlayerVolumeReassert(sessionId);
            return;
        }
        ThreadPool.QueueUserWorkItem(_ =>
        {
            // New output session on track start/swap — drop the previous track's
            // cached session so we re-resolve to the new active one (no accumulation).
            _sessionVolume.Invalidate();
            // The session is created a few ms after Play(); poll quickly so the
            // user level lands almost immediately instead of a 100% blip. Only a
            // write that landed on the ACTIVE (rendering) session ends the loop:
            // during a handoff the just-stopped outgoing session can still be the
            // resolver's pick, and stopping at that success left the incoming
            // session at whatever level VLC opened it with — 0 when the un-park
            // write was lost, i.e. a whole track of "plays but no audio" until a
            // manual skip rebuilt the session. Re-resolve each round so the
            // incoming is picked up the moment it appears; the repeated writes
            // all carry the same level, so they're inaudible. Window is generous
            // because the session can surface late under save/artwork I/O load.
            for (var waited = 0; waited < 1500; waited += 20)
            {
                if (_disposed || sessionId != CurrentSessionId) return;
                if (ReapplySessionVolume() && _sessionVolume.HoldsActiveSession) return;
                _sessionVolume.Invalidate();
                Thread.Sleep(20);
            }
            // The user level may never have reached the rendering session: the
            // "plays but no audio" / full-volume-blip class.
            DebugLogger.Warn(DebugLogger.Category.Playback, "SessionVolume.ReassertGaveUp",
                $"origin=trackStart, session={sessionId}, heldActive={_sessionVolume.HoldsActiveSession}");
        });
    }

    /// <summary>
    /// Per-player (macOS/Linux) mirror of the session reassert above. On this path
    /// MediaPlayer.Volume rides libvlc_audio_set_volume, which returns -1 — and
    /// LibVLCSharp discards it — whenever the player has no live audio output:
    /// exactly the state a long-idle pre-rolled standby is in while a gapless
    /// handoff writes its un-park. A lost write there leaves pulse to open the new
    /// stream at the server's stream-restore level for the app (0, because the
    /// handoff zeroes the outgoing stream moments earlier), and with no session
    /// handle nothing else ever corrects it — a whole track of "plays but no
    /// audio" until a manual restart (f7uh, Fedora 44 / PipeWire, v1.4.4, the
    /// post-82-minute-pause transition). Watch the readable volume for a short
    /// window after every track start/swap and rewrite the target whenever they
    /// disagree: a missing aout reads -1, a restore-clobbered stream reads the
    /// imposed level (VLC's pulse module reports external sink-input changes back
    /// — the same events the ViewModel's VolumeChanged echo rides), and a
    /// same-value rewrite is inaudible. Ticks hold off while the slider ramp is
    /// mid-glide; both converge on GetTargetVlcVolume so neither can strand the
    /// other.
    /// </summary>
    private void SchedulePlayerVolumeReassert(long sessionId)
    {
        ThreadPool.QueueUserWorkItem(_ =>
            RunPlayerVolumeReassert(
                PlayerVolumeReassertWindowMs,
                PlayerVolumeReassertTickMs,
                () => !_disposed && sessionId == CurrentSessionId,
                () => Volatile.Read(ref _rampWorkerActive) != 0,
                GetTargetVlcVolume,
                () => { try { return _player.Volume; } catch { return -1; } },
                v => SetPlayerVolumeGuarded(_player, v),
                () => Thread.Sleep(PlayerVolumeReassertTickMs)));
    }

    /// <summary>
    /// The tick schedule of <see cref="SchedulePlayerVolumeReassert"/>, with the
    /// player reads/writes injected so the correction guarantee is testable
    /// without LibVLC (same seam style as <see cref="RunVolumeFadeIn"/>). The
    /// target is re-read every tick (the user can move the slider inside the
    /// window) and the loop keeps watching after agreement — the stream can
    /// connect, and inherit the wrong level, ticks after the readback first
    /// echoed the cached target.
    /// </summary>
    /// <param name="shouldContinue">False once the session changed or we are disposing.</param>
    /// <param name="rampBusy">True while the slider ramp worker is gliding the volume.</param>
    public static void RunPlayerVolumeReassert(
        int windowMs, int tickMs,
        Func<bool> shouldContinue, Func<bool> rampBusy,
        Func<int> readTarget, Func<int> readVolume,
        Action<int> write, Action sleep)
    {
        var ticks = Math.Max(1, windowMs / Math.Max(1, tickMs));
        for (var i = 0; i < ticks; i++)
        {
            if (!shouldContinue()) return;
            if (!rampBusy())
            {
                var target = readTarget();
                if (readVolume() != target)
                    write(target);
            }
            sleep();
        }
    }

    /// <summary>
    /// Slack on top of <see cref="OutputLatency"/> before a faded pause restores the
    /// level: the shared-mode engine rounds the 100 ms client buffer up to whole
    /// device periods (10 ms default) and Thread.Sleep runs on the ~15.6 ms system
    /// tick, so 50 ms covers both with room while staying short of the 300 ms fade.
    /// </summary>
    internal const int PauseDrainMarginMs = 50;

    /// <summary>How long a faded pause waits for the output buffer to play out; 0 when nothing is buffered past the pause.</summary>
    internal static int PausedOutputDrainMs(TimeSpan outputLatency) =>
        outputLatency > TimeSpan.Zero ? (int)outputLatency.TotalMilliseconds + PauseDrainMarginMs : 0;

    /// <summary>
    /// The step order of <see cref="Pause"/>, with the output calls injected so it is
    /// testable without LibVLC (same seam style as <see cref="RunVolumeFadeIn"/>).
    /// GitHub #77: on the Windows engine the fade rides the OS session level, but
    /// NAudio's WasapiOut.Pause() only stops FILLING the stream (see the note on
    /// WasapiGainOutput.Pause) — the ~100 ms already queued keeps rendering, and the
    /// session level is applied as it renders. Restoring the level straight after
    /// the pause played that tail back at full volume: a short burst at the end of
    /// every faded pause. The restore now waits for the buffer to drain.
    /// </summary>
    /// <param name="drainMs">Output still buffered past the pause (see <see cref="PausedOutputDrainMs"/>); 0 skips the wait.</param>
    public static void RunFadedPause(
        bool fade, int drainMs,
        Action fadeOut, Action pauseOutput, Action restoreLevel, Action<int> sleep)
    {
        if (fade) fadeOut();
        pauseOutput();
        if (!fade) return;
        if (drainMs > 0) sleep(drainMs);
        restoreLevel();
    }

    public void Pause()
    {
        if (_disposed) return;
        _keepAlive?.NotifyActivity();
        CancelSkipCts();
        CancelPreparedNext();

        // Queued to the ThreadPool + serialized by _playbackLock like every other
        // playback entry point (Play, Stop, Resume, PrepareNext). Inline, a pause
        // landing while a transition worker held the lock read the pre-swap _player
        // and was then overwritten by the swap's _isPaused = false — audio kept
        // playing while the UI showed paused. The CancelSkipCts above makes any
        // in-flight fade bail within one step, so the lock wait stays short.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { _playbackLock.Wait(); }
            catch (ObjectDisposedException) { return; }

            try
            {
                if (_disposed) return;
                // Gated on intent, not on VLC's IsPlaying: that is false while a new
                // input is still opening and through the engine's tail (the input is
                // Ended ~2 s before the ring has played out). A pause dropped there
                // left the audio playing under a Paused UI, and the end of the tail
                // then started the next track.
                if (_currentMedia != null && !_isPaused)
                {
                    ResetEndReachedPending();
                    // Not twice: a pause the sleep timer's fade-out already silenced lands
                    // straight away (the fade-out was the fade).
                    var fade = PlayPauseFadeArmed && !PlaybackFadeSilenced;
                    var drainMs = PausedOutputDrainMs(OutputLatency);
                    var vlcState = _player.State;
                    RunFadedPause(
                        fade,
                        drainMs,
                        FadeOutBeforePause,
                        () =>
                        {
                            // SetPause, not the Pause() toggle: idempotent, a no-op on an
                            // Ended input, and queued until an opening input can pause.
                            _player.SetPause(true);
                            // Engine: the ring holds seconds of decoded audio — pausing
                            // only VLC would keep the sink audibly playing it out.
                            if (_gaplessEngine)
                                _gaplessSink?.Pause();
                            _isPaused = true;
                            _positionTimer.Stop();
                            // The first tick after a resume would measure the whole
                            // pause as a stall.
                            Interlocked.Exchange(ref _lastPositionTickUtcTicks, 0);
                        },
                        RestoreLevelWhilePaused,
                        ms =>
                        {
                            // Slider parked for the drain too: a level written now
                            // would lift the same buffered tail. The setters still
                            // store the value, and the restore reads it.
                            _transitionInFlight = true;
                            try { Thread.Sleep(ms); }
                            finally { _transitionInFlight = false; }
                        });
                    DebugLogger.Info(DebugLogger.Category.Playback, "Playback.Pause",
                        $"engine={_gaplessEngine}, fade={fade}, drainMs={(fade ? drainMs : 0)}, vlcState={vlcState}");
                }
                else
                {
                    // No media loaded, or already paused: dropped.
                    DebugLogger.Info(DebugLogger.Category.Playback, "Pause.Ignored",
                        $"vlcState={_player.State}, engineTail={EngineActiveTailSegment() != null}, paused={_isPaused}");
                }
            }
            catch (ObjectDisposedException) { /* disposed mid-pause */ }
            finally
            {
                try { _playbackLock.Release(); } catch (ObjectDisposedException) { }
            }
        });
    }

    public void Resume()
    {
        if (_disposed) return;
        if (_currentMedia == null)
        {
            // The view model shows Playing after this all the same; say so in the log.
            DebugLogger.Info(DebugLogger.Category.Playback, "Resume.Ignored",
                $"reason=noMedia, vlcState={_player.State}, paused={_isPaused}");
            return;
        }
        _keepAlive?.NotifyActivity();

        // Queued to the ThreadPool like every other playback entry point (Play, Stop,
        // PrepareNext, SetExclusiveMode). This used to take _playbackLock inline, and
        // PlayerViewModel.PlayPause is a [RelayCommand] — i.e. it ran on the UI thread.
        // Lock holders include PrepareNext's non-cancellable parseTask.Wait(8000) and the
        // native _player.Stop(), so unpausing while the next track was being prepared
        // from a slow or network path froze the window for up to 8 seconds.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { _playbackLock.Wait(); }
            catch (ObjectDisposedException) { return; }

            try
            {
                if (_disposed || _currentMedia == null) return;
                if (_isPaused)
                {
                    ResetEndReachedPending();
                    var fade = PlayPauseFadeArmed;
                    if (fade) DipLevelBeforeResume();
                    if (_gaplessEngine)
                        _gaplessSink?.Resume();
                    // Not the Pause() toggle: it pauses when the input still reads Playing
                    // (a pause queued on an opening input that hasn't applied yet).
                    _player.SetPause(false);
                    _isPaused = false;
                    // Paused after the input hit EOF (the engine tail): an Ended input
                    // raises no second end, so arm the end grace from here.
                    var inputEnded = _player.State == VLCState.Ended;
                    if (inputEnded)
                        ArmEndGrace(CurrentSessionId);
                    StartPositionTimer();
                    if (fade) FadeInAfterResume();
                    DebugLogger.Info(DebugLogger.Category.Playback, "Playback.Resume",
                        $"engine={_gaplessEngine}, fade={fade}, inputEnded={inputEnded}");
                }
                else
                {
                    DebugLogger.Info(DebugLogger.Category.Playback, "Resume.Ignored",
                        $"vlcState={_player.State}, engineTail={EngineActiveTailSegment() != null}");
                }
            }
            catch (ObjectDisposedException) { /* disposed mid-resume */ }
            finally
            {
                try { _playbackLock.Release(); } catch (ObjectDisposedException) { }
            }
        });
    }

    public void Stop()
    {
        if (_disposed) return;

        CancelSkipCts();
        CancelOpenCts();
        ResetEndReachedPending();
        // Written under _seekGate like every other mutation of this field; Stop() racing
        // a Seek() could otherwise let the seek target survive the clear and be applied
        // to the *next* track.
        lock (_seekGate) { _latestSeekMs = -1; }
        _positionTimer.Stop();
        _isPaused = false;
        _transitionInFlight = false;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try { _playbackLock.Wait(); }
            catch (ObjectDisposedException) { return; }

            try
            {
                // Disposed while this waited (a Stop right before Dispose): Dispose let go of the
                // lock after disposing the players, and a Stop on one crashed the process
                // (0xC0000005 in libvlc_media_player_stop, LongPathPlaybackTests 12-13).
                if (_disposed) return;
                if (_gaplessEngine)
                    EngineClearAll(); // unblock all writers before the Stops below
                ReleasePreparedNext();
                _player.Stop();

                // Detach and dispose media so VLC cannot replay it.
                var oldMedia = _currentMedia;
                _currentMedia = null;
                oldMedia?.Dispose();

                // Let go of the Exclusive Mode device (or its shared fallback stream): the sink
                // stays open across tracks for gapless reuse, so without this a stopped player
                // kept the endpoint locked and every other app silent. _player.Stop() above has
                // joined LibVLC's aout, so no callback can reach the sink while it closes; the
                // next Play reopens it (PrepareExclusiveOutputFor). The keep-warm stream stays
                // parked: a shared stream would block another app's exclusive open.
                var releasedExclusive = false;
                lock (_exclusiveSinkLock)
                {
                    if (_exclusiveOut != null)
                    {
                        try { _exclusiveOut.Dispose(); } catch { }
                        _exclusiveOut = null;
                        releasedExclusive = true;
                    }
                }
                if (releasedExclusive)
                    ApplyMuteToOwner(); // sink gone: the player owns mute again until the next open
                DebugLogger.Info(DebugLogger.Category.Playback, "VLC.Stop",
                    $"session={CurrentSessionId}, engine={_gaplessEngine}, releasedDevice={releasedExclusive}");
            }
            finally
            {
                try { _playbackLock.Release(); }
                catch (ObjectDisposedException) { } // Dispose has finished meanwhile
            }
        });
    }

    // How long a tag save waits for the playback lock before giving up on releasing the
    // file (a holder is at most an 8 s header parse).
    private const int ReleaseLockTimeoutMs = 10000;

    /// <summary>
    /// <see cref="IOpenFileHolder"/>: a tag save of the playing (or staged next) track on
    /// Windows cannot rename its copy over a file LibVLC has open. LibVLC's handle shares
    /// delete, so on NTFS a POSIX rename replaces it without this; FAT, exFAT and network
    /// shares refuse that rename, and there this player lets go of the file instead: it
    /// stops the input on that file and returns the reopen at the heard position, paused
    /// when it was paused, the way a restart seek reopens a track. The
    /// playback lock stays held until the reopen, so a pause, skip or stop made meanwhile
    /// lands on the reopened track. Null when this player does not have the file open.
    /// </summary>
    public Action? Release(string path)
    {
        if (_disposed || string.IsNullOrWhiteSpace(path) || IsPathlessMedia(path)) return null;
        string full;
        try { full = Path.GetFullPath(path); }
        catch { return null; }
        if (!IsSameFile(_currentMediaPath, full) && !IsSameFile(_standbyPath, full)) return null;

        try
        {
            if (!_playbackLock.Wait(ReleaseLockTimeoutMs)) return null;
        }
        catch (ObjectDisposedException) { return null; }

        var keepLock = false;
        try
        {
            if (_disposed) return null;
            // A crossfade in flight runs its own workers on the current player: leave it be.
            var current = _currentMedia != null && !_transitionInFlight && IsSameFile(_currentMediaPath, full);
            var staged = _standbyPrepared && _standbyMedia != null && IsSameFile(_standbyPath, full);
            if (!current && !staged) return null;

            // Any staged next track is staged again afterwards: the reopen below is a fresh
            // open, and a fresh open drops the standby.
            var restagePath = _standbyPrepared ? _standbyPath : null;
            var restageStartMs = _standbyStartPositionMs;
            var reopenPath = _currentMediaPath;
            var reopenFallback = _currentFallbackPath;
            var wasPaused = _isPaused;
            var positionMs = current ? HeardPositionMs() : 0;

            if (current)
            {
                CancelSkipCts();
                ResetEndReachedPending();
                lock (_seekGate) { _latestSeekMs = -1; }
                _positionTimer.Stop();
                if (_gaplessEngine)
                    EngineClearAll(); // unblock the writers before the Stop below joins them
            }
            ReleasePreparedNext();
            if (current)
            {
                _player.Stop();
                var oldMedia = _currentMedia;
                _currentMedia = null;
                oldMedia?.Dispose();
            }
            DebugLogger.Info(DebugLogger.Category.Playback, "FileRelease.Released",
                $"path={LogName(full)}, current={current}, staged={staged}, positionMs={positionMs}, paused={wasPaused}");

            keepLock = true;
            return () =>
            {
                try
                {
                    if (current && !_disposed && reopenPath != null)
                    {
                        Interlocked.Exchange(ref _pendingSeekMs, positionMs > 0 ? positionMs : -1);
                        // PlayInternal's session; the lock keeps any other open out.
                        Interlocked.Exchange(ref _reopenFloorMs, positionMs);
                        Interlocked.Exchange(ref _reopenFloorUntilTicks, DateTime.UtcNow.AddSeconds(3).Ticks);
                        Interlocked.Exchange(ref _reopenFloorSession, CurrentSessionId + 1);
                        PlayInternal(reopenPath, startPaused: wasPaused, reopenFallback);
                        DebugLogger.Info(DebugLogger.Category.Playback, "FileRelease.Reopened",
                            $"path={LogName(reopenPath)}, positionMs={positionMs}, paused={wasPaused}");
                    }
                }
                finally
                {
                    try { _playbackLock.Release(); } catch (ObjectDisposedException) { }
                }
                if (restagePath != null && !_disposed && !wasPaused)
                    PrepareNext(restagePath, restageStartMs);
            };
        }
        finally
        {
            if (!keepLock)
            {
                try { _playbackLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private static bool IsSameFile(string? path, string fullPath)
    {
        if (string.IsNullOrEmpty(path) || IsPathlessMedia(path)) return false;
        try { return string.Equals(Path.GetFullPath(path), fullPath, Helpers.PathComparison.Comparison); }
        catch { return false; }
    }

    /// <summary>The position the listener is at, as the position timer reports it: on the
    /// engine the sink's consumed frames (VLC's clock runs a ring ahead of the speaker).</summary>
    private long HeardPositionMs()
    {
        try
        {
            if (_gaplessEngine && _gaplessSink?.Provider.ActiveSegment is { } seg)
                return seg.Source is int slot && slot == EngineSlotOf(_player) ? seg.PositionMs : 0;
            return Math.Max(0, _player.Time);
        }
        catch
        {
            return 0;
        }
    }

    public void Seek(TimeSpan position)
    {
        if (_disposed) return;
        if (_currentMedia == null)
        {
            DebugLogger.Info(DebugLogger.Category.Playback, "Seek.Dropped",
                $"reason=noMedia, targetMs={(long)position.TotalMilliseconds}");
            return;
        }

        _keepAlive?.NotifyActivity();
        CancelSkipCts();
        CancelPreparedNext();
        ResetEndReachedPending();

        // After a track ends (or is stopped) the audio output is torn down and
        // _player.Length reports 0, so the in-place seek below early-returns and the
        // write is ignored — dragging the slider back from the end then plays nothing.
        // Restart the media and apply the dropped position as a pending seek so audio
        // resumes from there (same mechanism as the start-region restart). Length is
        // 0 once ended, so fall back to the last known length for the end guard.
        var state = _player.State;
        if ((state == VLCState.Ended || state == VLCState.Stopped) &&
            !string.IsNullOrEmpty(_currentMediaPath))
        {
            var endedLen = CurrentLengthMs();
            if (endedLen <= 0) endedLen = Interlocked.Read(ref _lastKnownLengthMs);
            long restartMs = -1;
            if (endedLen > 0)
            {
                var maxMs = endedLen - Math.Min(EndSeekGuardMs, endedLen / 20);
                var clamped = (long)Math.Clamp(position.TotalMilliseconds, 0, maxMs);
                if (clamped > 0) restartMs = clamped;
            }
            else if (position.TotalMilliseconds > 0)
            {
                // No length known (a restart of the same burst reset it): the target as asked,
                // not 0:00.
                restartMs = (long)position.TotalMilliseconds;
            }
            lock (_seekGate) { _latestSeekMs = -1; }
            _positionTimer.Stop();
            Interlocked.Exchange(ref _pendingSeekMs, restartMs);
            // Paused in the engine tail: the restart must open paused too.
            _restartPausedRequest = _isPaused;
            DebugLogger.Info(DebugLogger.Category.Playback, "Seek.Restart",
                $"reason=ended, vlcState={state}, targetMs={restartMs}, opensPaused={_isPaused}");
            Interlocked.Exchange(ref _lastSeekRestartTick, Environment.TickCount64);
            Play(_currentMediaPath, _currentFallbackPath);
            return;
        }

        var len = CurrentLengthMs();
        // A seek right behind a restart (a scrub burst): the input that restart opened is
        // still buffering, and an in-place seek into it stalled the audio for 0.7-1.1 s
        // (harness 11-29, WAV). Restart at this target instead; the queued open is superseded.
        var restartedRecently = Environment.TickCount64 - Interlocked.Read(ref _lastSeekRestartTick) < SeekBurstRestartMs;
        // No length while the input (re)opens — typically the restart a previous seek of the
        // same burst just issued — or that restart only just happened: restart at this target
        // too. Dropping it left the burst at an earlier target; an in-place seek into the still
        // buffering input stalled the audio for 0.7-1.1 s (harness 11-29, WAV). Clamped by the
        // last length known.
        if (!string.IsNullOrEmpty(_currentMediaPath) &&
            (restartedRecently || (len <= 0 && state is VLCState.Opening or VLCState.NothingSpecial or VLCState.Buffering)))
        {
            var knownLen = Interlocked.Read(ref _lastKnownLengthMs);
            var t = (long)Math.Max(0, position.TotalMilliseconds);
            if (knownLen > 0) t = Math.Min(t, knownLen - Math.Min(EndSeekGuardMs, knownLen / 20));
            lock (_seekGate) { _latestSeekMs = -1; }
            _positionTimer.Stop();
            Interlocked.Exchange(ref _pendingSeekMs, t > 0 ? t : -1);
            _restartPausedRequest = _isPaused;
            DebugLogger.Info(DebugLogger.Category.Playback, "Seek.Restart",
                $"reason={(restartedRecently ? "burst" : "opening")}, vlcState={state}, targetMs={t}, opensPaused={_isPaused}");
            Interlocked.Exchange(ref _lastSeekRestartTick, Environment.TickCount64);
            Play(_currentMediaPath, _currentFallbackPath);
            return;
        }
        if (len <= 0)
        {
            DebugLogger.Info(DebugLogger.Category.Playback, "Seek.Dropped",
                $"reason=lengthZero, targetMs={(long)position.TotalMilliseconds}, vlcState={state}");
            return;
        }

        // Keep manual seeks a guard's-width short of the end (scaled down on very
        // short clips) so seeking to the far right never trips EndReached and
        // advances the track. Natural end-of-track playback is unaffected — this
        // only bounds explicit seeks.
        var maxSeekMs = len - Math.Min(EndSeekGuardMs, len / 20);
        var clampedMs = (long)Math.Clamp(position.TotalMilliseconds, 0, maxSeekMs);
        DebugLogger.Info(DebugLogger.Category.Playback, "Seek.Request", $"targetMs={clampedMs}, playerState={_player.State}");
        // Engine: the seek's flush callback re-bases the active segment's position from
        // this value (the flush itself clears the stale ring). The clamped target, which is
        // where VLC goes: the requested one put the clock ahead of the audio by the clamp
        // (a 64:30 seek on a file VLC thought 62:27 long showed 64:34 over 62:31 audio).
        if (_gaplessEngine)
            Interlocked.Exchange(ref _enginePendingBaseMs[EngineSlotOf(_player)], clampedMs);

        // Restart-instead-of-seek for the start region. An in-place backward seek
        // to the beginning desyncs LibVLC's mmdevice output clock on files with
        // encoder-delay priming: VLC logs "playback too early (-58000)" (the
        // inserted priming samples), abandons resampling, then drops + flushes
        // every buffer ~4×/sec permanently — the audible restart stutter, proven
        // in the VLC diagnostic log. A fresh Play() tears down and rebuilds the
        // audio output clock with correct priming, avoiding the desync. This
        // covers both the Previous-restart and drag-to-start paths, which both
        // funnel into Seek(~0). Forward / mid-track seeks keep the fast in-place
        // path below.
        if (clampedMs <= StartSeekRestartThresholdMs &&
            !string.IsNullOrEmpty(_currentMediaPath))
        {
            lock (_seekGate)
            {
                _latestSeekMs = -1; // discard any queued in-place seek for this drag
            }
            _positionTimer.Stop();
            // Apply the residual offset (e.g. drag to 0.4s) after the clean
            // restart; exact-zero restarts need no pending seek.
            Interlocked.Exchange(ref _pendingSeekMs, clampedMs > 0 ? clampedMs : -1);
            _restartPausedRequest = _isPaused;
            DebugLogger.Info(DebugLogger.Category.Playback, "Seek.Restart",
                $"reason=startRegion, vlcState={state}, targetMs={clampedMs}, opensPaused={_isPaused}");
            Interlocked.Exchange(ref _lastSeekRestartTick, Environment.TickCount64);
            Play(_currentMediaPath, _currentFallbackPath);
            return;
        }

        // An MP3 playing on the native MP3 demuxer (the gapless open, see ApplyMp3Demux)
        // keeps its end padding after an in-place seek, and a VBR one lands seconds off the
        // target with the timeline showing the target. Reopen it at the position instead:
        // an open at a position goes through avformat (exact seeks, padding cut by the engine).
        if (_seekReopensMedia.TryGetValue(_currentMedia, out _) &&
            !string.IsNullOrEmpty(_currentMediaPath))
        {
            lock (_seekGate)
            {
                _latestSeekMs = -1;
            }
            _positionTimer.Stop();
            Interlocked.Exchange(ref _pendingSeekMs, clampedMs > 0 ? clampedMs : -1);
            _restartPausedRequest = _isPaused;
            DebugLogger.Info(DebugLogger.Category.Playback, "Seek.Restart",
                $"reason=gaplessMp3, vlcState={state}, targetMs={clampedMs}, opensPaused={_isPaused}");
            Interlocked.Exchange(ref _lastSeekRestartTick, Environment.TickCount64);
            Play(_currentMediaPath, _currentFallbackPath);
            return;
        }

        // Stop the position timer before enqueuing the seek so the timer thread
        // cannot read _player.Time concurrently while the seek worker writes it.
        // The worker restarts the timer after the seek is applied.
        _positionTimer.Stop();

        lock (_seekGate)
        {
            _latestSeekMs = clampedMs;
        }

        EnsureSeekWorker();
    }

    // ── VLC event handlers (fired on VLC's internal thread) ─────

    // LibVLCSharp raises MediaPlayer events with its internal event manager as the sender,
    // never the MediaPlayer (MediaPlayerEventManager.OnEndReached: Invoke(this, EventArgs.Empty);
    // LibVLCSharp 3.9.3 and 3.10.2). Every handler that compared the sender with _player read
    // every event as coming from an inactive player: EndReached was ignored and VLC errors
    // never surfaced, since 05-04. Each player's handlers therefore close over the player.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<MediaPlayer, Tuple<EventHandler<EventArgs>, EventHandler<EventArgs>>> _playerEvents = new();

    private void AttachPlayerEvents(MediaPlayer player)
    {
        EventHandler<EventArgs> ended = (_, e) => OnEndReached(player, e);
        EventHandler<EventArgs> error = (_, e) => OnError(player, e);
        _playerEvents.AddOrUpdate(player, Tuple.Create(ended, error));
        player.EndReached += ended;
        player.EncounteredError += error;
    }

    private void DetachPlayerEvents(MediaPlayer player)
    {
        if (!_playerEvents.TryGetValue(player, out var handlers)) return;
        player.EndReached -= handlers.Item1;
        player.EncounteredError -= handlers.Item2;
        _playerEvents.Remove(player);
    }

    // VLC invokes these on its own native event thread. An exception unwinding out of a
    // managed handler back into native code terminates the process — it cannot be caught
    // upstream. Both handlers are therefore wrapped whole. (The concrete case: Dispose()
    // frees _positionTimer while an EndReached is in flight, and the _positionTimer.Start()
    // at the end of the handler — outside the old inner try — threw ObjectDisposedException.)
    private void OnEndReached(object? sender, EventArgs e)
    {
        try { OnEndReachedCore(sender); }
        catch (Exception ex)
        {
            try { DebugLogger.Warn(DebugLogger.Category.Playback, "VLC.EndReached.Threw", ex.Message); }
            catch { }
        }
    }

    private void OnEndReachedCore(object? sender)
    {
        if (_disposed) return;
        // Logged off this thread: it is LibVLC's input thread, inside its event callback, and
        // with the diagnostic log on every entry is a synchronous file write (WriteVlcDiag).

        // Engine: the input's end of stream for its segment. The amem drain callback marks it
        // first (harness 11-29: GaplessEngine.Drain at "EOF reached", ~100 ms before this
        // event); this repeats it, idempotent, for both roles (the staged player's early
        // input end included). Only for a player that is still an engine slot: EngineSlotOf
        // reads any other player as slot 1 and would end the live segment there.
        if (_gaplessEngine && sender is MediaPlayer endedPlayer &&
            (ReferenceEquals(endedPlayer, _enginePlayers[0]) || ReferenceEquals(endedPlayer, _enginePlayers[1])))
        {
            try
            {
                var slot = EngineSlotOf(endedPlayer);
                Volatile.Read(ref _engineSegments[slot])?.MarkEndOfStream();
                Volatile.Write(ref _engineEndAnnounced[slot], true);
            }
            catch { /* transitional */ }
        }
        if (!ReferenceEquals(sender, _player))
        {
            // Engine diagnosis: name the sender so a wedged end can be traced.
            if (_gaplessEngine && sender is MediaPlayer sp)
                DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Info, "VLC.EndReached.IgnoredInactive",
                    $"senderSlot={EngineSlotOf(sp)}, playerSlot={EngineSlotOf(_player)}");
            else
                DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Info, "VLC.EndReached.IgnoredInactive");
            return;
        }

        var sessionId = CurrentSessionId;
        if (_gaplessEngine)
        {
            // Engine: the input ends ~1 s (the ring depth) before the audible end, and the
            // segment being heard can still be the previous track's tail on the other slot.
            // The end of THIS track is when its own segment has played out — the position
            // tick's drained check (see OnPositionTimerElapsed) arms the end grace from that,
            // which was the only end path in production for months (this event never got
            // here, see AttachPlayerEvents). A grace timed from here, from whatever segment
            // the sink was rendering, fired TrackEnded before a short spliced-in track was
            // heard. No pause / timer side effects either: a paused tail stays paused.
            DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Info, "VLC.EndReached", $"session={sessionId}, engine=True");
            return;
        }

        if (_transitionInFlight)
        {
            // A crossfade/AutoMix transition is committing: this EndReached is the
            // OUTGOING track reaching its natural end mid-fade (sender is still the
            // pre-swap _player), but sessionId already names the INCOMING track —
            // PlayInternal bumps it before the transition worker runs. Arming the
            // grace deadline here would fire TrackEnded for the new session ~1.2 s
            // later and double-advance the queue (a track gets skipped). The
            // transition owns the advance; every cancel/fault path clears the flag.
            DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Info, "VLC.EndReached.IgnoredTransition", $"session={sessionId}");
            return;
        }

        var elapsedSinceStartMs = (DateTime.UtcNow.Ticks - Interlocked.Read(ref _lastPlayStartTicksUtc)) / TimeSpan.TicksPerMillisecond;
        if (elapsedSinceStartMs is >= 0 and < 500)
        {
            // A track genuinely shorter than the stale window ends this fast for
            // real — swallowing its EndReached stalled the queue forever. Only treat
            // the event as stale when the current media is known to be longer.
            // No libvlc call in here (the position timer's last length only): this runs on
            // the input thread inside VLC's event callback, and a _player.Length waits for
            // the input lock that a concurrent Stop() holds while it waits for this callback.
            var knownLenMs = Interlocked.Read(ref _lastKnownLengthMs);
            if (knownLenMs <= 0 || knownLenMs >= 500)
            {
                DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Info, "VLC.EndReached.IgnoredStale", $"session={sessionId}");
                return;
            }
        }

        DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Info, "VLC.EndReached", $"session={sessionId}");
        _isPaused = false;

        // Fire a final position update at the track's full duration so lyrics
        // and UI reflect the complete position before the track transitions.
        // VLC fires EndReached before the audio buffer fully drains, which
        // can cause lyrics/UI to cut early if TrackEnded is fired immediately.
        // The last known good length (captured by the position timer): _player.Length
        // can return 0 after EndReached, and must not be called here (see above).
        try
        {
            var len = Interlocked.Read(ref _lastKnownLengthMs);
            if (len > 0)
                PositionChanged?.Invoke(this, TimeSpan.FromMilliseconds(len));
        }
        catch { /* a subscriber threw */ }

        ArmEndGrace(sessionId);
        // A track change that swapped _player while this handler ran (a handoff commits on
        // another thread, and its post-swap reset may already have passed) must not inherit
        // this end: the grace would fire TrackEnded for the incoming track (a skipped song).
        var armedDeadline = Interlocked.Read(ref _endReachedDeadlineTicksUtc);
        if (!ReferenceEquals(sender, _player) || sessionId != CurrentSessionId)
        {
            Interlocked.CompareExchange(ref _endReachedDeadlineTicksUtc, 0, armedDeadline);
            DebugLogger.LogOffThread(DebugLogger.Category.Playback, DebugLogger.Level.Info, "VLC.EndReached.IgnoredSwapped", $"session={sessionId}");
            return;
        }
        StartPositionTimer();
    }

    // macOS (no splice engine there, so every track ends on the classic path): an input that
    // read its file and ended without handing a single audio block to the output (random bytes
    // named .flac, an .mp3 of zeros) ended like a song after the grace, so the queue moved on
    // with no "can't play" notice. The engine tells this from its empty segment (VLC.NoAudio
    // above); here the media's own counters say it (harness, dummy output: random .mp3 read
    // 262 KB, 47 blocks "decoded", 0 played; a 3 s song 141 played). Null for a song that
    // played, and when the counters say nothing (nothing read), so a song is never failed for it.
    private string? ClassicInputPlayedNoAudio()
    {
        if (!OperatingSystem.IsMacOS() || _gaplessEngine || _currentMedia is not { } media)
            return null;
        try
        {
            var stats = media.Statistics;
            return stats.ReadBytes > 0 && stats.PlayedAudioBuffers == 0
                ? $"read {stats.ReadBytes} B, decoded blocks {stats.DecodedAudio}, played blocks 0"
                : null;
        }
        catch
        {
            return null; // media released under us: let the end stand
        }
    }

    // Arms the end grace for the current input (classic path; on the engine the position
    // tick's drained check arms it, see OnPositionTimerElapsed).
    private void ArmEndGrace(long sessionId)
    {
        if (_gaplessEngine)
            return;
        var deadline = DateTime.UtcNow.AddMilliseconds(EndReachedGraceMs).Ticks;
        Interlocked.Exchange(ref _endReachedSessionId, sessionId);
        Interlocked.Exchange(ref _endReachedDeadlineTicksUtc, deadline);
    }

    private void OnError(object? sender, EventArgs e)
    {
        try
        {
            if (_disposed) return;
            if (!ReferenceEquals(sender, _player))
            {
                // Engine: a staged input that failed decodes nothing more. Its segment ends
                // where it stopped, so the sink plays what it has and moves on instead of
                // padding silence for it; once it is spliced in, the drained check reports
                // the error (see OnPositionTimerElapsed).
                if (_gaplessEngine && sender is MediaPlayer failed &&
                    (ReferenceEquals(failed, _enginePlayers[0]) || ReferenceEquals(failed, _enginePlayers[1])))
                {
                    try { Volatile.Read(ref _engineSegments[EngineSlotOf(failed)])?.MarkEndOfStream(); }
                    catch { /* transitional */ }
                }
                DebugLogger.Warn(DebugLogger.Category.Playback, "VLC.Error.IgnoredInactive");
                return;
            }

            DebugLogger.Error(DebugLogger.Category.Playback, "VLC.Error", "VLC encountered a playback error");
            Interlocked.Exchange(ref _inputErrorReportedSession, CurrentSessionId);
            ResetEndReachedPending();
            _positionTimer.Stop();
            _isPaused = false;
            PlaybackError?.Invoke(this, "VLC encountered a playback error.");
        }
        catch (Exception ex)
        {
            try { DebugLogger.Warn(DebugLogger.Category.Playback, "VLC.Error.Threw", ex.Message); }
            catch { }
        }
    }

    // 1 while a position-timer callback is inside the body. Timer.Stop() does NOT
    // wait for an in-flight Elapsed callback, so RebuildOutputModeLocked/Dispose
    // spin on this after stopping the timer — otherwise the old player can be
    // disposed while a late callback is still inside a native _player call
    // (use-after-free the CLR can't catch).
    private int _positionTickActive;
    private long _lastPositionTickUtcTicks;

    // Every (re)start after the timer was stopped on purpose: a track change, a seek or a
    // pause stops it, and the first tick after it measured that whole stop as a stall. The
    // field log's "PositionTimer.Stall | gapMs=260..700" right after nearly every track start
    // was PlayInternal's own open (timer stopped from its start to after _player.Play), with
    // VLC logging all through it — not a freeze, but it buried the real ones.
    private void StartPositionTimer()
    {
        Interlocked.Exchange(ref _lastPositionTickUtcTicks, 0);
        _positionTimer.Start();
    }

    private void OnPositionTimerElapsed(object? sender, System.Timers.ElapsedEventArgs e)
    {
        if (_disposed) return;

        // The timer runs only while audio is playing — it doubles as the
        // keep-alive's "still in use" heartbeat (cheap: one volatile write).
        _keepAlive?.NotifyActivity();

        if (Interlocked.CompareExchange(ref _positionTickActive, 1, 0) != 0) return;

        // Rare-dropout diagnostic (2026-07-23 fingerprint: VLC "PCR too late" +
        // "buffer too late" with the 1000ms cushion exhausted): a tick-to-tick
        // gap far past the 100ms cadence means THIS process/system stalled too.
        // Next occurrence: gap line + VLC lines = system-wide freeze; VLC lines
        // alone = native input (disk) stall. A pause and every restart after an
        // intentional stop (track change, seek) clear the baseline (see
        // StartPositionTimer). One line per event.
        var tickNowTicks = DateTime.UtcNow.Ticks;
        // A tick landing while paused (one already queued when Pause stopped the timer)
        // must not re-seed the baseline the pause just cleared.
        var tickPrevTicks = Interlocked.Exchange(ref _lastPositionTickUtcTicks, _isPaused ? 0 : tickNowTicks);
        if (tickPrevTicks != 0 && !_isPaused && _currentMedia != null)
        {
            var gapMs = (tickNowTicks - tickPrevTicks) / TimeSpan.TicksPerMillisecond;
            // Was "> 750 and < 10_000", which straddled the evidence on both sides: a
            // dropout costing ~1s of clock can stall well under 750ms, and the upper
            // bound silently discarded the long freezes that most need reporting.
            // 250ms is still 2.5x the 100ms cadence, so ordinary scheduling jitter
            // stays quiet.
            if (gapMs > 250)
            {
                DebugLogger.Info(DebugLogger.Category.Playback, "PositionTimer.Stall", $"gapMs={gapMs}");
                // Also mirrored into the dev-mode session log: this marker next to
                // VLC's "buffer too late … dropped" pair = app/system-wide freeze;
                // the VLC pair alone = input/disk-side stall (see rare-dropout hunt).
                DebugLog.Write("Playback", $"position-timer stall: gapMs={gapMs}");
            }
        }

        try
        {
            var sessionId = CurrentSessionId;
            var endDeadlineTicks = Interlocked.Read(ref _endReachedDeadlineTicksUtc);
            if (endDeadlineTicks != 0)
            {
                var pendingEndSessionId = Interlocked.Read(ref _endReachedSessionId);
                if (pendingEndSessionId != sessionId)
                {
                    DebugLogger.Info(DebugLogger.Category.Playback, "VLC.Event.IgnoredStale", $"eventSession={pendingEndSessionId}, currentSession={sessionId}");
                    ResetEndReachedPending();
                    return;
                }

                // During grace period, report the full track duration so lyrics/UI
                // see the complete position. Fall back to last known good length
                // because _player.Length can return 0 after EndReached.
                // Engine: while the audible tail still renders, report the honest
                // sink position instead (see the deadline note in OnEndReachedCore);
                // the full-duration snap still happens once the tail drains.
                if (EngineActiveTailSegment() is { } graceSeg)
                {
                    PositionChanged?.Invoke(this, TimeSpan.FromMilliseconds(graceSeg.PositionMs));
                }
                else
                {
                    var len = CurrentLengthMs();
                    if (len <= 0)
                        len = Interlocked.Read(ref _lastKnownLengthMs);
                    if (len > 0)
                        PositionChanged?.Invoke(this, TimeSpan.FromMilliseconds(len));
                }

                if (DateTime.UtcNow.Ticks >= endDeadlineTicks &&
                    Interlocked.CompareExchange(ref _endReachedDeadlineTicksUtc, 0, endDeadlineTicks) == endDeadlineTicks)
                {
                    _positionTimer.Stop();
                    if (pendingEndSessionId == CurrentSessionId)
                    {
                        if (ClassicInputPlayedNoAudio() is { } stats)
                        {
                            if (Interlocked.Exchange(ref _inputErrorReportedSession, sessionId) != sessionId)
                            {
                                DebugLogger.Warn(DebugLogger.Category.Playback, "VLC.NoAudio",
                                    $"input ended without playing audio ({stats}), path={LogName(_currentMediaPath ?? string.Empty)}");
                                PlaybackError?.Invoke(this, $"No audio in: {_currentMediaPath}");
                            }
                        }
                        else
                        {
                            TrackEnded?.Invoke(this, EventArgs.Empty);
                        }
                    }
                }

                return;
            }

            // Don't gate on IsPlaying — VLC sets IsPlaying=false before the audio
            // output buffer fully drains, which kills position updates while music
            // is still audible. The timer lifecycle (Start on Play, Stop on
            // Pause/Stop) already controls when updates should fire.
            //
            // End of track the events did not arm. Engine: once VLC says the current
            // input Ended and that input's OWN segment has played out, arm the end
            // grace — the engine's end path (EndReached only marks the input end, see
            // OnEndReachedCore); the log says when VLC never announced the end. Classic
            // path: an Ended input with nothing armed (its EndReached was taken for a
            // stale one: a file shorter or broken enough to end inside the 500 ms window
            // wedged there) gets the regular grace. An input that failed (Error) plays
            // out what it decoded, then reports the error once (a staged input's
            // failure was never reported when it happened).
            if (!_isPaused && _currentMedia != null &&
                Interlocked.Read(ref _endReachedDeadlineTicksUtc) == 0)
            {
                try
                {
                    var inputState = _player.State;
                    if (inputState is VLCState.Ended or VLCState.Error)
                    {
                        var drained = !_gaplessEngine || EngineEndedInputDrained(
                            Volatile.Read(ref _engineSegments[EngineSlotOf(_player)]));
                        if (drained && inputState == VLCState.Error)
                        {
                            if (Interlocked.Exchange(ref _inputErrorReportedSession, sessionId) != sessionId)
                            {
                                DebugLogger.Error(DebugLogger.Category.Playback, "VLC.Error", "input failed (reported by the end check)");
                                _positionTimer.Stop();
                                PlaybackError?.Invoke(this, "VLC encountered a playback error.");
                            }
                            return;
                        }
                        // Engine: an input that ended without ever writing a block had nothing to
                        // play. It used to end like a song after a stretch of silence and the
                        // queue moved on with no "can't play" notice; it fails like an unreadable file.
                        if (drained && _gaplessEngine &&
                            Volatile.Read(ref _engineSegments[EngineSlotOf(_player)]) is { EndedWithoutAudio: true })
                        {
                            if (Interlocked.Exchange(ref _inputErrorReportedSession, sessionId) != sessionId)
                            {
                                DebugLogger.Warn(DebugLogger.Category.Playback, "VLC.NoAudio",
                                    $"input ended without a single audio block, path={LogName(_currentMediaPath ?? string.Empty)}");
                                _positionTimer.Stop();
                                PlaybackError?.Invoke(this, $"No audio in: {_currentMediaPath}");
                            }
                            return;
                        }
                        if (drained)
                        {
                            var announced = _gaplessEngine && Volatile.Read(ref _engineEndAnnounced[EngineSlotOf(_player)]);
                            DebugLogger.Log(DebugLogger.Category.Playback,
                                announced ? DebugLogger.Level.Info : DebugLogger.Level.Warn,
                                "GaplessEngine.EndWatchdog",
                                announced
                                    ? "input ended and played out — arming end grace"
                                    : $"input Ended with no end armed (engine={_gaplessEngine}) — arming end grace");
                            Interlocked.Exchange(ref _endReachedSessionId, sessionId);
                            Interlocked.Exchange(ref _endReachedDeadlineTicksUtc,
                                DateTime.UtcNow.AddMilliseconds(_gaplessEngine ? 250 : EndReachedGraceMs).Ticks);
                            // Engine: the segment that played out is no longer the sink's, so the
                            // read below would fall back to _player.Time, which stands where the
                            // input's last block was dated (12-14: 10.7 s of a 12.0 s song): the
                            // position stepped back 1.2 s at the end of every song. The grace
                            // reports the full length from the next tick.
                            if (_gaplessEngine) return;
                        }
                    }
                }
                catch { /* transitional player state */ }
            }

            // Engine: _player.Time leads the AUDIBLE position by the ring depth
            // (amem reports no latency to VLC), so position comes from the sink's
            // active segment. While the previous track's tail is still rendering
            // (segment belongs to the swapped-out player), the incoming track
            // hasn't audibly started — report 0 for it.
            long time;
            if (_gaplessEngine && _gaplessSink?.Provider.ActiveSegment is { } audibleSeg)
                time = audibleSeg.Source is int audibleSlot && audibleSlot == EngineSlotOf(_player)
                    ? audibleSeg.PositionMs
                    : 0;
            else
                time = _player.Time;
            if (time >= 0 && sessionId == Interlocked.Read(ref _reopenFloorSession))
            {
                if (time + 500 < Interlocked.Read(ref _reopenFloorMs) &&
                    DateTime.UtcNow.Ticks < Interlocked.Read(ref _reopenFloorUntilTicks))
                    return; // the reopened input is not at its position yet
                Interlocked.Exchange(ref _reopenFloorSession, -1);
            }
            if (time >= 0)
            {
                // Track the last known good length during normal playback.
                // _player.Length is reliable while playing but can return 0
                // after EndReached. Capturing it here ensures the grace
                // handler always has a valid fallback.
                var len = CurrentLengthMs();
                if (len > 0)
                    Interlocked.Exchange(ref _lastKnownLengthMs, len);

                var pos = TimeSpan.FromMilliseconds(time);
                if (sessionId == CurrentSessionId)
                    PositionChanged?.Invoke(this, pos);
            }
        }
        catch
        {
            // Player may have been disposed between check and read — safe to ignore
        }
        finally
        {
            Volatile.Write(ref _positionTickActive, 0);
        }
    }

    // Bounded spin-waits used before disposing a player: drain a late in-flight
    // position-timer callback / seek-worker iteration so neither is still inside
    // a native _player call when the handle is freed. Bounded so a wedged native
    // call can't hang rebuild/shutdown.
    private void DrainPositionTimerCallback(int maxMs = 500)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref _positionTickActive) != 0 && sw.ElapsedMilliseconds < maxMs)
            Thread.Sleep(1);
    }

    private void DrainSeekWorker(int maxMs = 1000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref _seekWorkerActive) != 0 && sw.ElapsedMilliseconds < maxMs)
            Thread.Sleep(1);
    }

    // RCU-style reclamation for a swapped-out MediaPlayer: readers hold the old
    // reference for microseconds, so a generous delay makes the free safe without
    // locking every _player read. Used by RebuildOutputModeLocked (not shutdown —
    // Dispose() reclaims immediately after draining, when no UI reader remains).
    private static void DisposePlayerDeferred(MediaPlayer player)
    {
        _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(
            _ => { try { player.Dispose(); } catch { } },
            TaskScheduler.Default);
    }

    private void EnsureSeekWorker()
    {
        if (Interlocked.CompareExchange(ref _seekWorkerActive, 1, 0) != 0)
            return;

        // Run on a dedicated, above-normal-priority thread rather than the shared
        // ThreadPool. The worker dips output volume to 0, writes _player.Time, then
        // restores — if it is descheduled mid-dip the audio stays silent. A library
        // scan saturates the pool with parallel metadata reads, so a pooled worker
        // gets starved between dip and restore (audible as the audio cutting out
        // while scrubbing during a scan). A dedicated prioritised thread keeps that
        // dip→restore window tight under load.
        var worker = new Thread(() =>
        {
            // Seek() stops the position timer before enqueuing; normally the worker
            // restarts it after applying the seek. If every dequeued seek was skipped
            // (transient Length==0 mid-transition), nothing restarted it and position/
            // lyrics updates stayed frozen — track that and recover on exit.
            var sawUnappliedSeek = false;
            try
            {
                while (true)
                {
                    long targetMs;
                    lock (_seekGate)
                    {
                        targetMs = _latestSeekMs;
                        _latestSeekMs = -1;
                    }

                    if (targetMs < 0)
                    {
                        if (sawUnappliedSeek && !_disposed && !_isPaused && _currentMedia != null)
                            StartPositionTimer();
                        break;
                    }

                    var lastAppliedTicks = Interlocked.Read(ref _lastAppliedSeekTicksUtc);
                    if (lastAppliedTicks > 0)
                    {
                        var elapsedMs = (DateTime.UtcNow.Ticks - lastAppliedTicks) / TimeSpan.TicksPerMillisecond;
                        var waitMs = SeekThrottleMs - elapsedMs;
                        if (waitMs > 0)
                            Thread.Sleep((int)waitMs);
                    }

                    if (_disposed || _currentMedia == null)
                        break;

                    var len = CurrentLengthMs();
                    if (len <= 0)
                    {
                        DebugLogger.Info(DebugLogger.Category.Playback, "Seek.Dropped",
                            $"reason=lengthZeroAtApply, targetMs={targetMs}");
                        sawUnappliedSeek = true;
                        continue;
                    }

                    targetMs = Math.Clamp(targetMs, 0, len);
                    sawUnappliedSeek = false;

                    var nowTicks = DateTime.UtcNow.Ticks;
                    DebugLogger.Info(DebugLogger.Category.Playback, "Seek.Apply", $"targetMs={targetMs}, state={_player.State}, isPlaying={_player.IsPlaying}");
                    // A seek before the playing file's background read began: start it now.
                    _fileWarmer.StartNow();
                    // Exclusive Mode: the flush this seek makes arms the head-block cut.
                    if (_exclusiveOut != null)
                        _exclusiveSeekTrim.Seeking(targetMs);

                    // An in-place Time write flushes the audio buffer and playback
                    // resumes mid-waveform — VLC drops a "buffer too late" on every
                    // seek, audible as a click. Silence the output across the seek to
                    // mask it. HOW we dip depends on the volume path, because writing
                    // the wrong control strands the volume:
                    //   • OS-session (Windows mmdevice): _player.Volume IS the shared
                    //     session, so restoring it to 100 would leave the session at
                    //     full volume. Dip the session LEVEL and restore it to the
                    //     user's current level instead (mmdevice ramps it click-free).
                    //   • Native integer volume (macOS/Linux): dip/restore _player.Volume.
                    //   • WASAPI callback sink (exclusive mode): the sink owns gain — seek.
                    // Paused/muted is already silent, so just seek.
                    if (_isPaused || IsMuted)
                    {
                        _player.Time = targetMs;
                    }
                    else if (ActiveCallbackSink != null || _gaplessEngine)
                    {
                        // Exclusive Mode / WASAPI gain path: the sink owns gain and
                        // _player.Volume is pinned at 100. Touching the OS session here
                        // (which the branch below would do, since _sessionVolume is
                        // non-null by default on Windows) would duck the whole process
                        // session on top of the sink's own level. Just seek — the
                        // sink declicks the flush cut and fades the refill in itself.
                        // Gapless engine: the splice provider declicks + fades every
                        // cut junction itself — the duck was masking a legacy VLC
                        // flush click that no longer reaches the speakers, while its
                        // -12dB dip (near-silence at low sliders) read as a pause on
                        // every timeline click.
                        _player.Time = targetMs;
                    }
                    else if (_sessionVolume is { } sv)
                    {
                        var savedMilli = Volatile.Read(ref _rampCurrentMilli);
                        if (savedMilli < 0)
                            savedMilli = CurvedVolumeToLevelMilli(
                                ApplyReplayGainScalar(ApplyVolumeCurve(Math.Clamp(_userVolume + _volumeAdjust, 0, 100))));
                        // Duck to 25% (~-12 dB) instead of muting. A full dip to 0
                        // measured as ~63-120 ms of dead output at the endpoint (the
                        // OS ramps every session write, stretching the 20 ms hold),
                        // audible as a split-second cut on every timeline/lyrics
                        // click. -12 dB still masks the buffer-flush click, but the
                        // output never goes silent.
                        sv.SetLevel(savedMilli / 4 / 1000.0);
                        _player.Time = targetMs;
                        Thread.Sleep(SeekFadeMs);
                        if (!sv.SetLevel(savedMilli / 1000.0))
                        {
                            // A failed restore strands the session ducked — and
                            // Windows persists per-app session volume across app
                            // restarts. Re-resolve the session and retry once.
                            sv.Invalidate();
                            if (!sv.SetLevel(savedMilli / 1000.0))
                                NoteSessionWriteFailed(savedMilli, "seekRestore");
                        }
                        Volatile.Write(ref _rampCurrentMilli, savedMilli);
                    }
                    else
                    {
                        // Native integer volume (macOS/Linux). The callback-sink and
                        // OS-session cases are both handled above, so this is the only
                        // remaining path. The seek still applies immediately (nothing
                        // slow runs BEFORE it), so the worker's seek-vs-track-change
                        // timing is unchanged; the fade-in bails if a Play() swaps the
                        // track so it never fights PlayInternal's volume set.
                        var mediaAtSeek = _currentMedia;
                        // The user's intended level, NOT the live _player.Volume. A
                        // scrub applies one fade per coalesced seek, so reading the
                        // player back made every run the next run's ceiling: a seek
                        // landing inside the previous fade (or inside PlayInternal's
                        // 40ms track-start fade) captured a partial value — 0 at the
                        // worst moment — and restored to that permanently. Same source
                        // PlayInternal uses for targetVolume, so a seek can no longer
                        // drift the track away from the slider.
                        var restoreVol = GetTargetVlcVolume();
                        SetPlayerVolumeGuarded(_player, 0);
                        _player.Time = targetMs;
                        FadePlayerVolumeFadeIn(restoreVol, SeekFadeMs, mediaAtSeek);
                    }
                    Interlocked.Exchange(ref _lastAppliedSeekTicksUtc, nowTicks);

                    // Restart the position timer now that the seek is applied.
                    // It was stopped in Seek() to prevent concurrent _player.Time
                    // reads from the timer thread racing the write above.
                    if (!_isPaused)
                        StartPositionTimer();
                    else
                        // When paused, VLC accepts seek but may not emit position updates.
                        PositionChanged?.Invoke(this, TimeSpan.FromMilliseconds(targetMs));
                }
            }
            catch (Exception ex)
            {
                // If a seek fails due to transient VLC state, keep player alive.
                try { DebugLogger.Warn(DebugLogger.Category.Playback, "Seek.Failed", $"{ex.GetType().Name}: {ex.Message}"); }
                catch { }
            }
            finally
            {
                Interlocked.Exchange(ref _seekWorkerActive, 0);
                lock (_seekGate)
                {
                    if (_latestSeekMs >= 0 && !_disposed && _currentMedia != null)
                        EnsureSeekWorker();
                }
            }
        })
        {
            IsBackground = true,
            Name = "VlcSeekWorker",
            Priority = ThreadPriority.AboveNormal
        };
        worker.Start();
    }

    private void ResetEndReachedPending()
    {
        Interlocked.Exchange(ref _endReachedDeadlineTicksUtc, 0);
        Interlocked.Exchange(ref _endReachedSessionId, 0);
    }

    private void CancelSkipCts()
    {
        try { _skipCts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void CancelOpenCts()
    {
        try { _openCts.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Engine: whether releasing the standby may touch it, given its slot's
    /// segment. Nothing staged means a splice made the standby the OUTGOING
    /// player, and an unfinished segment there is the audible tail (a crossfade's
    /// fading tail for up to 12 s, or a drained ring's last moment). Killing it
    /// on a queue edit, shuffle/repeat toggle, pause, seek or settings change
    /// dropped the old track in one read and snapped the new one to full level;
    /// QueueInactivePlayerCleanup retires it. Only PrepareNext reusing the
    /// standby takes it over: a live tail is abandoned (its decoder is about to
    /// be stopped), a drained one keeps playing out of the ring.
    /// <paramref name="abandon"/>: abandon the segment before the Stop.
    /// </summary>
    internal static bool EngineStandbyReleasable(
        GaplessTrackSegment? standbySegment, bool standbyPrepared, bool reuseStandby, out bool abandon)
    {
        abandon = false;
        if (standbySegment == null)
            return true;
        if (!standbyPrepared && !reuseStandby && !standbySegment.IsFinished)
            return false;
        abandon = standbyPrepared || !standbySegment.EndOfStream;
        return true;
    }

    private void ReleasePreparedNext(bool reuseStandby = false)
    {
        if (_gaplessEngine)
        {
            _engineStagedPath = null;
            var standbySeg = Volatile.Read(ref _engineSegments[EngineSlotOf(_standbyPlayer)]);
            if (!EngineStandbyReleasable(standbySeg, _standbyPrepared, reuseStandby, out var abandon))
            {
                DebugLogger.Info(DebugLogger.Category.Playback, "GaplessEngine.TailKept",
                    $"slot={EngineSlotOf(_standbyPlayer)}, eos={standbySeg!.EndOfStream}");
                return;
            }
            // Unblock the staging writer BEFORE Stop() joins its decoder thread
            // (a Write blocked on a full ring would deadlock the stop). The
            // abandoned segment is skipped by the sink's splice loop.
            if (abandon)
            {
                try { standbySeg!.Abandon(); } catch { }
            }
            // A held staged input is stopped below, not resumed.
            if (ReferenceEquals(_engineHeldStandby, _standbyPlayer)) _engineHeldStandby = null;
        }
        try { _standbyPlayer.Stop(); } catch { }
        SetPlayerVolumeGuarded(_standbyPlayer, 0);
        try { _standbyPlayer.UnsetEqualizer(); } catch { }
        _standbyMedia?.Dispose();
        _standbyMedia = null;
        _standbyPath = null;
        _standbyStartPositionMs = -1;
        Interlocked.Exchange(ref _standbyPreparedTicksUtc, 0);
        _standbyPrepared = false;
    }

    // ── Dispose ─────────────────────────────────────────────────

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Volatile.Write(ref _rampTargetMilli, -1); // stop the volume ramp worker
        _fileWarmer.Dispose();
        _nextFileWarmer.Dispose();

        ResetEndReachedPending();
        lock (_seekGate) { _latestSeekMs = -1; }

        // Engine first: Clear() unblocks any writer stuck in a full ring so the
        // player Stops/Disposes below can join their decoder threads.
        if (_gaplessEngine)
        {
            EngineClearAll();
            try { _gaplessSink?.Dispose(); } catch { }
            _gaplessSink = null;
        }

        // Unsubscribe BEFORE disposing the timer. OnEndReached ends with
        // _positionTimer.Start(), so an event landing between the Dispose and the
        // unsubscribe threw ObjectDisposedException on VLC's native event thread and
        // killed the process. (The handlers are also wrapped now, but ordering these
        // correctly means the window doesn't exist in the first place.)
        DetachPlayerEvents(_player);
        DetachPlayerEvents(_standbyPlayer);

        _positionTimer.Stop();
        _positionTimer.Dispose();
        // Timer.Stop/Dispose don't wait for an in-flight callback; drain it (and
        // the seek worker) so the _player.Dispose() below can't free a handle a
        // late callback is still using.
        DrainPositionTimerCallback();
        DrainSeekWorker();

        CancelSkipCts();
        _skipCts.Dispose();
        CancelOpenCts();
        _openCts.Dispose();
        lock (_volumeWriteLock)
        {
            try { _volumeTrailingCts?.Cancel(); } catch { }
            _volumeTrailingCts?.Dispose();
            _volumeTrailingCts = null;
        }

        // Wait (briefly) for any in-flight PlayInternal/crossfade worker to drain so
        // the native players/libvlc below aren't disposed under its feet. _disposed
        // is already set and _skipCts cancelled, so fades bail within a step; the
        // timeout keeps shutdown bounded if a worker is wedged inside libvlc.
        var lockHeld = false;
        try { lockHeld = _playbackLock.Wait(TimeSpan.FromSeconds(3)); }
        catch (ObjectDisposedException) { }

        try { _player.Stop(); } catch { }
        try { _standbyPlayer.Stop(); } catch { }

        lock (_equalizerLock)
        {
            _equalizer?.Dispose();
            _equalizer = null;
        }
        DebugLog.VlcBridgeChanged -= OnVlcBridgeChanged;
        try { _libVlc.Log -= OnVlcLogForDecoderWedge; } catch { }
        try { _libVlc.Log -= OnVlcLogForResampler; } catch { }
        lock (_devBridgeLock)
        {
            if (_devBridgeAttached)
            {
                try { _libVlc.Log -= OnVlcLogForBridge; } catch { }
                _devBridgeAttached = false;
            }
        }
        if (_vlcDiagWriter != null)
        {
            try { _libVlc.Log -= OnVlcLog; } catch { }
            try { DebugLogger.EntryAdded -= OnDebugEntryForDiag; } catch { }
            var w = _vlcDiagWriter;
            _vlcDiagWriter = null;
            try { w.Dispose(); } catch { } // drains what is queued (bounded wait)
        }

        _osSessionVolume?.Dispose();
        _wasapiOut?.Dispose();
        lock (_exclusiveSinkLock)
        {
            _exclusiveOut?.Dispose();
            _exclusiveOut = null;
        }
        _keepAlive?.Dispose();

        _currentMedia?.Dispose();
        _standbyMedia?.Dispose();
        _player.Dispose();
        _standbyPlayer.Dispose();
        _libVlc.Dispose();
        lock (_engineInTapLock)
        {
            try { _engineInTap?.Dispose(); } catch { }
            _engineInTap = null;
        }
        if (lockHeld)
        {
            try { _playbackLock.Release(); } catch { }
        }
        _playbackLock.Dispose();
    }

    // ── VLC diagnostics (gated; see field comment above) ───────────

    private void TryEnableVlcDiagnostics()
    {
        try
        {
            // NOCTIS_VLC_LOG_DIR: a second copy (a dev build next to the installed app) cannot
            // share the Desktop file, which the first one holds open for writing.
            var dir = Environment.GetEnvironmentVariable("NOCTIS_VLC_LOG_DIR");
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                dir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var path = Path.Combine(dir, "noctis_vlc_diag.log");

            var file = new StreamWriter(path, append: false);
            _vlcDiagStartTicks = Stopwatch.GetTimestamp();
            _vlcDiagWriter = new VlcDiagLineWriter(file, "noctis-vlc-diag");

            WriteVlcDiag("=== Noctis VLC diagnostic log ===");
            WriteVlcDiag($"started {DateTime.Now:O}");
            WriteVlcDiag("Reproduce the stutter, then quit the app and send this file.");
            WriteVlcDiag("[APP] lines are our own markers; all other lines are LibVLC's own log.");
            WriteVlcDiag("--------------------------------------------------");

            // Mirror our Playback markers (Seek.Request / Seek.Apply / VLC.Play …)
            // into the same timeline so VLC's underrun lines can be tied to the
            // exact user action that triggered them.
            DebugLogger.IsEnabled = true;
            DebugLogger.EntryAdded += OnDebugEntryForDiag;

            _libVlc.Log += OnVlcLog;
        }
        catch
        {
            // Best-effort: diagnostics must never break playback.
            _vlcDiagWriter = null;
        }
    }

    private void OnDebugEntryForDiag(DebugLogger.LogEntry entry)
    {
        if (entry.Category != DebugLogger.Category.Playback) return;
        var meta = entry.Metadata != null ? $" | {entry.Metadata}" : "";
        WriteVlcDiag($"[APP] {entry.Action}{meta}");
    }

    private void OnVlcLog(object? sender, LogEventArgs e)
        => WriteVlcDiag($"[{e.Level}] {e.Module}: {e.Message}");

    private void OnVlcBridgeChanged()
    {
        bool justAttached = false;
        List<string>? pending = null;
        lock (_devBridgeLock)
        {
            var want = DebugLog.VlcBridgeEnabled && !_disposed;
            if (want == _devBridgeAttached) return;
            try
            {
                if (want) _libVlc.Log += OnVlcLogForBridge;
                else _libVlc.Log -= OnVlcLogForBridge;
                _devBridgeAttached = want;
                justAttached = want;
            }
            catch
            {
                // Bridging is best-effort instrumentation — never break playback.
                _devBridgeAttached = false;
            }
            // Detaching: report repeats still held back, so no count is lost.
            if (!_devBridgeAttached)
                pending = _devBridgeCollapser.Flush(Environment.TickCount64);
        }
        if (pending != null)
            foreach (var line in pending)
                DebugLog.Write("VLC", line);
        if (justAttached)
            DebugLog.Write("VLC", "audio-engine log bridge on — VLC warnings/errors will appear here");
    }

    /// <summary>
    /// VLC lines that carry no information for us and must not trip the error-context
    /// dump. Opening callback media (the Linux keep-alive's endless silence, see
    /// EndlessSilenceInput) makes LibVLC probe its legacy "imem" access_demux before
    /// the callback access that actually serves it; the probe always fails with this
    /// Error, once per start. Internal for tests.
    /// </summary>
    internal static bool IsBenignVlcLogLine(string? module, string? message)
        => module == "imem" && message == "Invalid get/release function pointers";

    /// <summary>
    /// Whether a VLC line can only have come from the Linux keep-alive's silent stream
    /// (<see cref="VlcSilenceKeepAlive"/>) when the splice engine renders the music.
    /// The engine's players output through amem, which has no time_get (amem.c), so
    /// VLC's drift correction (aout_DecSynchronize: "playback too late … up-sampling",
    /// "playback way too early … playing silence", "timing screwed") returns before it
    /// says or does anything for them; the keep-alive is the only player left on a real
    /// output (pulse). GitHub #139: those lines in a report of skips read as the music
    /// being resampled or flushed, but the harness (WSL, pulse null sink, process
    /// freezes, pauses, GC storms, CPU burn) showed them only with the keep-alive on,
    /// and the engine's delivered audio phase-continuous throughout. "buffer too late …
    /// dropped" is checked before the output is asked anything and does hit amem, so it
    /// is not one of them. Pure; internal for tests.
    /// </summary>
    internal static bool IsKeepAliveOutputLine(bool engineWithVlcKeepAlive, string? module, string? message)
    {
        if (!engineWithVlcKeepAlive || message == null)
            return false;
        if (module is "pulse" or "vlcpulse")
            return true;
        return module == "main" &&
               (message.StartsWith("playback too late", StringComparison.Ordinal) ||
                message.StartsWith("playback too early", StringComparison.Ordinal) ||
                message.StartsWith("playback way too", StringComparison.Ordinal) ||
                message.StartsWith("timing screwed", StringComparison.Ordinal));
    }

    private void OnVlcLogForBridge(object? sender, LogEventArgs e)
    {
        if (IsBenignVlcLogLine(e.Module, e.Message)) return;
        var msg = IsKeepAliveOutputLine(_gaplessEngine && _keepAlive is VlcSilenceKeepAlive, e.Module, e.Message)
            ? $"{e.Level} {e.Module} (keep-alive): {e.Message}"
            : $"{e.Level} {e.Module}: {e.Message}";
        var now = Stopwatch.GetTimestamp();

        // Runs on the VLC thread that emitted the line, so everything under this lock
        // must stay allocation-light and I/O-free — blocking here blocks a demux or
        // aout thread, which is the very stall we are trying to catch.
        string[]? context = null;
        List<string>? toWrite = null;
        lock (_devBridgeLock)
        {
            _devBridgeRing[_devBridgeRingNext] = $"{DateTime.Now:HH:mm:ss.fff} {msg}";
            _devBridgeRingNext = (_devBridgeRingNext + 1) % DevBridgeRingSize;

            if (e.Level == LogLevel.Error &&
                (_devBridgeLastContextTicks == 0 ||
                 now - _devBridgeLastContextTicks > Stopwatch.Frequency * DevBridgeContextCooldownSec))
            {
                _devBridgeLastContextTicks = now;
                context = SnapshotDevBridgeRingLocked();
            }

            if (e.Level is not (LogLevel.Warning or LogLevel.Error)) return;

            // Rate-limit repeats of the same line shape — a stutter spiral can emit
            // "playback too late" many times per second, which would flush the bounded
            // session log. An Error that carries context is never held back: dropping it
            // would strand the ring dump with no cause line.
            toWrite = _devBridgeCollapser.Accept(msg, Environment.TickCount64, force: context != null);
        }

        // DebugLog.Write appends to the session log under its lock: not on this VLC thread.
        if (toWrite == null && context == null) return;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (toWrite != null)
                    foreach (var line in toWrite)
                        DebugLog.Write("VLC", line);

                // Cooldown-limited, so a spiral dumps the ring once rather than per error.
                if (context != null)
                {
                    DebugLog.Write("VLC", $"── last {context.Length} engine lines before the error ──");
                    foreach (var line in context)
                        DebugLog.Write("VLC", "  " + line);
                    DebugLog.Write("VLC", "── end context ──");
                }
            }
            catch { /* diagnostic only */ }
        });
    }

    /// <summary>Ring contents oldest-first. Caller holds <c>_devBridgeLock</c>.</summary>
    private string[] SnapshotDevBridgeRingLocked()
    {
        var ordered = new List<string>(DevBridgeRingSize);
        for (var i = 0; i < DevBridgeRingSize; i++)
        {
            var line = _devBridgeRing[(_devBridgeRingNext + i) % DevBridgeRingSize];
            if (line != null) ordered.Add(line);
        }
        return ordered.ToArray();
    }

    private void WriteVlcDiag(string line)
    {
        var w = _vlcDiagWriter;
        if (w == null) return;
        // Only the stamp is taken here; scrubbing (LibVLC quotes full MRLs, stream URLs
        // embed auth tokens) and formatting run on the writer thread.
        var ms = (Stopwatch.GetTimestamp() - _vlcDiagStartTicks) * 1000L / Stopwatch.Frequency;
        w.Enqueue(ms, line);
    }

    [DllImport("libc", EntryPoint = "setenv")]
    private static extern int LibcSetenv(string name, string value, int overwrite);

    private static void SetUnixEnv(string name, string value)
    {
        try
        {
            // overwrite=1 so we replace any stale value on the C side too.
            LibcSetenv(name, value, 1);
            // Also set via .NET so any managed code reading via Environment sees it.
            Environment.SetEnvironmentVariable(name, value);
        }
        catch
        {
            // Best effort; fall back to managed-only set.
            Environment.SetEnvironmentVariable(name, value);
        }
    }

    private static int _linuxSonameFallbackRegistered;
    private static IntPtr _linuxLibVlcFallbackHandle;

    /// <summary>
    /// LibVLCSharp imports DllImport("libvlc"), which .NET probes on Linux as
    /// libvlc.so only: the unversioned name distros ship solely in libvlc-dev /
    /// vlc-devel. With just the vlc / libvlc5 runtime installed (libvlc.so.5) the
    /// tarball builds refused to start (P25; the AppImage adds its own libvlc.so
    /// symlink). ResolvingUnmanagedDll fires only after default probing fails, so
    /// bundled and -dev installs load exactly as before.
    /// </summary>
    private static void RegisterLinuxLibVlcSonameFallback()
    {
        if (Interlocked.Exchange(ref _linuxSonameFallbackRegistered, 1) != 0) return;
        var alc = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(typeof(Core).Assembly)
                  ?? System.Runtime.Loader.AssemblyLoadContext.Default;
        alc.ResolvingUnmanagedDll += (assembly, libraryName) =>
        {
            var soname = LinuxLibVlcFallbackSoname(assembly, libraryName);
            if (soname == null) return IntPtr.Zero;
            // Not cached by the runtime on this path: every LibVLCSharp import's
            // first call lands here, so load (and log) once.
            if (_linuxLibVlcFallbackHandle == IntPtr.Zero && NativeLibrary.TryLoad(soname, out var handle))
            {
                _linuxLibVlcFallbackHandle = handle;
                DebugLogger.Info(DebugLogger.Category.Playback, "VLC.SonameFallback",
                    $"{libraryName} -> {soname}");
            }
            return _linuxLibVlcFallbackHandle;
        };
    }

    /// <summary>
    /// Versioned soname to try when default probing could not find
    /// <paramref name="libraryName"/> for <paramref name="assembly"/>, or null to
    /// leave the import alone. libvlc.so.5 is the libvlc 3.x ABI LibVLCSharp 3
    /// requires. Pure; internal for tests (InternalsVisibleTo Noctis.Tests).
    /// </summary>
    internal static string? LinuxLibVlcFallbackSoname(System.Reflection.Assembly assembly, string libraryName)
        => assembly == typeof(Core).Assembly && libraryName == "libvlc" ? "libvlc.so.5" : null;

    private static string? TryFindMacLibVlcPath()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        return PickMacLibVlcDirectory(AppContext.BaseDirectory, File.Exists);
    }

    /// <summary>
    /// First libvlc directory (one holding libvlc.dylib) to hand Core.Initialize on
    /// macOS. Pure; internal for tests (InternalsVisibleTo Noctis.Tests).
    /// </summary>
    internal static string? PickMacLibVlcDirectory(string baseDirectory, Func<string, bool> fileExists)
    {
        // The libvlc payload the CI .app packaging step bundles at
        // Contents/MacOS/libvlc (dylibs + plugins/) comes first: it is the pinned
        // universal VLC 3.0.24, so it loads on both arm64 and x64 builds and matches
        // LibVLCSharp 3's major version. A VLC.app in /Applications may be Intel-only
        // (dlopen fails on the arm64 build) or VLC 4.x (version-mismatch VLCException),
        // and Core.Initialize gets one shot, so preferring it failed startup even with
        // a good bundle present (P24). VLC.app (covers `brew install --cask vlc` and
        // manual installs) and Homebrew serve unbundled/dev runs. The VideoLAN.LibVLC.Mac
        // NuGet was dropped because its 3.0.21 pin never existed on nuget.org
        // and restore floated to an abandoned 2019 payload (AUDIT H7/H8).
        // The bundle mirrors VLC.app's lib/ + plugins/ sibling layout because the
        // plugins' install names reference libvlccore via @loader_path/../lib/.
        string[] candidates =
        {
            Path.Combine(baseDirectory, "libvlc", "lib"),
            "/Applications/VLC.app/Contents/MacOS/lib",
            "/opt/homebrew/lib",
            "/usr/local/lib",
        };

        foreach (var dir in candidates)
        {
            if (fileExists(Path.Combine(dir, "libvlc.dylib")))
                return dir;
        }
        return null;
    }

    /// <summary>
    /// Whether to pass --demux=avformat (the VBR-MP3/M4A O(1)-seek fix). True
    /// everywhere the avformat plugin is guaranteed to exist: Windows/macOS ship
    /// VideoLAN's full plugin payload, and the Linux AppImage bundles it and
    /// says so via NOCTIS_BUNDLED_VLC=1. Plain Linux system libvlc must NOT
    /// force it: distros split the ffmpeg plugins into optional packages (Arch:
    /// vlc-plugin-ffmpeg), and forcing an uninstalled demux module fails every
    /// media open with "VLC is unable to open the MRL" (issue #26).
    /// Internal for tests (InternalsVisibleTo Noctis.Tests).
    /// </summary>
    internal static bool ShouldForceAvformatDemux(bool isLinux, string? bundledVlcEnv)
        => !isLinux || bundledVlcEnv == "1";

    /// <summary>
    /// Platforms the gapless splice engine has an output for: WASAPI on Windows, a
    /// PulseAudio stream on Linux (GitHub #127). macOS keeps the per-track LibVLC output.
    /// Pure; internal for tests.
    /// </summary>
    internal static bool IsGaplessEnginePlatform(bool isWindows, bool isLinux) => isWindows || isLinux;

    /// <summary>
    /// Whether to pick VLC's speex resampler at quality 10. Every engine platform
    /// needs it: the engine runs at a fixed rate and amem only delivers S16N, so
    /// VLC's "samplerate" module refuses and "any" lands on "ugly" (nearest
    /// neighbour that drops a fractional frame per decoder block, GitHub #139:
    /// 48/96/192 kHz files crackled on Linux in 1.6.3). The resampler lookup is
    /// non-strict, so a build without speex falls back rather than failing.
    /// macOS keeps VLC's default (its VLC.app payload may lack the module and
    /// its per-track output opens at the file's own rate). Pure; internal for tests.
    /// </summary>
    internal static bool ShouldForceSpeexResampler(bool isWindows, bool isLinux) => isWindows || isLinux;

    /// <summary>
    /// The LibVLC instance option behind Settings → Audio → Headphone surround: stereo-mode 6
    /// (AOUT_VAR_CHAN_HEADPHONES). It has to be an instance option: every audio output takes its
    /// stereo mode from it when the output is created, and resets to it at each new track, so it
    /// reaches all players (both engine slots, standby/crossfade, exclusive, LibVLC's own output)
    /// from a track's first sample. A per-media ":stereo-mode" never reaches the output, and
    /// SetChannel after Play lasts one track and restarts the output mid-track (harness, 10-17).
    /// For input above two channels VLC then adds its "binauralizer" filter (spatialaudio
    /// module + the hrtfs/*.sofa beside libvlc); stereo and mono pass through bit-identical, and
    /// a libvlc without the module or the HRTF file skips the filter and downmixes as before.
    /// Pure; internal for tests.
    /// </summary>
    internal static string? StereoModeArg(bool headphoneSurround) => headphoneSurround ? "--stereo-mode=6" : null;

    /// <summary>
    /// Whether an MP3 opens on LibVLC's own MP3 demuxer instead of the forced avformat one:
    /// only with avformat forced (otherwise it is already the native one), only for a file
    /// with a LAME tag (the native demuxer is what trims it; files without one keep the
    /// avformat seek fix), and only from the start (its VBR seeks are bitrate estimates).
    /// Only when its probe reaches the first frame, too: it looks for it in the
    /// <see cref="NativeMp3DemuxSyncWindow"/> bytes after the tags and refuses the file past
    /// that (VLC 3.0.24 es.c MpgaProbe), where avformat plays it. Padding or junk a tag editor
    /// left after the ID3 tag (harness 12-05: 16 KB of zeros) made every such file fail with
    /// "VLC encountered a playback error" and get skipped, and its gapless prepare fail.
    /// Pure; internal for tests.
    /// </summary>
    internal static bool UseNativeMp3Demux(bool avformatForced, bool hasGaplessInfo, long startMs, int frameOffset = 0)
        => avformatForced && hasGaplessInfo && startMs <= 0 && frameOffset <= NativeMp3DemuxSyncWindow;

    /// <summary>How far after the tags LibVLC's MP3 demuxer finds a first frame: it scans
    /// 8096 bytes for a 4-byte header (es.c MpgaProbe); a little under, for margin. VLC skips
    /// at least the ID3v2 tag Mp3GaplessInfo skips, so its offset is never larger than ours.</summary>
    internal const int NativeMp3DemuxSyncWindow = 8000;

    /// <summary>
    /// Whether a deferred cleanup's player was re-staged by PrepareNext after the cleanup
    /// was queued (<paramref name="generationAtQueue"/> vs <paramref name="generationNow"/>):
    /// it is the standby again holding the prepared next track, or that track was already
    /// swapped in and the player is the active one. Either way it carries audio that must
    /// not be stopped. Pure; internal for tests.
    /// </summary>
    internal static bool CleanupTargetRestaged(bool isStandby, bool isActive, bool standbyPrepared,
        long generationAtQueue, long generationNow)
        => generationNow != generationAtQueue && (isActive || (isStandby && standbyPrepared));

    /// <summary>
    /// Read-ahead for media opened after a delivery gap of <paramref name="gapMs"/> was
    /// seen with <paramref name="currentMs"/> in force: the gap plus a second of margin,
    /// rounded up to 500 ms, never below today's value and capped at
    /// <see cref="MaxReadAheadMs"/>. Gaps under <see cref="MinStallForReadAheadMs"/> are
    /// ordinary jitter; gaps over <see cref="IgnoreStallAboveMs"/> mean the process itself
    /// was stopped (system sleep) and say nothing about the disk. Pure; internal for tests.
    /// </summary>
    internal static int NextReadAheadMs(int currentMs, double gapMs)
    {
        if (gapMs < MinStallForReadAheadMs || gapMs > IgnoreStallAboveMs)
            return currentMs;
        var want = (int)Math.Ceiling((gapMs + 1000) / 500.0) * 500;
        return Math.Max(currentMs, Math.Min(want, MaxReadAheadMs));
    }

    /// <summary>
    /// Expected pts of the engine's next block after a pause from <paramref name="pauseDate"/>
    /// to <paramref name="resumeDate"/> (µs, VLC's clock). VLC moves its input clock on by the
    /// pause length, so the next block is stamped exactly that much later. Unchanged while no
    /// continuity is tracked (0: head block pending), when no pause was seen, or when the dates
    /// run backwards. Pure; internal for tests.
    /// </summary>
    internal static long ExpectedPtsAfterPause(long expectedPts, long pauseDate, long resumeDate)
        => expectedPts > 0 && pauseDate > 0 && resumeDate > pauseDate
            ? expectedPts + (resumeDate - pauseDate)
            : expectedPts;

    /// <summary>Per-media libvlc option carrying a raised read-ahead, or null while the
    /// session value still equals the configured one (the LibVLC-wide --file-caching).</summary>
    internal static string? ReadAheadOption(int baseMs, int adaptiveMs)
        => adaptiveMs > baseMs ? $":file-caching={adaptiveMs}" : null;

    /// <summary>Called from the engine's play callback when consecutive blocks left a hole;
    /// raises the session read-ahead so later media ride out a stall of that length.</summary>
    private void NoteInputGap(double gapMs)
    {
        var current = Volatile.Read(ref _adaptiveCachingMs);
        var next = NextReadAheadMs(current, gapMs);
        if (next == current) return;
        Volatile.Write(ref _adaptiveCachingMs, next);
        DebugLogger.Warn(DebugLogger.Category.Playback, "GaplessEngine.ReadAheadRaised",
            $"gapMs={gapMs:0}, fileCachingMs={current}->{next} (input stalled past the read-ahead window; media opened from now on read further ahead)");
    }

    /// <summary>Applies the session read-ahead to a local-file media before it is played.</summary>
    private void ApplyReadAhead(Media media)
    {
        var adaptiveMs = Volatile.Read(ref _adaptiveCachingMs);
        if (IsCallbackMedia(media))
        {
            if (CallbackReadAheadOption(Math.Max(_baseCachingMs, adaptiveMs)) is { } callbackOption)
                media.AddOption(callbackOption);
            return;
        }
        var option = ReadAheadOption(_baseCachingMs, adaptiveMs);
        if (option != null)
            media.AddOption(option);
        // Exact seeks on fixed-block FLAC (engine only): see EngineSeekTrimFrames.
        if (FlacSeekTrimEnabled)
        {
            string? path = null;
            try { path = new Uri(media.Mrl).LocalPath; } catch { /* not a file URI */ }
            if (path != null && FlacSeekDesyncOption(FlacFixedBlockFrames(path)) is { } desync)
                media.AddOption(desync);
        }
    }

    // LibVLC 3's imem access (media read through callbacks) reports a fixed 300 ms input
    // delay (DEFAULT_PTS_DELAY, modules/access/imem-access.c) and ignores --file-caching.
    private const int CallbackInputDelayMs = 300;

    /// <summary>
    /// The read-ahead of a file for media read through callbacks: there the input buffers
    /// only 300 ms, so the decoder ran 0.34 s ahead instead of 1.03 s and a gapless handoff
    /// (taken 0.5 s before the end) abandoned the outgoing track before its last block
    /// (harness 11-19: 425 ms cut from a cold-started Opus track, 475 ms from a DSD one).
    /// VLC lengthens the input
    /// delay by a negative subtitle delay (src/input/input.c UpdatePtsDelay: min(audio,
    /// spu) delay below zero is added to it) without moving the audio, and the players run
    /// with --no-spu; ":sub-delay" is in 100 ms steps. Measured: "Stream buffering done
    /// (1020 ms)", the same as a file at 1000 ms. Null when nothing needs adding. Pure.
    /// </summary>
    internal static string? CallbackReadAheadOption(int cachingMs)
    {
        var extra = cachingMs - CallbackInputDelayMs;
        return extra > 0 ? FormattableString.Invariant($":sub-delay=-{(extra + 99) / 100}") : null;
    }

    private static string BuildLibVlcMissingMessage()
    {
        if (OperatingSystem.IsLinux())
        {
            return "libvlc is required but was not found. Install it with your package manager:\n" +
                   "  Debian/Ubuntu:  sudo apt install vlc\n" +
                   "  Fedora:         sudo dnf install vlc\n" +
                   "  Arch:           sudo pacman -S vlc\n" +
                   "(On Arch, VLC's plugins are split into separate packages — if playback " +
                   "errors persist after installing, add vlc-plugins-all.)";
        }
        if (OperatingSystem.IsMacOS())
        {
            return "libvlc is required but was not found. Install VLC from https://www.videolan.org/vlc/ " +
                   "or via Homebrew: brew install --cask vlc";
        }
        return "libvlc native libraries were not found in the application directory. " +
               "Reinstall Noctis or check that the libvlc/ folder ships alongside the executable.";
    }
}

/// <summary>
/// A log file written by one background thread. <see cref="Enqueue"/> never blocks and never
/// touches the disk: the caller can be a LibVLC decoder thread or the render path. Lines keep
/// their order and the stamp taken at enqueue; each batch is flushed. The queue is bounded:
/// a stalled or dead disk drops the overflow and writes one "[APP] Diag.LinesDropped" marker
/// instead of growing memory. <see cref="Dispose"/> drains what is queued, bounded in time.
/// Format of every line: "{ms,8} ms  {line}" (scrubbed by <see cref="LogRedaction"/>).
/// </summary>
internal sealed class VlcDiagLineWriter : IDisposable
{
    internal const int DefaultCapacity = 20_000;
    private readonly TextWriter _sink;
    private readonly int _capacity;
    private readonly System.Collections.Concurrent.ConcurrentQueue<(long Ms, string Line)> _queue = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly Thread _thread;
    private int _count;
    private long _dropped;
    private long _droppedAtMs;
    private volatile bool _stopping;

    public VlcDiagLineWriter(TextWriter sink, string threadName, int capacity = DefaultCapacity)
    {
        _sink = sink;
        _capacity = Math.Max(1, capacity);
        _thread = new Thread(Run) { IsBackground = true, Name = threadName, Priority = ThreadPriority.BelowNormal };
        _thread.Start();
    }

    /// <summary>Lines dropped because the queue was full (tests).</summary>
    internal long Dropped => Interlocked.Read(ref _dropped);

    public void Enqueue(long ms, string line)
    {
        if (_stopping) return;
        if (Interlocked.Increment(ref _count) > _capacity)
        {
            Interlocked.Decrement(ref _count);
            Interlocked.Exchange(ref _droppedAtMs, ms);
            Interlocked.Increment(ref _dropped);
            return;
        }
        _queue.Enqueue((ms, line));
        _wake.Set();
    }

    private void Run()
    {
        long droppedWritten = 0;
        while (true)
        {
            _wake.WaitOne(250);
            var any = false;
            try
            {
                while (_queue.TryDequeue(out var item))
                {
                    Interlocked.Decrement(ref _count);
                    var dropped = Interlocked.Read(ref _dropped);
                    if (dropped != droppedWritten)
                    {
                        WriteLine(Interlocked.Read(ref _droppedAtMs), $"[APP] Diag.LinesDropped | lines={dropped - droppedWritten}, reason=queueFull");
                        droppedWritten = dropped;
                    }
                    WriteLine(item.Ms, item.Line);
                    any = true;
                }
                var tail = Interlocked.Read(ref _dropped);
                if (tail != droppedWritten)
                {
                    WriteLine(Interlocked.Read(ref _droppedAtMs), $"[APP] Diag.LinesDropped | lines={tail - droppedWritten}, reason=queueFull");
                    droppedWritten = tail;
                    any = true;
                }
                if (any) _sink.Flush();
            }
            catch { /* disk gone: keep draining so memory stays bounded */ }
            if (_stopping && _queue.IsEmpty) break;
        }
    }

    private void WriteLine(long ms, string line) =>
        _sink.WriteLine($"{ms,8} ms  {LogRedaction.Scrub(line)}");

    /// <summary>Stops taking lines and writes out what is queued (waits at most <paramref name="drainMs"/>).</summary>
    public void Dispose() => Dispose(2000);

    public void Dispose(int drainMs)
    {
        if (_stopping) return;
        _stopping = true;
        _wake.Set();
        if (_thread.Join(drainMs))
        {
            try { _sink.Flush(); _sink.Dispose(); } catch { }
        }
        // _wake is left to the finalizer: a late Enqueue racing the stop may still Set it.
        // Not drained in time (the disk is stalled): the background thread finishes on its
        // own; the process exit closes the file.
    }
}
