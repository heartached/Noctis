using System.Diagnostics;
using System.Text.Json;
using Noctis.Helpers;

namespace Noctis.Services;

/// <summary>
/// The one-time pass over a cover cache written before covers were kept as JPEG
/// (<see cref="CoverCacheJpeg"/>, 12-14): each cover that would be stored as a JPEG today is
/// replaced by that JPEG, in one rename per file (a reader sees the old picture or the new one).
/// Names that shared one file (<see cref="SharedTrackCovers"/>) share the new one. Covers that stay
/// as they came are remembered beside the covers (<see cref="StateFileName"/>, so Clear Artwork
/// Cache takes the list with it) and not decoded again; a folder that was gone through to the end
/// is not listed again until the rules change (<see cref="RulesVersion"/>). Safe to stop at any
/// file: the next start goes on with what is left.
/// </summary>
internal static class CoverCacheMigration
{
    internal const string StateFileName = "cover_cache_jpeg.json";

    /// <summary>Raised when <see cref="CoverCacheJpeg"/> changes what it re-encodes.</summary>
    internal const int RulesVersion = 1;

    internal sealed record KeptFile(long Length, long WriteTicks);

    internal sealed class State
    {
        public int Version { get; set; }
        public bool Complete { get; set; }
        public Dictionary<string, KeptFile> Kept { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>What a <see cref="Run"/> did in one folder.</summary>
    public sealed record Result(int Files, int Converted, int Linked, int KeptAsCame, long BytesBefore, long BytesAfter,
        bool AlreadyComplete, TimeSpan Elapsed);

    /// <summary>Test seam: saves the kept list after this many newly kept files (and at the end).</summary>
    internal static int SaveEvery { get; set; } = 32;

    private static State LoadState(string path)
    {
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<State>(File.ReadAllText(path)) is { } loaded
                && loaded.Version == RulesVersion)
            {
                loaded.Kept = new Dictionary<string, KeptFile>(loaded.Kept ?? new(), StringComparer.OrdinalIgnoreCase);
                return loaded;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or NotSupportedException) { }
        return new State { Version = RulesVersion };
    }

    private static void SaveState(string path, State state)
    {
        try { AtomicFileWriter.WriteAllBytes(path, JsonSerializer.SerializeToUtf8Bytes(state)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* asked again next start */ }
    }

    /// <summary>
    /// Covers were stored as they came in <paramref name="folder"/> to be re-encoded later
    /// (<see cref="CoverCacheConverter"/>): a folder marked done is gone through again at the next
    /// start, so a cover the app closed before converting still gets converted.
    /// </summary>
    internal static void Reopen(string folder)
    {
        var statePath = Path.Combine(folder, StateFileName);
        var state = LoadState(statePath);
        if (!state.Complete) return;
        state.Complete = false;
        SaveState(statePath, state);
    }

    /// <summary>
    /// Goes through the covers in <paramref name="folder"/> (its "*.jpg" names, not its subfolders).
    /// <paramref name="pace"/> runs between files.
    /// </summary>
    public static Result Run(string folder, CancellationToken ct, Action? pace = null)
    {
        var started = Stopwatch.GetTimestamp();
        if (!Directory.Exists(folder)) return new Result(0, 0, 0, 0, 0, 0, false, TimeSpan.Zero);
        var statePath = Path.Combine(folder, StateFileName);
        var state = LoadState(statePath);
        if (state.Complete) return new Result(0, 0, 0, 0, 0, 0, true, Stopwatch.GetElapsedTime(started));

        int files = 0, converted = 0, linked = 0, kept = 0, unsaved = 0;
        long before = 0, after = 0;
        // Per picture, the first name converted in this run: later names with that picture link to it.
        var done = new Dictionary<string, string>(StringComparer.Ordinal);
        var stopped = false;
        foreach (var info in new DirectoryInfo(folder).EnumerateFiles("*.jpg"))
        {
            if (ct.IsCancellationRequested) { stopped = true; break; }
            files++;
            long length, ticks;
            try { length = info.Length; ticks = info.LastWriteTimeUtc.Ticks; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            before += length;
            if (state.Kept.TryGetValue(info.Name, out var k) && k.Length == length && k.WriteTicks == ticks)
            {
                kept++;
                after += length;
                continue;
            }

            var path = info.FullName;
            if (CoverCacheJpeg.CandidateFingerprint(path) is not { } fingerprint)
            {
                // A JPEG already (as it came, or converted before), small, or unreadable right now.
                after += length;
                continue;
            }

            bool Unchanged()
            {
                var now = new FileInfo(path);
                return now.Exists && now.Length == length && now.LastWriteTimeUtc.Ticks == ticks;
            }

            var ok = false;
            if (done.TryGetValue(fingerprint, out var first) && File.Exists(first) && Unchanged()
                && SharedTrackCovers.LinkOver(first, path))
            {
                linked++;
                ok = true;
            }
            else if (CoverCacheJpeg.ConvertFile(path, fingerprint, Unchanged))
            {
                converted++;
                done.TryAdd(fingerprint, path);
                ok = true;
            }

            if (ok)
            {
                try { after += new FileInfo(path).Length; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            else
            {
                after += length;
                // Kept as it came (transparent, animated, no smaller) — unless it changed under the
                // pass, in which case whoever wrote it stored it by today's rules already.
                if (Unchanged())
                {
                    state.Kept[info.Name] = new KeptFile(length, ticks);
                    kept++;
                    if (++unsaved >= SaveEvery)
                    {
                        SaveState(statePath, state);
                        unsaved = 0;
                    }
                }
            }
            pace?.Invoke();
        }

        if (!stopped) state.Complete = true;
        if (!stopped || unsaved > 0) SaveState(statePath, state);
        return new Result(files, converted, linked, kept, before, after, false, Stopwatch.GetElapsedTime(started));
    }

    /// <summary>
    /// Runs <see cref="Run"/> for each folder once, on its own lowest-priority thread after
    /// <paramref name="delay"/>, in Windows' background mode (CPU and disk behind playback and the
    /// UI), pausing <paramref name="pause"/> between files. A background thread: closing the app
    /// stops it. <paramref name="done"/> gets each folder's result (or exception);
    /// <paramref name="then"/> runs after the last folder, on that thread.
    /// </summary>
    public static void StartInBackground(IReadOnlyList<string> folders, TimeSpan delay, TimeSpan pause,
        Action<string, Result?, Exception?> done, Action? then = null)
    {
        var thread = new Thread(() =>
        {
            Thread.Sleep(delay);
            BackgroundMode.Run(() =>
            {
                foreach (var folder in folders)
                {
                    try { done(folder, Run(folder, CancellationToken.None, () => Thread.Sleep(pause)), null); }
                    catch (Exception ex) { done(folder, null, ex); }
                }
                return 0;
            });
            then?.Invoke();
        })
        {
            IsBackground = true,
            Name = "Noctis cover cache",
            Priority = ThreadPriority.Lowest,
        };
        thread.Start();
    }
}
