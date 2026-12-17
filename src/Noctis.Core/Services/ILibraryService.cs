using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Manages the music library: scanning folders, building track/album/artist indexes.
/// </summary>
public interface ILibraryService
{
    /// <summary>All tracks in the library, minus those under a hidden folder
    /// (<see cref="HiddenFolders"/>) and those waiting in the Inbox (<see cref="InboxTracks"/>).
    /// Albums, artists and <see cref="GetTrackById"/> follow it (GetTrackById also finds
    /// Inbox songs).</summary>
    IReadOnlyList<Track> Tracks { get; }

    /// <summary>Every track, hidden folders and the Inbox included — for the Folders view (which
    /// must keep showing a hidden folder so it can be shown again) and file bookkeeping.</summary>
    IReadOnlyList<Track> AllTracks => Tracks;

    /// <summary>Folders hidden from the library (AppSettings.HiddenLibraryFolders).</summary>
    IReadOnlyList<string> HiddenFolders => Array.Empty<string>();

    /// <summary>
    /// Hides (or shows again) every track under <paramref name="folderPath"/>, at any depth.
    /// Nothing is deleted or rescanned: the setting is saved, the indexes rebuild from the
    /// tracks already in memory and <see cref="LibraryUpdated"/> fires.
    /// </summary>
    Task SetFolderHiddenAsync(string folderPath, bool hidden) => Task.CompletedTask;

    /// <summary>
    /// Music folders whose drive is away right now (Settings › Hide songs when their drive is
    /// disconnected). Never saved: the app finds them again at start.
    /// </summary>
    IReadOnlyList<string> OfflineFolders => Array.Empty<string>();

    /// <summary>
    /// The songs under <see cref="OfflineFolders"/> (minus hidden folders). Out of
    /// <see cref="Tracks"/>, albums and artists, but <see cref="GetTrackById"/> still finds them
    /// (the queue, playlists, plays and sync must never take them for deleted songs).
    /// </summary>
    IReadOnlyList<Track> OfflineTracks => Array.Empty<Track>();

    /// <summary>True for a song in <see cref="OfflineTracks"/>: lists that resolve ids
    /// (playlists, Home's played rows) leave it out while its drive is away.</summary>
    bool IsOffline(Guid trackId) => false;

    /// <summary>
    /// Takes the songs under <paramref name="folders"/> out of every list (an empty set brings
    /// them all back). Nothing is deleted, rescanned or saved: the indexes rebuild from the
    /// tracks in memory and <see cref="LibraryUpdated"/> fires. No-op when the set is unchanged.
    /// </summary>
    Task SetOfflineFoldersAsync(IReadOnlyCollection<string> folders) => Task.CompletedTask;

    /// <summary>The volume each music folder was last seen on (null: not kept).</summary>
    FolderVolumes? FolderVolumes => null;

    /// <summary>A scan kept these music folders away because they are on another volume than
    /// before (another card in the slot): their songs stay hidden, as they were.</summary>
    event EventHandler<string[]>? FoldersHeldBack { add { } remove { } }

    /// <summary>The paths of the library's own songs under <paramref name="folder"/>.</summary>
    IReadOnlyList<string> KnownFilesUnder(string folder) => Array.Empty<string>();

    /// <summary>Songs of a whole drive stored as "W:Artist\song.mp3" before 12-16 got their full path
    /// and id as the library loaded: old id → new id, for what the library does not reach (the play
    /// log). Empty when nothing was healed.</summary>
    IReadOnlyDictionary<Guid, Guid> HealedTrackIds => new Dictionary<Guid, Guid>();

    /// <summary>The play log follows <see cref="HealedTrackIds"/> now: the ids need not be applied again.</summary>
    Task ForgetHealedTrackIdsAsync() => Task.CompletedTask;

    /// <summary>
    /// <see cref="ScanAsync"/> over <paramref name="folder"/> alone (one of <paramref name="folders"/>,
    /// the music folders): its new, changed and removed files apply; every other song stays as it
    /// is, nothing else is walked (a drive come back must not wake the others).
    /// </summary>
    Task RescanFolderAsync(IEnumerable<string> folders, string folder, CancellationToken ct = default) => Task.CompletedTask;

