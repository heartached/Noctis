using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using LibVLCSharp.Shared;
using Noctis.Helpers;
using Noctis.Services;

namespace Noctis.Controls;

/// <summary>
/// Full-bleed looping video / GIF background (lyrics page). Same mechanism as
/// <see cref="AnimatedCoverImage"/> — LibVLC decodes frames into a <see cref="WriteableBitmap"/>
/// shown by a plain <c>Image</c>, so the clip composes under the lyrics, clips to the
/// page and never spawns a native video window — but tuned for a backdrop:
/// <list type="bullet">
/// <item>The decode buffer keeps the clip's aspect ratio and is capped at
/// <see cref="MaxLongSide"/> px on the long side (a 4K clip decodes at 960px — behind a
/// blur-strength scrim nothing above that is visible, and it keeps the per-frame copy
/// to ~2 MB instead of ~33 MB).</item>
/// <item>Frames are coalesced: at most one UI invalidation is in flight, so a 60 fps
/// clip on a busy UI thread drops frames instead of queueing them.</item>
/// <item>Decoding stops whenever the control is detached, <see cref="IsActive"/> is
/// false, or the hosting window is minimized — a hidden backdrop costs nothing.</item>
/// </list>
/// Software-decoded (required for the callback path); GIF plays through LibVLC's
/// image/avformat demuxers like any video.
/// </summary>
public sealed class VideoBackdrop : Control
{
    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<VideoBackdrop, string?>(nameof(Source));

    public static readonly StyledProperty<bool> IsActiveProperty =
        AvaloniaProperty.Register<VideoBackdrop, bool>(nameof(IsActive), defaultValue: true);

