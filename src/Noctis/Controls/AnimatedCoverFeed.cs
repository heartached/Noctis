using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using LibVLCSharp.Shared;
using Noctis.Services;

namespace Noctis.Controls;

/// <summary>
/// One looping decoder per animated-cover file, shared by every
/// <see cref="AnimatedCoverImage"/> showing that file (lyrics page, mini player, Cover Flow,
/// album page, …). Frames land in one of a few rotating <see cref="WriteableBitmap"/>s
/// and all of them display the latest. Each consumer used to run its own LibVLC player:
/// a 2160×2160 HEVC cover costs ~0.5–0.75 GB and about one CPU core per software
/// decoder, so five hosts of the same clip cost five times that for one picture.
///
/// All LibVLC calls (first-use core initialization, Play, Stop, Dispose) run on worker
/// threads: they block for hundreds of milliseconds and froze the UI when a cover was
/// applied or replaced. Registry, leases and frame cache are UI-thread only.
/// </summary>
internal sealed class AnimatedCoverFeed
{
    // VLC scales every frame into a square RV32 (BGRA in memory) buffer of this size.
    // Animated covers are square; a non-square source is squashed into this square (measured
    // 12-12: an 800×600 clip's 200×200 block came out 150×200), so the session asks LibVLC
    // for the video's real size and the frame is drawn back at that shape (CoverFraming).
    // Not sized per host: measured, a 400 px buffer cost the same RAM and CPU as 600 px —
    // decoding the 1080p/2160p source is the whole bill, not the scaled output.
    private const int RenderSize = 600;
    private const int Stride = RenderSize * 4;
    private const int BufferBytes = Stride * RenderSize;

    // Decoder threads per cover. LibVLC's default scales with the core count, and every
    // frame thread holds its own set of full-size pictures: a 2160×2160 HEVC cover
    // measured +750 MB at the default on a 24-thread CPU, +522 MB at 4 threads, with the
    // same ~1 core of CPU and full frame rate. 4 still leaves ~4x decode headroom there.
    private const string DecoderThreads = ":avcodec-threads=4";

    // Apple's covers are fragmented MP4 (brand hlsf), one fragment per keyframe. Read by
    // LibVLC's own MP4 reader, a 2160 px cover fell behind at every fragment and LibVLC threw
    // away the three late pictures: the loop stood still for a moment every 2.8 s (measured
    // 12-07 on a 24 fps cover: 15 pictures lost in 16 s; the same video read by libavformat,
    // or remuxed unfragmented, lost none). "any" keeps LibVLC's reader for a build without
    // the libavformat plugin.
    private const string Demuxer = ":demux=avformat,any";

    /// <summary>The media options a cover loop opens with (tests pin them).</summary>
    internal static string[] MediaOptions() =>
        [":no-audio", ":input-repeat=65535", DecoderThreads, Demuxer];

    /// <summary>The media options a cover loop's concat list (<see cref="CoverLoopList"/>) opens
    /// with. Only libavformat reads the list: with no fallback reader a LibVLC that cannot read
    /// it fails to open (and the loop is opened again on its own) instead of a stray reader
    /// taking the text for video and ending, and starting again, over and over.</summary>
    internal static string[] ListMediaOptions() =>
        [":no-audio", ":input-repeat=65535", DecoderThreads, ":demux=avformat", ":avformat-format=concat"];

    // A consumer that stops being visible releases its lease, but the decoder outlives
    // the last lease by this long so a hand-off (main window hidden as the mini player
    // opens, a form switch, a tab re-attach) keeps the running loop instead of restarting.
    private static readonly TimeSpan LingerAfterLastLease = TimeSpan.FromMilliseconds(300);

    private static readonly Dictionary<string, AnimatedCoverFeed> s_feeds = new(StringComparer.Ordinal);
    private static readonly AnimatedCoverLeases<AnimatedCoverImage> s_leases = new();

    public string Source { get; }

    private Session? _session;          // current decoder (starting or running)
    private WriteableBitmap? _frame;    // what every consumer shows; owned by the feed
    private CoverFraming _framing;      // the part of _frame that is the picture
    private CoverBars _bars = new();    // black bars baked into this file, as found so far
    private int _framesSeen;
    private bool _startQueued;
    private bool _closed;
    private int _lingerToken;
    private int _peakConsumers;
    // GitHub #283: resting while every consumer's song is paused (see UpdateRest).
    private bool _restWanted;
    private bool _resting;
    private long _pausedSince;
    private DispatcherTimer? _restTimer;