    /// <summary>
    /// Songs waiting in the Inbox (<see cref="Track.IsInInbox"/>, AppSettings.InboxEnabled),
    /// minus those under a hidden folder. They are not in <see cref="Tracks"/>, albums or
    /// artists, but <see cref="GetTrackById"/> still finds them so they play, queue and
    /// survive a restart like any other song.
    /// </summary>
    IReadOnlyList<Track> InboxTracks => Array.Empty<Track>();

    /// <summary>
    /// Moves the given Inbox songs into the library (ids not in the Inbox are ignored):
    /// clears the mark, stamps <see cref="Track.DateAdded"/>, rebuilds, saves and raises
    /// <see cref="LibraryUpdated"/>. Turning the Inbox off passes every Inbox id.
    /// </summary>
    Task AcceptInboxTracksAsync(IEnumerable<Guid> ids) => Task.CompletedTask;

    /// <summary>
    /// <see cref="ImportFilesAsync"/> for files the folder watcher found on its own (not a
    /// drop, download or conversion the user started): with the Inbox on, a new song under a
    /// music folder that already holds songs lands in the Inbox.
    /// </summary>
    Task ImportDiscoveredFilesAsync(IEnumerable<string> filePaths, CancellationToken ct = default)
        => ImportFilesAsync(filePaths, ct);

    /// <summary>
    /// <see cref="ImportFilesAsync"/> for files dropped on Noctis: with "Skip songs you already
    /// have" on (AppSettings.SkipKnownSongs), a file that is the same song as one in the library
    /// stays out. Returns each file that stayed out with the path of the copy it stayed out for
    /// (a drop onto a playlist puts that copy in its place).
    /// </summary>
    async Task<IReadOnlyDictionary<string, string>> ImportDroppedFilesAsync(IEnumerable<string> filePaths,
        CancellationToken ct = default, IProgress<int>? progress = null)
    {
        await ImportFilesAsync(filePaths, ct, progress);
        return new Dictionary<string, string>();
    }

    /// <summary>
    /// "Skip songs you already have" for a drop that moves its files into the Imports folder: the
    /// files (not in the library yet) that are the same song as one in it, asked before anything
    /// is moved, each with the path of the copy it stays out for. Empty while the setting is off.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> FindSongsYouHaveAsync(IReadOnlyCollection<string> filePaths,
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

    /// <summary>A scan or import left out this many files with "Skip songs you already have" on
    /// (raised only when there were some).</summary>
    event EventHandler<int>? KnownSongsSkipped { add { } remove { } }

    /// <summary>All albums, aggregated from tracks.</summary>
    IReadOnlyList<Album> Albums { get; }

    /// <summary>All artists, aggregated from tracks.</summary>
    IReadOnlyList<Artist> Artists { get; }

    /// <summary>Fires when a library scan completes (full or incremental).</summary>
    event EventHandler? LibraryUpdated;

    /// <summary>Fires during scanning with progress info (current file count).</summary>
    event EventHandler<int>? ScanProgress;

    /// <summary>
    /// True while a scan/import is surfacing partial snapshots (the progressive fill):
    /// <see cref="LibraryUpdated"/> then carries only the tracks found so far, so a
    /// missing id is "not scanned yet", not "deleted". Consumers that treat a missing
    /// track as removed (the player's queue purge) must wait for the authoritative
    /// publish, which arrives with this false (GitHub #72).
    /// </summary>
    bool IsPublishingPartial => false;

    /// <summary>
    /// True for the whole of a folder scan, first publish to last: <see cref="Tracks"/> may be a
    /// partial list (<see cref="IsPublishingPartial"/>) or one the scan is about to replace.
    /// The Noctis Server reports it (getScanStatus) so a phone never takes a song missing from
    /// a mid-scan catalog for a deleted one.
    /// </summary>
    bool IsScanning => IsPublishingPartial;

    /// <summary>Fires when track favorites have been toggled (lightweight, no re-index).</summary>
    event EventHandler? FavoritesChanged;

    /// <summary>
    /// Fires when the library itself rewrote the configured music-folder list (a root that
    /// no longer exists on disk and contributes no tracks is dropped). Carries the new
    /// list, so Settings doesn't have to re-read settings.json to notice.
    /// </summary>
    event EventHandler<List<string>>? MusicFoldersChanged;

