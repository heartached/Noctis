namespace Noctis.Models;

/// <summary>
/// Discord (Halil, 12-13): one song that an album lists from another release, such as a single
/// that is also on the album and on a greatest hits compilation, kept as one file. Where
/// <see cref="AlbumLink"/> borrows a whole album, this borrows one song and may say where it
/// goes. Lives in the library only (<see cref="AppSettings.AlbumSongLinks"/>); no file is copied
/// or re-tagged, and the song stays the same Track instance on every album that lists it.
/// </summary>
public sealed class AlbumSongLink : IJsonExtensible
{
    /// <summary>Members a newer Noctis saved that this build does not know, written back unchanged.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>The album that lists the song.</summary>
    public Guid AlbumId { get; set; }

    /// <summary>The song, a file of another album.</summary>
    public Guid TrackId { get; set; }

    /// <summary>The song's disc on <see cref="AlbumId"/>; 0 = the song's own.</summary>
    public int DiscNumber { get; set; }

    /// <summary>The song's number on <see cref="AlbumId"/> (the place of the copy it stands in
    /// for); 0 = the song's own number.</summary>
    public int TrackNumber { get; set; }
}
