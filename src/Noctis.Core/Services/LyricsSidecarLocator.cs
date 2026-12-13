namespace Noctis.Services;

/// <summary>Where a song's lyrics files are kept (Settings ▸ Lyrics ▸ Lyrics location).</summary>
public enum LyricsLocationMode
{
    /// <summary>Next to the audio file.</summary>
    Beside,
    /// <summary>In a subfolder of the song's own folder.</summary>
    Subfolder,
    /// <summary>In one folder, under the same subfolders as the song has below its music folder.</summary>
    CentralMirrored,
    /// <summary>In one folder, all together.</summary>
    CentralFlat,
}

/// <summary>
/// Where a song's lyrics files live for the chosen <see cref="LyricsLocationMode"/>. Files already
/// beside the song are always still read, so switching mode loses nothing.
/// </summary>
public static class LyricsSidecarLocator
{
    public const string DefaultSubfolderName = "lyrics";

    private static volatile string _folder = string.Empty;
    private static volatile string _subfolderName = DefaultSubfolderName;
    private static volatile string[] _musicRoots = Array.Empty<string>();
    private static volatile int _mode;

    public static LyricsLocationMode Mode
    {
        get => (LyricsLocationMode)_mode;
        set => _mode = (int)value;
    }

    /// <summary>The central lyrics folder (<see cref="LyricsLocationMode.CentralFlat"/> / <see cref="LyricsLocationMode.CentralMirrored"/>).</summary>
    public static string Folder
    {
        get => _folder;
        set => _folder = value?.Trim() ?? string.Empty;
    }

    /// <summary>The subfolder name for <see cref="LyricsLocationMode.Subfolder"/>; anything but a plain name reads as the default.</summary>
    public static string SubfolderName
    {
        get => _subfolderName;
        set => _subfolderName = IsPlainName(value) ? value!.Trim() : DefaultSubfolderName;
    }

    /// <summary>The library's music folders: what <see cref="LyricsLocationMode.CentralMirrored"/> measures a song's folder from.</summary>
    public static IReadOnlyList<string> MusicRoots
    {
        get => _musicRoots;
        set => _musicRoots = value?.Where(r => !string.IsNullOrWhiteSpace(r)).ToArray() ?? Array.Empty<string>();
    }

    public static bool IsPlainName(string? name) =>
        !string.IsNullOrWhiteSpace(name)
        && name.Trim() is var n && n != "." && n != ".."
        && n.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Where a sidecar with <paramref name="extension"/> is written for the song.</summary>
    public static string PathFor(string audioPath, string extension) =>
        Path.Combine(WriteDirectory(audioPath), Path.GetFileNameWithoutExtension(audioPath) + extension);

    /// <summary>The directory sidecars are written to (not created here).</summary>
    public static string WriteDirectory(string audioPath)
    {
        var beside = Path.GetDirectoryName(audioPath) ?? string.Empty;
        switch (Mode)
        {
            case LyricsLocationMode.Subfolder:
                return Path.Combine(beside, _subfolderName);
            case LyricsLocationMode.CentralFlat when _folder.Length > 0:
                return _folder;
            case LyricsLocationMode.CentralMirrored when _folder.Length > 0:
                return RelativeToRoot(beside) is { } relative ? Path.Combine(_folder, relative) : _folder;
            default:
                return beside;
        }
    }

    /// <summary>The song's folder below its music folder (the deepest one holding it), or null when it is in none.</summary>
    private static string? RelativeToRoot(string songDirectory)
    {
        string? best = null;
        foreach (var root in _musicRoots)
        {
            try
            {
                var rel = Path.GetRelativePath(root, songDirectory);
                if (rel.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(rel)) continue;
                if (best is null || rel.Length < best.Length) best = rel;
            }
            catch (ArgumentException) { /* unusable root */ }
        }
        return best == "." ? string.Empty : best;
    }

    /// <summary>Directories searched for the song's sidecars: the write location first, then beside the song.</summary>
    public static IReadOnlyList<string> SearchDirectories(string audioPath)
    {
        var dirs = new List<string>(2) { WriteDirectory(audioPath) };
        var beside = Path.GetDirectoryName(audioPath);
        if (!string.IsNullOrEmpty(beside) && !dirs.Contains(beside, PathComparer)) dirs.Add(beside);
        return dirs;
    }

    /// <summary>Where to save an edit: the sidecar where it already is, else the write location. Its directory is created.</summary>
    public static string ForWrite(string audioPath, string extension)
    {
        var path = CandidatePaths(audioPath, extension).FirstOrDefault(File.Exists) ?? PathFor(audioPath, extension);
        if (Path.GetDirectoryName(path) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        return path;
    }

    /// <summary>Old and new sidecar paths for a renamed or moved song, one pair per place the sidecar can be.</summary>
    public static IEnumerable<(string Old, string New)> RenamedPaths(string oldAudioPath, string newAudioPath, string extension)
    {
        var besideOld = Path.ChangeExtension(oldAudioPath, extension);
        yield return (besideOld, Path.ChangeExtension(newAudioPath, extension));
        var configuredOld = PathFor(oldAudioPath, extension);
        if (!PathComparer.Equals(configuredOld, besideOld))
            yield return (configuredOld, PathFor(newAudioPath, extension));
    }

    /// <summary>Moves a sidecar when it exists and the target does not, creating the target's folder.</summary>
    public static void MoveIfPresent(string oldPath, string newPath)
    {
        if (!File.Exists(oldPath) || File.Exists(newPath)) return;
        if (Path.GetDirectoryName(newPath) is { Length: > 0 } dir) Directory.CreateDirectory(dir);
        File.Move(oldPath, newPath);
    }

    /// <summary>Every path the sidecar could be at, in read order.</summary>
    public static IEnumerable<string> CandidatePaths(string audioPath, string extension)
    {
        var stem = Path.GetFileNameWithoutExtension(audioPath);
        if (string.IsNullOrEmpty(stem)) yield break;
        foreach (var dir in SearchDirectories(audioPath))
            yield return Path.Combine(dir, stem + extension);
    }
}