    /// <summary>
    /// Fires when a scan found configured music folders unavailable (offline drive /
    /// unreachable share). Carries the missing root paths. The scan was abandoned and the
    /// library left untouched, or (LibraryService.ScanPastUnavailableFolders, the phone) their
    /// songs were kept as they were and the other folders applied.
    /// </summary>
    event EventHandler<string[]>? ScanAborted;

    /// <summary>
    /// Fires once a scan or import has published tracks for files the library did not know
    /// before (re-read known files are not included). Raised on the scan's thread, after
    /// <see cref="LibraryUpdated"/>. Drives the automatic ReplayGain scan (GitHub #148).
    /// </summary>
    event EventHandler<IReadOnlyList<Track>>? TracksAdded { add { } remove { } }

    /// <summary>
    /// Scans configured music folders for audio files.
    /// Reads metadata, extracts artwork, and builds the library index.
    /// </summary>
    Task ScanAsync(IEnumerable<string> folders, CancellationToken ct = default);

    /// <summary>
    /// Cancels any in-flight scan and flushes whatever has been scanned so far to
    /// disk — merged with the existing library, so no already-known track is dropped —
    /// so the next launch resumes the scan incrementally instead of restarting it.
    /// Returns once the checkpoint is persisted or <paramref name="timeout"/> elapses.
    /// No-op when no scan is running.
    /// </summary>
    Task PauseActiveScanForShutdownAsync(TimeSpan timeout);

    /// <summary>
    /// Imports specific audio files into the existing library without a full-folder rescan.
    /// Existing tracks are updated if the source file has changed.
    /// <paramref name="progress"/> receives the 1-based count of files processed so far.
    /// </summary>
    Task ImportFilesAsync(IEnumerable<string> filePaths, CancellationToken ct = default, IProgress<int>? progress = null);

    /// <summary>Looks up a track by its ID. Returns null if not found.</summary>
    Track? GetTrackById(Guid id);

    /// <summary>Looks up an album by its ID. Returns null if not found.</summary>
    Album? GetAlbumById(Guid id);

    /// <summary>Gets all albums for a specific artist name.</summary>
    IReadOnlyList<Album> GetAlbumsByArtist(string artistName);

    /// <summary>Removes a track from the library by ID (does not delete the file).</summary>
    Task RemoveTrackAsync(Guid id);

    /// <summary>Removes multiple tracks from the library in a single batch (one rebuild + save).</summary>
    Task RemoveTracksAsync(IEnumerable<Guid> ids);

    /// <summary>
    /// A music folder was taken out of the list: its songs leave the library now, not only when
    /// the rescan that follows finishes. That rescan can take minutes, a desktop scan that finds
    /// any folder unreachable is abandoned, and a quit mid-scan saves a checkpoint that keeps every
    /// song it started with, so the songs stayed. Songs still under one of
    /// <paramref name="remainingFolders"/> (or a folder include rule), songs added on their own and
    /// the phone's desktop songs stay. Nothing is excluded and the user-state journal is kept, so
    /// adding the folder again brings the songs back with their play counts, ratings and favorites.
    /// </summary>
    Task RemoveFolderTracksAsync(string folder, IReadOnlyCollection<string> remainingFolders) => Task.CompletedTask;

    /// <summary>
    /// Phone app: replaces the whole <see cref="SourceType.NoctisServer"/> set (the signed-in
    /// desktop's songs) with <paramref name="tracks"/>; local tracks are untouched. A song
    /// already present keeps its instance when its catalog metadata is unchanged, or keeps its
    /// phone-side user state when it changed (rescan rule); a new song takes the state it
    /// arrives with, which is also written to the user-state journal. Rebuilds, saves and
    /// raises <see cref="LibraryUpdated"/> — unless nothing changed, when it does none of that.
    /// Waits for a running scan to finish.
    /// </summary>
    Task ReplaceRemoteTracksAsync(IReadOnlyCollection<Track> tracks, CancellationToken ct = default)
        => throw new NotSupportedException();

