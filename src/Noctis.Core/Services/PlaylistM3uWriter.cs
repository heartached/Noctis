using System.Text;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// An .m3u8 playlist's text, as Export Playlist writes it on the desktop (PlaylistInteropService)
/// and on the phone: "#EXTM3U", then per song "#EXTINF:seconds,Artist - Title" and the line the
/// caller makes of its path. The #EXTINF line is what an importer falls back to when the path is
/// not one it has (Noctis's FuzzyTrackMatcher matches it by title and artist).
/// </summary>
public static class PlaylistM3uWriter
{
    public static string Write(IEnumerable<Track> tracks, Func<Track, string> pathLine, CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#EXTM3U");
        foreach (var track in tracks)
        {
            ct.ThrowIfCancellationRequested();
            var seconds = (int)Math.Round(track.Duration.TotalSeconds);
            sb.AppendLine($"#EXTINF:{seconds},{SanitizeExtinfField(track.Artist)} - {SanitizeExtinfField(track.Title)}");
            sb.AppendLine(SanitizePathLine(pathLine(track)));
        }
        return sb.ToString();
    }

    // Tag text goes into a line-oriented format: a CR/LF embedded in an Artist/
    // Title tag would inject attacker-chosen lines (including entry paths) into
    // the exported playlist. A leading '#' is stripped so a tag can't pose as a
    // directive either. Titles with newlines are already malformed for m3u.
    internal static string SanitizeExtinfField(string? value)
        => string.IsNullOrEmpty(value)
            ? string.Empty
            : value.Replace("\r", string.Empty).Replace("\n", string.Empty).TrimStart('#');

    /// <summary>A path line stays one line (a file name may hold a line break on Linux and Android).</summary>
    private static string SanitizePathLine(string value) =>
        value.Replace("\r", string.Empty).Replace("\n", string.Empty);

    /// <summary>
    /// An Android document URI as the file's path on the phone, which other players and file
    /// managers read: "content://…/document/primary%3AMusic%2FA%2F01.flac" is
    /// "/storage/emulated/0/Music/A/01.flac", one on a card ("1A2B-3C4D:Music/…") is
    /// "/storage/1A2B-3C4D/Music/…". Anything else (a MediaStore id, a computer's song, a plain
    /// path) comes back as it is.
    /// </summary>
    public static string AndroidStoragePath(string path)
    {
        if (!path.StartsWith("content://", StringComparison.OrdinalIgnoreCase)) return path;
        var doc = path.LastIndexOf("/document/", StringComparison.Ordinal);
        if (doc < 0) return path;
        string id;
        try { id = Uri.UnescapeDataString(path[(doc + "/document/".Length)..]); }
        catch (UriFormatException) { return path; }
        var colon = id.IndexOf(':');
        if (colon <= 0) return path;
        var volume = id[..colon];
        var rest = id[(colon + 1)..].Replace('\\', '/').TrimStart('/');
        // "home" is the Documents folder of primary storage (DocumentsUI's own root).
        var root = volume switch
        {
            "primary" => "/storage/emulated/0",
            "home" => "/storage/emulated/0/Documents",
            _ when volume.All(c => char.IsAsciiHexDigit(c) || c == '-') => "/storage/" + volume,
            _ => null,
        };
        return root == null ? path : rest.Length == 0 ? root : root + "/" + rest;
    }
}
