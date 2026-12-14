using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;

namespace Noctis.Services;

/// <summary>
/// Diagnostic, installed only with NOCTIS_DRIVE: reads what Skia's GPU resource cache holds
/// (the cache <c>SkiaOptions.MaxGpuResourceSizeBytes</c> caps) from the render thread, where the
/// context lives. A 1x1 marker in the window's root draws a custom operation; each time it is
/// asked to draw it stores the cache's count, bytes and limit, and runs a purge when one was
/// requested. <c>gpu</c> / <c>gpupurge</c> in <see cref="MemoryProbeDriver"/> report the figures.
/// </summary>
internal sealed class GpuCacheProbe : Control
{
    private static long _bytes = -1, _limit = -1, _reads;
    private static int _count = -1;
    private static int _purge;   // 0 none, 1 unlocked resources, 2 everything

    public static GpuCacheProbe? Install(Window window)
    {
        if (window.Content is not Panel root) return null;
        var probe = new GpuCacheProbe { Width = 1, Height = 1, IsHitTestVisible = false,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top };
        root.Children.Add(probe);
        return probe;
    }

    /// <summary>Asks for a fresh read (and a purge, if <paramref name="purge"/> is 1 or 2) on the next frame.</summary>
    public void Request(int purge = 0)
    {
        if (purge != 0) Volatile.Write(ref _purge, purge);
        InvalidateVisual();
    }

    public static string Describe() => string.Create(CultureInfo.InvariantCulture,
        $"gpuCacheMB={Volatile.Read(ref _bytes) / 1048576.0:F1} gpuCacheCount={Volatile.Read(ref _count)} " +
        $"gpuCacheLimitMB={Volatile.Read(ref _limit) / 1048576.0:F0} reads={Volatile.Read(ref _reads)}");

    public override void Render(DrawingContext context) =>
        context.Custom(new Op(new Rect(Bounds.Size), Volatile.Read(ref _reads)));

    private sealed class Op(Rect bounds, long stamp) : ICustomDrawOperation
    {
        public Rect Bounds { get; } = bounds;
        public bool HitTest(Point p) => false;
        // Never equal: every invalidate must reach Render.
        public bool Equals(ICustomDrawOperation? other) => other is Op o && o._stamp == _stamp && false;
        private readonly long _stamp = stamp;
        public void Dispose() { }

        public void Render(ImmediateDrawingContext context)
        {
            if (context.TryGetFeature<ISkiaSharpApiLeaseFeature>() is not { } feature) return;
            using var lease = feature.Lease();
            if (lease.GrContext is not { } gr) return;   // software rendering: no GPU cache
            var purge = Interlocked.Exchange(ref _purge, 0);
            if (purge == 1) gr.PurgeUnlockedResources(false);
            else if (purge == 2) gr.PurgeResources();
            gr.GetResourceCacheUsage(out var count, out var bytes);
            Volatile.Write(ref _count, count);
            Volatile.Write(ref _bytes, bytes);
            Volatile.Write(ref _limit, gr.GetResourceCacheLimit());
            Interlocked.Increment(ref _reads);
        }
    }
}
