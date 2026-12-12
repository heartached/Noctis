namespace Noctis.Services.Server;

/// <summary>
/// Guest accounts (Discord 12-10, Halil: "Host/Client Streaming Mode"): a friend signs in to the
/// owner's library with an account of their own that can browse and play it and do nothing
/// else. Every other account on this server writes into the one library it serves (favourites,
/// play counts, playlists, uploads, the play queue, the computer's player), so until 12-12
/// sharing the library meant handing out an account that could change all of it.
/// <para>
/// The rule is an allow-list checked once, after authentication and before any handler
/// (<see cref="GuestMay"/>): a method added to the server later is refused to guests until it
/// is named here.
/// </para>
/// </summary>
public sealed partial class NoctisServer
{
    internal enum GuestVerdict
    {
        Allowed,
        /// <summary>Answered "ok" and not done: calls a player makes on its own (a play
        /// report, saving its queue) that must not fail in the friend's app.</summary>
        Ignored,
        Refused,
    }

    /// <summary>What a guest may call: reading the catalogue, playing, covers and lyrics.</summary>
    private static readonly HashSet<string> GuestMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "ping", "getLicense", "getOpenSubsonicExtensions", "getMusicFolders", "getUser",
        "getArtists", "getIndexes", "getArtist", "getMusicDirectory", "getAlbum", "getSong",
        "getAlbumList", "getAlbumList2", "getRandomSongs", "getGenres", "getSongsByGenre",
        "search2", "search3", "getStarred", "getStarred2", "getPlaylists", "getPlaylist",
        "getArtistInfo", "getArtistInfo2", "getAlbumInfo", "getAlbumInfo2", "getScanStatus",
        "getLyrics", "getNoctisLyrics", "getBookmarks", "getInternetRadioStations", "getPodcasts",
        "stream", "getCoverArt", "getNoctisPlaylistCover", "getNoctisAnimatedCover",
    };

    /// <summary>Accepted from a guest and dropped: the plays, the play queue.</summary>
    private static readonly HashSet<string> GuestIgnoredMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "scrobble", "savePlayQueue", "getPlayQueue",
    };

    internal static GuestVerdict GuestMay(string method, ServerUser guest)
    {
        if (method.Equals("download", StringComparison.OrdinalIgnoreCase))
            return guest.CanDownload ? GuestVerdict.Allowed : GuestVerdict.Refused;
        if (GuestMethods.Contains(method)) return GuestVerdict.Allowed;
        return GuestIgnoredMethods.Contains(method) ? GuestVerdict.Ignored : GuestVerdict.Refused;
    }

    /// <summary>The owner's account: the admin, else the first account that is not a guest.
    /// Never a guest, also when a guest is the only account left.</summary>
    public static ServerUser? MainAccount(IReadOnlyList<ServerUser> users) =>
        users.FirstOrDefault(u => u.IsAdmin && !u.IsGuest) ?? users.FirstOrDefault(u => !u.IsGuest);
}
