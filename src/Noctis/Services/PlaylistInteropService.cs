using System.Text;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Deterministic m3u/m3u8 import/export.
/// </summary>
public sealed class PlaylistInteropService : IPlaylistInteropService
{
    public async Task ExportM3uAsync(string filePath, IEnumerable<Track> tracks, CancellationToken ct = default)
    {
        var baseDir = Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? string.Empty;
        // The phone's Export Playlist writes the same text (PlaylistM3uWriter), with its own paths.
        var text = PlaylistM3uWriter.Write(tracks.ToList(), track => PortablePath(baseDir, track.FilePath), ct);
        await File.WriteAllTextAsync(filePath, text, new UTF8Encoding(false), ct);
    }

    /// <summary>
    /// Relative to the playlist's own folder with forward slashes whenever a
    /// relative form exists, so the file keeps working when the library moves
    /// between machines/OSes (Syncthing, NAS shares, other players). Absolute
    /// only as a fallback (different drive/root).
    /// </summary>
    internal static string PortablePath(string baseDir, string trackPath)
    {
        // A server stream or phone document is a URI: GetFullPath read it as a file name under
        // the working folder and wrote a "../../…/http:/host/…" path no player can open.
        if (!Track.IsFilesystemPath(trackPath)) return trackPath;
        try
        {
            var full = Path.GetFullPath(trackPath);
            if (baseDir.Length == 0) return full;
            var relative = Path.GetRelativePath(baseDir, full);
            return Path.IsPathRooted(relative) ? full : relative.Replace('\\', '/');
        }
        catch (ArgumentException)
        {
            return trackPath; // invalid characters — write as stored
        }
    }

    public async Task<IReadOnlyList<Track>> ImportM3uAsync(string filePath, IReadOnlyList<Track> libraryTracks, CancellationToken ct = default)
    {
        var pathLookup = libraryTracks
            .Where(t => !string.IsNullOrWhiteSpace(t.FilePath))
            .GroupBy(t => NormalizePath(t.FilePath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var playlistDir = Path.GetDirectoryName(Path.GetFullPath(filePath)) ?? string.Empty;
        var lines = await File.ReadAllLinesAsync(filePath, ct);
        var resolved = new List<Track>(lines.Length);

        foreach (var raw in lines)
        {
            ct.ThrowIfCancellationRequested();
            var line = raw.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#')) continue;

            var candidate = DecodeM3uEntry(line);
            if (!Path.IsPathRooted(candidate))
                candidate = Path.GetFullPath(Path.Combine(playlistDir, candidate));

            if (pathLookup.TryGetValue(NormalizePath(candidate), out var track))
                resolved.Add(track);
        }

        return resolved;
    }

    // file:// URIs and percent-encoding: the shared decoder (PlaylistImportParser, which the
    // import dialog and the phone's import use too).
    private static string DecodeM3uEntry(string line) => PlaylistImportParser.DecodeM3uEntry(line);

    private static string NormalizePath(string value) =>
        value.Replace('/', '\\').Trim();
}