    /// <summary>Phone app sign-out: drops every <see cref="SourceType.NoctisServer"/> track but those
    /// in <paramref name="keep"/> (downloads a sign-out keeps; null = none), and covers no remaining
    /// track uses; rebuilds, saves, raises <see cref="LibraryUpdated"/>.</summary>
    Task RemoveRemoteTracksAsync(IReadOnlySet<Guid>? keep = null) => throw new NotSupportedException();

    /// <summary>
    /// Updates the on-disk location of tracks that have been moved/renamed, preserving
    /// each track's user state (favorites, play count, rating). Because track IDs are
    /// derived from the file path, IDs are recomputed; the returned map (old ID → new ID)
    /// lets callers fix up references such as playlist track lists.
    /// </summary>
    Task<IReadOnlyDictionary<Guid, Guid>> RelocateTracksAsync(
        IReadOnlyList<(string oldPath, string newPath)> moves, CancellationToken ct = default);

    /// <summary>Loads the library from persisted JSON data.</summary>
    Task LoadAsync();

    /// <summary>Saves the current library state to JSON.</summary>
    Task SaveAsync();

    /// <summary>
    /// GitHub #283: persists lyrics just assigned to <paramref name="tracks"/> (and nothing else changed).
    /// Lyrics live in their own store, not in library.json, so this does not rewrite the whole library
    /// file as <see cref="SaveAsync"/> does (a background lyrics lookup did that after every 200 songs).
    /// </summary>
    Task SaveLyricsAsync(IReadOnlyCollection<Track> tracks) => SaveAsync();

    /// <summary>
    /// Persists a pure user-state change (rating, favorite, play count, snooze,
    /// saved position) for the given tracks as small journal rows in library.db
    /// instead of re-serializing the entire library.json. The journal overlays the
    /// JSON on load (journal wins), and the JSON catches up on the next structural
    /// save (scan, metadata edit, shutdown flush). Falls back to a full JSON save
    /// when the journal is unavailable so a broken library.db never loses a rating.
    /// Call this — not <see cref="SaveAsync"/> — after mutating any of those fields.
    /// </summary>
    Task SaveTrackUserStateAsync(IReadOnlyCollection<Track> tracks);

    /// <summary>Clears all tracks, albums, and artists from the library and persists the empty state.</summary>
    Task ClearAsync();

    /// <summary>Rebuilds indexes and durable library index storage from current persisted state.</summary>
    Task RebuildIndexAsync(CancellationToken ct = default);

    /// <summary>Raises the FavoritesChanged event to notify subscribers.</summary>
    void NotifyFavoritesChanged();

    /// <summary>
    /// Same as <see cref="NotifyFavoritesChanged()"/> but only re-raises album state for
    /// the albums owning <paramref name="changed"/> — a full sweep is two PropertyChanged
    /// raises per album in the library for a single heart click.
    /// </summary>
    void NotifyFavoritesChanged(IReadOnlyCollection<Track>? changed);

    /// <summary>Sets a 0-5 star rating on the given tracks, saves the library, and writes the file tags.</summary>
    Task SetTracksRatingAsync(IReadOnlyList<Track> tracks, int rating);
    /// <summary>GitHub #74: set (null/blank clears) the user badge on the tracks.</summary>
    Task SetTracksBadgeAsync(IReadOnlyList<Track> tracks, string? badge);
    /// <summary>Badge names in use across the library, sorted, de-duplicated case-insensitively.</summary>
    IReadOnlyList<string> GetBadgeNames();

    /// <summary>Sets the "not liked" flag on the given tracks, saves the library, and writes the file tags.</summary>
    Task SetTracksDislikedAsync(IReadOnlyList<Track> tracks, bool isDisliked);

    /// <summary>Sets/clears the snooze expiry on the given tracks and saves the library.</summary>
    Task SetTracksSnoozedAsync(IReadOnlyList<Track> tracks, DateTime? until);

    /// <summary>
    /// User state from another device (sync) as one change: <paramref name="apply"/> sets every
    /// field, then one save (so one sync-ledger record, of the whole new state) and the file tags
    /// when the rating or "not liked" changed. A save per field let the ledger's background record
    /// catch the track half applied and stamp the old rating as a newer change of this computer.
    /// </summary>
    Task ApplyTrackUserStateAsync(Track track, Action<Track> apply)
    {
        apply(track);
        return SaveTrackUserStateAsync(new[] { track });
    }

