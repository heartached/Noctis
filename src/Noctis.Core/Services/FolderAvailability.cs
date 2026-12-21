using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Noctis.Helpers;

namespace Noctis.Services;

/// <summary>
/// What the drive check may touch (Discord, jfoifs: a music folder on an SD card or USB drive that
/// is not always there). The real one asks the file system; tests rename folders or swap it.
/// Every call may block (an offline network share): callers time-limit them
/// (<see cref="FolderPresence.CheckAsync"/>).
/// </summary>
public interface IFolderAvailabilityProbe
{
    bool FolderExists(string folder);
    bool FileExists(string path);

    /// <summary>The volumes mounted right now (drive letters on Windows, mount points on Linux and
    /// macOS). Read from the system's table, no disk is touched, so it may be asked every few
    /// seconds: a drive plugged in or pulled out changes it.</summary>
    IReadOnlyCollection<string> MountedVolumes();

    /// <summary>The folder is on a removable drive (an SD card, a USB stick: nothing that spins
    /// down), so a slow look now and then cannot wake a sleeping disk.</summary>
    bool IsOnRemovableDrive(string folder);

    /// <summary>Which volume the (existing) folder is on, the same string for the same card or
    /// drive every time: Windows the volume serial, a share its UNC target, Linux the filesystem
    /// UUID. Null when it cannot be told cheaply (macOS, a Linux device without a UUID).</summary>
    string? VolumeId(string folder) => null;

    /// <summary>The folder is on a fixed (internal or external, not removable) drive. macOS: on
    /// the startup disk.</summary>
    bool IsOnFixedDrive(string folder) => false;

    /// <summary>The folder holds anything at all (one directory read).</summary>
    bool HasEntries(string folder) => true;
}

/// <summary>The file system as it is.</summary>
public sealed class LocalFolderAvailabilityProbe : IFolderAvailabilityProbe
{
    public static readonly LocalFolderAvailabilityProbe Instance = new();

    public bool FolderExists(string folder) => Directory.Exists(folder);

    public bool FileExists(string path) => File.Exists(path);

    // Windows: GetLogicalDrives (the letters, nothing more is asked of a drive here; a mapped
    // network letter stays while its share is down). Linux: /proc/self/mountinfo. macOS: getmntinfo.
    public IReadOnlyCollection<string> MountedVolumes()
    {
        try { return DriveInfo.GetDrives().Select(d => d.Name).ToArray(); }
        catch { return Array.Empty<string>(); }
    }

    // GetDriveType: answered by the volume manager, the drive itself is not asked. Windows only
    // (elsewhere the mount table already changes when a card leaves).
    public bool IsOnRemovableDrive(string folder) => DriveTypeOf(folder) == DriveType.Removable;

    // macOS has no drive types to ask (DriveTypeOf) and no volume id here, so without this a
    // folder on the Mac's own disk whose songs were all moved or renamed outside the app read as
    // "another card": kept away for good, its new files never scanned (seen 12-21).
    public bool IsOnFixedDrive(string folder) => OperatingSystem.IsMacOS()
        ? IsOnMacStartupVolume(folder, MountedVolumes())
        : DriveTypeOf(folder) == DriveType.Fixed;

    /// <summary>
    /// macOS: the folder is on the startup disk, which is never unplugged. Told from the mount
    /// table alone: the deepest mount point the path lies under is "/" (or the startup disk's
    /// data volume). Every other disk, card, share or disk image is mounted somewhere below
    /// (/Volumes/Name), and stays judged by its songs.
    /// </summary>
    internal static bool IsOnMacStartupVolume(string folder, IEnumerable<string> mountPoints)
    {
        string full;
        try { full = Path.GetFullPath(folder); }
        catch { return false; }
        string? deepest = null;
        foreach (var point in mountPoints)
        {
            var mount = point.Length > 1 ? point.TrimEnd('/') : point;
            if (mount.Length == 0) continue;
            if (mount != "/" && !FolderPathMatch.IsSame(full, mount) && !FolderPathMatch.IsInside(full, mount)) continue;
            if (deepest == null || mount.Length > deepest.Length) deepest = mount;
        }
        return deepest is "/" or "/System/Volumes/Data";
    }

    public bool HasEntries(string folder)
    {
        try { return Directory.EnumerateFileSystemEntries(folder).Any(); }
        catch { return false; }
    }

