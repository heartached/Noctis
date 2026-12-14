using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Threading;

namespace Noctis.Services;

/// <summary>
/// Gives back what Skia's GPU resource cache no longer uses (GitHub #286, #270). The cache keeps
/// every texture and layer a page drew until its cap (128 MB, Program.cs) is reached, long after
/// the page is gone, and the graphics driver holds process memory for them. Measured 12-14 on the
/// owner's PC, 60-song library: opening Settings took the cache from 24 MB / 34 resources to
/// 67 MB / 119 and they stayed for the rest of the session; purging the unlocked ones brought it
/// back to 24 MB (GPU memory 102 -> 87 MB), and freeing the cached atlases as well gave back
/// another 28 MB of private memory (301 -> 273 MB; GPU 76 MB).
/// The context lives on the render thread, so a 1x1 marker in the window's root draws a custom
/// operation that runs the purge there. Every <see cref="Period"/> it drops resources unused for
/// <see cref="UnusedFor"/> (something scrolled back into view after that is uploaded again, as on
/// its first draw); <see cref="PurgeAll"/> also frees the atlases (the next frame rebuilds what
/// it needs), for moments nobody can see a frame take a few milliseconds longer. Software
/// rendering has no such cache: nothing happens there.
/// </summary>
internal sealed class GpuCacheTrim : Control
{
    /// <summary>How often unused resources are dropped.</summary>
    internal static TimeSpan Period = TimeSpan.FromSeconds(30);

    /// <summary>How long a resource must have gone unused to be dropped by the periodic purge.</summary>
    internal static TimeSpan UnusedFor = TimeSpan.FromSeconds(60);

    private const int None = 0, Unused = 1, All = 2;

    private static GpuCacheTrim? _current;
    private int _pending;
    private long _stamp;
    private DispatcherTimer? _timer;
    private DispatcherTimer? _later;

    /// <summary>How long after an idle trim's collection everything unused is freed.</summary>
    internal static TimeSpan AfterCollection = TimeSpan.FromSeconds(3);

    /// <summary>Purges asked for so far (tests).</summary>
    internal int Requests { get; private set; }

    /// <summary>Purges the render thread ran (0 under software rendering).</summary>
    internal static long Purges => Interlocked.Read(ref _purges);
    private static long _purges;

    /// <summary>Adds the marker to the window's root panel and starts the periodic purge. Null when
    /// the window's content is not a panel.</summary>
    public static GpuCacheTrim? Install(Window window)
    {
        if (window.Content is not Panel root) return null;
        var trim = new GpuCacheTrim
        {
            Width = 1, Height = 1, IsHitTestVisible = false,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
        };
        root.Children.Add(trim);
        trim._timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = Period };
        trim._timer.Tick += (_, _) => trim.Request(Unused);
        trim._timer.Start();
        // After an idle trim's collection: the composition resources of views it collected are
        // released a moment later (finalizers, then the render thread), so the purge follows it.
        Action collected = () => Dispatcher.UIThread.Post(() => trim.PurgeAllIn(AfterCollection));
        MemoryTrim.Collected += collected;
        window.Closed += (_, _) =>
        {
            trim._timer?.Stop();
            trim._later?.Stop();
            MemoryTrim.Collected -= collected;
            if (ReferenceEquals(_current, trim)) _current = null;
        };
        _current = trim;
        return trim;
    }

    /// <summary>Frees everything the cache does not need for the frame in flight, atlases included
    /// (UI thread). For a moment a slightly longer frame cannot be seen. It also runs by itself a
    /// moment after each idle trim's collection (start-up, a scan's end, the Settings view let go,
    /// the window in the background), when what the collection dropped has left the cache's hands:
    /// asked the instant the Settings view was let go it came too early (measured 12-14: a second
    /// purge afterwards still freed 22 MB). Nothing happens before <see cref="Install"/>.</summary>
    public static void PurgeAll() => _current?.Request(All);

    private void PurgeAllIn(TimeSpan delay)
    {
        if (!ReferenceEquals(_current, this)) return;
        _later ??= CreateLater();
        _later.Stop();
        _later.Interval = delay;
        _later.Start();
    }

    private DispatcherTimer CreateLater()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background);
        timer.Tick += (_, _) => { timer.Stop(); Request(All); };
        return timer;
    }

    private void Request(int level)
    {
        // The stronger request wins when two are pending.
        int seen;
        do { seen = Volatile.Read(ref _pending); }
        while (seen < level && Interlocked.CompareExchange(ref _pending, level, seen) != seen);
        Requests++;
        _stamp++;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context) =>
        context.Custom(new Op(this, new Rect(Bounds.Size), _stamp));

    private sealed class Op(GpuCacheTrim owner, Rect bounds, long stamp) : ICustomDrawOperation
    {
        public Rect Bounds { get; } = bounds;
        public bool HitTest(Point p) => false;
        public bool Equals(ICustomDrawOperation? other) => other is Op o && o._stamp == _stamp;
        private readonly long _stamp = stamp;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            if (Volatile.Read(ref owner._pending) == None) return;
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            using var lease = feature.Lease();
            if (lease.GrContext is not { } gr) return;   // software rendering: no GPU cache
            var level = Interlocked.Exchange(ref owner._pending, None);
            if (level == All) gr.PurgeResources();
            else if (level == Unused) gr.PurgeUnusedResources((long)UnusedFor.TotalMilliseconds);
            else return;
            Interlocked.Increment(ref _purges);
        }
    }
}
