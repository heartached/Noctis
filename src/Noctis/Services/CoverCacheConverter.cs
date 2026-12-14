using System.Collections.Concurrent;
using Noctis.Helpers;

namespace Noctis.Services;

/// <summary>
/// Re-encodes, in the background, the covers a scan or a cover rebuild stored as they came
/// (<see cref="PersistenceService.CoverCacheDeferral"/>): the same JPEG the pass would have written
/// (<see cref="CoverCacheJpeg.ConvertFile"/>), written over the stored file in one rename once it
/// is ready. Lowest-priority threads in Windows' background mode, as many at once as the encode
/// budget lets run (<see cref="CoverCacheJpeg.EncodeBudget"/>); they end when nothing is left.
/// A cover rewritten meanwhile is left to whoever wrote it. Covers still waiting when the app
/// closes are converted by <see cref="CoverCacheMigration"/> at the next start.
/// </summary>
internal static class CoverCacheConverter
{
    private static readonly ConcurrentQueue<(string Path, long Length, long Ticks)> Queue = new();
    private static readonly ConcurrentDictionary<string, byte> Reopened = new(StringComparer.OrdinalIgnoreCase);
    private static int _pending;
    private static int _workers;

    /// <summary>Most worker threads: three 3000 px re-encodes fit the encode budget's ceiling.</summary>
    internal const int MaxWorkers = 3;

    /// <summary>Covers queued or being converted (tests).</summary>
    internal static int Pending => Volatile.Read(ref _pending);

    /// <summary>Queues the cover stored as it came at <paramref name="path"/>.</summary>
    public static void Enqueue(string path)
    {
        long length, ticks;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < CoverCacheJpeg.MinSourceBytes) return;
            length = info.Length;
            ticks = info.LastWriteTimeUtc.Ticks;
        }
        catch
        {
            return;
        }
        if (Path.GetDirectoryName(path) is { } folder && Reopened.TryAdd(folder, 0))
        {
            try { CoverCacheMigration.Reopen(folder); }
            catch { /* the next start just may not look again */ }
        }
        Interlocked.Increment(ref _pending);
        Queue.Enqueue((path, length, ticks));
        StartWorker();
    }

    private static void StartWorker()
    {
        while (true)
        {
            var running = Volatile.Read(ref _workers);
            if (running >= MaxWorkers || Queue.IsEmpty) return;
            if (Interlocked.CompareExchange(ref _workers, running + 1, running) == running) break;
        }
        var thread = new Thread(Work)
        {
            IsBackground = true,
            Name = "Noctis cover re-encode",
            Priority = ThreadPriority.Lowest,
        };
        thread.Start();
    }

    private static void Work()
    {
        try
        {
            BackgroundMode.Run(() =>
            {
                while (Queue.TryDequeue(out var item))
                {
                    try { Convert(item.Path, item.Length, item.Ticks); }
                    catch { /* best effort: the next start's pass looks again */ }
                    finally { Interlocked.Decrement(ref _pending); }
                }
                return 0;
            });
        }
        finally
        {
            Interlocked.Decrement(ref _workers);
            // Queued between this worker's last look and its exit.
            if (!Queue.IsEmpty) StartWorker();
        }
    }

    private static void Convert(string path, long length, long ticks)
    {
        bool Unchanged()
        {
            var now = new FileInfo(path);
            return now.Exists && now.Length == length && now.LastWriteTimeUtc.Ticks == ticks;
        }

        if (!Unchanged()) return;
        if (CoverCacheJpeg.CandidateFingerprint(path) is not { } fingerprint) return;
        if (CoverCacheJpeg.ConvertFile(path, fingerprint, Unchanged))
            ArtworkThumbnailCache.Invalidate(path);   // thumbnails of the file as it came
    }

    /// <summary>Waits until nothing is queued or being converted (tests); false on timeout.</summary>
    internal static bool WaitIdle(TimeSpan timeout)
    {
        var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Pending > 0)
        {
            if (Environment.TickCount64 > deadline) return false;
            Thread.Sleep(20);
        }
        return true;
    }
}