    private static DriveType? DriveTypeOf(string folder)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var root = Path.GetPathRoot(folder);
            if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            return new DriveInfo(root).DriveType;
        }
        catch { return null; }
    }

    public string? VolumeId(string folder)
    {
        try
        {
            if (OperatingSystem.IsWindows()) return WindowsVolumeId(folder);
            if (OperatingSystem.IsLinux()) return LinuxVolumeId(folder);
        }
        catch { }
        return null;
    }

    private static string? WindowsVolumeId(string folder)
    {
        var full = Path.GetFullPath(folder);
        // A share: the same server and share is the same place, whatever letter maps it.
        if (full.StartsWith(@"\\", StringComparison.Ordinal)) return "unc:" + UncShare(full);
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root)) return null;
        if (new DriveInfo(root).DriveType == DriveType.Network)
        {
            var len = 1024;
            var target = new StringBuilder(len);
            return WNetGetConnection(root.TrimEnd('\\'), target, ref len) == 0 ? "unc:" + UncShare(target.ToString()) : null;
        }
        // The volume the folder is on (a volume mounted in a folder counts as its own), its serial:
        // set when it was formatted, so another card, even in the same slot, has another one.
        var mount = new StringBuilder(1024);
        if (!GetVolumePathName(full, mount, mount.Capacity)) return null;
        if (!GetVolumeInformation(mount.ToString(), null, 0, out var serial, out _, out _, null, 0)) return null;
        return "vol:" + serial.ToString("X8");
    }

    private static string UncShare(string unc)
    {
        var parts = unc.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
        return (parts.Length >= 2 ? parts[0] + "\\" + parts[1] : unc).ToLowerInvariant();
    }

    // /proc/self/mountinfo: the mount the folder is under, then its device's UUID from
    // /dev/disk/by-uuid (a share: its source). Files in memory, no disk is asked.
    private static string? LinuxVolumeId(string folder)
    {
        var full = Path.GetFullPath(folder);
        string? bestMount = null, bestSource = null, bestType = null;
        foreach (var line in File.ReadLines("/proc/self/mountinfo"))
        {
            var dash = line.IndexOf(" - ", StringComparison.Ordinal);
            if (dash < 0) continue;
            var head = line[..dash].Split(' ');
            var tail = line[(dash + 3)..].Split(' ');
            if (head.Length < 5 || tail.Length < 2) continue;
            var mount = head[4].Replace("\\040", " ");
            if (!(FolderPathMatch.IsSame(full, mount) || FolderPathMatch.IsInside(full, mount) || mount == "/")) continue;
            if (bestMount != null && mount.Length < bestMount.Length) continue;
            bestMount = mount;
            bestType = tail[0];
            bestSource = tail[1];
        }
        if (bestSource == null) return null;
        if (bestType is "nfs" or "nfs4" or "cifs" or "smb3" || bestSource.StartsWith("//", StringComparison.Ordinal))
            return "net:" + bestSource;
        if (!bestSource.StartsWith("/dev/", StringComparison.Ordinal) || !Directory.Exists("/dev/disk/by-uuid")) return null;
        var device = Path.GetFullPath(new FileInfo(bestSource).ResolveLinkTarget(true)?.FullName ?? bestSource);
        foreach (var link in Directory.EnumerateFileSystemEntries("/dev/disk/by-uuid"))
        {
            var target = new FileInfo(link).ResolveLinkTarget(true)?.FullName;
            if (target != null && string.Equals(Path.GetFullPath(target), device, StringComparison.Ordinal))
                return "uuid:" + Path.GetFileName(link);
        }
        return null;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumePathNameW")]
    private static extern bool GetVolumePathName(string fileName, StringBuilder volumePathName, int bufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "GetVolumeInformationW")]
    private static extern bool GetVolumeInformation(string rootPathName, StringBuilder? volumeName, int volumeNameSize,
        out uint serialNumber, out uint maxComponentLength, out uint fileSystemFlags, StringBuilder? fileSystemName, int fileSystemNameSize);

    [DllImport("mpr.dll", CharSet = CharSet.Unicode, EntryPoint = "WNetGetConnectionW")]
    private static extern int WNetGetConnection(string localName, StringBuilder remoteName, ref int length);
}

/// <summary>
/// The volume each music folder was last seen on (<see cref="IFolderAvailabilityProbe.VolumeId"/>),
/// kept per computer in folder-volumes.json beside library.json: the same card back counts as back
/// however its files were moved or renamed meanwhile, another card in the same slot does not.
/// </summary>
public sealed class FolderVolumes
{
    private readonly string? _path;
    private readonly object _gate = new();
    private Dictionary<string, string>? _map;

    /// <param name="path">The file, or null to keep them in memory only.</param>
    public FolderVolumes(string? path) => _path = path;

    public const string FileName = "folder-volumes.json";

    // "W:\" and "W:" (saved before 12-16) are one key; "/" stays "/" (trimmed to nothing, it was
    // never read back).
    private static string Key(string folder)
    {
        var key = folder.TrimEnd('/', '\\');
        return key.Length == 0 && folder.Length > 0 ? folder[..1] : key;
    }