    /// <summary>Rebuilds indexes and raises LibraryUpdated after a track's metadata has been edited.</summary>
    void NotifyMetadataChanged();

    /// <summary>
    /// GitHub #178 "Group into One Album": files <paramref name="tracks"/> under one album named
    /// <paramref name="album"/> by <paramref name="albumArtist"/>. Written to each file's Album and
    /// Album Artist tags so it survives rescans and other apps; a file that cannot be written
    /// (read-only, held open, a stream) still moves in the library and is listed in the result.
    /// Cached covers follow to the new album. Rebuilds, saves and raises LibraryUpdated.
    /// </summary>
    Task<AlbumGroupResult> GroupIntoAlbumAsync(IReadOnlyList<Track> tracks, string album, string albumArtist,
        CancellationToken ct = default) => Task.FromResult(new AlbumGroupResult(Guid.Empty, 0, Array.Empty<string>()));

    /// <summary>
    /// GitHub #239 "Move to Album": moves <paramref name="tracks"/> (in this order) into the
    /// album named <paramref name="album"/> by <paramref name="albumArtist"/>: an existing one
    /// (matched as albums are, case-insensitively; its own spelling is kept) or a new one, which
    /// exists from then on because its songs name it. The files get the album's tags
    /// (<see cref="AlbumMove"/>); songs already on it are left alone. Failures, cover carry,
    /// rebuild, save and LibraryUpdated as <see cref="GroupIntoAlbumAsync"/>.
    /// </summary>
    Task<AlbumGroupResult> MoveToAlbumAsync(IReadOnlyList<Track> tracks, string album, string albumArtist,
        CancellationToken ct = default) => Task.FromResult(new AlbumGroupResult(Guid.Empty, 0, Array.Empty<string>()));

    /// <summary>
    /// Undo Grouping (Discord 11-27): puts the songs of <paramref name="tracks"/> that a
    /// <see cref="GroupIntoAlbumAsync"/> or <see cref="MoveToAlbumAsync"/> changed back on what
    /// they had before (<see cref="AlbumUndo"/>), in the library and in the files. Songs edited
    /// since, or grouped by older builds, are left alone. Failures, cover carry, rebuild, save and
    /// LibraryUpdated as <see cref="GroupIntoAlbumAsync"/>; the result's Grouped is how many songs
    /// went back.
    /// </summary>
    Task<AlbumGroupResult> UndoAlbumGroupingAsync(IReadOnlyList<Track> tracks, CancellationToken ct = default)
        => Task.FromResult(new AlbumGroupResult(Guid.Empty, 0, Array.Empty<string>()));

    /// <summary>GitHub #193: whether the automatic album grouping (#178) is on.</summary>
    bool AlbumGroupingEnabled => true;

    /// <summary>Albums that also list another album's songs (<see cref="Services.AlbumLinks"/>).</summary>
    IReadOnlyList<AlbumLink> AlbumLinks => Array.Empty<AlbumLink>();

    /// <summary>Makes <paramref name="albumId"/> list <paramref name="sourceAlbumId"/>'s songs too
    /// (a deluxe edition and its original): saved, rebuilt, LibraryUpdated. No file changes.</summary>
    Task LinkAlbumTracksAsync(Guid albumId, Guid sourceAlbumId) => Task.CompletedTask;

    /// <summary>Undoes <see cref="LinkAlbumTracksAsync"/>.</summary>
    Task UnlinkAlbumTracksAsync(Guid albumId, Guid sourceAlbumId) => Task.CompletedTask;

    /// <summary>Replaces every link at once (the phone takes the computer's links at each sync):
    /// saved, rebuilt, LibraryUpdated; nothing happens when they are the same.</summary>
    Task SetAlbumLinksAsync(IReadOnlyList<AlbumLink> links) => Task.CompletedTask;

    /// <summary>Single songs an album lists from another release (<see cref="AlbumSongLink"/>).</summary>
    IReadOnlyList<AlbumSongLink> AlbumSongLinks => Array.Empty<AlbumSongLink>();

