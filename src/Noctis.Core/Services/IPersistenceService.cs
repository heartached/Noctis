using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Handles all file I/O for persisting application state:
/// settings, library data, playlists, queue state, and artwork cache.
/// All files are stored under %APPDATA%\Noctis\.
/// </summary>
public interface IPersistenceService
{
    /// <summary>Base directory for all persisted data.</summary>
    string DataDirectory { get; }

    // --- Settings ---
    Task<AppSettings> LoadSettingsAsync();
    Task SaveSettingsAsync(AppSettings settings);

    /// <summary>
    /// Loads the settings, lets <paramref name="change"/> set the caller's own fields, and saves
    /// them, with no other save of the file in between (PersistenceService gates the file). For
    /// writers that own a few fields: a plain load-then-save let a save from elsewhere land in
    /// the gap, and the stale copy written after it undid that save.
    /// </summary>
    async Task UpdateSettingsAsync(Action<AppSettings> change)
    {
        var settings = await LoadSettingsAsync();
        change(settings);
        await SaveSettingsAsync(settings);
    }

    /// <summary>
    /// True when settings.json existed but could not be parsed on the last load attempt.
    /// The damaged file was renamed aside and the values came from settings.json.bak, or
    /// from defaults when no usable backup existed. Unlike the library, settings stay
    /// writable — refusing to save would leave the app unable to persist anything.
    /// </summary>
    bool SettingsLoadFailed { get; }

    // --- Library ---
    Task<List<Track>?> LoadLibraryAsync();
    Task SaveLibraryAsync(List<Track> tracks);

    /// <summary>
    /// GitHub #283: writes the pending lyric edits of <paramref name="tracks"/> to the per-track lyrics
    /// store, as <see cref="SaveLibraryAsync"/> does for every track, without rewriting library.json
    /// (which holds no lyrics). False when this persistence keeps no such store: save the library instead.
    /// </summary>
    Task<bool> CommitLyricsAsync(IReadOnlyCollection<Track> tracks) => Task.FromResult(false);

    /// <summary>
    /// True when library.json existed but could not be parsed on the last load attempt.
    /// The damaged file has been renamed aside (see <see cref="LastCorruptFilePath"/>) and
    /// <see cref="SaveLibraryAsync"/> refuses to write for the rest of the session, so an
    /// empty in-memory library can never overwrite recoverable user data.
    /// </summary>
    bool LibraryLoadFailed { get; }

    /// <summary>Path the damaged file was renamed to, or null when nothing was quarantined.</summary>
    string? LastCorruptFilePath { get; }

    // --- Playlists ---
    Task<List<Playlist>> LoadPlaylistsAsync();
    Task SavePlaylistsAsync(List<Playlist> playlists);

    /// <summary>Sidebar folders made with New Folder… (playlist_folders.json): a folder is
    /// otherwise only the Folder name on its playlists, so one with none in it yet is kept
    /// here to stay on screen. Local to this data folder; playlist sync carries no folders.</summary>
    Task<List<string>> LoadPlaylistFoldersAsync() => Task.FromResult(new List<string>());
    Task SavePlaylistFoldersAsync(List<string> folders) => Task.CompletedTask;

    /// <summary>Sidebar place (as Playlist.SidebarOrder) of each saved folder while it is empty
    /// (playlist_folder_order.json): an empty folder has no playlist to carry its place, so a
    /// New Folder… put at the top (Discord 11-24, sina) or dragged stays there.</summary>
    Task<Dictionary<string, int>> LoadPlaylistFolderOrderAsync() => Task.FromResult(new Dictionary<string, int>());
    Task SavePlaylistFolderOrderAsync(Dictionary<string, int> order) => Task.CompletedTask;

    // --- Queue ---

    /// <summary>
    /// The saved queue, with any newer <see cref="SaveQueuePositionAsync"/> checkpoint for the
    /// same track already folded into <see cref="QueueState.PositionSeconds"/>.
    /// </summary>
    Task<QueueState?> LoadQueueStateAsync();

    /// <summary>Writes the queue and supersedes any position checkpoint.</summary>
    Task SaveQueueStateAsync(QueueState state);

