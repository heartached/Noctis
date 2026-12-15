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

    /// <summary>A link being made: ".&lt;name&gt;.&lt;32 hex&gt;.sharing" beside the name. Never ends in ".jpg".</summary>
    private static readonly Regex TempName = new(@"^\..+\.[0-9a-f]{32}\.sharing$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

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
        var temp = Path.Combine(dir, $".{Path.GetFileName(target)}.{Guid.NewGuid():N}.sharing");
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

    /// <summary>What a <see cref="Run"/> did. <see cref="Hashed"/>: files whose content was read to
    /// hash it (a run with nothing new hashes none).</summary>
    public sealed record Result(int Files, int Pictures, int Relinked, long BytesFreed, int Skipped, int LeftoversRemoved,
        TimeSpan Elapsed, int Hashed = 0);

    /// <summary>
    /// What earlier runs learnt, beside the covers (so Clear Artwork Cache and Reset, which delete
    /// the artwork folder, take it with them): per name, the size, write time and file it named when
    /// its content was hashed, and that hash. A name whose size and time are unchanged is not opened
    /// or read again; one that changed is.
    /// </summary>
    internal const string StateFileName = "shared_covers.json";

    internal sealed record Known(long Length, long WriteTicks, ulong Index, string Hash);

    /// <summary>Test seam: hashes in a run are saved after this many new ones (and at the end), so a
    /// run stopped part-way does not read again what it already hashed.</summary>
    internal static int SaveEvery { get; set; } = 64;

    private static Dictionary<string, Known> LoadState(string path)
    {
        try
        {
            if (File.Exists(path)
                && System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, Known>>(File.ReadAllText(path)) is { } loaded)
                return new Dictionary<string, Known>(loaded, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or NotSupportedException) { }
        return new Dictionary<string, Known>(StringComparer.OrdinalIgnoreCase);
    }

    private static void SaveState(string path, Dictionary<string, Known> state)
    {
        try { AtomicFileWriter.WriteAllBytes(path, System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(state)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the next run hashes again */ }
    }

    private sealed record Cover(string Path, string Name, long Length, long WriteTicks);

    /// <summary>
    /// Shares the identical cover files in <paramref name="folder"/> (its "*.jpg" files, not
    /// sub-folders): files are grouped by size, names already sharing a file (same file index) count
    /// once, the rest are grouped by content hash, and every name in a group is pointed at one file
    /// once a full byte comparison agrees and the name is unchanged since it was read. What a run
    /// learns is remembered (<see cref="StateFileName"/>), so a run with nothing new lists the folder
    /// and opens no file. Anything in doubt (unreadable, locked, changed meanwhile, no link possible)
    /// is left as it is. <paramref name="pace"/> runs before each file read (the caller's yield).
    /// </summary>
    public static Result Run(string folder, CancellationToken ct, Action? pace = null)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        int files = 0, pictures = 0, relinked = 0, skipped = 0, leftovers = 0, hashed = 0;
        long freed = 0;
        if (!OperatingSystem.IsWindows() || !Directory.Exists(folder))
            return new Result(0, 0, 0, 0, 0, 0, started.Elapsed);

        var covers = new List<Cover>();
        try
        {
            foreach (var info in new DirectoryInfo(folder).EnumerateFiles())
            {
                var name = info.Name;
                if (TempName.IsMatch(name))
                {
                    // A link a stopped run was making: the name it was meant for still has its own bytes.
                    try { info.Delete(); leftovers++; }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    continue;
                }
                // Only real cover names ("*.jpg" would also match ".jpgx" on Windows).
                if (!name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase) || name.StartsWith('.')) continue;
                covers.Add(new Cover(info.FullName, name, info.Length, info.LastWriteTimeUtc.Ticks));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Result(0, 0, 0, 0, 0, leftovers, started.Elapsed);
        }
        files = covers.Count;

        var statePath = Path.Combine(folder, StateFileName);
        var known = LoadState(statePath);
        var next = new Dictionary<string, Known>(StringComparer.OrdinalIgnoreCase);
        var unsaved = 0;
        var dirty = false;

        Known? Unchanged(Cover c) =>
            known.TryGetValue(c.Name, out var k) && k.Length == c.Length && k.WriteTicks == c.WriteTicks ? k : null;

        // The file a name points at: from what a run saw when the name is unchanged since, else opened.
        ulong? IndexOf(Cover c) => Unchanged(c)?.Index ?? HardLinks.Identity(c.Path)?.Index;

        string? HashOf(Cover c, ulong index)
        {
            if (Unchanged(c) is { } k && k.Index == index)
            {
                next[c.Name] = k;
                return k.Hash;
            }
            pace?.Invoke();
            var hash = FingerprintOf(c.Path);
            if (hash is null) return null;
            hashed++;
            next[c.Name] = new Known(c.Length, c.WriteTicks, index, hash);
            dirty = true;
            if (++unsaved >= SaveEvery)
            {
                SaveState(statePath, Merge(known, next));
                unsaved = 0;
            }
            return hash;
        }

        foreach (var sameSize in covers.GroupBy(c => c.Length).Where(g => g.Count() > 1))
        {
            if (ct.IsCancellationRequested) break;
            // Names already sharing a file are one candidate; a name that cannot be opened is left.
            var byFile = new Dictionary<ulong, List<Cover>>();
            foreach (var c in sameSize)
            {
                if (IndexOf(c) is { } index) Add(byFile, index, c);
                else skipped++;
            }
            if (byFile.Count < 2)
            {
                // All one file already: what is known about its names stays known.
                foreach (var c in sameSize)
                    if (Unchanged(c) is { } k) next[c.Name] = k;
                continue;
            }

            var byHash = new Dictionary<string, List<(ulong Index, List<Cover> Names)>>(StringComparer.Ordinal);
            foreach (var (index, names) in byFile)
            {
                if (ct.IsCancellationRequested) break;
                if (HashOf(names[0], index) is { } hash)
                {
                    Add(byHash, hash, (index, names));
                    foreach (var other in names.Skip(1))
                        next[other.Name] = new Known(other.Length, other.WriteTicks, index, hash);
                }
                else skipped += names.Count;
            }

            foreach (var (hash, group) in byHash)
            {
                pictures++;
                if (group.Count < 2) continue;
                // Keep the file most names already share: fewest names to move.
                var keep = group.OrderByDescending(g => g.Names.Count).First();
                var keepInfo = new FileInfo(keep.Names[0].Path);
                foreach (var (_, names) in group)
                {
                    if (ReferenceEquals(names, keep.Names)) continue;
                    if (ct.IsCancellationRequested) break;
                    foreach (var name in names)
                    {
                        if (ct.IsCancellationRequested) break;
                        pace?.Invoke();
                        if (RelinkIfUnchanged(keep.Names[0].Path, name.Path, out var freedHere))
                        {
                            relinked++;
                            freed += freedHere;
                            // The name now carries the kept file's size, time and identity.
                            keepInfo.Refresh();
                            next[name.Name] = new Known(keepInfo.Length, keepInfo.LastWriteTimeUtc.Ticks, keep.Index, hash);
                            dirty = true;
                        }
                        else skipped++;
                    }
                }
            }
        }
        // Names gone from the folder are dropped; a stopped run keeps everything it knew.
        if (ct.IsCancellationRequested) next = Merge(known, next);
        if (dirty || next.Count != known.Count) SaveState(statePath, next);
        return new Result(files, pictures, relinked, freed, skipped, leftovers, started.Elapsed, hashed);
    }

    private static Dictionary<string, Known> Merge(Dictionary<string, Known> known, Dictionary<string, Known> next)
    {
        var merged = new Dictionary<string, Known>(known, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, k) in next) merged[name] = k;
        return merged;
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
        => StartInBackground([folder], delay, pause, (_, result, error) => done(result, error));

    /// <summary>
    /// As above for several folders, one after the other on the one thread (a busy disk reads
    /// one folder at a time): the per-song covers, then the album covers (12-13: albums with the
    /// same picture, a two-disc set split in two or a single beside its album, each kept a copy;
    /// every writer of an album cover replaces its file by a rename, so a shared one is never
    /// written through). <paramref name="done"/> gets each folder's result (or exception).
    /// </summary>
    public static void StartInBackground(IReadOnlyList<string> folders, TimeSpan delay, TimeSpan pause, Action<string, Result?, Exception?> done)
    {
        if (!OperatingSystem.IsWindows()) return;
        var thread = new Thread(() =>
        {
            var background = false;
            try
            {
                Thread.Sleep(delay);
                background = SetThreadPriority(GetCurrentThread(), ThreadModeBackgroundBegin);
                foreach (var folder in folders)
                {
                    try
                    {
                        var result = Run(folder, CancellationToken.None, () => Thread.Sleep(pause));
                        done(folder, result, null);
                    }
                    catch (Exception ex)
                    {
                        done(folder, null, ex);
                    }
                }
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
/// persisted <see cref="Track.ArtworkHash"/> and checked against the picture the file holds
/// (<see cref="CoverCacheStamp"/>: a re-encoded cover names its source) before it is used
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
                _verified[candidate] = actual = File.Exists(candidate) ? CoverCacheStamp.SourceFingerprintOfFile(candidate) : null;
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
