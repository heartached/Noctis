using System.Text.Json.Serialization;

namespace Noctis.Models;

/// <summary>
/// A single persisted playback event. Title/Artist are denormalized so the
/// log stays readable even after the track leaves the library.
/// </summary>
public class PlayHistoryEvent
{
    /// <summary>Members a newer Noctis saved that this build does not know, written back
    /// unchanged so an older build sharing the data folder does not erase them (GitHub #230).</summary>
    [System.Text.Json.Serialization.JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>
    /// This play's own id, the same on every computer it reaches (sync with another computer
    /// pairs plays by it, and a removed play is remembered by it). Plays logged before it existed
    /// get one from their song and time when the log loads (<see cref="Noctis.Services.PlayHistoryService"/>),
    /// written on the next save.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? Id { get; set; }

    /// <summary>
    /// The device that logged the play: a phone's or another computer's sync device id. Null is
    /// this computer: its own plays, and every play logged before devices were told apart (a
    /// phone's plays sent to this computer included; the log cannot tell those apart).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Device { get; set; }

    public Guid TrackId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public DateTime PlayedAtUtc { get; set; }

    /// <summary>True when the user skipped away before hearing half the track.</summary>
    public bool Skipped { get; set; }

    /// <summary>
    /// How long the song was actually heard in this play, in milliseconds (the phone logs it;
    /// see <see cref="Noctis.Services.PlayHistoryService.SetListened"/>). Null on events logged
    /// before it existed, and on plays the desktop logged: <see cref="Noctis.Services.PlayListening"/>
    /// estimates those.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ListenedMs { get; set; }

    /// <summary>
    /// A media-server song's album, as the Server section keys it: "&lt;connection id&gt;:&lt;server
    /// album id&gt;" (ServerAlbum.Key), so Album Roulette counts plays made in Noctis for that
    /// album (GitHub #268). Null on library plays, on events logged before it existed, and when
    /// the server did not name the album.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ServerAlbumKey { get; set; }

    /// <summary>
    /// A media-server song's album identity (album artist + title, <see cref="Track.ComputeAlbumId"/>),
    /// the identity the merged server list shares across servers. Matches the album when the
    /// server's album id changed or was unknown. Null on library plays and older events.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ServerAlbumIdentity { get; set; }

    /// <summary>
    /// The playlist the play was started from (the desktop's "Playing from" a playlist, smart ones
    /// too), for Statistics › Top Playlists (Discord 12-05). Null on every other play, on plays
    /// logged before it existed and on plays a phone reports.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? PlaylistId { get; set; }

    /// <summary>The playlist's name at the time, so the line stays readable after it is renamed
    /// or deleted (as <see cref="Title"/> and <see cref="Artist"/> are).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlaylistName { get; set; }
}