    private AnimatedCoverFeed(string source) => Source = source;

    /// <summary>Consumers currently leasing <paramref name="source"/> (tests, diagnostics).</summary>
    internal static int ConsumerCount(string source) => s_leases.CountOf(source);

    /// <summary>Whether a feed (decoding or lingering) exists for <paramref name="source"/>.</summary>
    internal static bool HasFeed(string source) => s_feeds.ContainsKey(source);

    /// <summary>UI thread: the files every feed (decoding or lingering) plays right now.</summary>
    internal static IReadOnlyList<string> Sources() => s_feeds.Keys.ToList();

    /// <summary>
    /// Joins (or creates) the feed for <paramref name="source"/>. The consumer is handed
    /// the latest frame at once — the running loop's, or on a fresh start the last frame
    /// this file rendered anywhere in the app — so neither a track skip nor a re-attach
    /// flashes the static cover underneath.
    /// </summary>
    public static AnimatedCoverFeed Acquire(string source, AnimatedCoverImage consumer)
    {
        if (!s_feeds.TryGetValue(source, out var feed))
        {
            feed = new AnimatedCoverFeed(source);
            if (TakeCachedFrame(source) is { } cached)
            {
                feed._frame = cached.Bitmap;
                feed._framing = cached.Framing;
                feed._bars = cached.Bars;
            }
            s_feeds[source] = feed;
        }

        s_leases.Acquire(source, consumer);
        feed._lingerToken++; // cancels a pending linger stop
        feed._peakConsumers = Math.Max(feed._peakConsumers, s_leases.CountOf(source));
        consumer.ShowFrame(feed._frame, feed._framing);
        feed.QueueStart();
        feed.UpdateRest();
        return feed;
    }

    /// <summary>
    /// Gives up <paramref name="consumer"/>'s lease. After the last one the decoder stops —
    /// at once when the consumer no longer wants this source (source changed, animation
    /// switched off: the file must be unlocked promptly for replace/remove), or after
    /// <see cref="LingerAfterLastLease"/> when it merely went out of sight.
    /// </summary>
    public void Release(AnimatedCoverImage consumer, bool linger)
    {
        var (_, wasLast) = s_leases.Release(consumer);
        if (!wasLast && !_closed) UpdateRest();
        if (!wasLast || _closed) return;

        if (!linger)
        {
            Close();
            return;
        }

        var token = ++_lingerToken;
        DispatcherTimer.RunOnce(() =>
        {
            if (token == _lingerToken && s_leases.CountOf(Source) == 0)
                Close();
        }, LingerAfterLastLease);
    }