    public string? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public bool IsActive
    {
        get => GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    /// <summary>Holds the clip on its current frame (Settings: pause the video with playback).
    /// Combined with the window-minimized park; the decoder resumes where it stopped.</summary>
    public static readonly StyledProperty<bool> IsPausedProperty =
        AvaloniaProperty.Register<VideoBackdrop, bool>(nameof(IsPaused));

    public bool IsPaused
    {
        get => GetValue(IsPausedProperty);
        set => SetValue(IsPausedProperty, value);
    }

    /// <summary>
    /// Music-video mode: the clip follows this playback position instead of looping
    /// freely. Null (default) keeps the free-running backdrop behaviour. The clip is
    /// re-seeked whenever it drifts more than <see cref="SyncToleranceMs"/> from it.
    /// </summary>
    public static readonly StyledProperty<TimeSpan?> SyncPositionProperty =
        AvaloniaProperty.Register<VideoBackdrop, TimeSpan?>(nameof(SyncPosition));
    public TimeSpan? SyncPosition
    {
        get => GetValue(SyncPositionProperty);
        set => SetValue(SyncPositionProperty, value);
    }

    /// <summary>UniformToFill (backdrop) or Uniform (music video inside the artwork slot).</summary>
    public static readonly StyledProperty<Stretch> StretchProperty =
        AvaloniaProperty.Register<VideoBackdrop, Stretch>(nameof(Stretch), defaultValue: Stretch.UniformToFill);
    public Stretch Stretch
    {
        get => GetValue(StretchProperty);
        set => SetValue(StretchProperty, value);
    }

    /// <summary>Corner radius of the painted frame (music video: flat or rounded).</summary>
    public static readonly StyledProperty<double> CornerRadiusProperty =
        AvaloniaProperty.Register<VideoBackdrop, double>(nameof(CornerRadius));
    public double CornerRadius
    {
        get => GetValue(CornerRadiusProperty);
        set => SetValue(CornerRadiusProperty, value);
    }

    /// <summary>False once the current source turned out to have no video stream (or could
    /// not be read): the page keeps the cover up instead of an empty frame.</summary>
    public static readonly DirectProperty<VideoBackdrop, bool> HasVideoStreamProperty =
        AvaloniaProperty.RegisterDirect<VideoBackdrop, bool>(nameof(HasVideoStream), o => o.HasVideoStream);
    private bool _hasVideoStream = true;
    public bool HasVideoStream
    {
        get => _hasVideoStream;
        private set => SetAndRaise(HasVideoStreamProperty, ref _hasVideoStream, value);
    }

    /// <summary>True once the current clip's first frame is on screen, false again when it is
    /// torn down: what still art over or under the clip cross-fades on (artist page hero).</summary>
    public static readonly DirectProperty<VideoBackdrop, bool> HasFrameProperty =
        AvaloniaProperty.RegisterDirect<VideoBackdrop, bool>(nameof(HasFrame), o => o.HasFrame);
    private bool _hasFrame;
    public bool HasFrame
    {
        get => _hasFrame;
        private set => SetAndRaise(HasFrameProperty, ref _hasFrame, value);
    }

    /// <summary>Music-video mode: the clip's playback speed, following the song's (Playback
    /// speed 0.75x-2x). Without it a sped-up song drifts past the tolerance every tick and the
    /// clip stutters from re-seek to re-seek.</summary>
    public static readonly StyledProperty<double> RateProperty =
        AvaloniaProperty.Register<VideoBackdrop, double>(nameof(Rate), defaultValue: 1.0);
    public double Rate
    {
        get => GetValue(RateProperty);
        set => SetValue(RateProperty, value);
    }

    /// <summary>Long-side cap of the decode buffer for this instance (default
    /// <see cref="MaxLongSide"/>); the full-size music video view raises it so the clip
    /// is not upscaled from 960 px. Read when a clip starts.</summary>
    public static readonly StyledProperty<int> MaxDecodeSideProperty =
        AvaloniaProperty.Register<VideoBackdrop, int>(nameof(MaxDecodeSide), defaultValue: MaxLongSide);
    public int MaxDecodeSide
    {
        get => GetValue(MaxDecodeSideProperty);
        set => SetValue(MaxDecodeSideProperty, value);
    }

    /// <summary>A stream (http/https source) broke: an error, its end long before the clip's,
    /// or no frame for a while as the song plays. Executed once per started stream, on the UI
    /// thread, with the failed <see cref="Source"/>; the owner resolves a fresh URL (11-25).</summary>
    public static readonly StyledProperty<ICommand?> StreamFailedCommandProperty =
        AvaloniaProperty.Register<VideoBackdrop, ICommand?>(nameof(StreamFailedCommand));
    public ICommand? StreamFailedCommand
    {
        get => GetValue(StreamFailedCommandProperty);
        set => SetValue(StreamFailedCommandProperty, value);
    }

    /// <summary>Name in the Developer Mode log lines ("ArtistVideo.Start", "Backdrop.Stop").</summary>
    public string LogName { get; set; } = "Backdrop";

    /// <summary>
    /// Free-running backdrop only (artist page hero): when the decoder keeps falling under
    /// <see cref="SlowFps"/> for <see cref="SlowWindows"/> seconds in a row while it plays (a
    /// machine too slow to decode the clip in software), the clip stops, the still art stays,
    /// and the same file is not started again this session.
    /// </summary>
    public bool StopWhenSlow { get; set; }

    /// <summary>Most frames a second handed to the UI (0 = every frame the decoder shows).</summary>
    public int MaxFps { get; set; }

    /// <summary>
    /// Decoder threads for the next clip (0 = LibVLC's own count: its log says "allowing 6
    /// thread(s)" for H.264 and "allowing 10" for H.265 on a 24-thread machine). With frame
    /// threading each thread holds pictures of its own: a 2160p H.265 10-bit clip took ~1.43 GB
    /// at the default against ~0.96 GB with 3 threads (ArtistVideoPerfProbeTests.DecodeCost_PerQuality).
    /// Read when a clip starts. The artist page's hero sets it per Artist Video Quality.
    /// </summary>
    public int DecoderThreads
    {
        get => GetValue(DecoderThreadsProperty);
        set => SetValue(DecoderThreadsProperty, value);
    }

    public static readonly StyledProperty<int> DecoderThreadsProperty =
        AvaloniaProperty.Register<VideoBackdrop, int>(nameof(DecoderThreads));

    /// <summary>Settings › Preload Video Into Memory (12-08, off by default): a local clip that
    /// follows the song opens by path as always, is read into memory once it is in step
    /// (<see cref="PreloadedVideoInput"/>), and then crosses over to a player that reads it from
    /// there (<see cref="OnPreloaded"/>). Read when a clip starts; a local clip playing in step
    /// starts again when it changes, crossing over.</summary>
    public static readonly StyledProperty<bool> PreloadProperty =
        AvaloniaProperty.Register<VideoBackdrop, bool>(nameof(Preload));
    public bool Preload
    {
        get => GetValue(PreloadProperty);
        set => SetValue(PreloadProperty, value);
    }

    /// <summary>Whether a clip is read into memory (<see cref="PreloadedVideoInput"/>): only a local
    /// file that follows the song, and only with the setting on. Off, nothing is read ahead and the
    /// clip opens by path with the same options as before. Pure; internal for tests.</summary>
    internal static bool PreloadsClip(bool preload, bool synced, bool remote) => preload && synced && !remote;

    /// <summary>The decode cap for the next clip: <see cref="MaxDecodeSide"/>, never wider than the
    /// screen the control is on once it asks for more than <see cref="MaxLongSide"/> (pixels past the
    /// screen's width are decoded only to be thrown away; same rule as the artist page's hero).</summary>
    private int DecodeCap()
    {
        var side = MaxDecodeSide;
        if (side <= MaxLongSide || !this.IsAttachedToVisualTree()) return side;
        var screen = 0;
        try { screen = TopLevel.GetTopLevel(this)?.Screens?.ScreenFromVisual(this)?.Bounds.Width ?? 0; }
        catch { }
        return Math.Max(MaxLongSide, screen > 0 ? Math.Min(side, screen) : side);
    }

    /// <summary>The media options a clip opens with (tests pin them).</summary>
    internal static string[] MediaOptions(bool synced, bool remote, int decoderThreads, long startMs = 0, string? source = null)
    {
        var options = new List<string> { ":no-audio" };
        if (!synced) options.Add(":input-repeat=65535");
        else if (remote) options.Add(":network-caching=1500");
        // A stream from YouTube is one fragmented MP4 (or WebM) file. LibVLC's own MP4 reader
        // seeks in such a file over http by reading its way there: after a seek the picture
        // stood still for seconds (1-2 frames a second for 8 s, measured on a frame-numbered
        // clip served over http, MusicVideoSyncProbeTests); libavformat's reader uses the
        // file's index and lands in about 50-100 ms. A playlist (HLS) keeps LibVLC's reader.
        if (remote && !IsPlaylistSource(source)) options.Add(":demux=avformat");
        // A synced clip opens where the song is instead of at 0 and a seek right after.
        if (synced && startMs > 0) options.Add(":start-time=" + (startMs / 1000.0).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        if (decoderThreads > 0) options.Add($":avcodec-threads={decoderThreads}");
        return options.ToArray();
    }

    /// <summary>An HLS / DASH playlist rather than one media file.</summary>
    internal static bool IsPlaylistSource(string? source) =>
        source != null && (source.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
                           || source.Contains("/manifest/", StringComparison.OrdinalIgnoreCase)
                           || source.Contains(".mpd", StringComparison.OrdinalIgnoreCase));

    /// <summary>Tests (information only): decode in hardware, as the player normally never does.</summary>
    internal static bool HardwareDecodingForTests;

    internal const double SlowFps = 10;
    internal const int SlowWindows = 3;

    /// <summary>Clips stopped as too slow to decode here; not started again this session.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> SlowSources = new(StringComparer.OrdinalIgnoreCase);
    internal static bool IsKnownSlow(string? source) => source != null && SlowSources.ContainsKey(source);
    internal static void MarkSlow(string source) => SlowSources[source] = 0;
    internal static void ClearKnownSlowForTests() => SlowSources.Clear();

    private static int s_liveSessions, s_active;

    /// <summary>LibVLC players alive right now (created, not yet disposed), app-wide.</summary>
    internal static int LiveSessionCount => Volatile.Read(ref s_liveSessions);

    /// <summary>Backdrops that want a player now (starting or playing), app-wide: what
    /// <see cref="LiveSessionCount"/> settles at once the thread pool has caught up.</summary>
    internal static int ActiveCount => Volatile.Read(ref s_active);

    /// <summary>Tests: count a start (<see cref="ActiveCount"/>) but never touch LibVLC.</summary>
    internal static bool SkipDecoderForTests;

    /// <summary>Frames this instance put on screen (tests).</summary>
    internal int FramesPresented { get; private set; }

    /// <summary>The frame on screen now (tests read its pixels).</summary>
    internal WriteableBitmap? CurrentFrameForTests => _current;

    /// <summary>The decoder's own clock now (tests; a native call).</summary>
    internal long? DecoderTimeForTests => _session?.Player.Time;

    /// <summary>Seeks (and restarts) issued to the decoder by the sync, app-wide (tests).</summary>
    internal static int SyncSeeksForTests;

    /// <summary>Tests: a local clip's sync check takes this long (ms), as a busy decoder's can.</summary>
    internal static int SyncCheckDelayForTests;

    /// <summary>Tests: LibVLC takes this long (ms) to act on a pause, as it can while decoding.</summary>
    internal static int SetPauseDelayForTests;

    private bool _countedActive;

    // ── One video at a time the user looks at (owner 11-26) ──

    /// <summary>
    /// Rank among the backdrops that want a player: one with a lower rank holds its frame
    /// (paused, the frame stays) while any with a higher rank wants one, and plays on once those
    /// are gone. The lyrics page's backdrops and anything new keep the default; the artist page's
    /// hero is <see cref="HeroPriority"/> and yields to them.
    /// </summary>
    public int Priority { get; set; } = DefaultPriority;

    public const int DefaultPriority = 1;
    public const int HeroPriority = 0;

    /// <summary>Backdrops that want a player now (UI thread), what <see cref="ActiveCount"/> counts.</summary>
    private static readonly List<VideoBackdrop> Registered = new();

    /// <summary>A backdrop of a higher <see cref="Priority"/> wants a player.</summary>
    internal bool IsYielding { get; private set; }

    /// <summary>The player holds its frame: paused, out of view or yielding.</summary>
    internal bool IsHeld => IsPaused || IsOutOfView || IsYielding;

    /// <summary>Music video (Settings › Music videos, 12-01, off by default): also hold while the
    /// window is not the active one. Many keep Noctis on a second screen while they work elsewhere.</summary>
    public static readonly StyledProperty<bool> PauseInBackgroundProperty =
        AvaloniaProperty.Register<VideoBackdrop, bool>(nameof(PauseInBackground));
    public bool PauseInBackground
    {
        get => GetValue(PauseInBackgroundProperty);
        set => SetValue(PauseInBackgroundProperty, value);
    }

    private bool _covered, _windowHidden, _windowInactive, _wasOutOfView, _occluded;

    /// <summary>
    /// Nobody can see the clip (12-01): the window is minimized or hidden (tray), the Settings
    /// sheet's still copy covers it (<see cref="SheetCover"/>; the music video kept decoding under
    /// it, 11-30), other windows cover all of it or it is on another virtual desktop (12-13,
    /// <see cref="WindowOcclusion"/>), or, with <see cref="PauseInBackground"/>, another app is in front.
    /// </summary>
    internal bool IsOutOfView => _hostWindow.IsMinimized || _windowHidden || _covered || _occluded || PauseInBackground && _windowInactive;

    /// <summary>How often a window with a video that wants to play is checked for being fully covered.</summary>
    internal static TimeSpan OcclusionPollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Whether a top-level window (its handle) is fully covered: true, false, or null for
    /// "cannot tell" (= visible). Windows only; null elsewhere turns the poll off. Tests swap it.</summary>
    internal static Func<IntPtr, bool?>? OcclusionCheck { get; set; } =
        OperatingSystem.IsWindows() ? WindowOcclusion.IsCovered : null;

    private DispatcherTimer? _occlusionPoll;

    /// <summary>
    /// Polls <see cref="OcclusionCheck"/> while this backdrop wants a player (playing, held, or
    /// parked waiting to be seen) and its window is up; stops otherwise. A covered window holds
    /// the clip like a minimized one (and lets its player go after <see cref="ParkDelay"/>);
    /// uncovered, it lines up with the song at once. The last answer is kept while not polling:
    /// the next start checks again within a tick.
    /// </summary>
    private void UpdateOcclusionPoll()
    {
        var want = OcclusionCheck != null && _viewWindow != null && (_countedActive || _parked);
        if (want == (_occlusionPoll != null)) return;
        if (!want)
        {
            _occlusionPoll!.Stop();
            _occlusionPoll = null;
            return;
        }
        _occlusionPoll = new DispatcherTimer(OcclusionPollInterval, DispatcherPriority.Background, (_, _) => PollOcclusion());
        _occlusionPoll.Start();
        // At once (posted: this runs inside Refresh/Teardown) so a stale answer lasts no longer.
        Dispatcher.UIThread.Post(PollOcclusion, DispatcherPriority.Background);
    }

    private void PollOcclusion()
    {
        if (_occlusionPoll == null || OcclusionCheck is not { } check || _viewWindow is not { } window) return;
        // Minimized or hidden is already out of view (and the walk cannot judge it).
        if (_hostWindow.IsMinimized || _windowHidden) return;
        var handle = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        var occluded = check(handle) == true;
        if (occluded == _occluded) return;
        _occluded = occluded;
        OnViewChanged();
    }

    /// <summary>Tests: one poll now, as the timer would.</summary>
    internal void PollOcclusionForTests() => PollOcclusion();

    /// <summary>Tests: whether the cover check is being polled.</summary>
    internal bool IsPollingOcclusion => _occlusionPoll != null;

    /// <summary>A synced clip out of view this long lets its player go (its decoder memory with
    /// it); the last frame stays up as a still, and coming back starts it again at the song's
    /// position. Before 12-01 a held music video also kept seeking after the song.</summary>
    internal static TimeSpan ParkDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Let go while out of view (see <see cref="ParkDelay"/>); starts again on return.</summary>
    internal bool IsParked => _parked;

    private bool _parked;
    private IDisposable? _parkTimer;
    // The last frame of a parked player, painted until the next player's first frame.
    private WriteableBitmap? _still;

    /// <summary>Backdrops that want a player and are not holding (tests).</summary>
    internal static int PlayingCount => Registered.Count(b => !b.IsHeld);

    private static void Register(VideoBackdrop backdrop, bool on)
    {
        if (on) Registered.Add(backdrop);
        else Registered.Remove(backdrop);
        var top = Registered.Count == 0 ? int.MinValue : Registered.Max(b => b.Priority);
        foreach (var b in Registered.ToList())
        {
            var yielding = b.Priority < top;
            if (yielding == b.IsYielding) continue;
            b.IsYielding = yielding;
            b.ApplyHold();
        }
        if (!on) backdrop.IsYielding = false;
        RegistrationChanged?.Invoke();
    }

    /// <summary>A backdrop started or stopped wanting a player (UI thread): the artist hero
    /// follows whether it is outranked (<see cref="IsOutranked"/>) even while it has no player.</summary>
    internal static event Action? RegistrationChanged;

    /// <summary>A backdrop of a higher <see cref="Priority"/> than <paramref name="priority"/> wants a
    /// player now: one of that priority would yield (or, without a player, would at once).</summary>
    internal static bool IsOutranked(int priority) => Registered.Any(b => b.Priority > priority);

    private void ApplyHold()
    {
        _session?.SetPaused(IsHeld);
        _incoming?.SetPaused(IsHeld);
    }

    /// <summary>The clip's own size, known once a player started on it (0x0 otherwise).</summary>
    public static readonly DirectProperty<VideoBackdrop, PixelSize> ClipPixelSizeProperty =
        AvaloniaProperty.RegisterDirect<VideoBackdrop, PixelSize>(nameof(ClipPixelSize), o => o.ClipPixelSize);
    private PixelSize _clipPixelSize;
    public PixelSize ClipPixelSize
    {
        get => _clipPixelSize;
        private set => SetAndRaise(ClipPixelSizeProperty, ref _clipPixelSize, value);
    }

    /// <summary>The decoder's rate in one-second windows (<see cref="SlowStep"/>).</summary>
    internal struct SlowMeter
    {
        public long Start, Frames;
        public int SlowRun;
        public bool Fired;
    }

    /// <summary>
    /// One decoded frame at <paramref name="now"/> (ticks of <paramref name="frequency"/>): the
    /// rate is taken over one-second windows, and <see cref="SlowWindows"/> windows in a row
    /// under <see cref="SlowFps"/> return that rate, once. Null otherwise.
    /// </summary>
    internal static double? SlowStep(ref SlowMeter m, long now, long frequency)
    {
        if (m.Fired) return null;
        if (m.Start == 0) { m.Start = now; m.Frames = 0; return null; }
        m.Frames++;
        var seconds = (now - m.Start) / (double)frequency;
        if (seconds < 1) return null;
        var fps = m.Frames / seconds;
        m.Start = now;
        m.Frames = 0;
        m.SlowRun = fps < SlowFps ? m.SlowRun + 1 : 0;
        if (m.SlowRun < SlowWindows) return null;
        m.Fired = true;
        return fps;
    }

    public const int SyncToleranceMs = 350;

    /// <summary>What a sync request does to the clip.</summary>
    internal enum SyncAction { None, Seek, Restart }

    /// <summary>
    /// A sync request against the clip's state: seek when it drifted past the tolerance (or
    /// when forced); restart when it has ENDED — VLC ignores a seek after the end, so a song
    /// replayed or sought back would otherwise leave the clip frozen — unless the song is
    /// already past the clip's end (<paramref name="lengthMs"/>; 0 = unknown, never restart).
    /// </summary>
    internal static SyncAction PlanSync(bool ended, long timeMs, long targetMs, long lengthMs, int toleranceMs, bool force)
    {
        if (ended)
            return lengthMs > 0 && targetMs < lengthMs - toleranceMs ? SyncAction.Restart : SyncAction.None;
        return force || Math.Abs(timeMs - targetMs) > toleranceMs ? SyncAction.Seek : SyncAction.None;
    }

    /// <summary>Long-side cap for the decode buffer.</summary>
    public const int MaxLongSide = Noctis.Services.ITunesArtworkService.ArtistVideoWantedWidth;

    /// <summary>
    /// Decode-buffer size for a clip of <paramref name="width"/>×<paramref name="height"/>:
    /// the same aspect ratio, long side capped at <paramref name="maxLongSide"/> (default
    /// <see cref="MaxLongSide"/>), both sides even (VLC's chroma planes want even dimensions)
    /// and at least 2 px. Unknown dimensions (0) fall back to a 16:9 buffer at the cap.
    /// </summary>
    public static (int Width, int Height) FitBuffer(int width, int height, int maxLongSide = MaxLongSide)
    {
        if (maxLongSide < 2) maxLongSide = MaxLongSide;
        if (width <= 0 || height <= 0) { width = maxLongSide; height = maxLongSide * 9 / 16; }
        var scale = Math.Min(1.0, (double)maxLongSide / Math.Max(width, height));
        var w = Math.Max(2, (int)Math.Round(width * scale)) & ~1;
        var h = Math.Max(2, (int)Math.Round(height * scale)) & ~1;
        return (Math.Max(2, w), Math.Max(2, h));
    }

    private Session? _session;
    private int _generation;
    private WriteableBitmap? _current;   // frame currently painted (owned by the session)
    private bool _currentDrawn;          // Render has picked _current up since it was set
    private readonly HostWindowWatch _hostWindow;

    public VideoBackdrop()
    {
        ClipToBounds = true;
        // Created before the handlers below so it has found the window by the time they run.
        _hostWindow = new HostWindowWatch(this, OnViewChanged);
        AttachedToVisualTree += (_, _) =>
        {
            HookView(true);
            Refresh();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            HookView(false);
            _parked = false;
            Teardown();
        };
    }

    private Window? _viewWindow;

    /// <summary>Follows what decides <see cref="IsOutOfView"/> while attached.</summary>
    private void HookView(bool on)
    {
        if (_viewWindow != null) _viewWindow.PropertyChanged -= OnWindowPropertyChanged;
        SheetCover.Changed -= OnSheetCoverChanged;
        _viewWindow = null;
        _occluded = false;
        if (on)
        {
            _viewWindow = _hostWindow.Window;
            if (_viewWindow != null) _viewWindow.PropertyChanged += OnWindowPropertyChanged;
            SheetCover.Changed += OnSheetCoverChanged;
        }
        _covered = on && SheetCover.IsCovered(this);
        _windowHidden = on && _viewWindow is { IsVisible: false };
        _windowInactive = on && _viewWindow is { IsActive: false };
        _wasOutOfView = IsOutOfView;
        UpdateOcclusionPoll();
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Visual.IsVisibleProperty) _windowHidden = _viewWindow is { IsVisible: false };
        else if (e.Property == WindowBase.IsActiveProperty) _windowInactive = _viewWindow is { IsActive: false };
        else return;
        OnViewChanged();
    }

    /// <summary>Tests: the host window went into (false) or came back to (true) the front.</summary>
    internal void SetWindowActiveForTests(bool active)
    {
        _windowInactive = !active;
        OnViewChanged();
    }

    private void OnSheetCoverChanged(object? sender, EventArgs e)
    {
        _covered = SheetCover.IsCovered(this);
        OnViewChanged();
    }

    /// <summary>The clip came into or went out of view: hold or play; a synced clip out of view
    /// stops following the song and lets its player go after <see cref="ParkDelay"/>; back in view
    /// it lines up with the song at once (or starts again, when it was let go).</summary>
    private void OnViewChanged()
    {
        var outOfView = IsOutOfView;
        ApplyHold();
        if (outOfView == _wasOutOfView) return;
        _wasOutOfView = outOfView;
        if (MusicVideoTrace.IsOn) MusicVideoTrace.Write($"{TraceName} outOfView={outOfView} (min={_hostWindow.IsMinimized} hidden={_windowHidden} covered={_covered} occluded={_occluded} inactive={_windowInactive}) parked={_parked}");
        if (SyncPosition is null) return;
        _parkTimer?.Dispose();
        _parkTimer = null;
        if (outOfView)
        {
            if (_session != null)
                _parkTimer = DispatcherTimer.RunOnce(Park, ParkDelay);
            return;
        }
        if (_parked) Refresh();
        else if (SyncPosition is { } pos) _session?.SyncTo((long)pos.TotalMilliseconds, force: true);
    }

    private void Park()
    {
        _parkTimer = null;
        if (!IsOutOfView || _session == null || SyncPosition is null) return;
        if (MusicVideoTrace.IsOn) MusicVideoTrace.Write($"{TraceName} parked: player let go, still kept");
        Teardown(keepStill: true);
        _parked = true;
        UpdateOcclusionPoll();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SourceProperty)
            // A stream swapped for the same video's new address (a new quality, a refreshed URL)
            // keeps playing until the new one shows its first frame (review 12-01: a quality
            // change left the page without a video for 3-10 s).
            Refresh(crossover: IsRemoteSource(change.GetOldValue<string?>()) && IsRemoteSource(change.GetNewValue<string?>()));
        else if (change.Property == IsActiveProperty)
            Refresh();
        // Settings › Music videos › Video quality (or Preload Video Into Memory): a local clip
        // playing now starts again at the new size, crossing over; a stream waits for its new
        // address (it comes with the quality).
        else if ((change.Property == MaxDecodeSideProperty || change.Property == DecoderThreadsProperty || change.Property == PreloadProperty) && _session != null && SyncPosition != null
                 && !IsRemoteSource(Source) && !_resizeQueued)
        {
            // The size and the thread count change together: one restart for both.
            _resizeQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                _resizeQueued = false;
                if (_session != null && SyncPosition != null && !IsRemoteSource(Source)) Refresh(crossover: true);
            });
        }
        else if (change.Property == IsPausedProperty)
            ApplyHold();
        else if (change.Property == PauseInBackgroundProperty)
            OnViewChanged();
        else if (change.Property == SyncPositionProperty)
        {
            // Out of view the clip holds and does not follow (it seeked every second before
            // 12-01); it lines up once it is back in view.
            if (SyncPosition is { } pos && !IsOutOfView)
            {
                _session?.SyncTo((long)pos.TotalMilliseconds);
                _incoming?.SyncTo((long)pos.TotalMilliseconds);
            }
        }
        else if (change.Property == RateProperty)
        {
            _session?.SetRate(Rate);
            _incoming?.SetRate(Rate);
        }
        else if (change.Property == StretchProperty || change.Property == CornerRadiusProperty)
            InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var frame = _current;
        if (frame == null) return;
        _currentDrawn = true;
        // UniformToFill: scale the frame to cover the control, centred, clipped by bounds.
        var bounds = Bounds;
        var src = frame.Size;
        if (src.Width <= 0 || src.Height <= 0 || bounds.Width <= 0 || bounds.Height <= 0) return;
        var scale = Stretch == Stretch.Uniform
            ? Math.Min(bounds.Width / src.Width, bounds.Height / src.Height)
            : Math.Max(bounds.Width / src.Width, bounds.Height / src.Height);
        var w = src.Width * scale;
        var h = src.Height * scale;
        var dest = new Rect((bounds.Width - w) / 2, (bounds.Height - h) / 2, w, h);
        var radius = CornerRadius;
        if (radius > 0)
        {
            var clipRect = Stretch == Stretch.Uniform ? dest : new Rect(bounds.Size);
            using (context.PushClip(new RoundedRect(clipRect, radius)))
                context.DrawImage(frame, new Rect(src), dest);
        }
        else
        {
            context.DrawImage(frame, new Rect(src), dest);
        }
    }

    /// <summary>An http(s) stream (a music video from YouTube, 11-25) rather than a file.</summary>
    internal static bool IsRemoteSource(string? source) =>
        !string.IsNullOrEmpty(source)
        && (source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("http://", StringComparison.OrdinalIgnoreCase));

    /// <summary>The trace's name for this instance (its x:Name, else <see cref="LogName"/>).</summary>
    private string TraceName => string.IsNullOrEmpty(Name) ? LogName : Name;

    private void Refresh(bool crossover = false)
    {
        var source = Source;
        var remote = IsRemoteSource(source);
        var active = IsActive && !string.IsNullOrEmpty(source) && (remote || File.Exists(source))
                     && this.IsAttachedToVisualTree() && !IsKnownSlow(source);
        var fromPark = _parked;
        _parked = false;
        _parkTimer?.Dispose();
        _parkTimer = null;
        // A crossover: the player on screen stays (and keeps following the song) while the new
        // one starts; the new one takes its place with its first frame (PromoteIncoming).
        if (crossover && CrossoverEnabled && active && SyncPosition != null && !IsOutOfView && _session is { LastShown: not null } && !SkipDecoderForTests)
        {
            _incoming?.ShutDown();
            _incoming = null;
            if (MusicVideoTrace.IsOn) MusicVideoTrace.Write($"{TraceName} crossover: the player on screen stays until the new one's first frame");
            BeginStart(source!, remote, incoming: true);
            return;
        }
        // Back from a park: the still stays up until the new player's first frame.
        Teardown(keepStill: fromPark && active && _current != null);
        // A synced clip out of view (a track change while minimized or under Settings) does not
        // start until it can be seen.
        if (active && SyncPosition != null && IsOutOfView)
        {
            if (MusicVideoTrace.IsOn) MusicVideoTrace.Write($"{TraceName} out of view: start deferred");
            _parked = true;
            UpdateOcclusionPoll();
            return;
        }
        if (MusicVideoTrace.IsOn && (active || !string.IsNullOrEmpty(source)))
            MusicVideoTrace.Write($"{TraceName} refresh active={active} src={MusicVideoTrace.Describe(source)} sync={SyncPosition != null}");
        if (!active || string.IsNullOrEmpty(source)) return;

        _countedActive = true;
        Interlocked.Increment(ref s_active);
        Register(this, true);
        UpdateOcclusionPoll();
        if (SkipDecoderForTests) return;

        // A music video starts once the placement switch it is part of is over: the placement
        // going away may let its player go after this one asked (Video -> Audio raises "behind
        // the lyrics" before "full size"), and that player is taken over instead of a new one.
        if (SyncPosition != null)
        {
            var asked = _generation;
            Dispatcher.UIThread.Post(() =>
            {
                if (asked == _generation && _session == null && _countedActive) BeginStart(source, remote);
            });
            return;
        }
        BeginStart(source, remote);
    }

    private void BeginStart(string source, bool remote, bool incoming = false)
    {
        if (!incoming && SyncPosition != null && TakeOffered(source, DecodeCap(), DecoderThreads) is { } handed)
        {
            if (MusicVideoTrace.IsOn) MusicVideoTrace.Write($"{TraceName} took the player over ({handed.Width}x{handed.Height})");
            handed.Rebind(this, _generation);
            _session = handed;
            HasVideoStream = true;
            ClipPixelSize = handed.ClipPixels;
            if (handed.LastShown is { } frame) Present(frame);
            handed.SetPaused(IsHeld);
            handed.SetRate(Rate);
            if (SyncPosition is { } at) handed.SyncTo((long)at.TotalMilliseconds);
            return;
        }

        var generation = _generation;
        var logName = LogName;
        var stopWhenSlow = StopWhenSlow && SyncPosition == null;
        var maxFps = MaxFps;
        var startPaused = IsHeld;
        var synced = SyncPosition != null;
        var rate = Rate;
        var maxSide = DecodeCap();
        var threads = DecoderThreads;
        var traceName = TraceName;
        var queuedAt = Environment.TickCount64;
        var startSync = SyncPosition;
        var preload = PreloadsClip(Preload, synced, remote);
        // The clip in memory, handed over by OnPreloaded for this start (null otherwise).
        var handoff = Interlocked.Exchange(ref _memoryHandoff, null);
        if (handoff != null && (!preload || !string.Equals(handoff.FilePath, source, StringComparison.Ordinal)))
        {
            handoff.Dispose();
            handoff = null;
        }
        if (incoming) _incomingSource = source;
        ThreadPool.QueueUserWorkItem(_ =>
        {
            Session session;
            var hasVideo = false;
            try
            {
                // Probe the clip's dimensions first so the buffer keeps its aspect ratio.
                // A stream is probed over the network (a little longer; on a timeout the
                // buffer falls back to 16:9, which is what music videos are anyway).
                using var probe = new Media(SharedLibVlc.Instance, remote ? source : Noctis.Services.NativeFilePath.For(source), remote ? FromType.FromLocation : FromType.FromPath);
                probe.Parse(remote ? MediaParseOptions.ParseNetwork : MediaParseOptions.ParseLocal, timeout: remote ? 6000 : 3000)
                    .GetAwaiter().GetResult();
                int vw = 0, vh = 0;
                foreach (var track in probe.Tracks)
                {
                    if (track.TrackType != TrackType.Video) continue;
                    hasVideo = true;
                    vw = (int)track.Data.Video.Width;
                    vh = (int)track.Data.Video.Height;
                    break;
                }
                var (bw, bh) = FitBuffer(vw, vh, maxSide);
                if (MusicVideoTrace.IsOn)
                    MusicVideoTrace.Write($"{traceName} probed in {Environment.TickCount64 - queuedAt} ms: video={hasVideo} {vw}x{vh} length={probe.Duration} ms gen={generation} current={_generation}");
                session = new Session(this, bw, bh, probe.Duration, remote, source, generation)
                {
                    LogName = logName, TraceName = traceName, StartedAt = queuedAt, ThreadCount = threads, ClipSize = $"{vw}x{vh}", ClipPixels = new PixelSize(vw, vh), StopWhenSlow = stopWhenSlow,
                    MinFrameTicks = maxFps > 0 ? Stopwatch.Frequency / maxFps : 0,
                };
            }
            catch
            {
                // LibVLC unavailable or unreadable clip — leave the artwork backdrop
                Dispatcher.UIThread.Post(() => { if (generation == _generation) HasVideoStream = false; });
                return;
            }

            try
            {
                // A synced music video plays once and follows the song; a backdrop loops.
                var from = remote ? FromType.FromLocation : FromType.FromPath;
                // Where the song is by the time the clip opens: its position when the start was
                // queued, plus the time since (probe), plus a stream's opening lead.
                long startMs = 0;
                if (startSync is { } at && !startPaused)
                    startMs = (long)(at.TotalMilliseconds + (Environment.TickCount64 - queuedAt) * rate) + (remote ? StreamSyncGate.InitialLeadMs : 0);
                else if (startSync is { } held)
                    startMs = (long)held.TotalMilliseconds;
                if (session.LengthMs > 0 && startMs > session.LengthMs - 1000) startMs = 0; // past the clip's end: the sync decides
                // Preload on: the clip opens by path (opening through callbacks on a busy disk was
                // slower to get in step, 12-08) and is read into memory beside it; a start handed
                // the clip in memory (OnPreloaded) reads it from there. The player owns either.
                session.Input = handoff;
                if (handoff == null && preload) session.Preload = PreloadedVideoInput.Start(source, startMs, session.LengthMs);
                using var media = handoff != null
                    ? new Media(SharedLibVlc.Instance, handoff, MediaOptions(synced, remote, threads, startMs, source))
                    : new Media(SharedLibVlc.Instance, remote ? source : Noctis.Services.NativeFilePath.For(source), from, MediaOptions(synced, remote, threads, startMs, source));
                session.StartAt(startMs, playing: !startPaused);
                session.Player.Play(media);
                if (synced) session.SetRate(rate);
                if (startPaused) session.SetPaused(true);
                // A stream URL carries the user's IP: never into the log.
                DebugLogger.Info(DebugLogger.Category.Playback, logName + ".Start",
                    (remote ? "src=<stream>" : $"src={Path.GetFileName(source)}")
                    + $" clip={session.ClipSize} decode={session.Width}x{session.Height}"
                    + (threads > 0 ? $" threads={threads}" : "") + (startPaused ? " (paused)" : ""));
            }
            catch
            {
                session.ShutDown();
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _generation || incoming && (_session == null || _incomingSource != source))
                {
                    if (MusicVideoTrace.IsOn) MusicVideoTrace.Write($"{traceName} started too late (gen {generation} != {_generation}): shut down");
                    session.ShutDown(); // restarted or torn down while starting up
                    return;
                }
                if (incoming)
                {
                    // Plays out of sight until its first frame (PromoteIncoming).
                    _incoming?.ShutDown();
                    _incoming = session;
                }
                else
                {
                    _session = session;
                    HasVideoStream = hasVideo;
                    ClipPixelSize = session.ClipPixels;
                }
                // Held (yielding, paused) since this start was queued: VLC takes the latest.
                session.SetPaused(IsHeld);
                // Line the clip up with the song as it is NOW. The source switches while the
                // track changes, before the song's position resets, so a position captured at
                // start-up could still be the previous song's.
                if (SyncPosition is { } now)
                {
                    if (Rate != rate) session.SetRate(Rate); // speed moved while starting up
                    // The clip opened where the song was; a seek only when the song moved on
                    // meanwhile (a track change: the position captured could be the old song's).
                    var moved = startSync is not { } was || Math.Abs((now - was).TotalMilliseconds) > StreamSyncGate.JumpMs + (Environment.TickCount64 - queuedAt) * rate;
                    session.SyncTo((long)now.TotalMilliseconds, force: moved);
                }
            });
        });
    }

    private void Teardown(bool keepStill = false)
    {
        if (_countedActive)
        {
            _countedActive = false;
            Interlocked.Decrement(ref s_active);
            Register(this, false);
        }
        _generation++;
        _incoming?.ShutDown();
        _incoming = null;
        _incomingSource = null;
        var session = _session;
        _session = null;
        WriteableBitmap? keep = null;
        if (keepStill && _current != null)
        {
            // The frame on screen stays as a still (no longer the player's to dispose).
            if (!ReferenceEquals(_still, _current)) ReleaseStill();
            keep = _still = _current;
        }
        else
        {
            _current = null;
            ReleaseStill();
            ClipPixelSize = default;
            HasFrame = false;
        }
        if (session != null && keep == null && SyncPosition != null && session.LastShown != null && !session.IsDead)
            Offer(session);
        else
            session?.ShutDown(keep);
        InvalidateVisual();
        UpdateOcclusionPoll();
    }

    // ── Handing a music video's player to another placement (12-01) ──
    // "the video reloads when switching from Audio to Video" (Halil): the three placements on the
    // lyrics page are three controls on the same clip, and a switch shut one player down and
    // opened the clip again in the next (a new connection, probe and seek: 0.6 s and more before
    // its first frame, measured 12-01). A synced player let go is now offered for the rest of the
    // switch; the placement that starts on the same clip at the same decode size takes it over,
    // frame and all. One not taken is shut down once the switch is over.

    /// <summary>Tests: off measures the old hard switch in the same harness.</summary>
    internal static bool CrossoverEnabled = true;

    private bool _resizeQueued;
    private Session? _incoming;
    private string? _incomingSource;

    /// <summary>The incoming player's first frame is ready: it takes the place of the one on screen.</summary>
    private void PromoteIncoming(Session session)
    {
        var old = _session;
        _session = session;
        _incoming = null;
        _incomingSource = null;
        HasVideoStream = true;
        ClipPixelSize = session.ClipPixels;
        if (MusicVideoTrace.IsOn) MusicVideoTrace.Write($"{TraceName} crossover done: the new player is on screen");
        // The old player's last frame stays painted until the new one's is (Present below).
        old?.ShutDown(_current);
        if (_current != null && old != null && !ReferenceEquals(_still, _current))
        {
            ReleaseStill();
            _still = _current;
        }
    }

    // Preload: the clip in memory, handed from OnPreloaded to the BeginStart it calls.
    private PreloadedVideoInput? _memoryHandoff;

    /// <summary>
    /// Preload: <paramref name="session"/>'s clip is in memory. While it is the player on screen,
    /// in view and following the song, a player that reads the clip from memory starts beside it
    /// and takes its place with its first picture (the crossover of a quality change); from then on
    /// seeks come from memory. Otherwise the memory stays with the player and goes with it.
    /// </summary>
    private void OnPreloaded(Session session)
    {
        if (!ReferenceEquals(_session, session) || session.IsDead || _incoming != null || SyncPosition == null || IsOutOfView
            || !CrossoverEnabled || session.LastShown == null || Source is not { } source || IsRemoteSource(source)
            || session.Preload is not { LoadedBytes: > 0 })
            return;
        var memory = session.TakePreload();
        if (memory == null) return;
        if (MusicVideoTrace.IsOn) MusicVideoTrace.Write($"{TraceName} preloaded {memory.LoadedBytes / PreloadedVideoInput.ChunkBytes} MB: crossing over to it");
        _memoryHandoff = memory;
        BeginStart(source, remote: false, incoming: true);
    }

    /// <summary>The player on screen reads its clip from memory (tests).</summary>
    internal bool PlaysFromMemoryForTests => _session?.Input != null;

    private static Session? s_offered;

    private static void Offer(Session session)
    {
        s_offered?.ShutDown();
        s_offered = session;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(s_offered, session)) return;
            s_offered = null;
            session.ShutDown();
        }, DispatcherPriority.Background);
    }

    /// <summary>The offered player when it plays <paramref name="source"/> at the size this
    /// control would decode it at; null otherwise.</summary>
    private static Session? TakeOffered(string source, int maxSide, int threads)
    {
        var s = s_offered;
        if (s == null || s.IsDead || !string.Equals(s.Source, source, StringComparison.Ordinal) || s.ThreadCount != threads) return null;
        var (w, h) = FitBuffer(s.ClipPixels.Width, s.ClipPixels.Height, maxSide);
        if (w != s.Width || h != s.Height) return null;
        s_offered = null;
        return s;
    }

    /// <summary>Lets the still go (after the frame that replaced it, or with the clip).</summary>
    private void ReleaseStill()
    {
        var still = _still;
        _still = null;
        if (still == null) return;
        if (ReferenceEquals(_current, still)) _current = null;
        // After the render that stopped drawing it.
        Dispatcher.UIThread.Post(still.Dispose, DispatcherPriority.Background);
    }

    /// <summary>The decoded <paramref name="frame"/> goes on screen: the one UI-thread step of
    /// every frame. Only this control is invalidated (its own bounds repaint, nothing else).</summary>
    private void Present(WriteableBitmap frame)
    {
        if (_still != null && !ReferenceEquals(frame, _still))
        {
            var still = _still;
            _still = null;
            Dispatcher.UIThread.Post(still.Dispose, DispatcherPriority.Background);
        }
        _current = frame;
        _currentDrawn = false;
        HasVideoStream = true;
        HasFrame = true;
        FramesPresented++;
        if (MusicVideoTrace.IsOn && (FramesPresented == 1 || FramesPresented % 50 == 0))
        {
            // What the viewer gets of it: the opacity down the tree (a layer fading in sits at 0).
            double opacity = 1;
            for (Visual? v = this; v != null; v = v.GetVisualParent()) opacity *= v.Opacity;
            MusicVideoTrace.Write($"{TraceName} shown #{FramesPresented} opacity={opacity:0.00} visible={IsEffectivelyVisible}");
        }
        InvalidateVisual();
    }

    /// <summary>Tests: a frame source without LibVLC through the same presentation step.</summary>
    internal void PresentForTests(WriteableBitmap frame) => Present(frame);

    /// <summary>The decoder could not keep up (<see cref="StopWhenSlow"/>): stop, keep the art.</summary>
    private void OnTooSlow(Session session, double fps)
    {
        if (!ReferenceEquals(_session, session) || Source is not { } source) return;
        MarkSlow(source);
        DebugLogger.Warn(DebugLogger.Category.Playback, LogName + ".TooSlow",
            $"decoder {fps:0.#} fps at {session.Width}x{session.Height} (clip {session.ClipSize}): stopped, still image kept for this clip");
        Teardown();
        HasVideoStream = false;
    }

    private sealed class Session
    {
        private volatile VideoBackdrop _owner;
        public readonly MediaPlayer Player;
        private readonly int _stride;
        private readonly int _bufferBytes;
        // VLC writes each picture straight into one of these two pinned arrays (the one not
        // waiting for the UI), and the UI copies it into a bitmap: one copy per frame. Before
        // 12-01 VLC wrote into one native buffer that was copied to a managed array on VLC's
        // thread and again into the bitmap (an 8 MB copy more per 1080p frame).
        private readonly byte[][] _frames = new byte[2][];
        private readonly IntPtr[] _frameAddress = new IntPtr[2];
        private int _waitingFrame = -1; // the array the UI has yet to copy, or -1
        // Frames rotate through these. A bitmap that is on screen is never written again
        // while the compositor can still draw it: the render thread repaints parts of the
        // page on its own (the animating lyrics), and a frame written in place showed up
        // in those parts one step before the rest of the page: a visible seam.
        private readonly WriteableBitmap[] _bitmaps = new WriteableBitmap[3];
        private int _nextBitmap;
        private volatile bool _framePending;
        private volatile bool _dead;
        private volatile bool _paused;
        private long _lengthMs;
        public long LengthMs => Interlocked.Read(ref _lengthMs);

        // Where the clip really is (LibVLC's clock is coarse), sampled per shown frame; and
        // the speed the clip plays at now: the song's, or nudged to take in a small drift.
        private readonly DecoderClock _clock = new();
        private int _clockSampling;
        private long _lastClockSample;
        private double _appliedRate = 1;
        private long _seekTarget = long.MinValue;

        /// <summary>The frame this player put on screen last (UI thread), or null.</summary>
        public WriteableBitmap? LastShown { get; private set; }

        public string? Source => _source;
        public int ThreadCount { get; init; }

        /// <summary>The clip in memory this player reads (after <see cref="OnPreloaded"/>), let go
        /// after the player in <see cref="ShutDown"/>.</summary>
        public PreloadedVideoInput? Input { get; set; }

        /// <summary>The clip being read into memory beside this player (it plays by path), let go
        /// with it unless handed to the player that takes its place.</summary>
        public PreloadedVideoInput? Preload
        {
            get => Volatile.Read(ref _preload);
            set => Volatile.Write(ref _preload, value);
        }
        private PreloadedVideoInput? _preload;

        /// <summary>Takes the clip in memory away from this player (UI thread), or null.</summary>
        public PreloadedVideoInput? TakePreload() => Interlocked.Exchange(ref _preload, null);

        /// <summary>Starts reading into memory and tells the owner (UI thread) once it is in.</summary>
        private void BeginPreload()
        {
            if (Preload is not { } preload || Interlocked.Exchange(ref _preloadBegun, 1) != 0) return;
            preload.BeginLoading();
            preload.Loading.ContinueWith(_ => Dispatcher.UIThread.Post(() => { if (!_dead) _owner.OnPreloaded(this); }),
                System.Threading.Tasks.TaskScheduler.Default);
        }
        private int _preloadBegun;

        /// <summary>Longest a clip that shows pictures waits to be in step before Preload reads it anyway.</summary>
        internal const int PreloadWaitMs = 5000;
        private long _firstShownAt; // Environment.TickCount64 of the first picture, 0 before
        private int _observedSinceSeek; // 1 once the decoder's clock moved on from the last seek's target
        private long _lastSeekAt;       // Environment.TickCount64 of the start or the last seek
        /// <summary>Preload waits this long after the start or a seek (its corrections read the disk).</summary>
        internal const int PreloadQuietMs = 2000;

        /// <summary>Another placement takes this player over (UI thread): frames, failures and the
        /// slow check go to <paramref name="owner"/> from now on.</summary>
        public void Rebind(VideoBackdrop owner, int generation)
        {
            _ownerGeneration = generation;
            _owner = owner;
        }

        /// <summary>Called once before Play: the clip opens at <paramref name="ms"/>.</summary>
        public void StartAt(long ms, bool playing)
        {
            var now = Environment.TickCount64;
            _clock.Reset(ms, now);
            _clock.SetPlaying(playing, now);
            Interlocked.Exchange(ref _seekTarget, ms);
            Interlocked.Exchange(ref _lastSeekAt, now);
        }

        public readonly int Width, Height;
        public string LogName { get; init; } = "Backdrop";
        public string TraceName { get; init; } = "Backdrop";
        /// <summary>When the start was queued (Environment.TickCount64), for the trace's first-frame time.</summary>
        public long StartedAt { get; init; }
        public string ClipSize { get; init; } = "?";
        public PixelSize ClipPixels { get; init; }
        public bool StopWhenSlow { get; init; }
        /// <summary>Shortest gap between two frames handed to the UI (Stopwatch ticks, 0 = none).</summary>
        public long MinFrameTicks { get; init; }

        // Stats for the Stop log line and the slow check. Decoder side on VLC's thread, the
        // presented side on the UI thread; play time counts only while not paused.
        private long _decoded, _presented, _uiTicks, _lastHanded;
        private long _playTicks, _playSince;
        private SlowMeter _slow;
        private int _slowReset;
        private volatile bool _handedAny;
        /// <summary>Until when (Environment.TickCount64) pictures still go on screen while paused:
        /// a seek's new picture. A window rather than a count of two (12-08): a pause and a seek at
        /// once (the queue's end, Stop) let the pictures LibVLC showed before the pause took effect
        /// use up the two, and the picture at the new position was dropped.</summary>
        private long _pausedShowUntil;
        internal const int PausedShowWindowMs = 1500;
        private void AllowPausedShow() => Interlocked.Exchange(ref _pausedShowUntil, Environment.TickCount64 + PausedShowWindowMs);

        // Delegates must stay alive for the player's lifetime (VLC keeps raw pointers).
        private readonly MediaPlayer.LibVLCVideoLockCb _lockCb;
        private readonly MediaPlayer.LibVLCVideoDisplayCb _displayCb;

        public Session(VideoBackdrop owner, int width, int height, long lengthMs, bool remote = false, string? source = null, int generation = 0)
        {
            _owner = owner;
            _lengthMs = lengthMs;
            _source = source;
            _ownerGeneration = generation;
            Width = width;
            Height = height;
            _playSince = Stopwatch.GetTimestamp();
            _stride = width * 4;
            _bufferBytes = _stride * height;
            for (var i = 0; i < _frames.Length; i++)
            {
                _frames[i] = GC.AllocateUninitializedArray<byte>(_bufferBytes, pinned: true);
                _frameAddress[i] = Marshal.UnsafeAddrOfPinnedArrayElement(_frames[i], 0);
            }
            for (var i = 0; i < _bitmaps.Length; i++)
                _bitmaps[i] = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Opaque);
            _lockCb = OnLock;
            _displayCb = OnDisplay;
            Player = new MediaPlayer(SharedLibVlc.Instance) { EnableHardwareDecoding = HardwareDecodingForTests, Mute = true };
            Player.SetVideoFormat("RV32", (uint)width, (uint)height, (uint)_stride);
            Player.SetVideoCallbacks(_lockCb, null, _displayCb);
            if (remote)
            {
                _gate = new StreamSyncGate();
                _capTimer = new Timer(_ => { if (!_dead && _gate.OnCapElapsed()) KickRemoteSync(); });
                // VLC's event thread: no player calls in here, only flags and a post.
                Player.EncounteredError += OnPlayerError;
                Player.EndReached += OnPlayerEndReached;
                // Cache progress while it starts or re-buffers: slow, not stalled (StreamSyncGate).
                Player.Buffering += OnPlayerBuffering;
            }
            Interlocked.Increment(ref s_liveSessions); // ShutDown takes it off once disposed
        }

        public void SetPaused(bool paused)
        {
            if (_dead) return;
            var wasPaused = _paused;
            _paused = paused;
            if (wasPaused && !paused) _gate?.Resumed();
            if (wasPaused != paused)
            {
                var now = Stopwatch.GetTimestamp();
                if (paused) Interlocked.Add(ref _playTicks, now - Interlocked.Exchange(ref _playSince, 0));
                else Interlocked.Exchange(ref _playSince, now);
                Interlocked.Exchange(ref _slowReset, 1); // the slow check starts over
            }
            if (MusicVideoTrace.IsOn && wasPaused != paused) MusicVideoTrace.Write($"{TraceName} paused={paused}");
            if (paused && !wasPaused) _drift.Reset(); // a drift window covers play only
            _clock.SetPlaying(!paused, Environment.TickCount64);
            if (!paused) Interlocked.Exchange(ref _pausedSeekTarget, long.MinValue);
            var pausing = paused && !wasPaused;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (SetPauseDelayForTests > 0) Thread.Sleep(SetPauseDelayForTests);
                    if (_dead) return; // shut down meanwhile: the player may be disposed (a native call would crash)
                    Player.SetPause(paused);
                    // A seek made for the paused song before this pause reached the player (both
                    // queued on other threads at once): the clip played on from it until now, or the
                    // pause landed while it decoded and its picture never showed (12-13: the old
                    // picture, about 1 in 38 runs). Once more now, behind the pause, and once more a
                    // moment later with the pause in effect, which shows its picture (SeekAgainWhilePaused).
                    if (pausing && !_dead && _paused && Interlocked.Read(ref _pausedSeekTarget) is var target
                        && target != long.MinValue && target == Interlocked.Read(ref _seekTarget))
                    {
                        AllowPausedShow();
                        Player.Time = target;
                        SeekAgainWhilePaused(target);
                    }
                }
                catch { }
            });
        }

        /// <summary>The last seek a local clip's sync made while paused (its target), or long.MinValue.</summary>
        private long _pausedSeekTarget = long.MinValue;

        /// <summary>Plays the clip at <paramref name="rate"/> (clamped to VLC's sane range).</summary>
        public void SetRate(double rate)
        {
            if (_dead || double.IsNaN(rate) || rate <= 0) return;
            var r = (float)Math.Clamp(rate, 0.25, 4.0);
            _rate = r;
            ApplyRate(r); // the song's speed; a nudge in progress starts over from it
        }

        /// <summary>Plays the clip at <paramref name="rate"/> (the song's, or a nudge of it).</summary>
        private void ApplyRate(double rate)
        {
            if (Math.Abs(rate - _appliedRate) < 0.004) return;
            _appliedRate = rate;
            _clock.SetRate(rate, Environment.TickCount64);
            var r = (float)rate;
            ThreadPool.QueueUserWorkItem(_ => { try { Player.SetRate(r); } catch { } });
        }

        private int _syncInFlight;

        // 12-16: how far the clip is from the song, summed up in the log every 30 s of play.
        private readonly MusicVideoDriftLog _drift = new();

        private void NoteDrift(long driftMs, bool corrected)
        {
            if (_drift.Add(driftMs, corrected, _appliedRate, Environment.TickCount64) is { } line)
                DebugLogger.Info(DebugLogger.Category.Playback, "MusicVideo.Drift", TraceName + " " + line);
        }

        // A stream (11-25 follow-ups): seeks and failure checks go through the gate, see
        // StreamSyncGate. Null for a local clip, which keeps the plain path below.
        private readonly string? _source;
        private volatile int _ownerGeneration;
        private readonly StreamSyncGate? _gate;
        private readonly Timer? _capTimer;
        private volatile float _rate = 1f;
        private int _failed;

        /// <summary>
        /// Keeps the clip within <see cref="SyncToleranceMs"/> of the song. Reading and
        /// setting the native time happens off the UI thread; at most one check runs at a
        /// time so a busy position stream cannot queue seeks. An ended clip is restarted
        /// (see <see cref="PlanSync"/>).
        /// </summary>
        public void SyncTo(long targetMs, bool force = false)
        {
            if (_dead) return;
            if (_gate != null)
            {
                _gate.Want(targetMs, force, !_paused, _rate);
                if (!_paused && !_gate.IsSeeking && _gate.IsStalled(targetMs, Interlocked.Read(ref _lengthMs)))
                    Fail("stalled");
                KickRemoteSync();
                return;
            }
            // The latest request waits for the check in flight (12-08: one that came meanwhile was
            // dropped; paused, no later position followed and the clip kept the old picture).
            lock (_pendingLock)
            {
                _pendingTarget = targetMs;
                _pendingForce |= force;
                _pendingSync = true;
            }
            KickLocalSync();
        }

        private readonly object _pendingLock = new();
        private bool _pendingSync, _pendingForce;
        private long _pendingTarget;

        private bool TakePendingSync(out long targetMs, out bool force)
        {
            lock (_pendingLock)
            {
                targetMs = _pendingTarget;
                force = _pendingForce;
                var any = _pendingSync;
                _pendingSync = _pendingForce = false;
                return any;
            }
        }

        /// <summary>A local clip's sync: one check at a time; one that finds a newer request run
        /// meanwhile runs it too.</summary>
        private void KickLocalSync()
        {
            if (_dead) return;
            if (Interlocked.CompareExchange(ref _syncInFlight, 1, 0) != 0) return;
            if (!TakePendingSync(out var targetMs, out var force))
            {
                Interlocked.Exchange(ref _syncInFlight, 0);
                return;
            }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (SyncCheckDelayForTests > 0) Thread.Sleep(SyncCheckDelayForTests);
                    var length = Player.Length;
                    if (length > 0) _lengthMs = length; // 0 once ended — keep the last known
                    var video = VideoTime();
                    var plan = PlanSync(Player.State == VLCState.Ended, video, targetMs, _lengthMs, SyncToleranceMs, force);
                    if (!force && !_paused) NoteDrift(targetMs - video, plan != SyncAction.None);
                    if (plan != SyncAction.None) Interlocked.Increment(ref SyncSeeksForTests);
                    if (plan != SyncAction.None && MusicVideoTrace.IsOn)
                        MusicVideoTrace.Write($"{TraceName} seek {plan} to={targetMs} video={video} vlc={Player.Time} force={force}");
                    switch (plan)
                    {
                        case SyncAction.Seek:
                            AllowPausedShow();
                            // Marked before the seek: a pause queued meanwhile seeks again after it.
                            if (_paused) Interlocked.Exchange(ref _pausedSeekTarget, targetMs);
                            SeekTo(targetMs);
                            if (_paused) SeekAgainWhilePaused(targetMs);
                            break;
                        case SyncAction.Restart:
                            AllowPausedShow();
                            Player.Stop();
                            Player.Play();
                            SeekTo(targetMs);
                            if (_paused) Player.SetPause(true);
                            break;
                        default:
                            Nudge(targetMs - video);
                            break;
                    }
                }
                catch { }
                finally { Interlocked.Exchange(ref _syncInFlight, 0); }
                bool waiting;
                lock (_pendingLock) waiting = _pendingSync;
                if (waiting) KickLocalSync(); // a request that came while this check ran
            });
        }

        /// <summary>A stream's sync: the latest request only, one seek in flight at a time; the
        /// landing (first frame at the target) or the safety cap runs whatever came meanwhile.</summary>
        private void KickRemoteSync()
        {
            var gate = _gate;
            if (_dead || gate == null || !gate.HasWork) return;
            if (Interlocked.CompareExchange(ref _syncInFlight, 1, 0) != 0) return;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    while (!_dead && gate.TryTake(out var target, out var jumped))
                    {
                        var length = Player.Length;
                        if (length > 0) _lengthMs = length;
                        var video = VideoTime();
                        var (action, to) = gate.Plan(target, jumped, Player.State == VLCState.Ended, video,
                            _lengthMs, !_paused, _rate);
                        if (!jumped && !_paused && !gate.IsAwaitingFrame) NoteDrift(target - video, action != SyncAction.None);
                        if (action == SyncAction.None)
                        {
                            Nudge(target - video);
                            continue;
                        }
                        gate.SeekIssued(to);
                        Interlocked.Increment(ref SyncSeeksForTests);
                        if (MusicVideoTrace.IsOn)
                            MusicVideoTrace.Write($"{TraceName} seek {action} to={to} target={target} video={video} vlc={Player.Time} jumped={jumped} lead={gate.LeadMs}");
                        AllowPausedShow();
                        _capTimer?.Change(StreamSyncGate.SeekCapMs + 50, Timeout.Infinite);
                        if (action == SyncAction.Restart)
                        {
                            Player.Stop();
                            Player.Play();
                        }
                        SeekTo(to);
                        if (action == SyncAction.Restart && _paused) Player.SetPause(true);
                    }
                }
                catch { }
                finally { Interlocked.Exchange(ref _syncInFlight, 0); }
                KickRemoteSync(); // a request that arrived while this one finished
            });
        }

        /// <summary>Where the clip is now: the sampled clock, or LibVLC's own before the first sample.</summary>
        private long VideoTime()
        {
            var est = _clock.Estimate(Environment.TickCount64);
            return est >= 0 ? est : Player.Time;
        }

        /// <summary>Seeks the decoder (the sync's thread): the clock starts there, at the song's speed.</summary>
        private void SeekTo(long ms)
        {
            Interlocked.Exchange(ref _seekTarget, ms);
            Volatile.Write(ref _observedSinceSeek, 0);
            Interlocked.Exchange(ref _lastSeekAt, Environment.TickCount64);
            _clock.Reset(ms, Environment.TickCount64);
            Player.Time = ms;
            ApplyRate(_rate);
        }

        /// <summary>
        /// A seek while paused, once more a moment later. LibVLC's pause (queued by SetPaused on
        /// another thread) arriving while the seek decoded left the new picture undisplayed (12-08:
        /// the queue's end pauses and goes back to 0 at once; 2 of 4 runs with a 40 ms gap); a seek
        /// with the pause in effect shows its picture.
        /// </summary>
        private void SeekAgainWhilePaused(long targetMs)
        {
            System.Threading.Tasks.Task.Delay(PausedReseekMs).ContinueWith(_ =>
            {
                if (_dead || !_paused || Interlocked.Read(ref _seekTarget) != targetMs) return;
                if (Interlocked.CompareExchange(ref _syncInFlight, 1, 0) != 0) return; // a newer check runs
                try
                {
                    AllowPausedShow();
                    Player.Time = targetMs;
                }
                catch { }
                finally { Interlocked.Exchange(ref _syncInFlight, 0); }
                bool waiting;
                lock (_pendingLock) waiting = _pendingSync;
                if (waiting) KickLocalSync(); // a request that came meanwhile
            }, System.Threading.Tasks.TaskScheduler.Default);
        }

        internal const int PausedReseekMs = 400;

        /// <summary>A drift under the seek tolerance (song minus clip): taken in by the speed.</summary>
        private void Nudge(long driftMs)
        {
            if (_paused) return;
            // In step with the song, by a reading of the decoder since the last seek (right after
            // one the clock only knows the target): the clip's memory may be read now (Preload).
            if (Math.Abs(driftMs) <= DecoderClock.NudgeStopMs && Volatile.Read(ref _observedSinceSeek) != 0
                && Environment.TickCount64 - Interlocked.Read(ref _lastSeekAt) >= PreloadQuietMs)
                BeginPreload();
            var rate = DecoderClock.NudgeRate(driftMs, _rate, _appliedRate);
            if (MusicVideoTrace.IsOn && Math.Abs(rate - _appliedRate) >= 0.004)
                MusicVideoTrace.Write($"{TraceName} nudge drift={driftMs} rate={rate:0.000}");
            ApplyRate(rate);
        }

        /// <summary>A frame showed: read LibVLC's clock off VLC's thread (at most every 30 ms) for
        /// <see cref="DecoderClock"/>, and let the gate decide whether a seek landed: right after
        /// a seek LibVLC reports the requested time, so only a reading that moved on counts.</summary>
        private void SampleClock()
        {
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastClockSample) < 30) return;
            if (Interlocked.CompareExchange(ref _clockSampling, 1, 0) != 0) return;
            Interlocked.Exchange(ref _lastClockSample, now);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (_dead) return;
                    var time = Player.Time;
                    _clock.Observe(time, Environment.TickCount64);
                    if (time != Interlocked.Read(ref _seekTarget)) Volatile.Write(ref _observedSinceSeek, 1);
                    if (_gate is not { IsSeeking: true } gate || time == Interlocked.Read(ref _seekTarget)) return;
                    var waiting = gate.OnFrame(time);
                    if (MusicVideoTrace.IsOn && !gate.IsSeeking)
                        MusicVideoTrace.Write($"{TraceName} landed video={time} lead={gate.LeadMs}");
                    if (waiting) KickRemoteSync();
                }
                catch { }
                finally { Interlocked.Exchange(ref _clockSampling, 0); }
            });
        }

        private int _traceBufferStep = -1;

        private void OnPlayerError(object? sender, EventArgs e) => Fail("error");

        private void OnPlayerBuffering(object? sender, MediaPlayerBufferingEventArgs e)
        {
            if (_dead) return;
            _gate?.NoteBuffering(e.Cache);
            if (MusicVideoTrace.IsOn && (e.Cache >= 100 || (int)(e.Cache / 25) != Interlocked.Exchange(ref _traceBufferStep, (int)(e.Cache / 25))))
                MusicVideoTrace.Write($"{TraceName} buffering {e.Cache:0}%");
        }

        private void OnPlayerEndReached(object? sender, EventArgs e)
        {
            if (_gate != null && StreamSyncGate.IsPrematureEnd(_gate.LastTargetMs, Interlocked.Read(ref _lengthMs)))
                Fail("ended early");
        }

        /// <summary>Tells the owner, once, that this stream broke (it re-resolves the URL).</summary>
        private void Fail(string reason)
        {
            if (_dead || _gate == null || Interlocked.Exchange(ref _failed, 1) != 0) return;
            DebugLogger.Warn(DebugLogger.Category.Playback, "Backdrop.StreamFailed",
                _gate.IsAwaitingFrame ? reason + " (no first frame)" : reason);
            if (MusicVideoTrace.IsOn) MusicVideoTrace.Write($"{TraceName} FAILED {reason} awaitingFrame={_gate.IsAwaitingFrame} lastTarget={_gate.LastTargetMs}");
            Dispatcher.UIThread.Post(() =>
            {
                if (_dead || _owner._generation != _ownerGeneration) return;
                var command = _owner.StreamFailedCommand;
                if (command?.CanExecute(_source) == true) command.Execute(_source);
            });
        }

        private IntPtr OnLock(IntPtr opaque, IntPtr planes)
        {
            // The array the UI is not copying from; its index is the picture's id in OnDisplay.
            var index = Volatile.Read(ref _waitingFrame) == 0 ? 1 : 0;
            Marshal.WriteIntPtr(planes, _frameAddress[index]);
            return (IntPtr)index;
        }

        private void OnDisplay(IntPtr opaque, IntPtr picture)
        {
            if (_dead) return;
            _gate?.NoteFrame();
            SampleClock();
            // Preload: reading into memory waits until the clip is in step (Nudge) or has shown
            // pictures for PreloadWaitMs: started with the clip, it raced the opening reads and the
            // first corrections on a busy disk (12-08: in step after 1.7-3.3 s, against 0.2-1.8 s).
            if (Preload != null)
            {
                var now0 = Environment.TickCount64;
                if (Interlocked.CompareExchange(ref _firstShownAt, now0, 0) != 0 && now0 - Interlocked.Read(ref _firstShownAt) >= PreloadWaitMs)
                    BeginPreload();
            }
            // Paused, VLC keeps re-displaying the same picture (~12.5 a second, measured): each
            // one was copied twice and repainted the page (and, under the Settings sheet, made
            // its blur retake the whole app). Only the first picture and a seek's land on screen
            // (those within PausedShowWindowMs of the seek).
            if (_paused && _handedAny && Environment.TickCount64 > Interlocked.Read(ref _pausedShowUntil))
                return;
            var now = Stopwatch.GetTimestamp();
            _decoded++;
            if (StopWhenSlow && !_paused) CheckSlow(now);
            if (_framePending) return;
            if (MinFrameTicks > 0 && now - _lastHanded < MinFrameTicks) return; // over MaxFps
            _lastHanded = now;
            _handedAny = true;
            _framePending = true;
            // This picture's array waits for the UI; VLC's next picture goes into the other.
            var frame = (int)picture is 0 or 1 ? (int)picture : 0;
            Volatile.Write(ref _waitingFrame, frame);
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    if (_dead) return;
                    if (ReferenceEquals(_owner._incoming, this)) _owner.PromoteIncoming(this);
                    else if (_owner._session != this) return;
                    // The frame before this one has not been painted yet: keep it and drop
                    // this one, so the bitmaps already on screen stay untouched.
                    if (_owner._current != null && !_owner._currentDrawn) return;
                    var started = Stopwatch.GetTimestamp();
                    var bitmap = _bitmaps[_nextBitmap];
                    _nextBitmap = (_nextBitmap + 1) % _bitmaps.Length;
                    using (var fb = bitmap.Lock())
                        Marshal.Copy(_frames[frame], 0, fb.Address, _bufferBytes);
                    _owner.Present(bitmap); // first real frame reveals the clip
                    LastShown = bitmap;
                    _presented++;
                    if (MusicVideoTrace.IsOn)
                        MusicVideoTrace.Write(_presented == 1
                            ? $"{TraceName} FIRST frame {Environment.TickCount64 - StartedAt} ms after start"
                            : $"{TraceName} F {_presented}");
                    _uiTicks += Stopwatch.GetTimestamp() - started;
                }
                finally
                {
                    Volatile.Write(ref _waitingFrame, -1);
                    _framePending = false;
                }
            }, DispatcherPriority.Render);
        }

        /// <summary>VLC's thread, per decoded frame while playing (see <see cref="SlowStep"/>).</summary>
        private void CheckSlow(long now)
        {
            if (Interlocked.Exchange(ref _slowReset, 0) == 1) _slow = default;
            if (SlowStep(ref _slow, now, Stopwatch.Frequency) is not { } fps) return;
            Dispatcher.UIThread.Post(() => { if (!_dead) _owner.OnTooSlow(this, fps); });
        }

        /// <summary>The Stop log line: how long it played and at what rates.</summary>
        private string Stats()
        {
            var play = Interlocked.Read(ref _playTicks);
            var since = Interlocked.Read(ref _playSince);
            if (since != 0) play += Stopwatch.GetTimestamp() - since;
            var seconds = play / (double)Stopwatch.Frequency;
            var shown = Interlocked.Read(ref _presented);
            var ui = shown > 0 ? Interlocked.Read(ref _uiTicks) * 1000.0 / Stopwatch.Frequency / shown : 0;
            var preloaded = (Input ?? Preload) is { } input ? $", {(Input != null ? "from memory" : "preloading")} {input.LoadedBytes / (double)PreloadedVideoInput.ChunkBytes:0} MB" : "";
            return seconds > 0.05
                ? $"decode={Width}x{Height} played {seconds:0.#} s: decoder {Interlocked.Read(ref _decoded) / seconds:0.#} fps, shown {shown / seconds:0.#} fps, UI {ui:0.00} ms/frame{preloaded}"
                : $"decode={Width}x{Height} never played{preloaded}";
        }

        public bool IsDead => _dead;

        public void ShutDown(WriteableBitmap? keep = null)
        {
            if (_dead) return;
            _dead = true;
            DebugLogger.Info(DebugLogger.Category.Playback, LogName + ".Stop", Stats());
            if (MusicVideoTrace.IsOn) MusicVideoTrace.Write($"{TraceName} stop {Stats()} decoded={Interlocked.Read(ref _decoded)}");
            try { _capTimer?.Dispose(); } catch { }
            ThreadPool.QueueUserWorkItem(_ =>
            {
                if (_gate != null)
                {
                    try { Player.EncounteredError -= OnPlayerError; } catch { }
                    try { Player.EndReached -= OnPlayerEndReached; } catch { }
                    try { Player.Buffering -= OnPlayerBuffering; } catch { }
                }
                try { Player.Stop(); } catch { }
#pragma warning disable CS8625
                try { Player.SetVideoCallbacks(null, null, null); } catch { }
#pragma warning restore CS8625
                try { Player.Dispose(); } catch { }
                // LibVLC is done with the clip: its memory goes now (Preload).
                try { Input?.Dispose(); } catch { }
                try { TakePreload()?.Dispose(); } catch { }
                Interlocked.Decrement(ref s_liveSessions);
                Dispatcher.UIThread.Post(() =>
                {
                    foreach (var b in _bitmaps)
                        if (!ReferenceEquals(b, keep)) b.Dispose();
                });
            });
        }
    }
}
