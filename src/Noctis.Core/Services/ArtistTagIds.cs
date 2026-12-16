using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// The artist's MusicBrainz id as the songs' own tags give it (Picard and beets write them), so
/// an artist lookup by id needs no name search and can never pick a namesake. Read from a few
/// of the artist's files only when a lookup is about to be made.
/// </summary>
public static class ArtistTagIds
{
    /// <summary>How many of the artist's files are opened at most.</summary>
    public const int MaxFiles = 3;

    /// <summary>
    /// The id the tags agree on: the album artist id of songs whose album artist is exactly
    /// <paramref name="artistName"/>, else the artist id of songs whose artist is exactly it and
    /// that carry one id only (a song by several artists lists several). Null when the files
    /// carry none, cannot be read, or disagree.
    /// </summary>
    public static string? MusicBrainzArtistId(IEnumerable<Track> tracks, string artistName)
    {
        var name = artistName.Trim();
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var opened = 0;
        foreach (var track in tracks)
        {
            if (opened >= MaxFiles) break;
            var asAlbumArtist = string.Equals(track.AlbumArtist?.Trim(), name, StringComparison.OrdinalIgnoreCase);
            var asArtist = string.Equals(track.Artist?.Trim(), name, StringComparison.OrdinalIgnoreCase);
            if (!asAlbumArtist && !asArtist) continue;
            if (string.IsNullOrEmpty(track.FilePath) || !File.Exists(track.FilePath)) continue;
            opened++;
            try
            {
                using var file = TagLib.File.Create(track.FilePath);
                var id = asAlbumArtist ? Single(file.Tag.MusicBrainzReleaseArtistId) : null;
                id ??= asArtist ? Single(file.Tag.MusicBrainzArtistId) : null;
                if (id != null) found.Add(id);
            }
            catch (Exception ex)
            {
                DebugLog.Write("Artist", $"Reading an artist id from the tags failed: {ex.GetType().Name}");
            }
        }
        return found.Count == 1 ? found.First().ToLowerInvariant() : null;
    }

    /// <summary>One id, or null for none or several ("id1/id2", "id1; id2").</summary>
    internal static string? Single(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var parts = value.Split(new[] { '/', ';', ',' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length == 1 && Guid.TryParse(parts[0], out _) ? parts[0] : null;
    }
}