    /// <summary>
    /// Checkpoints the playback position alone, without rewriting the queue. For hosts that
    /// checkpoint on a timer (the phone, every five seconds) where re-serializing and fsyncing
    /// the whole queue for a moved position would cost hundreds of MB of flash writes an hour.
    /// Superseded by the next <see cref="SaveQueueStateAsync"/>.
    /// </summary>
    Task SaveQueuePositionAsync(Guid? currentTrackId, double positionSeconds);

    // --- Index Cache ---
    Task<LibraryIndexCache?> LoadIndexCacheAsync();
    Task SaveIndexCacheAsync(LibraryIndexCache cache);

    // --- Artwork ---
    /// <summary>Returns the expected file path for an album's cached artwork.</summary>
    string GetArtworkPath(Guid albumId);

    /// <summary>Saves raw image bytes as the cached artwork for an album.</summary>
    void SaveArtwork(Guid albumId, byte[] imageData);

    /// <summary>As <see cref="SaveArtwork(Guid, byte[])"/>, for a picture held in part of a buffer
    /// (<see cref="PictureBytes"/>); the bytes are not kept after the call.</summary>
    void SaveArtwork(Guid albumId, ReadOnlyMemory<byte> imageData) => SaveArtwork(albumId, imageData.ToArray());

    /// <summary>As <see cref="SaveArtwork(Guid, ReadOnlyMemory{byte})"/>, for a scan or a cover rebuild:
    /// the cover may be stored as it came now and re-encoded later (<see cref="PersistenceService.CoverCacheDeferral"/>).</summary>
    void SaveArtworkForPass(Guid albumId, ReadOnlyMemory<byte> imageData) => SaveArtwork(albumId, imageData);

    /// <summary>Cache path of a track's OWN cover (<see cref="TrackArtwork"/>): the
    /// "tracks" folder beside the album covers.</summary>
    string GetTrackArtworkPath(Guid trackId) =>
        Path.Combine(Path.GetDirectoryName(GetArtworkPath(Guid.Empty)) ?? string.Empty, "tracks", $"{trackId}.jpg");

    /// <summary>Saves a track's own cover (best effort, like <see cref="SaveArtwork"/>).</summary>
    void SaveTrackArtwork(Guid trackId, byte[] imageData)
    {
        try
        {
            var path = GetTrackArtworkPath(trackId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            PersistenceService.WriteCover(path, imageData);
        }
        catch { /* Non-critical: the track just shows its album's cover */ }
    }

    /// <summary>Drops a track's own cover so it shows its album's again.</summary>
    void DeleteTrackArtwork(Guid trackId)
    {
        try { File.Delete(GetTrackArtworkPath(trackId)); }
        catch { /* Non-critical */ }
    }

    /// <summary>
    /// Returns the cache path for an animated cover.
    /// Album scope: <DataRoot>/animated_covers/<albumId>.<ext>
    /// Track scope: <DataRoot>/animated_covers/<albumId>__<trackId>.<ext>
    /// </summary>
    string GetAnimatedCoverPath(Guid albumId, Guid? trackId, string extension);

    /// <summary>
    /// Where an automatically fetched animated cover is kept (GitHub #167): a size-capped,
    /// least-recently-used cache beside the saved ones, <DataRoot>/animated_covers/cache/<albumId>.mp4.
    /// Saved covers (picked by hand, or by Find Animated Artwork) never live here, so evicting
    /// the cache can never take one of those.
    /// </summary>
    string GetCachedAnimatedCoverPath(Guid albumId)
        => Path.Combine(Path.GetDirectoryName(GetAnimatedCoverPath(albumId, null, ".mp4")) ?? string.Empty,
            "cache", $"{albumId}.mp4");

    /// <summary>Ensures the animated_covers directory exists. Idempotent.</summary>
    void EnsureAnimatedCoverDir();

    /// <summary>
    /// Deletes every stored per-track lyric text (lyrics_store) and forgets the ones held in
    /// memory (Settings › Reset Everything). The default does nothing (test doubles).
    /// </summary>
    void ClearLyricsStore() { }
}
