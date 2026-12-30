using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Noctis.Helpers;

/// <summary>
/// NTFS hard links: several names for one file on disk. The per-song covers
/// (<c>artwork/tracks/&lt;trackId&gt;.jpg</c>) keep one name per song, which every reader of a
/// cover path relies on, while songs that share a picture share its bytes on disk. The file
/// system counts the names: deleting one name leaves the others (and the bytes) in place, the
/// last one frees them, and a cover written over one name (<see cref="AtomicFileWriter"/> puts
/// a new file under the name) leaves the other names with the old picture. Windows only; on
/// other systems, or a volume without hard links (FAT, exFAT, many network shares), every call
/// says no and the caller keeps writing a copy per song, as before.
/// </summary>
public static class HardLinks
{
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateHardLinkW")]
    private static extern bool CreateHardLink(string newName, string existingName, IntPtr security);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleFileInformation info);

    /// <summary>Test seam: false makes every link attempt fail, as on a volume without hard links.</summary>
    internal static bool Enabled { get; set; } = true;

    /// <summary>Makes <paramref name="newName"/> (which must not exist) a second name of
    /// <paramref name="existing"/>. False when the system or the volume cannot.</summary>
    public static bool TryCreate(string newName, string existing)
    {
        if (!Enabled || !OperatingSystem.IsWindows()) return false;
        try { return CreateHardLink(NativePath(newName), NativePath(existing), IntPtr.Zero); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ArgumentException) { return false; }
    }

    // Unlike managed File APIs, CreateHardLinkW can still enforce MAX_PATH.
    // The staging name for an animated cover may cross it before the final name does.
    private static string NativePath(string path)
    {
        var full = Path.GetFullPath(path);
        if (full.Length < 260 || full.StartsWith(@"\\?\", StringComparison.Ordinal)
            || full.StartsWith(@"\\.\", StringComparison.Ordinal))
            return full;
        return full.StartsWith(@"\\", StringComparison.Ordinal)
            ? @"\\?\UNC\" + full[2..]
            : @"\\?\" + full;
    }

    /// <summary>The file a name points at (volume serial and file index) and how many names it
    /// has; null when it cannot be read (not Windows, the file is gone or locked for reading).</summary>
    public static (ulong Volume, ulong Index, uint Links)? Identity(string path)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!GetFileInformationByHandle(handle, out var info)) return null;
            return (info.VolumeSerialNumber, ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow, info.NumberOfLinks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Bytes <paramref name="files"/> take on disk: a file with several names among them counts
    /// once (Settings › Storage summed every name, so shared covers showed as if still copied).
    /// Off Windows, or for a file whose identity cannot be read, its length counts as before.
    /// </summary>
    public static long DiskBytes(IEnumerable<string> files)
    {
        long total = 0;
        HashSet<(ulong, ulong)>? seen = null;
        foreach (var file in files)
        {
            long length;
            try { length = new FileInfo(file).Length; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            if (OperatingSystem.IsWindows() && Identity(file) is { Links: > 1 } id)
            {
                seen ??= new HashSet<(ulong, ulong)>();
                if (!seen.Add((id.Volume, id.Index))) continue;
            }
            total += length;
        }
        return total;
    }

    /// <summary>Whether two names are the same file on disk.</summary>
    public static bool SameFile(string a, string b)
    {
        var x = Identity(a);
        var y = Identity(b);
        return x is { } p && y is { } q && p.Volume == q.Volume && p.Index == q.Index;
    }
}
