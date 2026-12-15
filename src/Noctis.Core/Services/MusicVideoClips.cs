namespace Noctis.Services;

/// <summary>
/// Which files are a song's music video clip (Discord, aaron 09-15): a video named like an audio
/// file beside it, or in a <c>videos</c> folder beside it. The lyrics page plays such a clip with
/// the song (Helpers.MusicVideoLocator); the library must not also import it as a song of its own
/// (12-01: an .mp4 clip is an importable audio extension, so every clip next to a song came in as
/// a second song with the song's title). A video with no audio file of its name stays importable.
/// </summary>
public static class MusicVideoClips
{
    /// <summary>The clip extensions, in the order the lyrics page prefers them.</summary>
    public static readonly string[] Extensions = { ".mp4", ".m4v", ".mov", ".mkv", ".webm" };

    /// <summary>The folder beside the songs that may hold their clips.</summary>
    public static readonly string[] SubFolders = { "videos", "Videos", "video", "Video" };

    private static readonly EnumerationOptions MatchAnyCase = new()
    {
        MatchCasing = MatchCasing.CaseInsensitive,
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
    };

    public static bool IsClipExtension(string? extension) =>
        !string.IsNullOrEmpty(extension) && Extensions.Any(e => e.Equals(extension, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True when <paramref name="path"/> is a song's clip: a clip extension, and an audio file (an
    /// importable extension that is not itself a clip extension) of the same base name in its
    /// folder, or in the folder above when it sits in a <see cref="SubFolders"/> folder. One folder
    /// listing per check; files of other extensions return at once without touching the disk.
    /// </summary>
    public static bool IsSongClip(string? path)
    {
        if (string.IsNullOrEmpty(path) || !IsClipExtension(Path.GetExtension(path))) return false;
        string? folder;
        string stem;
        try
        {
            folder = Path.GetDirectoryName(path);
            stem = Path.GetFileNameWithoutExtension(path);
        }
        catch { return false; }
        if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(stem)) return false;
        if (HasAudioNamed(folder, stem)) return true;
        var name = Path.GetFileName(folder);
        return SubFolders.Any(s => s.Equals(name, StringComparison.OrdinalIgnoreCase))
               && Path.GetDirectoryName(folder) is { Length: > 0 } parent
               && HasAudioNamed(parent, stem);
    }

    /// <summary>
    /// The desktop scan's two rules (<see cref="IsSongClip"/>, <see cref="AnimatedCoverLocator.IsAlbumLoop"/>)
    /// for a scan that lists folders itself and has no paths to look at (the phone's SAF folders,
    /// 12-13): true when <paramref name="name"/>, a file of a folder holding <paramref name="folderNames"/>,
    /// is a song's clip (a clip named like an audio file there, or, in a <see cref="SubFolders"/>
    /// folder named <paramref name="folderName"/>, like one of <paramref name="parentNames"/>, the
    /// folder above) or the album's loop (<c>cover.mp4</c> / <c>.webm</c> beside a song).
    /// </summary>
    public static bool IsNotASongInListing(string name, IReadOnlyCollection<string> folderNames,
        string? folderName = null, IReadOnlyCollection<string>? parentNames = null)
    {
        if (string.IsNullOrEmpty(name) || !IsClipExtension(Path.GetExtension(name))) return false;
        if (AnimatedCoverLocator.SidecarNames.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)))
            return folderNames.Any(IsAudioName);
        var stem = Path.GetFileNameWithoutExtension(name);
        if (stem.Length == 0) return false;
        if (HasAudioNamed(folderNames, stem)) return true;
        return parentNames != null && folderName != null
               && SubFolders.Any(s => s.Equals(folderName, StringComparison.OrdinalIgnoreCase))
               && HasAudioNamed(parentNames, stem);
    }

    private static bool IsAudioName(string name)
    {
        var ext = Path.GetExtension(name);
        return MetadataService.SupportedExtensions.Contains(ext) && !IsClipExtension(ext) && !MetadataService.IsOwnTempFile(name);
    }

    private static bool HasAudioNamed(IEnumerable<string> names, string stem)
        => names.Any(n => IsAudioName(n) && Path.GetFileNameWithoutExtension(n).Equals(stem, StringComparison.OrdinalIgnoreCase));

    private static bool HasAudioNamed(string folder, string stem)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, stem + ".*", MatchAnyCase))
            {
                var ext = Path.GetExtension(file);
                if (!Path.GetFileNameWithoutExtension(file).Equals(stem, StringComparison.OrdinalIgnoreCase)) continue;
                if (MetadataService.SupportedExtensions.Contains(ext) && !IsClipExtension(ext)
                    && !MetadataService.IsOwnTempFile(file))
                    return true;
            }
        }
        catch
        {
            // An unreadable folder: not known to be a clip, so it imports as before.
        }
        return false;
    }
}