    // Deferred to Background priority so consumers attaching in the same layout pass (a
    // window being shown) are counted before the decoder starts, and a lease taken and
    // dropped within one turn never starts one at all.
    private void QueueStart()
    {
        if (_startQueued || _session != null || _closed) return;
        _startQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _startQueued = false;
            if (_session != null || _closed || s_leases.CountOf(Source) == 0) return;
            Start();
        }, DispatcherPriority.Background);
    }

    private void Start()
    {
        var session = new Session(this);
        _session = session;
        var consumers = s_leases.CountOf(Source);
        ThreadPool.QueueUserWorkItem(_ => session.Open(consumers));
    }

    /// <summary>
    /// UI thread, on any lease, consumer pause or sheet cover change: with every consumer's song paused the
    /// loop keeps its pace for a moment, slows down and stops on its frame, so a paused lyrics
    /// page stops decoding video (a 1080 px cover measured 17-18% of a core while paused,
    /// 11-30); play resumes it at full pace from there. With every consumer under the Settings
    /// sheet's still copy it stops at once, and the sheet lifting resumes it.
    /// </summary>
    internal void UpdateRest()
    {
        if (_closed) return;
        var consumers = s_leases.ConsumersOf(Source);
        var paused = new bool[consumers.Count];
        var allCovered = paused.Length > 0;
        for (var i = 0; i < paused.Length; i++)
        {
            // A consumer under the Settings sheet's still copy counts as paused: it can't be seen.
            var covered = consumers[i].IsCovered;
            paused[i] = consumers[i].IsPaused || covered;
            allCovered &= covered;
        }
        var wanted = AnimatedCoverPolicy.ShouldRest(paused);
        if (wanted && allCovered && !_resting)
        {
            // Nobody can see the slow-down: stop on the frame at once, not after the hold and ease.
            _restWanted = true;
            _restTimer?.Stop();
            _resting = true;
            if (_frame != null) _session?.SetPace(1f, paused: true);
            return;
        }
        if (wanted == _restWanted) return;
        _restWanted = wanted;
        if (wanted)
        {
            _pausedSince = Stopwatch.GetTimestamp();
            if (_restTimer == null)
            {
                _restTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
                _restTimer.Tick += (_, _) => StepRest();
            }
            _restTimer.Start();
        }
        else
        {
            _restTimer?.Stop();
            _resting = false;
            _session?.SetPace(1f, paused: false);
        }
    }

    private void StepRest()
    {
        if (_closed || !_restWanted)
        {
            _restTimer?.Stop();
            return;
        }
        var rate = AnimatedCoverPolicy.PausedRate(Stopwatch.GetElapsedTime(_pausedSince).TotalMilliseconds,
            Helpers.FlowingArtworkAnimator.PauseHoldMs, Helpers.FlowingArtworkAnimator.PauseEaseMs);
        if (rate is { } pace)
        {
            _session?.SetPace(pace, paused: false);
            return;
        }
        _restTimer?.Stop();
        _resting = true;
        // Only on a frame: a loop still starting keeps going until OnFrame shows its first one.
        if (_frame != null) _session?.SetPace(1f, paused: true);
    }

    private void Close()
    {
        if (_closed) return;
        _closed = true;
        _restTimer?.Stop();
        s_feeds.Remove(Source);

        var session = _session;
        var frame = _frame;
        _session = null;
        _frame = null;

        // A frame that was painted (by this loop or bridged in from the cache) goes back
        // to the cache so the next start of this file is seamless. The session gives up
        // only the bitmap that IS the retired frame and disposes its others; it must
        // never hand uninitialized pixels to the cache.
        session?.ShutDown(keep: frame, peakConsumers: _peakConsumers);
        if (frame != null)
            CacheFrame(Source, frame, _framing, _bars);
    }

    /// <summary>UI thread: a decoded frame is waiting in <paramref name="session"/>'s buffer.
    /// One copy into the session's next bitmap, then every consumer shows that one.</summary>
    private void OnFrame(Session session)
    {
        if (_closed || !ReferenceEquals(_session, session)) return;

        var bitmap = session.CopyToNextBitmap();
        var previous = _frame;
        _frame = bitmap;
        // Baked-in bars: every one of a loop's first frames is looked at, so the very first
        // one is already drawn without them; after that a few a second are enough to notice
        // a frame that draws inside a bar.
        if (_framesSeen++ < BarCheckEveryFrame || _framesSeen % BarCheckInterval == 0)
            _bars.Add(session.MeasureBars(), RenderSize, RenderSize);
        _framing = _bars.Framing(session.AspectRatio, RenderSize, RenderSize);
        foreach (var consumer in s_leases.ConsumersOf(Source))
            consumer.ShowFrame(bitmap, _framing);
        // A loop (re)started while resting stops on its first frame.
        if (_resting) session.SetPace(1f, paused: true);

        // First real frame of this loop: the bridge frame it replaces came from the cache.
        // It can only be disposed after every Image let go of it, and after the render
        // pass that may still reference it — hence the post. The session's own bitmaps
        // stay alive: they are written again in turn.
        if (previous != null && !session.Owns(previous))
            Dispatcher.UIThread.Post(previous.Dispose);
    }

    // Process-wide bridge-frame cache: the last decoded frame of recently played covers,
    // keyed by source path. On a track skip the feed shows the cached frame immediately
    // while VLC warms up, instead of flashing the static cover underneath. Cached bitmaps
    // are owned by the cache and are not referenced by any Image while they sit here;
    // TakeCachedFrame transfers ownership out.
    private const int FrameCacheCapacity = 8;
    // With the frame: how it is cut and what is known about the file's bars, so a cover that
    // comes back is drawn the same from its bridge frame on.
    private static readonly List<(string Source, WriteableBitmap Bitmap, CoverFraming Framing, CoverBars Bars)> s_frameCache = new();

    private const int BarCheckEveryFrame = 10;
    private const int BarCheckInterval = 10;

    private static void CacheFrame(string source, WriteableBitmap bitmap, CoverFraming framing, CoverBars bars)
    {
        for (var i = 0; i < s_frameCache.Count; i++)
        {
            if (s_frameCache[i].Source == source)
            {
                var old = s_frameCache[i].Bitmap;
                s_frameCache.RemoveAt(i);
                if (!ReferenceEquals(old, bitmap))
                    Dispatcher.UIThread.Post(old.Dispose);
                break;
            }
        }

        s_frameCache.Add((source, bitmap, framing, bars));
        if (s_frameCache.Count > FrameCacheCapacity)
        {
            var evicted = s_frameCache[0].Bitmap;
            s_frameCache.RemoveAt(0);
            Dispatcher.UIThread.Post(evicted.Dispose);
        }
    }

    private static (WriteableBitmap Bitmap, CoverFraming Framing, CoverBars Bars)? TakeCachedFrame(string source)
    {
        for (var i = 0; i < s_frameCache.Count; i++)
        {
            if (s_frameCache[i].Source == source)
            {
                var entry = s_frameCache[i];
                s_frameCache.RemoveAt(i);
                return (entry.Bitmap, entry.Framing, entry.Bars);
            }
        }

        return null;
    }

    /// <summary>
    /// One playback attempt: owns its MediaPlayer, frame buffer, and bitmap. Constructed
    /// on the UI thread (managed allocations only), opened and shut down on workers.
    /// </summary>
    private sealed class Session
    {
        private readonly AnimatedCoverFeed _feed;
        private readonly object _playerGate = new(); // Open vs. ShutDown on two workers
        private MediaPlayer? _player;
        // The concat list this session plays (CoverLoopList), until it is read and deleted.
        private string? _list;
        private int _listFailed;

        // VLC decodes straight into this pinned array, so a frame is copied exactly once
        // (into the bitmap) instead of native buffer → managed scratch → bitmap.
        private readonly byte[] _pixels = GC.AllocateUninitializedArray<byte>(BufferBytes, pinned: true);
        private readonly IntPtr _pixelsAddress;
        // Frames rotate through these, so the bitmap on screen is not written while the
        // compositor can still draw it: a frame written in place shows up early in
        // whatever part of the window the render thread repaints on its own (seen as a
        // seam on the lyrics page video).
        private readonly WriteableBitmap[] _bitmaps = new WriteableBitmap[3];
        private int _nextBitmap;                         // UI thread only
        private volatile bool _framePending;             // coalesce UI copies
        private long _lastFrameTimestamp;                // VLC display thread only
        private int _dead;
        // The video's real width / height. Asked from a worker on the first decoded frame
        // (never inside the callback), and no frame is shown before the answer: a loop that
        // is not square would flash squashed.
        private int _sizeAsked;
        private volatile bool _sizeKnown;
        private double _aspectRatio = 1;

        /// <summary>UI thread: the video's real width / height (1 when LibVLC could not say).</summary>
        public double AspectRatio => Volatile.Read(ref _aspectRatio);

        /// <summary>UI thread: the black bands at the edges of the frame in the buffer.</summary>
        public CoverBarMeasure? MeasureBars() => CoverBars.Measure(_pixels, RenderSize, RenderSize, Stride);

        /// <summary>Whether <paramref name="bitmap"/> is one of this session's frame targets.</summary>
        public bool Owns(WriteableBitmap bitmap) => Array.IndexOf(_bitmaps, bitmap) >= 0;

        private bool IsDead => Volatile.Read(ref _dead) != 0;

        // Keep delegate instances alive for the player's lifetime — VLC stores raw
        // function pointers and will crash if these are garbage-collected.
        private readonly MediaPlayer.LibVLCVideoLockCb _lockCb;
        private readonly MediaPlayer.LibVLCVideoDisplayCb _displayCb;

        public Session(AnimatedCoverFeed feed)
        {
            _feed = feed;
            _pixelsAddress = Marshal.UnsafeAddrOfPinnedArrayElement(_pixels, 0);
            for (var i = 0; i < _bitmaps.Length; i++)
                _bitmaps[i] = new WriteableBitmap(new PixelSize(RenderSize, RenderSize), new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Opaque);
            // A bitmap holds uninitialized pixels until a decoded frame is copied into
            // it; the feed only hands one to consumers after that copy, so no garbage
            // ever flashes.
            _lockCb = OnLock;
            _displayCb = OnDisplay;
        }

        /// <summary>Worker thread: creates the player and starts the muted loop.</summary>
        public void Open(int consumers)
        {
            var source = _feed.Source;
            lock (_playerGate)
            {
                if (IsDead) return; // closed before it started
                try
                {
                    // Software decoding is required for the frame-callback path.
                    var player = new MediaPlayer(SharedLibVlc.Instance) { EnableHardwareDecoding = false, Mute = true };
                    _player = player;
                    player.SetVideoFormat("RV32", RenderSize, RenderSize, Stride);
                    player.SetVideoCallbacks(_lockCb, null, _displayCb);
                    // One pass after the other in one stream, so the loop does not stand still where
                    // it starts again (CoverLoopList); input-repeat when there is no list.
                    _list = CoverLoopList.Write(source, Noctis.Helpers.AppPaths.DataRoot);
                    if (_list != null) player.EncounteredError += OnListFailed;
                    using var media = _list != null
                        ? new Media(SharedLibVlc.Instance, _list, FromType.FromPath, ListMediaOptions())
                        : new Media(SharedLibVlc.Instance, Noctis.Services.NativeFilePath.For(source), FromType.FromPath, MediaOptions());
                    player.Play(media);
                    DebugLogger.Info(DebugLogger.Category.Playback, "Cover.Play",
                        $"src={Path.GetFileName(source)} | consumers={consumers} | list={_list != null}");
                    return;
                }
                catch
                {
                    // LibVLC unavailable or unreadable file — the static cover stays.
                }
            }
            ShutDown();
        }

        // LibVLC's event thread: the list could not be read (a LibVLC without libavformat's concat
        // reader, a list gone before it was opened). LibVLC must not be called from its own
        // event thread, so a worker opens the loop on its own, with input-repeat.
        private void OnListFailed(object? sender, EventArgs e) => ThreadPool.QueueUserWorkItem(_ => PlayWithoutList());

        private void PlayWithoutList()
        {
            lock (_playerGate)
            {
                var player = _player;
                if (player == null || IsDead || Interlocked.Exchange(ref _listFailed, 1) != 0) return;
                try
                {
                    player.EncounteredError -= OnListFailed;
                    CoverLoopList.Delete(_list);
                    _list = null;
                    using var media = new Media(SharedLibVlc.Instance, Noctis.Services.NativeFilePath.For(_feed.Source), FromType.FromPath, MediaOptions());
                    player.Play(media);
                    DebugLogger.Info(DebugLogger.Category.Playback, "Cover.PlayWithoutList",
                        $"src={Path.GetFileName(_feed.Source)}");
                }
                catch
                {
                    // The static cover stays.
                }
            }
        }

        // VLC asks where to write the next frame; hand back the single shared buffer.
        // Minor tearing under load is accepted (one buffer).
        private IntPtr OnLock(IntPtr opaque, IntPtr planes)
        {
            Marshal.WriteIntPtr(planes, _pixelsAddress);
            return _pixelsAddress; // picture id — unused
        }

        // A decoded frame is in the buffer. At most one UI copy is in flight: a busy UI
        // thread drops frames instead of queueing them.
        private void OnDisplay(IntPtr opaque, IntPtr picture)
        {
            if (!_sizeKnown)
            {
                if (Interlocked.Exchange(ref _sizeAsked, 1) == 0) ThreadPool.QueueUserWorkItem(_ => ReadVideoSize());
                return;
            }
            if (_framePending || IsDead || _restingApplied) return;
            var now = Stopwatch.GetTimestamp();
            if (!AnimatedCoverPolicy.AcceptFrame(now, _lastFrameTimestamp, Stopwatch.Frequency)) return;
            _lastFrameTimestamp = now;
            _framePending = true;
            Dispatcher.UIThread.Post(() =>
            {
                _framePending = false;
                // _dead is set on the UI thread before the shutdown worker is queued,
                // so any closure dequeued after ShutDown() always bails here — the
                // bitmap is only freed after that point.
                if (IsDead) return;
                _feed.OnFrame(this);
            }, DispatcherPriority.Render);
        }

        // Worker thread. Whatever happens the size counts as known afterwards, so frames flow.
        private void ReadVideoSize()
        {
            try
            {
                lock (_playerGate)
                {
                    var player = _player;
                    if (player == null || IsDead) return;
                    uint width = 0, height = 0;
                    if (player.Size(0, ref width, ref height) && width > 0 && height > 0)
                        Volatile.Write(ref _aspectRatio, (double)width / height);
                    // A picture came: the list was read and is not read again.
                    if (CoverLoopList.Delete(_list)) _list = null;
                }
            }
            catch
            {
                // LibVLC could not say: the frame is drawn as a square, as before.
            }
            finally
            {
                _sizeKnown = true;
            }
        }

        /// <summary>UI thread: the one per-frame copy, pinned buffer → the next bitmap in
        /// the rotation, which is returned.</summary>
        public WriteableBitmap CopyToNextBitmap()
        {
            var bitmap = _bitmaps[_nextBitmap];
            _nextBitmap = (_nextBitmap + 1) % _bitmaps.Length;
            using var fb = bitmap.Lock();
            if (fb.RowBytes == Stride)
            {
                Marshal.Copy(_pixels, 0, fb.Address, BufferBytes);
                return bitmap;
            }

            for (var y = 0; y < RenderSize; y++)
                Marshal.Copy(_pixels, y * Stride, fb.Address + y * fb.RowBytes, Stride);
            return bitmap;
        }

        private float _wantedRate = 1f;
        private bool _wantedPaused;
        private float _appliedRate = 1f;
        private bool _appliedPaused;
        // Set once the player is paused (resting): LibVLC goes on redrawing its paused picture
        // through the display callback, and each of those was copied and drawn again although it
        // is the frame already on screen.
        private volatile bool _restingApplied;

        /// <summary>UI thread: the pace and pause wanted (UpdateRest). LibVLC calls block, so a
        /// worker applies whatever is wanted when it gets the player (the latest wins).</summary>
        public void SetPace(float rate, bool paused)
        {
            if (IsDead) return;
            _wantedRate = rate;
            _wantedPaused = paused;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_playerGate)
                {
                    var player = _player;
                    if (player == null || IsDead) return;
                    try
                    {
                        var wantRate = _wantedRate;
                        var wantPaused = _wantedPaused;
                        if (wantRate != _appliedRate) { player.SetRate(wantRate); _appliedRate = wantRate; }
                        if (wantPaused != _appliedPaused)
                        {
                            // Before the resume, so its first frames go through.
                            if (!wantPaused) _restingApplied = false;
                            player.SetPause(wantPaused);
                            _appliedPaused = wantPaused;
                            if (wantPaused) _restingApplied = true;
                        }
                    }
                    catch
                    {
                        // A player going away: the next session starts at full pace.
                    }
                }
            });
        }

        /// <summary>
        /// Stops and disposes the player on a worker thread (Stop blocks in LibVLC 3.x).
        /// Safe to call multiple times, from the UI thread or the opening worker. The feed
        /// adopted <paramref name="keep"/> as its frame and now owns its disposal; every
        /// other bitmap of this session is disposed here.
        /// </summary>
        public void ShutDown(WriteableBitmap? keep = null, int peakConsumers = 0)
        {
            if (Interlocked.Exchange(ref _dead, 1) != 0) return;
            DebugLogger.Info(DebugLogger.Category.Playback, "Cover.Stop",
                $"src={Path.GetFileName(_feed.Source)} | peakConsumers={peakConsumers}");
            ThreadPool.QueueUserWorkItem(_ =>
            {
                lock (_playerGate)
                {
                    var player = _player;
                    _player = null;
                    if (player != null)
                    {
                        // Stop() is synchronous — after it returns, no more callbacks
                        // fire, so the pinned buffer may be collected with the session.
                        try { player.Stop(); } catch { }
                        // Nulls are the documented way to detach LibVLCSharp's video
                        // callbacks; the parameters just aren't annotated nullable.
#pragma warning disable CS8625
                        try { player.SetVideoCallbacks(null, null, null); } catch { }
#pragma warning restore CS8625
                        try { player.Dispose(); } catch { }
                    }
                    if (CoverLoopList.Delete(_list)) _list = null;
                }
                Dispatcher.UIThread.Post(() =>
                {
                    foreach (var bitmap in _bitmaps)
                        if (!ReferenceEquals(bitmap, keep)) bitmap.Dispose();
                });
            });
        }

        // NEVER dispose the shared LibVLC — it's reused across surfaces.
    }
}