    private Dictionary<string, string> Map()
    {
        if (_map != null) return _map;
        var map = new Dictionary<string, string>(PathComparison.Comparer);
        try
        {
            if (_path != null && File.Exists(_path))
                foreach (var (k, v) in JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_path)) ?? new())
                    if (!string.IsNullOrWhiteSpace(k) && !string.IsNullOrWhiteSpace(v)) map[Key(k)] = v;
        }
        catch (Exception ex) { DebugLog.Write("Drives", $"reading {FileName} failed: {ex.Message}"); }
        return _map = map;
    }

    public string? Get(string folder)
    {
        lock (_gate) return Map().TryGetValue(Key(folder), out var v) ? v : null;
    }

    public void Remember(string folder, string? volume)
    {
        if (string.IsNullOrWhiteSpace(volume) || string.IsNullOrWhiteSpace(folder)) return;
        lock (_gate)
        {
            var map = Map();
            if (map.TryGetValue(Key(folder), out var had) && had == volume) return;
            map[Key(folder)] = volume;
            Save(map);
        }
    }

    /// <summary>Forgets the folders not in <paramref name="folders"/> (taken out of the music folders).</summary>
    public void KeepOnly(IEnumerable<string> folders)
    {
        var keep = new HashSet<string>(folders.Select(Key), PathComparison.Comparer);
        lock (_gate)
        {
            var map = Map();
            var gone = map.Keys.Where(k => !keep.Contains(k)).ToList();
            if (gone.Count == 0) return;
            foreach (var k in gone) map.Remove(k);
            Save(map);
        }
    }

    /// <summary>Reset Everything: forget the loaded copy (the file is deleted by the reset).</summary>
    public void Clear()
    {
        lock (_gate) _map = new Dictionary<string, string>(PathComparison.Comparer);
    }

    private void Save(Dictionary<string, string> map)
    {
        if (_path == null) return;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(map));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) { DebugLog.Write("Drives", $"saving {FileName} failed: {ex.Message}"); }
    }
}

/// <summary>Whether a music folder is there, and whether it is the same folder as before.</summary>
public static class FolderPresence
{
    public enum State
    {
        /// <summary>The folder is there (and is the same folder as before).</summary>
        Present,
        /// <summary>Not there, or no answer in time (an offline network share).</summary>
        Missing,
        /// <summary>A folder by that name is there but on another volume than before (another card
        /// in the same slot, an empty Linux mount point), or, the volume unknown, with none of the
        /// songs known from it. Counted as not there: never a reason to drop songs.</summary>
        Other,
    }

    /// <summary>Known songs looked for when the volume cannot tell. Spread over the folder's songs.</summary>
    public const int SampleSize = 8;

    /// <summary>
    /// Is <paramref name="folder"/> there, and the same folder as before? In this order:
    /// <list type="number">
    /// <item>Not there: Missing.</item>
    /// <item>The library knows no song from it: Present (nothing to keep).</item>
    /// <item>Its volume and the one it was last seen on (<paramref name="volumes"/>) both known:
    /// the same is Present whatever happened to its files (a folder reorganised outside the app is
    /// then scanned as usual), another is Other (another card).</item>
    /// <item>A volume unknown: Present when one of up to <see cref="SampleSize"/> known songs is
    /// there, or when it is a fixed drive's folder that is not empty; otherwise Other (an empty
    /// mount point stays away).</item>
    /// </list>
    /// A folder found Present has its volume remembered. Blocking: see <see cref="CheckAsync"/>.
    /// </summary>
    public static State Check(IFolderAvailabilityProbe probe, string folder, IReadOnlyList<string> knownFiles,
        FolderVolumes? volumes = null)
    {
        if (!probe.FolderExists(folder)) return State.Missing;
        var now = probe.VolumeId(folder);
        State Present()
        {
            volumes?.Remember(folder, now);
            return State.Present;
        }
        if (knownFiles.Count == 0) return Present();
        var before = volumes?.Get(folder);
        if (now != null && before != null)
            return string.Equals(now, before, StringComparison.OrdinalIgnoreCase) ? Present() : State.Other;
        foreach (var path in Sample(knownFiles))
            if (probe.FileExists(path)) return Present();
        if (probe.IsOnFixedDrive(folder) && probe.HasEntries(folder)) return Present();
        return State.Other;
    }

    /// <summary><see cref="Check"/> on the thread pool, given up after <paramref name="timeout"/>
    /// (Missing then: Directory.Exists on an offline share can hang for many seconds). The check
    /// itself runs on; <paramref name="started"/> receives it so a caller can avoid asking again
    /// while it still hangs.</summary>
    public static async Task<State> CheckAsync(IFolderAvailabilityProbe probe, string folder, IReadOnlyList<string> knownFiles,
        TimeSpan timeout, Action<Task<State>>? started = null, FolderVolumes? volumes = null)
    {
        var check = Task.Run(() =>
        {
            try { return Check(probe, folder, knownFiles, volumes); }
            catch { return State.Missing; }
        });
        started?.Invoke(check);
        try { return await check.WaitAsync(timeout).ConfigureAwait(false); }
        catch (TimeoutException) { return State.Missing; }
    }

    /// <summary>Up to <see cref="SampleSize"/> paths spread evenly over <paramref name="paths"/>.</summary>
    internal static IEnumerable<string> Sample(IReadOnlyList<string> paths)
    {
        if (paths.Count <= SampleSize)
        {
            foreach (var p in paths) yield return p;
            yield break;
        }
        for (var i = 0; i < SampleSize; i++)
            yield return paths[(int)((long)i * paths.Count / SampleSize)];
    }
}
