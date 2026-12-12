using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Where an album's animated cover is, for a caller that holds no desktop AnimatedCoverService:
/// the server's getNoctisAnimatedCover (a phone asks for the computer's loop). The same files
/// and the same order the desktop's AnimatedCoverService.Resolve looks in, album first:
/// <list type="number">
/// <item><c>cover.mp4</c> / <c>cover.webm</c> beside the music (the user's own file),</item>
/// <item>the album's saved loop in <c>animated_covers</c>,</item>
/// <item>the loop fetched on opening the album (<c>animated_covers/cache</c>, GitHub #167),</item>
/// <item>a loop saved for one of its songs (the first song given that has one).</item>
/// </list>
/// A song's same-name clip is its music video, never its cover (AnimatedCoverService.Resolve).
/// </summary>
public static class AnimatedCoverLocator
{
    /// <summary>The loop's file types, as the desktop keeps them.</summary>
    public static readonly IReadOnlyList<string> Extensions = new[] { ".mp4", ".webm" };

    /// <summary>The names an album's own loop has beside its music: <c>cover.mp4</c>, <c>cover.webm</c>.</summary>
    public static readonly IReadOnlyList<string> SidecarNames = new[] { "cover.mp4", "cover.webm" };

    /// <summary>
    /// True when <paramref name="path"/> is an album's own loop beside its music: named like
    /// <see cref="SidecarNames"/>, in a folder that holds at least one song (an importable file
    /// that is not a video). The library must not import it as a song (12-12: ".mp4" is an
    /// importable audio extension, so every album with a cover.mp4 got a silent extra "song",
    /// filed under an album of its own). A cover.mp4 alone in a folder stays importable.
    /// </summary>
    public static bool IsAlbumLoop(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        string name;
        string? folder;
        try
        {
            name = Path.GetFileName(path);
            folder = Path.GetDirectoryName(path);
        }
        catch { return false; }
        if (string.IsNullOrEmpty(folder) || !SidecarNames.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase))) return false;
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                var ext = Path.GetExtension(file);
                if (MetadataService.SupportedExtensions.Contains(ext) && !MusicVideoClips.IsClipExtension(ext)
                    && !MetadataService.IsOwnTempFile(file))
                    return true;
            }
        }
        catch
        {
            // An unreadable folder: not known to be a loop, so it imports as before.
        }
        return false;
    }

    /// <summary>The album's loop, or null. <paramref name="albumTracks"/> are its songs (their folders
    /// and song-scoped loops are looked in), the song asked for first when there is one.</summary>
    public static string? ResolveAlbum(IPersistenceService persistence, Guid albumId, IReadOnlyList<Track> albumTracks)
    {
        try
        {
            foreach (var folder in albumTracks.Select(t => SafeFolder(t.FilePath)).Where(f => f is not null).Distinct(StringComparer.Ordinal))
                foreach (var name in SidecarNames)
                {
                    var p = Path.Combine(folder!, name);
                    if (File.Exists(p)) return p;
                }

            foreach (var ext in Extensions)
            {
                var p = persistence.GetAnimatedCoverPath(albumId, null, ext);
                if (File.Exists(p)) return p;
            }

            var cached = persistence.GetCachedAnimatedCoverPath(albumId);
            if (File.Exists(cached)) return cached;

            foreach (var track in albumTracks)
                foreach (var ext in Extensions)
                {
                    var p = persistence.GetAnimatedCoverPath(albumId, track.Id, ext);
                    if (File.Exists(p)) return p;
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // An unreadable folder: no loop rather than a failed request.
        }
        return null;
    }

    /// <summary>True when both files exist with the same size and the same SHA-256 (GitHub #287:
    /// only such copies of a loop are ever merged). Unreadable counts as different.</summary>
    public static bool SameBytes(string a, string b)
    {
        try
        {
            var x = new FileInfo(a);
            var y = new FileInfo(b);
            if (!x.Exists || !y.Exists || x.Length != y.Length) return false;
            return Hash(a).AsSpan().SequenceEqual(Hash(b));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }

        static byte[] Hash(string path)
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.SequentialScan);
            return System.Security.Cryptography.SHA256.HashData(fs);
        }
    }

    /// <summary>The loop's media type from its extension (<c>video/mp4</c> or <c>video/webm</c>).</summary>
    public static string ContentTypeFor(string path) =>
        string.Equals(Path.GetExtension(path), ".webm", StringComparison.OrdinalIgnoreCase) ? "video/webm" : "video/mp4";

    private static string? SafeFolder(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return null;
        try { return Path.GetDirectoryName(filePath) is { Length: > 0 } dir ? dir : null; }
        catch (ArgumentException) { return null; }
    }
}
