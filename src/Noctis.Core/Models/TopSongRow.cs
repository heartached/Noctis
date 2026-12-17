namespace Noctis.Models;

/// <summary>
/// Display row for the Home tab's ranked "Most Listened To" list:
/// a track plus its 1-based rank by play count.
/// </summary>
public sealed class TopSongRow
{
    public required Track Track { get; init; }

    /// <summary>1-based rank by play count (or position in the recent-play list).</summary>
    public int Rank { get; init; }

    /// <summary>
    /// True for Home's "Last Played" chart, which shares the row template with "Most
    /// Played": the numeral is a plain position (no podium) and a click queues the
    /// last-played list rather than the top-songs list.
    /// </summary>
    public bool IsLastPlayed { get; init; }

    /// <summary>Podium tints for the rank numeral (Home, Albums artist rows, Artist page):
    /// #1 gold, #2 silver, #3 bronze; everything below stays the dim default.</summary>
    public bool IsTop => !IsLastPlayed && Rank == 1;
    public bool IsSecond => !IsLastPlayed && Rank == 2;
    public bool IsThird => !IsLastPlayed && Rank == 3;

    /// <summary>Artist page "Top Songs" subtitle: "Album · Year".</summary>
    public string AlbumYearText => Track.DisplayYear > 0 && Track.Album.Length > 0
        ? $"{Track.Album} · {Track.DisplayYear}"
        : SubtitleText;

    /// <summary>Artist page, Songs by album: set on the first song of each album, which shows the
    /// album's line above it.</summary>
    public Album? GroupAlbum { get; init; }

    /// <summary>Song row subtitle: the release year (same tag the album page prints), falling
    /// back to the album name for untagged files.</summary>
    public string SubtitleText => Track.DisplayYear > 0 ? Track.DisplayYear.ToString() : Track.Album;
}
