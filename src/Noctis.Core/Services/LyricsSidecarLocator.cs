namespace Noctis.Services;

/// <summary>
/// Where a song's lyrics files live: in the user's lyrics folder (Settings ▸ Lyrics) when one is
/// set, otherwise beside the song. Files already beside the song are still read, so turning the
/// setting on loses nothing.
/// </summary>
public static class LyricsSidecarLocator
{
    private static volatile string _folder = string.Empty;

    /// <summary>The lyrics folder; empty means beside the song.</summary>
    public static string Folder
    {
        get => _folder;
        set => _folder = value?.Trim() ?? string.Empty;
    }

    /// <summary>Where a sidecar with <paramref name="extension"/> is written for the song.</summary>
    public static string PathFor(string audioPath, string extension) =>
        Path.Combine(WriteDirectory(audioPath), Path.GetFileNameWithoutExtension(audioPath) + extension);

    /// <summary>The directory sidecars are written to (not created here).</summary>
    public static string WriteDirectory(string audioPath) =>
        _folder.Length > 0 ? _folder : Path.GetDirectoryName(audioPath) ?? string.Empty;

    /// <summary>Directories searched for the song's sidecars: the lyrics folder first, then beside the song.</summary>
    public static IReadOnlyList<string> SearchDirectories(string audioPath)
    {
        var dirs = new List<string>(2);
        if (_folder.Length > 0) dirs.Add(_folder);
        var beside = Path.GetDirectoryName(audioPath);
        if (!string.IsNullOrEmpty(beside)
            && !dirs.Contains(beside, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal))
            dirs.Add(beside);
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
        yield return (Path.ChangeExtension(oldAudioPath, extension), Path.ChangeExtension(newAudioPath, extension));
        if (_folder.Length > 0)
            yield return (PathFor(oldAudioPath, extension), PathFor(newAudioPath, extension));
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
