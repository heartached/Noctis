namespace Noctis.Helpers;

/// <summary>
/// Folder paths that may be a whole drive or the file system root. A music folder can be "W:\"
/// (an SD card or USB drive added as a whole) or "/" (Linux, macOS). Trimmed like any other
/// folder, "W:\" became "W:", which Windows reads as "the current folder on W:": a scan of it
/// stored every song as "W:Artist\Album\song.mp3", a path with no separator after the drive,
/// and no folder check ever found those songs inside "W:\" (Hide Songs on Disconnected Drives
/// never hid them). "/" became an empty string.
/// </summary>
public static class RootPaths
{
    /// <summary><paramref name="path"/> without trailing separators, except the one a root needs:
    /// "W:\" and "/" stay as they are, "W:\Music\" becomes "W:\Music". A UNC share
    /// ("\\server\share\") is trimmed as before.</summary>
    public static string TrimTrailingSeparators(string path)
    {
        if (string.IsNullOrEmpty(path)) return path;
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (trimmed.Length == path.Length) return path;
        if (trimmed.Length == 0) return path[..1];
        return IsBareDrive(trimmed) ? trimmed + Path.DirectorySeparatorChar : trimmed;
    }

    /// <summary>A Windows path with a drive letter and no separator after it ("W:Artist\song.mp3",
    /// "W:"): what a scan of a whole drive stored before 12-16. Always false elsewhere.</summary>
    public static bool IsDriveRelative(string? path) =>
        OperatingSystem.IsWindows()
        && path is { Length: >= 2 }
        && char.IsAsciiLetter(path[0]) && path[1] == ':'
        && (path.Length == 2 || (path[2] != '\\' && path[2] != '/'));

    /// <summary>A drive-relative path (<see cref="IsDriveRelative"/>) as the path it always meant,
    /// from the drive's root ("W:Artist\song.mp3" is "W:\Artist\song.mp3", "W:" is "W:\"); any
    /// other path as it is. The process never changes folder on another drive, so the current
    /// folder Windows used for them was the drive's root.</summary>
    public static string HealDriveRelative(string path) =>
        IsDriveRelative(path) ? path[..2] + Path.DirectorySeparatorChar + path[2..] : path;

    private static bool IsBareDrive(string path) =>
        OperatingSystem.IsWindows() && path.Length == 2 && char.IsAsciiLetter(path[0]) && path[1] == ':';
}
