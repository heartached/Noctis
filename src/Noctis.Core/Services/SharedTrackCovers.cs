using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Noctis.Helpers;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// The per-song covers (<c>artwork/tracks/&lt;trackId&gt;.jpg</c>, see <see cref="TrackArtwork"/>) stored
/// once per picture. A song keeps its own name, which is all any reader of a cover path knows;
/// songs with the same picture share one file on disk through NTFS hard links
/// (<see cref="HardLinks"/>), so deleting or replacing one song's cover is what it always was and
/// leaves the others alone, and the bytes go when the last name does. Measured on the dev profile
/// (11-29): 1,703 per-song files held 317 pictures, 10.79 GB of copies.
///
/// <see cref="LinkOver"/> is the one place a name is pointed at another file. <see cref="Run"/>
/// shares the copies already on disk: safe to stop at any instant (power loss included), since
/// every name holds either its own bytes or a link to byte-identical ones, and a name is only
/// re-pointed after a full byte comparison and when it has not changed since it was read.
/// </summary>
public static class SharedTrackCovers
{
    /// <summary>Test seam: called with a stage ("linked", "replaced") and the name; a throw there is
    /// a process killed at that instant.</summary>
    internal static Action<string, string>? StageHook { get; set; }

    /// <summary>A link being made: ".&lt;name&gt;.&lt;32 hex&gt;.lnk" beside the name. Never ends in ".jpg".</summary>
    private static readonly Regex TempName = new(@"^\..+\.[0-9a-f]{32}\.lnk$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly int[] RetryDelaysMs = [25, 100, 400];

    /// <summary>
    /// Points <paramref name="target"/> at the file <paramref name="source"/> names, replacing what it
    /// named (if anything) in one rename. The caller has made sure both hold the same bytes. False,
    /// with <paramref name="target"/> as it was, when no link can be made or the rename is refused.
    /// </summary>
    public static bool LinkOver(string source, string target)
    {
        var dir = Path.GetDirectoryName(target);
        if (string.IsNullOrEmpty(dir)) return false;
        var temp = Path.Combine(dir, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.lnk");
        if (!HardLinks.TryCreate(temp, source)) return false;
        try
        {
            if (!HardLinks.SameFile(temp, source)) return false;
            StageHook?.Invoke("linked", target);
            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    File.Move(temp, target, overwrite: true);
                    StageHook?.Invoke("replaced", target);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           && ex is not FileNotFoundException and not DirectoryNotFoundException
                                           && attempt < RetryDelaysMs.Length)
                {
                    Thread.Sleep(RetryDelaysMs[attempt]);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    return false;
                }
            }
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* swept by the next Run */ }
        }
    }

    /// <summary>Whether two files hold the same bytes (read in full; false on any read error).</summary>
    internal static bool SameBytes(string a, string b)
    {
        try
        {
            using var x = new FileStream(a, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            using var y = new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            if (x.Length != y.Length) return false;
            var bx = new byte[1 << 16];
            var by = new byte[1 << 16];
            while (true)
            {
                var n = x.ReadAtLeast(bx, bx.Length, throwOnEndOfStream: false);
                var m = y.ReadAtLeast(by, by.Length, throwOnEndOfStream: false);
                if (n != m) return false;
                if (n == 0) return true;
                if (!bx.AsSpan(0, n).SequenceEqual(by.AsSpan(0, m))) return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The <see cref="TrackArtwork.Fingerprint"/> of a file's bytes, or null when unreadable.</summary>
    internal static string? FingerprintOf(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            return Convert.ToHexString(SHA1.HashData(s));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>What a <see cref="Run"/> did.</summary>
    public sealed record Result(int Files, int Pictures, int Relinked, long BytesFreed, int Skipped, int LeftoversRemoved, TimeSpan Elapsed);

    /// <summary>
    /// Shares the identical cover files in <paramref name="folder"/> (its "*.jpg" files, not
    /// sub-folders): files are grouped by size, then by content hash, and every name in a group is
    /// pointed at one file once a full byte comparison agrees and the name is unchanged since it
    /// was read. Names already sharing a file are not read again, so a second run reads nothing it
    /// did not change. Anything in doubt (unreadable, locked, changed meanwhile, no link possible)
    /// is left as it is. <paramref name="pace"/> runs between files (the caller's yield).
    /// </summary>
    public static Result Run(string folder, CancellationToken ct, Action? pace = null)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        int files = 0, pictures = 0, relinked = 0, skipped = 0, leftovers = 0;
        long freed = 0;
        if (!OperatingSystem.IsWindows() || !Directory.Exists(folder))
            return new Result(0, 0, 0, 0, 0, 0, started.Elapsed);

        // Links a stopped run was making: the name they were meant for still has its own bytes.
        foreach (var path in SafeEnumerate(folder, "*"))
        {
            if (!TempName.IsMatch(Path.GetFileName(path))) continue;
            try { File.Delete(path); leftovers++; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var covers = new List<(string Path, long Length)>();
        foreach (var path in SafeEnumerate(folder, "*.jpg"))
        {
            // "*.jpg" also matches longer extensions on Windows (".jpgx"); only real cover names.
            var name = Path.GetFileName(path);
            if (!name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.')) continue;
            try { covers.Add((path, new FileInfo(path).Length)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped++; }
        }
        files = covers.Count;

        foreach (var sameSize in covers.GroupBy(c => c.Length).Where(g => g.Count() > 1))
        {
            if (ct.IsCancellationRequested) break;
            // Names already sharing a file are one candidate; a name that cannot be opened is left.
            var byFile = new Dictionary<(ulong, ulong), List<string>>();
            foreach (var (path, _) in sameSize)
            {
                if (HardLinks.Identity(path) is { } id) Add(byFile, (id.Volume, id.Index), path);
                else skipped++;
            }
            if (byFile.Count < 2) continue;

            var byHash = new Dictionary<string, List<List<string>>>(StringComparer.Ordinal);
            foreach (var names in byFile.Values)
            {
                if (ct.IsCancellationRequested) break;
                pace?.Invoke();
                if (FingerprintOf(names[0]) is { } hash) Add(byHash, hash, names);
                else skipped += names.Count;
            }

            foreach (var group in byHash.Values)
            {
                pictures++;
                if (group.Count < 2) continue;
                // Keep the file most names already share: fewest names to move.
                var keep = group.OrderByDescending(n => n.Count).First();
                foreach (var names in group)
                {
                    if (ReferenceEquals(names, keep)) continue;
                    if (ct.IsCancellationRequested) break;
                    pace?.Invoke();
                    foreach (var name in names)
                    {
                        if (ct.IsCancellationRequested) break;
                        if (RelinkIfUnchanged(keep[0], name, out var freedHere)) { relinked++; freed += freedHere; }
                        else skipped++;
                    }
                }
            }
        }
        return new Result(files, pictures, relinked, freed, skipped, leftovers, started.Elapsed);
    }

    /// <summary>Points <paramref name="name"/> at <paramref name="keep"/>'s file when it still is the
    /// file that was compared (same identity, size and time); reports the bytes freed when it was
    /// that file's last name.</summary>
    private static bool RelinkIfUnchanged(string keep, string name, out long freed)
    {
        freed = 0;
        try
        {
            var before = new FileInfo(name);
            var identity = HardLinks.Identity(name);
            if (identity is null || !before.Exists) return false;
            var (length, written) = (before.Length, before.LastWriteTimeUtc);
            // Re-read just before the rename: another computer sharing the data folder (#165) may
            // have written a new cover under this name since the comparison.
            if (!SameBytes(keep, name)) return false;
            before.Refresh();
            if (!before.Exists || before.Length != length || before.LastWriteTimeUtc != written) return false;
            if (!LinkOver(keep, name)) return false;
            if (identity.Value.Links == 1) freed = length;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private static void Add<TKey, TValue>(Dictionary<TKey, List<TValue>> map, TKey key, TValue value) where TKey : notnull
    {
        if (!map.TryGetValue(key, out var list)) map[key] = list = new List<TValue>();
        list.Add(value);
    }

    private static IEnumerable<string> SafeEnumerate(string folder, string pattern)
    {
        try { return Directory.EnumerateFiles(folder, pattern).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    // ── Running it in the background ── (see StartInBackground below)

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadPriority(IntPtr thread, int priority);

    private const int ThreadModeBackgroundBegin = 0x00010000;
    private const int ThreadModeBackgroundEnd = 0x00020000;

    /// <summary>
    /// Runs <see cref="Run"/> once on its own thread after <paramref name="delay"/>, in Windows'
    /// background mode (lowest CPU and disk priority, so playback and the UI go first), pausing
    /// <paramref name="pause"/> between files. A background thread: closing the app stops it,
    /// which is safe at any point. <paramref name="done"/> gets the result (or the exception).
    /// </summary>
    public static void StartInBackground(string folder, TimeSpan delay, TimeSpan pause, Action<Result?, Exception?> done)
    {
        if (!OperatingSystem.IsWindows()) return;
        var thread = new Thread(() =>
        {
            var background = false;
            try
            {
                Thread.Sleep(delay);
                background = SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundBegin);
                var result = Run(folder, CancellationToken.None, () => Thread.Sleep(pause));
                done(result, null);
            }
            catch (Exception ex)
            {
                done(null, ex);
            }
            finally
            {
                if (background) SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundEnd);
            }
        })
        {
            IsBackground = true,
            Name = "Noctis shared covers",
            Priority = ThreadPriority.Lowest,
        };
        thread.Start();
    }
}

/// <summary>
/// For one <see cref="LibraryService.ResolveTrackArtwork"/> pass: which own-cover files hold which
/// picture, so a song whose picture is already on disk gets a second name for that file
/// (<see cref="SharedTrackCovers.LinkOver"/>) instead of a copy. A candidate is taken from a song's
/// persisted <see cref="Track.ArtworkHash"/> and checked against the file's bytes before it is used
/// (a file written before its song was re-read may hold an older picture).
/// </summary>
internal sealed class SharedCoverIndex
{
    private readonly Dictionary<string, List<string>> _byHash = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _verified = new(StringComparer.OrdinalIgnoreCase);

    public SharedCoverIndex(IPersistenceService persistence, IEnumerable<Track> tracks, IReadOnlySet<string> ownFiles)
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var t in tracks)
        {
            if (t.ArtworkHash is not { } hash) continue;
            var own = persistence.GetTrackArtworkPath(t.Id);
            if (ownFiles.Contains(own)) Add(hash, own);
        }
    }

    private void Add(string hash, string path)
    {
        if (!_byHash.TryGetValue(hash, out var list)) _byHash[hash] = list = new List<string>();
        if (!list.Contains(path, StringComparer.OrdinalIgnoreCase)) list.Add(path);
    }

    /// <summary>Points <paramref name="own"/> at a file that holds the picture <paramref name="hash"/>
    /// names; false when none is known (or none checks out), and the caller writes the picture.</summary>
    public bool TryLink(string? hash, string own)
    {
        if (hash is null || !_byHash.TryGetValue(hash, out var candidates)) return false;
        foreach (var candidate in candidates)
        {
            if (string.Equals(candidate, own, StringComparison.OrdinalIgnoreCase)) continue;
            if (!_verified.TryGetValue(candidate, out var actual))
                _verified[candidate] = actual = File.Exists(candidate) ? SharedTrackCovers.FingerprintOf(candidate) : null;
            if (!string.Equals(actual, hash, StringComparison.Ordinal)) continue;
            if (!SharedTrackCovers.LinkOver(candidate, own)) return false;
            _verified[own] = hash;
            Add(hash, own);
            return true;
        }
        return false;
    }

    /// <summary>A picture written to <paramref name="own"/> during the pass: later songs can share it.</summary>
    public void Wrote(string? hash, string own)
    {
        if (hash is null || !OperatingSystem.IsWindows()) return;
        _verified[own] = hash;
        Add(hash, own);
    }
}
