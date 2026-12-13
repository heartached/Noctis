using System.Runtime.InteropServices;
using System.Text;

namespace Noctis.Services;

/// <summary>
/// A local file's path as native code that opens files itself can take. LibVLC 3 on Windows
/// opens a path with _wopen and no "\\?\" prefix, so a file whose full path is 260 characters or
/// longer did not play (parse Failed, "cannot open file"), even with long paths enabled, while
/// .NET (the scan, TagLib, artwork) and FFmpeg read it fine. A "\\?\" path is no way around it:
/// VLC turns it into "file://?/…", read as a host and a query. The file's 8.3 short name is: the
/// same file under a path short enough. Every other path is returned unchanged, and so is a long
/// one on a volume with 8.3 names turned off (nothing shorter exists there): the player reads
/// that one through a .NET stream instead (<see cref="NeedsStream"/>, <see cref="LongPathInput"/>).
/// </summary>
internal static class NativeFilePath
{
    /// <summary>MAX_PATH less the terminating NUL: the longest path _wopen opens unprefixed.</summary>
    internal const int MaxUnprefixedLength = 259;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string longPath, StringBuilder? shortPath, uint bufferLength);

    /// <summary>Test hook: every volume as if 8.3 names were turned off (no path has a short form).</summary>
    internal static bool NoShortNamesForTests { get; set; }

    /// <summary>The path is too long for native code to open unprefixed (Windows).</summary>
    public static bool IsTooLong(string path) =>
        OperatingSystem.IsWindows() && !string.IsNullOrEmpty(path) && path.Length > MaxUnprefixedLength;

    /// <summary><paramref name="nativePath"/> (what <see cref="For"/> returned for <paramref name="path"/>)
    /// still cannot be opened by native code: too long, and no short form exists.</summary>
    public static bool NeedsStream(string path, string nativePath) =>
        IsTooLong(path) && string.Equals(path, nativePath, StringComparison.Ordinal);

    /// <summary><paramref name="path"/>, or its 8.3 short form when it is too long to open unprefixed.</summary>
    public static string For(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(path) || path.Length <= MaxUnprefixedLength)
            return path;
        if (NoShortNamesForTests) return path;
        try
        {
            var full = Path.GetFullPath(path);
            if (full.StartsWith(@"\\", StringComparison.Ordinal)) return path; // UNC / already prefixed: left as it was
            var prefixed = @"\\?\" + full;
            var size = GetShortPathNameW(prefixed, null, 0);
            if (size == 0) return path;
            var buffer = new StringBuilder((int)size);
            var written = GetShortPathNameW(prefixed, buffer, size);
            if (written == 0 || written >= size) return path;
            var shortPath = buffer.ToString();
            if (shortPath.StartsWith(@"\\?\", StringComparison.Ordinal)) shortPath = shortPath[4..];
            return shortPath.Length <= MaxUnprefixedLength ? shortPath : path;
        }
        catch
        {
            return path;
        }
    }
}