    /// <summary>Makes each link's album list its song too, at the link's place when it names one
    /// (a newer link for the same album and song replaces the older): saved, rebuilt,
    /// LibraryUpdated once. No file changes.</summary>
    Task LinkAlbumSongsAsync(IReadOnlyList<AlbumSongLink> links) => Task.CompletedTask;

    /// <summary>Undoes one song link of <see cref="LinkAlbumSongsAsync"/>.</summary>
    Task UnlinkAlbumSongAsync(Guid albumId, Guid trackId) => Task.CompletedTask;

    /// <summary>Replaces every song link at once (the phone takes the computer's at each sync):
    /// saved, rebuilt, LibraryUpdated; nothing happens when they are the same.</summary>
    Task SetAlbumSongLinksAsync(IReadOnlyList<AlbumSongLink> links) => Task.CompletedTask;

    /// <summary>Releases kept by their song links after their last own file went
    /// (<see cref="LinkedRelease"/>, <see cref="Services.LinkedReleaseAlbums"/>).</summary>
    IReadOnlyList<LinkedRelease> LinkedReleases => Array.Empty<LinkedRelease>();

    /// <summary>The album's cover as it is now: its cached cover, else the picture its own files
    /// carry (read before those files go); null when it has none.</summary>
    byte[]? ReadAlbumCover(Guid albumId) => null;

    /// <summary>
    /// Link &amp; Save Space took the last own files of <paramref name="releases"/>: they stay in
    /// the library with these facts and <paramref name="covers"/> (by album id), listing the songs
    /// of <paramref name="links"/>. Removes <paramref name="ids"/> as <see cref="RemoveTracksAsync"/>
    /// does, but the kept releases' covers and links stay; then adds <paramref name="links"/> as
    /// <see cref="LinkAlbumSongsAsync"/>. One rebuild, one LibraryUpdated. No file is touched here.
    /// </summary>
    async Task RemoveTracksKeepingReleasesAsync(IReadOnlyCollection<Guid> ids, IReadOnlyList<LinkedRelease> releases,
        IReadOnlyList<AlbumSongLink> links, IReadOnlyDictionary<Guid, byte[]>? covers = null)
    {
        await RemoveTracksAsync(ids);
        if (links.Count > 0) await LinkAlbumSongsAsync(links);
    }

    /// <summary>Removes kept releases (<see cref="LinkedReleases"/>) from the library with their
    /// links: no file is touched, the songs they listed stay on their own releases, and they do
    /// not come back. Rebuilt, LibraryUpdated.</summary>
    Task ForgetLinkedReleasesAsync(IReadOnlyCollection<Guid> albumIds) => Task.CompletedTask;

    /// <summary>
    /// GitHub #193: switches the automatic album grouping (#178) on or off and rebuilds right
    /// away. Off puts every song the grouping re-keyed back on the album artist and album name
    /// it had (cached covers and pins follow); on groups again. Rebuilds, saves and raises
    /// LibraryUpdated when an album changed. Returns how many songs changed album.
    /// </summary>
    Task<int> SetAlbumGroupingAsync(bool enabled, CancellationToken ct = default) => Task.FromResult(0);

    /// <summary>
    /// GitHub #190: switches writing the grouping into the files on or off. On (while the
    /// grouping is on) writes the grouped album's Album Artist and album name into the files of
    /// the songs the grouping re-keyed now, and into newly grouped songs' files after later
    /// rebuilds (reported through <see cref="AlbumGroupingWritten"/>). Returns this pass's result:
    /// files written, and the names of those that could not be.
    /// </summary>
    Task<AlbumGroupResult> SetAlbumGroupingWriteTagsAsync(bool enabled, CancellationToken ct = default)
        => Task.FromResult(new AlbumGroupResult(Guid.Empty, 0, Array.Empty<string>()));

    /// <summary>
    /// GitHub #201: writes every grouping the files do not carry yet, once, whatever Save
    /// Grouping to Files is set to: the songs the automatic grouping re-keyed (while it is on),
    /// and "Group into One Album" songs whose file could not be written then. The same two tags
    /// a new grouping writes (Album Artist and album name); nothing else in the file changes.
    /// Missing and read-only files are skipped and listed. Returns files written and not written.
    /// </summary>
    Task<AlbumGroupResult> SaveAlbumGroupingToFilesAsync(CancellationToken ct = default)
        => Task.FromResult(new AlbumGroupResult(Guid.Empty, 0, Array.Empty<string>()));

