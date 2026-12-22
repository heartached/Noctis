namespace Noctis.Models;

/// <summary>
/// Discord (Halil, 12-17): a release that Link &amp; Save Space (or a duplicate deleted for a copy
/// on another release) took the last own file of, and that stays in the library listing the
/// kept songs (<see cref="AlbumSongLink"/>). Albums are built from their own files, and no file
/// carries this release's tags any more: its album-level facts are kept here, as they were when
/// its last file went. Lives in the library only (<see cref="AppSettings.LinkedReleases"/>); its
/// cover is kept beside it (LibraryService's linked_releases folder).
/// The rules (<see cref="Services.LinkedReleaseAlbums"/>): built only while no own file of the
/// album is shown (an own file put back wins) and while it lists at least one song.
/// </summary>
public sealed class LinkedRelease : IJsonExtensible
{
    /// <summary>Members a newer Noctis saved that this build does not know, written back unchanged.</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>The album's id (the one its songs' links name).</summary>
    public Guid AlbumId { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The album artist.</summary>
    public string Artist { get; set; } = string.Empty;

    public int Year { get; set; }

    public string Genre { get; set; } = string.Empty;

    /// <summary>The release type it had (<see cref="Album.ReleaseType"/>, resolved).</summary>
    public ReleaseType ReleaseType { get; set; } = ReleaseType.Album;

    public bool IsCompilation { get; set; }

    public bool IsExplicit { get; set; }

    /// <summary>The full release date its songs' tags carried, empty when none did.</summary>
    public string ReleaseDate { get; set; } = string.Empty;

    public string Copyright { get; set; } = string.Empty;

    /// <summary>The record label its songs' tags named.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>When its last own file went.</summary>
    public DateTime KeptUtc { get; set; }
}
