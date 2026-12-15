namespace Noctis.Services;

/// <summary>Where a song's lyrics files are kept (Settings ▸ Lyrics ▸ Lyrics location, GitHub #302).</summary>
public enum LyricsLocationMode
{
    /// <summary>Next to the audio file.</summary>
    Beside,
    /// <summary>In a subfolder of the song's own folder.</summary>
    Subfolder,
    /// <summary>In one folder, under the same subfolders as the song has below its music folder.</summary>
    CentralMirrored,
}

/// <summary>
/// Where a song's lyrics files live for the chosen <see cref="LyricsLocationMode"/>.
/// <para>New files are written to the chosen place only. Reading looks in every place the
/// setting can name (the chosen one first, then beside the song, the subfolder, the central
/// folder), so changing the setting never hides lyrics that are already on disk.</para>
/// <para>There is no "one folder, all together" mode: two songs with the same file name in
/// different folders ("01 Intro.flac" in two albums) would share one lyrics file there, so one
/// song showed the other's lyrics and removing either took the file from both.</para>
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

    /// <summary>Takes the stored Lyrics location settings in one go. The desktop's Settings sets
    /// the parts as they change; the standalone server calls this once at start, or it would
    /// look beside the songs only and miss lyrics kept in a named subfolder or the central folder.</summary>
    public static void Configure(string? mode, string? subfolderName, string? folder, IEnumerable<string>? musicRoots)
    {
        Mode = ParseMode(mode);
        SubfolderName = subfolderName ?? DefaultSubfolderName;
        Folder = folder ?? string.Empty;
        MusicRoots = musicRoots?.ToArray() ?? Array.Empty<string>();
    }

    /// <summary>The stored setting as a mode; anything unknown is <see cref="LyricsLocationMode.Beside"/>.</summary>
    public static LyricsLocationMode ParseMode(string? value) =>
        Enum.TryParse<LyricsLocationMode>(value, ignoreCase: true, out var mode) && Enum.IsDefined(mode)
            ? mode : LyricsLocationMode.Beside;

    /// <summary>The central lyrics folder (<see cref="LyricsLocationMode.CentralMirrored"/>).</summary>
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

    // Names Windows will not make a folder of, whatever their extension ("CON", "nul.txt").
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>One folder name and nothing else: no path, no "." / "..", no character or name a
    /// file system refuses, and no trailing dot (Windows drops it, so the folder made would not
    /// be the folder asked for).</summary>
    public static bool IsPlainName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        var n = name.Trim();
        if (n is "." or ".." || n.EndsWith('.')) return false;
        if (n.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return false;
        if (n.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0) return false;
        return !ReservedNames.Contains(n.Split('.')[0]);
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Where a sidecar with <paramref name="extension"/> is written for the song.</summary>
    public static string PathFor(string audioPath, string extension) =>
        Path.Combine(WriteDirectory(audioPath), Path.GetFileNameWithoutExtension(audioPath) + extension);

    /// <summary>The directory sidecars are written to (not created here).</summary>
    public static string WriteDirectory(string audioPath)
    {
        var beside = Path.GetDirectoryName(audioPath) ?? string.Empty;
        return Mode switch
        {
            LyricsLocationMode.Subfolder => SubfolderOf(beside),
            LyricsLocationMode.CentralMirrored => CentralFor(beside) ?? beside,
            _ => beside,
        };
    }

    private static string SubfolderOf(string songDirectory) => Path.Combine(songDirectory, _subfolderName);

    /// <summary>The song folder's place under the central folder, or null when no central folder
    /// is set or the song is in none of the music folders (its lyrics then stay beside it:
    /// with no folder to mirror they would all land in one heap, names clashing).</summary>
    private static string? CentralFor(string songDirectory)
    {
        var folder = _folder;
        if (folder.Length == 0) return null;
        return RelativeToRoot(songDirectory) is { } relative ? Path.Combine(folder, relative) : null;
    }

    /// <summary>The song's folder below its music folder (the deepest one holding it), or null when it is in none.</summary>
    private static string? RelativeToRoot(string songDirectory)
    {
        if (songDirectory.Length == 0) return null;
        string? best = null;
        foreach (var root in _musicRoots)
        {
            try
            {
                var rel = Path.GetRelativePath(root, songDirectory);
                // Outside this root: a path that climbs out of it, or (another drive) a full path.
                if (Path.IsPathRooted(rel) || rel == ".." || rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    || rel.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal))
                    continue;
                if (best is null || rel.Length < best.Length) best = rel;
            }
            catch (ArgumentException) { /* unusable root */ }
        }
        return best == "." ? string.Empty : best;
    }

    /// <summary>Directories searched for the song's sidecars: where they are written first, then
    /// every other place the setting can name, so a changed setting loses nothing.</summary>
    public static IReadOnlyList<string> SearchDirectories(string audioPath)
    {
        var beside = Path.GetDirectoryName(audioPath) ?? string.Empty;
        var dirs = new List<string>(4);
        Add(WriteDirectory(audioPath));
        Add(beside);
        if (beside.Length > 0) Add(SubfolderOf(beside));
        if (CentralFor(beside) is { } central) Add(central);
        return dirs;

        void Add(string dir)
        {
            if (dir.Length > 0 && !dirs.Contains(dir, PathComparer)) dirs.Add(dir);
        }
    }

    /// <summary>Where to save an edit: the sidecar where it already is, else the write location.
    /// Nothing is created: call <see cref="EnsureDirectory"/> when the file is really written
    /// (creating it here left an empty lyrics folder behind every tag edit).</summary>
    public static string ForWrite(string audioPath, string extension) =>
        CandidatePaths(audioPath, extension).FirstOrDefault(File.Exists) ?? PathFor(audioPath, extension);

    /// <summary>
    /// Creates the lyrics folder a sidecar is about to be written into: a song's lyrics subfolder
    /// (only inside a song folder that exists) or a folder under the central one. A song's own
    /// folder is never created: when it is gone (the song was deleted, its drive unplugged) the
    /// write fails as it always did, instead of leaving a new folder holding one lyrics file.
    /// </summary>
    public static void EnsureDirectory(string sidecarPath)
    {
        if (Path.GetDirectoryName(sidecarPath) is not { Length: > 0 } dir || Directory.Exists(dir)) return;
        if (IsStrictlyInside(dir, _folder))
        {
            Directory.CreateDirectory(dir);
            return;
        }
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(dir));
        if (PathComparer.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(dir)), _subfolderName)
            && !string.IsNullOrEmpty(parent) && Directory.Exists(parent))
            Directory.CreateDirectory(dir);
    }

    /// <summary>Old and new sidecar paths for a renamed or moved song, one pair per place a
    /// sidecar can be (beside the song, its subfolder, the central folder).</summary>
    public static IEnumerable<(string Old, string New)> RenamedPaths(string oldAudioPath, string newAudioPath, string extension)
    {
        var oldPaths = CandidatePaths(oldAudioPath, extension, KindOrder(oldAudioPath)).ToList();
        var newPaths = CandidatePaths(newAudioPath, extension, KindOrder(newAudioPath)).ToList();
        var seen = new HashSet<string>(PathComparer);
        for (var i = 0; i < oldPaths.Count && i < newPaths.Count; i++)
        {
            if (oldPaths[i] is not { } from || newPaths[i] is not { } to) continue;
            if (seen.Add(from)) yield return (from, to);
        }
    }

    /// <summary>Beside, subfolder, central: the same three slots for any song, null where a slot
    /// does not exist for it, so a renamed song's files pair up place by place.</summary>
    private static string?[] KindOrder(string audioPath)
    {
        var beside = Path.GetDirectoryName(audioPath) ?? string.Empty;
        return new[]
        {
            beside.Length > 0 ? beside : null,
            beside.Length > 0 ? SubfolderOf(beside) : null,
            CentralFor(beside),
        };
    }

    private static IEnumerable<string?> CandidatePaths(string audioPath, string extension, string?[] directories)
    {
        var stem = Path.GetFileNameWithoutExtension(audioPath);
        foreach (var dir in directories)
            yield return dir is null || string.IsNullOrEmpty(stem) ? null : Path.Combine(dir, stem + extension);
    }

    /// <summary>Moves a sidecar when it exists and the target does not, creating the target's
    /// folder and removing the old lyrics folder if that emptied it.</summary>
    public static void MoveIfPresent(string oldPath, string newPath)
    {
        if (PathComparer.Equals(oldPath, newPath) || !File.Exists(oldPath) || File.Exists(newPath)) return;
        EnsureDirectory(newPath);
        File.Move(oldPath, newPath);
        RemoveIfEmptied(Path.GetDirectoryName(oldPath));
    }

    /// <summary>
    /// Removes a lyrics folder the app left empty (a song's lyrics subfolder, or a folder under
    /// the central one, walking up to but never removing the central folder itself). A folder
    /// that holds anything, or is not a lyrics-only folder, is left alone.
    /// </summary>
    public static void RemoveIfEmptied(string? directory)
    {
        try
        {
            for (var depth = 0; depth < 32 && !string.IsNullOrEmpty(directory); depth++)
            {
                var underCentral = IsStrictlyInside(directory, _folder);
                var isSubfolder = PathComparer.Equals(Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)), _subfolderName);
                if (!underCentral && !isSubfolder) return;
                if (!Directory.Exists(directory) || Directory.EnumerateFileSystemEntries(directory).Any()) return;
                Directory.Delete(directory, recursive: false);
                if (!underCentral) return;
                directory = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // In use, or gone already: an empty folder left behind is harmless.
        }
    }

    private static bool IsStrictlyInside(string directory, string root)
    {
        if (root.Length == 0) return false;
        try
        {
            var rel = Path.GetRelativePath(root, directory);
            return rel != "." && !Path.IsPathRooted(rel) && rel != ".."
                   && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                   && !rel.StartsWith(".." + Path.AltDirectorySeparatorChar, StringComparison.Ordinal);
        }
        catch (ArgumentException) { return false; }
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