    /// <summary>GitHub #190: a background pass wrote the grouping into files (Grouped = files
    /// written) or could not write some (UnwrittenFiles).</summary>
    event EventHandler<AlbumGroupResult>? AlbumGroupingWritten { add { } remove { } }

    /// <summary>
    /// Applies a "Merge Featured Artists From Titles" toggle flip to the already-indexed
    /// library immediately — a rescan reuses unchanged files wholesale, so it would never
    /// propagate the setting. On enable, merges in-memory; on disable, re-reads tags of
    /// merged-looking local tracks in the background to restore the original credits.
    /// A newer flip cancels an in-flight pass. Returns the number of tracks changed.
    /// </summary>
    Task<int> ApplyMergeFeaturedFromTitlesAsync(bool enabled, CancellationToken ct = default);

    /// <summary>
    /// GitHub #117: multi-value artist tags are stored joined with ArtistCredit.JoinText, which
    /// follows the separators. When the join recorded in AppSettings.ArtistCreditJoin differs
    /// from the active one, re-reads the artist tags of local tracks whose credit carries a
    /// stale join (a rescan reuses unchanged files, so it never would), then records the new
    /// join. User state is untouched: only Artist / AlbumArtist (and AlbumId) change.
    /// Passes run one at a time. Returns the number of tracks changed.
    /// </summary>
    Task<int> ApplyArtistCreditJoinAsync(CancellationToken ct = default);

    /// <summary>
    /// "Keep these names together" (Discord, Riri 12-15): re-reads the artist tags of local songs
    /// whose stored credit splits into the pieces of a kept name in a row ("Leo, need" for
    /// "Leo/need": a slash-split ID3v2.3 frame or a multi-value tag read before the name was
    /// kept), so the name is joined back. Only Artist / AlbumArtist (and AlbumId) change; a
    /// joined credit no longer matches, so a repeat reads no file. Returns the songs changed.
    /// </summary>
    Task<int> RejoinProtectedNamesAsync(CancellationToken ct = default) => Task.FromResult(0);

    /// <summary>
    /// GitHub #187: songs indexed before <see cref="Track.ArtistAsTagged"/> existed whose
    /// artist may hold names merged in from the title get the tag's own credit re-read, so
    /// "Show artists as written in the tags" shows it. Bounded to those songs, local files
    /// only; nothing else about a song changes. Returns how many songs were resolved.
    /// </summary>
    Task<int> ResolveArtistTagTextAsync(CancellationToken ct = default) => Task.FromResult(0);

    /// <summary>
    /// Extracts and caches covers for indexed albums that have none (embedded tag art
    /// when enabled, else a cover image beside the tracks), then republishes and
    /// persists the indexes if anything was healed. Albums that already have cached
    /// art cost one existence probe and no file reads. Single-flight: a call while a
    /// pass is running returns 0. Returns the number of albums that gained a cover.
    /// </summary>
    Task<int> BackfillMissingArtworkAsync(CancellationToken ct = default);

    /// <summary>
    /// GitHub #312: the album cover file at <paramref name="coverPath"/> is there but could not be
    /// decoded. Writes it again from the album's song file when that picture differs from the
    /// file's bytes; true when the cover was rewritten. Album covers only; anything else is false.
    /// </summary>
    Task<bool> RepairCoverAsync(string coverPath) => Task.FromResult(false);

    /// <summary>
    /// Reads the ReplayGain tags of those of <paramref name="tracks"/> never read yet, now, on
    /// a background thread, instead of when the startup pass reaches them (GitHub #158: the
    /// Songs list's ReplayGain column asks for the rows on screen). No-op for the rest.
    /// </summary>
    void ReadReplayGainSoon(IEnumerable<Track> tracks) { }
}

/// <summary>Outcome of <see cref="ILibraryService.GroupIntoAlbumAsync"/>: the album the songs now
/// share, how many songs moved, and the files whose tags could not be written.</summary>
public sealed record AlbumGroupResult(Guid AlbumId, int Grouped, IReadOnlyList<string> UnwrittenFiles);
