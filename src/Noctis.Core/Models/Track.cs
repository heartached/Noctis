using CommunityToolkit.Mvvm.ComponentModel;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Noctis.Models;

/// <summary>
/// Represents a single audio track in the library.
/// All metadata is populated from TagLib# during library scanning.
/// </summary>
public partial class Track : ObservableObject
{
    /// <summary>Members a newer Noctis saved that this build does not know, written back
    /// unchanged so an older build sharing the data folder does not erase them (GitHub #230).</summary>
    [JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>Stable unique identifier, generated on first scan.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Absolute filesystem path to the audio file.</summary>
    public string FilePath { get; set; } = string.Empty;

    /// <summary>Track title from ID3/Vorbis tag. Falls back to filename if tag is missing.</summary>
    public string Title
    {
        get => _title;
        set { _title = value; _searchTitleKey = null; }
    }
    private string _title = string.Empty;

    /// <summary>Performing artist (TPE1 / ARTIST tag).</summary>
    public string Artist
    {
        get => _artist;
        set { _artist = value; _searchArtistKey = null; _primaryArtist = null; }
    }
    private string _artist = "Unknown Artist";

    /// <summary>
    /// GitHub #187: the artist tag's own credit, kept for "Show artists as written in the
    /// tags" because <see cref="Artist"/> may carry names merged in from a "(feat. X)" title.
    /// The scan stores it whenever the title names featured artists (the only case where the
    /// two can differ); null means <see cref="Artist"/> is the tag's credit — or, for songs
    /// indexed before this existed, not known yet (LibraryService.ResolveArtistTagTextAsync
    /// re-reads those). Not written to the library file while null, so old files load as is.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ArtistAsTagged { get; set; }

    /// <summary>
    /// The artist tag's credit as written: <see cref="ArtistAsTagged"/> while
    /// <see cref="Artist"/> still starts with it (title merging only appends names), else
    /// <see cref="Artist"/> — so an edit of the credit that missed clearing the stored value
    /// never shows a stale one.
    /// </summary>
    [JsonIgnore]
    public string ArtistTagText =>
        ArtistAsTagged is { Length: > 0 } tagged && _artist.StartsWith(tagged, StringComparison.Ordinal)
            ? tagged
            : _artist;

    /// <summary>Album artist (TPE2), used to group "Various Artists" compilations.</summary>
    public string AlbumArtist
    {
        get => _albumArtist;
        set { _albumArtist = value; _searchAlbumArtistKey = null; }
    }
    private string _albumArtist = "Unknown Artist";

    /// <summary>Album name (TALB tag).</summary>
    public string Album
    {
        get => _album;
        set { _album = value; _searchAlbumKey = null; }
    }
    private string _album = "Unknown Album";

    private string? _searchTitleKey;
    private string? _searchArtistKey;
    private string? _searchAlbumKey;
    private string? _searchAlbumArtistKey;
    private string? _searchGenreKey;

    /// <summary>
    /// Lazily cached <see cref="Noctis.Helpers.SearchText.Normalize"/> key for Title.
    /// Search used to re-normalize Title/Artist/Album twice per matching track per
    /// keystroke — hundreds of thousands of throwaway strings at 100k tracks. Costs
    /// three short strings per track; the setters above invalidate on metadata edits.
    /// </summary>
    [JsonIgnore] public string SearchTitleKey => _searchTitleKey ??= Helpers.SearchText.Normalize(_title);

    /// <summary>Lazily cached normalized search key for Artist. See <see cref="SearchTitleKey"/>.</summary>
    [JsonIgnore] public string SearchArtistKey => _searchArtistKey ??= Helpers.SearchText.Normalize(_artist);

    /// <summary>Lazily cached normalized search key for Album. See <see cref="SearchTitleKey"/>.</summary>
    [JsonIgnore] public string SearchAlbumKey => _searchAlbumKey ??= Helpers.SearchText.Normalize(_album);

    /// <summary>Lazily cached normalized search key for AlbumArtist (GitHub #107 combined search).</summary>
    [JsonIgnore] public string SearchAlbumArtistKey => _searchAlbumArtistKey ??= Helpers.SearchText.Normalize(_albumArtist);

    /// <summary>Lazily cached normalized search key for Genre (GitHub #107 combined search).</summary>
    [JsonIgnore] public string SearchGenreKey => _searchGenreKey ??= Helpers.SearchText.Normalize(_genre);

    /// <summary>Genre tag value: every genre in the file, joined with <see cref="GenreSeparator"/>.</summary>
    public string Genre
    {
        get => _genre;
        set { _genre = value; _searchGenreKey = null; }
    }
    private string _genre = string.Empty;

    /// <summary>Genre as shown in "Genre · Year" lines: "Rock · Pop" (see <see cref="DotGenres"/>).</summary>
    [JsonIgnore] public string GenreDisplay => DotGenres(_genre);

    private ShownGenreKey? _shownGenreKey;

    private sealed record ShownGenreKey(string Genre, int Separators, int Rules, string Text, string Key);

    /// <summary>
    /// <see cref="GenreDisplay"/> and its search key while genre renames or merges apply
    /// (<see cref="GenreRules"/>), so search finds "Hip-Hop" in a song tagged "Hip Hop" that shows
    /// under it. Cached like <see cref="SearchGenreKey"/>, again only when the genre, the
    /// separators or the rules changed.
    /// </summary>
    internal (string Text, string Key) SearchShownGenre
    {
        get
        {
            var cached = _shownGenreKey;
            var separators = GenreSeparators.Version;
            var rules = GenreRules.Version;
            if (cached == null || !ReferenceEquals(cached.Genre, _genre) || cached.Separators != separators || cached.Rules != rules)
            {
                var text = DotGenres(_genre);
                _shownGenreKey = cached = new ShownGenreKey(_genre, separators, rules, text, Helpers.SearchText.Normalize(text));
            }
            return (cached.Text, cached.Key);
        }
    }

    /// <summary>Track number within the disc (TRCK tag).</summary>
    public int TrackNumber { get; set; }

    /// <summary>Disc number for multi-disc albums.</summary>
    public int DiscNumber { get; set; } = 1;

    /// <summary>Release year.</summary>
    public int Year { get; set; }

    /// <summary>Full release date string from RELEASETIME/TDRL tag (e.g., "2014-10-27" or "2014-10-27T00:00:00Z").</summary>
    public string ReleaseDate { get; set; } = string.Empty;

    /// <summary>
    /// Year to show next to the track: the year of <see cref="ReleaseDate"/> when the
    /// tag carries a parseable one, else <see cref="Year"/>. The album page prints the
    /// release date, so a page that shows only a year must derive it from the same
    /// tag or the two disagree whenever a file's YEAR and RELEASEDATE differ (a deluxe
    /// re-issue tagged 2025 over an original 2024-11-01 release date).
    /// </summary>
    [JsonIgnore]
    public int DisplayYear => TryParseReleaseDate(ReleaseDate, out var released) ? released.Year : Year;

    /// <summary>
    /// Parses a <see cref="ReleaseDate"/> tag value. Taggers write these several ways
    /// ("2014-10-27", an ISO timestamp, or slash-separated), and plenty of files carry
    /// none at all — so callers get a bool and decide the fallback themselves. Shared by
    /// the album page's formatted date and the playlist release-date sort, which have to
    /// agree on what a given tag means.
    /// </summary>
    public static bool TryParseReleaseDate(string? value, out DateTime date)
    {
        date = default;
        if (string.IsNullOrWhiteSpace(value)) return false;

        if (DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out date))
            return true;

        // Date-only formats like "2024/11/29" that TryParse rejects.
        return DateTime.TryParseExact(value.Replace('/', '-'),
            new[] { "yyyy-MM-dd", "yyyy-M-d", "dd-MM-yyyy", "MM-dd-yyyy" },
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out date);
    }

    /// <summary>Track duration as reported by TagLib#.</summary>
    public TimeSpan Duration { get; set; }

    /// <summary>
    /// Computed album identifier: deterministic hash of AlbumArtist + Album.
    /// Allows grouping tracks into albums without a separate album table.
    /// </summary>
    public Guid AlbumId { get; set; }

    /// <summary>
    /// GitHub #178: whether <see cref="AlbumArtist"/> came from the file's own album-artist
    /// tag (true) or was filled in by Noctis (false: the first performer, "Various Artists"
    /// for a compilation, or the folder name). Only the scan and the editor know; null for
    /// tracks read before this existed and for server streams. Untagged tracks of one album
    /// in one folder are re-keyed to a shared album artist by <see cref="Services.AlbumGrouping"/>;
    /// a real tag is never overridden.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AlbumArtistFromTag { get; set; }

    /// <summary>
    /// GitHub #193: <see cref="Album"/> is the file's folder name, filled in by
    /// <see cref="Helpers.FolderMetadata"/> because the file has no album tag. Such a name says
    /// where the file sits, not which album it belongs to, so <see cref="Services.AlbumGrouping"/>
    /// never groups by it (a folder of loose singles became one album).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AlbumFromFolder { get; set; }

    /// <summary>
    /// GitHub #193: the album artist <see cref="Services.AlbumGrouping"/> replaced when it
    /// re-keyed this song into a grouped album (the file's own value), so switching the grouping
    /// off can put the song back. Null when the song was never re-keyed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UngroupedAlbumArtist { get; set; }

    /// <summary>GitHub #193: the album name spelling the song had before the grouping re-keyed it
    /// (see <see cref="UngroupedAlbumArtist"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UngroupedAlbum { get; set; }

    /// <summary>
    /// GitHub #201: "Group into One Album" put this song on an album (<see cref="Album"/> /
    /// <see cref="AlbumArtist"/>) that its file does not name yet, because the file could not be
    /// written then (read-only, missing, held open). The next pass writing the grouping into the
    /// files (at startup, or Settings › Library › Save to Files Now) tries it again.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AlbumGroupingUnwritten { get; set; }

    /// <summary>
    /// Undo Grouping (Discord 11-27): what this song had before "Group into One Album" or "Move to
    /// Album" changed it (<see cref="AlbumGroupUndo"/>). Null when no grouping changed it, or when
    /// the song was edited since (see <see cref="Services.AlbumUndo"/>). Not written while null, so
    /// old library files load as they are.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AlbumGroupUndo? GroupUndo { get; set; }

    /// <summary>
    /// The Group into One Album / Move to Album / Undo Grouping write this song's file has not
    /// taken yet (it was read-only or held open; <see cref="AlbumGroupingUnwritten"/> is set too).
    /// The next pass writes exactly it, then clears both; so does any other save of the file
    /// before then, which writes it first (<see cref="Services.PendingAlbumWrites"/>). Null when
    /// nothing is pending.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Services.AlbumFileWrite? PendingAlbumWrite { get; set; }

    /// <summary>File size in bytes, used for change detection during rescan.</summary>
    public long FileSize { get; set; }

    /// <summary>Last-modified timestamp from the filesystem, used for incremental scanning.</summary>
    public DateTime LastModified { get; set; }

    /// <summary>Whether the track is marked as explicit (ITUNESADVISORY=1).</summary>
    [ObservableProperty]
    private bool _isExplicit;

    /// <summary>Source type where this track came from.</summary>
    public SourceType SourceType { get; set; } = SourceType.Local;

    /// <summary>Source-side identifier (e.g., Navidrome track ID). Empty for local-only tracks.</summary>
    public string SourceTrackId { get; set; } = string.Empty;

    /// <summary>Source connection identifier for remote tracks.</summary>
    public string SourceConnectionId { get; set; } = string.Empty;

    /// <summary>
    /// The media server's id for the album this song belongs to (Subsonic <c>albumId</c>,
    /// Jellyfin <c>AlbumId</c>); null for library songs. The play log keeps it with a server
    /// song's play, so Album Roulette knows the album was played in Noctis (GitHub #268).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceAlbumId { get; set; }

    /// <summary>
    /// True for tracks whose FilePath is not a local file: media-server streams
    /// (http(s) URL), audio-CD tracks (cdda:// MRL) and the phone's desktop songs
    /// (noctis-remote://). File-only paths — tag writes, sidecars, file operations — must
    /// no-op for these.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRemoteStream => SourceType is SourceType.Navidrome or SourceType.Jellyfin or SourceType.Plex or SourceType.AudioCd
        or SourceType.NoctisServer;

    /// <summary>
    /// True when <see cref="FilePath"/> is a real filesystem path rather than a URI.
    /// <see cref="SourceType"/> cannot answer this: an Android SAF track is
    /// <see cref="SourceType.Local"/> yet its path is a <c>content://</c> document URI.
    /// Anything that reads the path's *shape* — folder-derived metadata above all — must
    /// ask first, because a URI's percent-encoded segments parse as directory names and
    /// yield credits like "primary%3AMusic%2FTones". The scan already draws this line with
    /// MetadataService.BuildTrack's <c>localPath</c> (null for stream-backed entries); this
    /// is the same line for code that only has a Track.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasFilesystemPath => IsFilesystemPath(FilePath);

    /// <summary>
    /// Path-shape test behind <see cref="HasFilesystemPath"/>. The marker is "://", not a
    /// bare ":", so a Windows drive letter ("C:\Music\…") stays a path while
    /// "content://…", "http://…" and "cdda://…" do not.
    /// </summary>
    public static bool IsFilesystemPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && !path.Contains("://", StringComparison.Ordinal);

    /// <summary>Timestamp of when this track was first discovered by a library scan.</summary>
    public DateTime DateAdded { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// GitHub #108: added to the library on its own from outside every music folder (a drop
    /// with "Import dropped files" off, a download or conversion saved elsewhere). No folder
    /// walk reaches the file, so the scan visits it by path. Written to library.json only
    /// when true, so a library without such tracks reads and writes exactly as before.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AddedIndividually { get; set; }

    /// <summary>
    /// Waiting in the Inbox (Settings › Library › Inbox for New Music): a file a scan or the
    /// folder watcher found for the first time, kept out of Songs, Albums, Artists, Home and
    /// search until the user adds it to the library or deletes it. Written to library.json
    /// only when true, like <see cref="AddedIndividually"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsInInbox { get; set; }

    /// <summary>Transient flag: true when the track was just drag-and-drop imported this session.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsRecentImport { get; set; }

    /// <summary>Transient flag: true for a dropped file played from where it is, outside the
    /// library (GitHub #71). Library reconciles must not prune it as "deleted" (#84). Not persisted.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsExternal { get; set; }

    /// <summary>Transient flag: true when this track is the one currently loaded in the player.
    /// Drives the now-playing row highlight in flat track lists. Not persisted.</summary>
    [ObservableProperty]
    [property: System.Text.Json.Serialization.JsonIgnore]
    private bool _isNowPlaying;

    /// <summary>Loaded AND audibly playing (IsNowPlaying alone means loaded). Album/single
    /// tiles show Pause on it and Play otherwise; PlayerViewModel keeps it in sync.</summary>
    [ObservableProperty] private bool _isCurrentlyPlaying;

    /// <summary>Transient flag (GitHub #154): its file was not on disk when the player last
    /// looked (moved, deleted, drive unplugged). The queue shows the row dimmed and marked;
    /// cleared again once the file is found. Not persisted.</summary>
    [ObservableProperty]
    [property: System.Text.Json.Serialization.JsonIgnore]
    private bool _isFileMissing;

    /// <summary>Transient flag (phone): a song downloaded from a computer that no longer has it
    /// (Account › No longer on your computer). Song rows show a small mark for it. Stamped by the
    /// phone's account service once per change, so rows never look it up. Not persisted.</summary>
    [ObservableProperty]
    [property: System.Text.Json.Serialization.JsonIgnore]
    private bool _isNotOnComputer;

    /// <summary>Transient 1-based position within the list view currently displaying this track
    /// (set by the Folders pane). Drives the leading row-number column. Not persisted.</summary>
    [ObservableProperty]
    [property: System.Text.Json.Serialization.JsonIgnore]
    private int _rowNumber;

    // ── Extended metadata ──

    /// <summary>Composer(s) of the track.</summary>
    public string Composer { get; set; } = string.Empty;

    /// <summary>Total number of tracks on the disc.</summary>
    public int TrackCount { get; set; }

    /// <summary>Total number of discs in the album.</summary>
    public int DiscCount { get; set; } = 1;

    /// <summary>Beats per minute (TBPM tag). 0 = unset. Observable so the background
    /// tempo/key backfill lights up the Songs BPM column without a full library refresh.</summary>
    [ObservableProperty]
    private int _bpm;

    /// <summary>Musical key tag value (TKEY / INITIALKEY / KEY). Empty = unset. Observable
    /// for the same reason as <see cref="Bpm"/>.</summary>
    [ObservableProperty]
    private string _musicalKey = string.Empty;

    // ── ReplayGain (GitHub #151: Songs list column) ──
    // A copy of the file's REPLAYGAIN_* tags for display and sorting. Playback still reads
    // the file itself (VlcAudioPlayer.ReadReplayGainTags). Null = the file has no such tag.
    // Observable so the background backfill and the ReplayGain scan update the column live.

    /// <summary>REPLAYGAIN_TRACK_GAIN in dB. Null = none (or not read yet, see <see cref="ReplayGainChecked"/>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ReplayGainFormatted))]
    private double? _replayGainTrackDb;

    /// <summary>REPLAYGAIN_TRACK_PEAK, linear (1.0 = full scale). Null = none.</summary>
    [ObservableProperty]
    private double? _replayGainTrackPeak;

    /// <summary>REPLAYGAIN_ALBUM_GAIN in dB. Null = none.</summary>
    [ObservableProperty]
    private double? _replayGainAlbumDb;

    /// <summary>True once the file's ReplayGain tags were read (by a scan or the backfill), with
    /// or without a value. False on tracks indexed before the field existed: the background
    /// backfill reads those once (LibraryService.RunTagBackfillsAsync).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReplayGainChecked { get; set; }

    /// <summary>Songs list cell: "-7.2 dB", blank when the file has no track gain.</summary>
    [JsonIgnore]
    public string ReplayGainFormatted => ReplayGainTrackDb is { } db ? $"{db:+0.0;-0.0;0.0} dB" : string.Empty;

    /// <summary>Stores what a tag read found and marks the track read. Non-finite values
    /// (a "nan dB" tag) count as none: JSON can't hold them and no player applies them.</summary>
    public void ApplyReplayGain(Services.ReplayGainValues values)
    {
        static double? Finite(double? v) => v is { } d && double.IsFinite(d) ? d : null;
        ReplayGainTrackDb = Finite(values.TrackGainDb);
        ReplayGainTrackPeak = Finite(values.TrackPeak);
        ReplayGainAlbumDb = Finite(values.AlbumGainDb);
        ReplayGainChecked = true;
    }

    // ── Lyrics (lazy, store-backed) ──
    //
    // These two strings used to be plain persisted properties, which made them
    // 56% of a measured 46 MB library.json (5,891 tracks) and permanently
    // resident in RAM for every track. They are now [JsonIgnore]d and backed by
    // Services.LyricsStore (one small file per track id, bounded LRU): the
    // getter reads through lazily, the setter records a pending value that
    // PersistenceService flushes to the store on every library save (writes
    // were already only persisted at the next library save, so the timing is
    // unchanged). A track with no store attached (unit tests, freshly scanned
    // tracks before their first save) behaves exactly like the old in-memory
    // string properties via the pending-override fields.

    private Services.LyricsStore? _lyricsStore;
    private string? _lyricsOverride;          // set this session, pending commit
    private string? _syncedLyricsOverride;
    private string? _legacyLyrics;            // parsed from pre-store library.json
    private string? _legacySyncedLyrics;
    private bool _lyricsAssigned;

    /// <summary>Plain/unsynced lyrics text for the track. Lazy: first read on a
    /// store-attached track loads from disk (sync by design — the getter has too
    /// many consumers to make async; hot paths read it off the UI thread).</summary>
    [JsonIgnore]
    public string Lyrics
    {
        get => _lyricsOverride ?? _legacyLyrics ?? ReadStoredLyrics().Plain;
        set { _lyricsOverride = value ?? string.Empty; _lyricsAssigned = true; LyricsEditVersion++; }
    }

    /// <summary>Time-synced lyrics in LRC format. See <see cref="Lyrics"/>.</summary>
    [JsonIgnore]
    public string SyncedLyrics
    {
        get => _syncedLyricsOverride ?? _legacySyncedLyrics ?? ReadStoredLyrics().Synced;
        set { _syncedLyricsOverride = value ?? string.Empty; _lyricsAssigned = true; LyricsEditVersion++; }
    }

    /// <summary>Bumped by every lyric assignment, so the lyric search index
    /// (<see cref="Services.LyricsSearchIndex"/>) re-reads only the songs whose lyrics changed.</summary>
    internal int LyricsEditVersion { get; private set; }

    /// <summary>
    /// Both lyric fields for the lyric search index: pending/legacy values as the getters return
    /// them, else the store entry read past the store's LRU (<see cref="Services.LyricsStore.Peek"/>).
    /// <paramref name="storedIds"/> (<see cref="Services.LyricsStore.StoredIds"/>) skips the disk
    /// probe for the many songs with nothing stored.
    /// </summary>
    internal (string Plain, string Synced) ReadLyricsForSearch(IReadOnlySet<Guid>? storedIds)
    {
        Services.LyricsStore.LyricsPair stored = Services.LyricsStore.LyricsPair.Empty;
        var needStore = (_lyricsOverride ?? _legacyLyrics) == null || (_syncedLyricsOverride ?? _legacySyncedLyrics) == null;
        if (needStore && _lyricsStore != null && (storedIds == null || storedIds.Contains(Id)))
            stored = _lyricsStore.Peek(Id);
        return (_lyricsOverride ?? _legacyLyrics ?? stored.Plain,
                _syncedLyricsOverride ?? _legacySyncedLyrics ?? stored.Synced);
    }

    /// <summary>The store this track's lyrics live in (null until the library's first load/save
    /// attaches one); the lyric search index lists it once per pass.</summary>
    internal Services.LyricsStore? AttachedLyricsStore => _lyricsStore;

    /// <summary>
    /// The lyric line a Songs search matched ("Include lyrics" / "Lyrics only"), shown under the
    /// title; null when the row matched on its tags or no lyric search is on. Session-only.
    /// </summary>
    [JsonIgnore]
    public string? LyricsSearchSnippet
    {
        get => _lyricsSearchSnippet;
        set => SetProperty(ref _lyricsSearchSnippet, value);
    }
    private string? _lyricsSearchSnippet;

    private Services.LyricsStore.LyricsPair ReadStoredLyrics()
        => _lyricsStore?.Read(Id) ?? Services.LyricsStore.LyricsPair.Empty;

    // Set-only shims keep old library.json (which still carries inline lyrics)
    // deserializing: they capture the legacy values for the one-time migration
    // below. Having no getter, they are never serialized, so every save emits
    // lyric-free JSON.
    [JsonPropertyName("lyrics")]
    public string? LegacyLyricsFromJson { set => _legacyLyrics = value; }

    [JsonPropertyName("syncedLyrics")]
    public string? LegacySyncedLyricsFromJson { set => _legacySyncedLyrics = value; }

    /// <summary>
    /// One-time migration hook, called per track while the library streams in.
    /// Moves inline lyrics from the old JSON into the store (write-if-absent —
    /// an existing store entry is newer by construction and must win) and
    /// releases the in-memory copies. Crash-safe: library.json keeps its inline
    /// lyrics until the first save after a fully migrated load, so an
    /// interrupted migration simply continues on the next launch.
    /// </summary>
    public void MigrateLegacyLyricsToStore(Services.LyricsStore store)
    {
        _lyricsStore = store;
        var plain = _legacyLyrics ?? string.Empty;
        var synced = _legacySyncedLyrics ?? string.Empty;
        _legacyLyrics = null;
        _legacySyncedLyrics = null;
        if (plain.Length == 0 && synced.Length == 0) return;
        try
        {
            store.WriteIfAbsent(Id, plain, synced);
        }
        catch
        {
            // Store write failed (disk full, permissions): keep the values as a
            // pending edit so the commit on every library save retries — the
            // lyrics must not be lost when the next save emits lyric-free JSON.
            _lyricsOverride = plain;
            _syncedLyricsOverride = synced;
            _lyricsAssigned = true;
        }
    }

    /// <summary>
    /// Flushes a pending lyric edit to the store; called for every track on
    /// every library save, before the (lyric-free) JSON hits disk. No-op unless
    /// a setter ran since the last commit. An assigned all-empty pair deletes
    /// the store entry (RemoveLyrics), matching the old field-clear semantics.
    /// </summary>
    public void CommitLyricsToStore(Services.LyricsStore store)
    {
        _lyricsStore ??= store;
        if (!_lyricsAssigned) return;
        try
        {
            var current = store.Read(Id);
            var plain = _lyricsOverride ?? current.Plain;
            var synced = _syncedLyricsOverride ?? current.Synced;
            if (plain != current.Plain || synced != current.Synced)
                store.Write(Id, plain, synced);
            _lyricsOverride = null;
            _syncedLyricsOverride = null;
            _lyricsAssigned = false;
        }
        catch
        {
            // Keep the pending flags: the edit stays readable in memory and the
            // next library save retries the flush.
        }
    }

    /// <summary>
    /// Call BEFORE reassigning <see cref="Id"/> (file relocation recomputes the
    /// path-derived id). Lifts the currently stored lyrics into pending values
    /// so the next commit re-files them under the new id.
    /// </summary>
    public void PrepareLyricsForIdChange()
    {
        if (_lyricsStore == null) return;
        var current = _lyricsStore.Read(Id);
        _lyricsOverride ??= _legacyLyrics ?? current.Plain;
        _syncedLyricsOverride ??= _legacySyncedLyrics ?? current.Synced;
        if (_lyricsOverride.Length > 0 || _syncedLyricsOverride.Length > 0)
            _lyricsAssigned = true;
    }

    /// <summary>Whether this track is part of a compilation album.</summary>
    public bool IsCompilation { get; set; }

    /// <summary>
    /// Album release classification for this track's release. Auto-detected from tags
    /// during scan; persisted with the library so the value survives without re-reading
    /// the file. <see cref="IsReleaseTypeOverridden"/> distinguishes a user override
    /// from an auto-detected value.
    /// </summary>
    public ReleaseType ReleaseType { get; set; } = ReleaseType.Album;

    /// <summary>True when the user has explicitly set the release type from the
    /// metadata Options tab; suppresses auto-detection on subsequent scans.</summary>
    public bool IsReleaseTypeOverridden { get; set; }

    /// <summary>True when ReleaseType was populated from a real tag value (RELEASETYPE,
    /// MUSICBRAINZ_ALBUM_TYPE, or the iTunes album-name suffix). Distinguishes an
    /// explicit "Album" from the unset default so the album-grouping fallback in
    /// <see cref="Services.LibraryService"/> can apply the track-count heuristic
    /// only when no tag information was present.</summary>
    public bool ReleaseTypeFromTag { get; set; }

    /// <summary>Grouping tag (e.g., a sub-genre or classical work grouping).</summary>
    public string Grouping { get; set; } = string.Empty;

    /// <summary>If true, library views should show the composer alongside the artist for this track.</summary>
    public bool ShowComposerInAllViews { get; set; }

    /// <summary>If true, this track is part of a classical Work with Movements; library views should prefer Work/Movement display over Title.</summary>
    public bool UseWorkAndMovement { get; set; }

    /// <summary>Name of the Work this track belongs to (e.g., "Symphony No. 9").</summary>
    public string WorkName { get; set; } = string.Empty;

    /// <summary>Title of the Movement (e.g., "Allegro ma non troppo").</summary>
    public string MovementName { get; set; } = string.Empty;

    /// <summary>Movement number within the Work (1-based).</summary>
    public int MovementNumber { get; set; }

    /// <summary>Total number of Movements in the Work.</summary>
    public int MovementCount { get; set; }

    /// <summary>If true, skip this track during shuffle playback.</summary>
    public bool SkipWhenShuffling { get; set; }

    /// <summary>If true, remember the playback position when switching away.</summary>
    public bool RememberPlaybackPosition { get; set; }

    /// <summary>Media kind classification for this track.</summary>
    public string MediaKind { get; set; } = "Music";

    /// <summary>Custom start time in milliseconds. 0 = disabled (play from beginning).</summary>
    public long StartTimeMs { get; set; }

    /// <summary>Custom stop time in milliseconds. 0 = disabled (play to end).</summary>
    public long StopTimeMs { get; set; }

    /// <summary>Per-track volume adjustment (-100 to +100). 0 = no adjustment.</summary>
    public int VolumeAdjust { get; set; }

    /// <summary>Per-track EQ preset name. Empty = use global setting.</summary>
    public string EqPreset { get; set; } = string.Empty;

    /// <summary>GitHub #102: the user's lyrics offset for this track in milliseconds, added to
    /// every lyric timestamp at display time (positive = lyrics later, negative = earlier).
    /// App-only state: lyric files are never rewritten. 0 = as timed.</summary>
    public int LyricsOffsetMs { get; set; }

    /// <summary>GitHub #162: the user marked this song as having no lyrics (an instrumental):
    /// no automatic lookup searches lyrics for it and the lyrics page says so. App-only state,
    /// kept in library.json like <see cref="LyricsOffsetMs"/>; finding lyrics by hand clears it.</summary>
    public bool NoLyrics { get; set; }

    /// <summary>Saved playback position in milliseconds (for RememberPlaybackPosition).</summary>
    public long SavedPositionMs { get; set; }

    /// <summary>Number of times this track has been played.</summary>
    [ObservableProperty]
    private int _playCount;

    /// <summary>Date and time when this track was last played.</summary>
    public DateTime? LastPlayed { get; set; }

    /// <summary>User rating from 0 to 5 stars. Observable so star displays update live.</summary>
    [ObservableProperty]
    private int _rating;

    /// <summary>Apple Music-style "not liked" flag (suggest less of this).</summary>
    [ObservableProperty]
    private bool _isDisliked;

    /// <summary>When set and in the future, the track is hidden from shuffle and radio until this time.</summary>
    public DateTime? SnoozedUntil { get; set; }
    /// <summary>True when the track is currently snoozed (SnoozedUntil in the future).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsSnoozed => SnoozedUntil is { } until && until > DateTime.UtcNow;

    /// <summary>Whether this track is marked as a favorite.</summary>
    [ObservableProperty]
    private bool _isFavorite;

    /// <summary>UTC timestamp when this track was last favorited. Null if never favorited.</summary>
    public DateTime? FavoritedAt { get; set; }

    /// <summary>GitHub #74: the user's own label for this track ("Gym", "Late night"…), shown as
    /// a pill next to the title on the playlist page and sortable there. Null = none.
    /// Library-wide (it follows the song into every playlist); journaled with the other
    /// user state.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasBadge))]
    private string? _badge;

    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasBadge => !string.IsNullOrWhiteSpace(Badge);

    partial void OnIsFavoriteChanged(bool value)
    {
        if (value)
        {
            // Only stamp when no timestamp exists: JSON deserialization replays
            // IsFavorite=true on every library load, and unconditionally stamping
            // here overwrote every favorite's history with load time (the
            // favorites grid then scattered after each restart). The persisted
            // FavoritedAt may be applied before or after this setter; ??= is
            // correct in both orders.
            FavoritedAt ??= DateTime.UtcNow;
        }
        else
        {
            // Clearing on unfavorite makes a later re-favorite stamp fresh.
            FavoritedAt = null;
        }
    }

    /// <summary>
    /// Raises a change notification for every property. Most metadata fields are
    /// plain non-notifying properties (they only change via the metadata editor),
    /// so views bound directly to a Track instance call-site-refresh through this
    /// after a save instead of requiring a full list rebuild.
    /// </summary>
    public void NotifyMetadataUpdated() => OnPropertyChanged(string.Empty);

    /// <summary>
    /// Takes the tags and Edit Info options of <paramref name="source"/>, the library's own
    /// instance of this song, and returns whether anything changed (the caller then raises
    /// <see cref="NotifyMetadataUpdated"/>). A rescan of a changed file (every tag save, through
    /// the folder watcher) builds a new Track and the queue keeps the one it had, so the
    /// playing song showed, and Edit Info opened on it wrote back, the tags from before the
    /// edit (Discord, NJZ: "the metadata edits itself back"). Favorites, snooze and the
    /// player's own flags have their own sync and are left alone.
    /// </summary>
    public bool CopyTagsFrom(Track source)
    {
        if (ReferenceEquals(source, this)) return false;
        var changed = false;
        void Set<T>(T current, T value, Action<T> assign)
        {
            if (EqualityComparer<T>.Default.Equals(current, value)) return;
            assign(value);
            changed = true;
        }

        Set(Title, source.Title, v => Title = v);
        Set(Artist, source.Artist, v => Artist = v);
        Set(ArtistAsTagged, source.ArtistAsTagged, v => ArtistAsTagged = v);
        Set(AlbumArtist, source.AlbumArtist, v => AlbumArtist = v);
        Set(AlbumArtistFromTag, source.AlbumArtistFromTag, v => AlbumArtistFromTag = v);
        Set(Album, source.Album, v => Album = v);
        Set(AlbumFromFolder, source.AlbumFromFolder, v => AlbumFromFolder = v);
        Set(AlbumId, source.AlbumId, v => AlbumId = v);
        Set(Genre, source.Genre, v => Genre = v);
        Set(Composer, source.Composer, v => Composer = v);
        Set(TrackNumber, source.TrackNumber, v => TrackNumber = v);
        Set(TrackCount, source.TrackCount, v => TrackCount = v);
        Set(DiscNumber, source.DiscNumber, v => DiscNumber = v);
        Set(DiscCount, source.DiscCount, v => DiscCount = v);
        Set(Bpm, source.Bpm, v => Bpm = v);
        Set(MusicalKey, source.MusicalKey, v => MusicalKey = v);
        Set(Year, source.Year, v => Year = v);
        Set(ReleaseDate, source.ReleaseDate, v => ReleaseDate = v);
        Set(IsCompilation, source.IsCompilation, v => IsCompilation = v);
        Set(ReleaseType, source.ReleaseType, v => ReleaseType = v);
        Set(IsReleaseTypeOverridden, source.IsReleaseTypeOverridden, v => IsReleaseTypeOverridden = v);
        Set(ShowComposerInAllViews, source.ShowComposerInAllViews, v => ShowComposerInAllViews = v);
        Set(Grouping, source.Grouping, v => Grouping = v);
        Set(UseWorkAndMovement, source.UseWorkAndMovement, v => UseWorkAndMovement = v);
        Set(WorkName, source.WorkName, v => WorkName = v);
        Set(MovementName, source.MovementName, v => MovementName = v);
        Set(MovementNumber, source.MovementNumber, v => MovementNumber = v);
        Set(MovementCount, source.MovementCount, v => MovementCount = v);
        Set(Comment, source.Comment, v => Comment = v);
        Set(Copyright, source.Copyright, v => Copyright = v);
        Set(Version, source.Version, v => Version = v);
        Set(IsExplicit, source.IsExplicit, v => IsExplicit = v);
        Set(PlayCount, source.PlayCount, v => PlayCount = v);
        Set(LastPlayed, source.LastPlayed, v => LastPlayed = v);
        Set(Rating, source.Rating, v => Rating = v);
        Set(IsDisliked, source.IsDisliked, v => IsDisliked = v);
        Set(SkipWhenShuffling, source.SkipWhenShuffling, v => SkipWhenShuffling = v);
        Set(RememberPlaybackPosition, source.RememberPlaybackPosition, v => RememberPlaybackPosition = v);
        Set(MediaKind, source.MediaKind, v => MediaKind = v);
        Set(StartTimeMs, source.StartTimeMs, v => StartTimeMs = v);
        Set(StopTimeMs, source.StopTimeMs, v => StopTimeMs = v);
        Set(VolumeAdjust, source.VolumeAdjust, v => VolumeAdjust = v);
        Set(EqPreset, source.EqPreset, v => EqPreset = v);
        Set(ArtworkHash, source.ArtworkHash, v => ArtworkHash = v);
        Set(AlbumArtworkPath, source.AlbumArtworkPath, v => AlbumArtworkPath = v);
        Set(FileSize, source.FileSize, v => FileSize = v);
        Set(LastModified, source.LastModified, v => LastModified = v);
        Set(Lyrics, source.Lyrics, v => Lyrics = v);
        Set(SyncedLyrics, source.SyncedLyrics, v => SyncedLyrics = v);
        return changed;
    }

    /// <summary>Cached artwork path, populated during index build: the track's OWN cover
    /// when its embedded art differs from its album's (<see cref="Services.TrackArtwork"/>),
    /// the album cover otherwise. Not persisted.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? AlbumArtworkPath { get; set; }

    /// <summary>Fingerprint of this file's embedded cover (<see cref="Services.TrackArtwork.Fingerprint"/>),
    /// null when it has none. Persisted so a rescan can tell an odd-one-out track from its
    /// album without re-reading every unchanged file.</summary>
    public string? ArtworkHash { get; set; }

    /// <summary>Whether this track has album artwork available.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool HasAlbumArt => !string.IsNullOrEmpty(AlbumArtworkPath);

    /// <summary>User comment or notes about the track.</summary>
    public string Comment { get; set; } = string.Empty;

    /// <summary>Copyright notice from file tags (e.g., "℗ 2014 Taylor Swift").</summary>
    public string Copyright { get; set; } = string.Empty;

    /// <summary>
    /// Record label from file tags (e.g., "Big Machine Label Group"): a LABEL field, else the
    /// publisher (ID3v2 TPUB, Vorbis ORGANIZATION); see <see cref="Services.ExtendedTagIO.ReadLabel"/>.
    /// Read by the scan, so a track indexed before the field existed keeps it empty until its
    /// file is read again (a rescan skips unchanged files).
    /// </summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>
    /// The song's version ("Acoustic", "Live at Wembley", "2011 Remaster"), from the file's
    /// VERSION tag (<see cref="Services.ExtendedTagIO.ReadVersion"/>) — Discord, coleman 11-19:
    /// so Other Versions can name a recording without the title saying it. Empty = none; the
    /// menu then reads the version from the title. Tracks indexed before the field existed
    /// get it from the v14 pass.
    /// </summary>
    public string Version { get; set; } = string.Empty;

    // ── Audio quality properties ──

    /// <summary>Audio bitrate in kbps.</summary>
    public int Bitrate { get; set; }

    /// <summary>Sample rate in Hz (e.g., 44100, 48000).</summary>
    public int SampleRate { get; set; }

    /// <summary>Bits per sample (e.g., 16, 24).</summary>
    public int BitsPerSample { get; set; }

    /// <summary>Audio codec description from TagLib# (e.g., "FLAC", "Apple Lossless", "MPEG Audio Layer 3").</summary>
    public string Codec { get; set; } = string.Empty;

    /// <summary>Canonical album-artist for Various-Artists compilations.</summary>
    public const string VariousArtists = "Various Artists";

    /// <summary>
    /// Resolves the effective album-artist used for both grouping and display.
    /// An explicit album-artist tag always wins (it already groups correctly).
    /// Otherwise a compilation-flagged track is filed under <see cref="VariousArtists"/>
    /// so a Various-Artists release stays as one album instead of fragmenting into
    /// one album per performer; non-compilation tracks fall back to the performer.
    /// Mirrors iTunes/Apple Music behavior.
    /// </summary>
    public static string ResolveAlbumArtist(string? explicitAlbumArtist, string? performer, bool isCompilation)
    {
        if (!string.IsNullOrWhiteSpace(explicitAlbumArtist))
            return explicitAlbumArtist;
        if (isCompilation)
            return VariousArtists;
        if (!string.IsNullOrWhiteSpace(performer))
            return performer;
        return "Unknown Artist";
    }

    /// <summary>
    /// Joins a file's genres into <see cref="Genre"/>. GitHub #123 follow-up, 2026-10-10: the
    /// reader kept only the first of several genres (Vorbis GENRE x2, ID3v2.4 TCON, M4A ©gen)
    /// and the editor wrote one back, dropping the rest. "; " is what users already typed
    /// for several genres; "/" is not a separator — it is part of names like "Hip-Hop/Rap".
    /// </summary>
    public const string GenreSeparator = "; ";

    /// <summary>The single genres in <paramref name="value"/>, as the library groups and shows
    /// them: split on ';' and every <see cref="GenreSeparators"/> separator ("Rock, Pop" → Rock,
    /// Pop; GitHub #260), each shown through <see cref="GenreRules"/> (renames, merges, one
    /// spelling), trimmed, blanks dropped, de-duplicated case-insensitively (first spelling wins).
    /// Read-time only: tag writes use <see cref="SplitStoredGenres"/>.</summary>
    public static string[] SplitGenres(string? value)
        => string.IsNullOrWhiteSpace(value) ? Array.Empty<string>() : GenreSeparators.Split(value);

    /// <summary>As <see cref="SplitGenres"/>, but the names the file holds: no rename, merge or
    /// spelling rule (<see cref="GenreRules"/>). What tag dialogs show and offer.</summary>
    public static string[] SplitTaggedGenres(string? value)
        => string.IsNullOrWhiteSpace(value) ? Array.Empty<string>() : GenreSeparators.Split(value, applyRules: false);

    /// <summary>As <see cref="DotGenres"/>, in the file's own names (<see cref="SplitTaggedGenres"/>).</summary>
    public static string DotTaggedGenres(string? value) => string.Join(" · ", SplitTaggedGenres(value));

    /// <summary>The separate genre values a stored <see cref="Genre"/> stands for: split on ';'
    /// only, as the reader joined the file's values. What the tag writer and the editor compare
    /// and write, so a "Rock, Pop" value shown as two genres is never rewritten as two
    /// (GitHub #260). Trimmed, blanks dropped, de-duplicated case-insensitively.</summary>
    public static string[] SplitStoredGenres(string? value)
        => string.IsNullOrWhiteSpace(value)
            ? Array.Empty<string>()
            : value.Split(GenreSeparators.Stored, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

    /// <summary>Tag genre values as one <see cref="Genre"/> string (see <see cref="SplitStoredGenres"/>).</summary>
    public static string JoinGenres(IEnumerable<string?>? values)
        => values == null
            ? string.Empty
            : string.Join(GenreSeparator, SplitStoredGenres(string.Join(";", values.Where(v => v != null))));

    /// <summary>Typed genre text in the stored form: "rock ;Pop;" → "rock; Pop". Splits on ';'
    /// only: "Rock, Pop" stays one value, as typed (GitHub #260).</summary>
    public static string NormalizeGenre(string? value) => string.Join(GenreSeparator, SplitStoredGenres(value));

    /// <summary>Stored genres for display, joined with " · " like the artist page's GENRE fact:
    /// "Alternative Rock; Alt-Pop" → "Alternative Rock · Alt-Pop" (GitHub #136).</summary>
    public static string DotGenres(string? value) => string.Join(" · ", SplitGenres(value));

    /// <summary>True when <paramref name="value"/> holds any of <paramref name="genres"/>
    /// (case-insensitive; split like <see cref="SplitGenres"/>). Allocation-free: Autoplay and
    /// radio call it for every library track.</summary>
    public static bool SharesGenre(string[] genres, string? value)
        => genres.Length > 0 && !string.IsNullOrEmpty(value)
           && GenreSeparators.Contains(value, GenreRules.ShownTargets(genres), default, out _);

    /// <summary>Raises <see cref="GenreDisplay"/> after the genre separators or rules changed.</summary>
    public void NotifyGenreDisplayChanged() => OnPropertyChanged(nameof(GenreDisplay));

    /// <summary>
    /// Generates a deterministic album ID from AlbumArtist and Album name.
    /// </summary>
    public static Guid ComputeAlbumId(string albumArtist, string album)
    {
        // Deterministic GUID v5 using a simple hash approach
        var key = $"{albumArtist.Trim().ToLowerInvariant()}::{album.Trim().ToLowerInvariant()}";
        var hash = System.Security.Cryptography.MD5.HashData(
            System.Text.Encoding.UTF8.GetBytes(key));
        return new Guid(hash);
    }

    /// <summary>
    /// The degenerate album bucket every track without a real album identity falls
    /// into. It is shared library-wide — anything keyed by AlbumId (cached artwork,
    /// most notably) must never treat it as a real album, because data attached to
    /// it surfaces on every untagged track at once. ComputeAlbumId lowercases, so
    /// this one GUID covers any casing of the placeholder names.
    /// </summary>
    public static readonly Guid UnknownAlbumBucketId = ComputeAlbumId("Unknown Artist", "Unknown Album");

    /// <summary>
    /// True when <paramref name="album"/> is a real album name — not blank and not the
    /// "Unknown Album" placeholder. The placeholder must be matched by VALUE, not just
    /// emptiness: files exported by other tools arrive with a literal
    /// <c>TALB=Unknown Album</c> tag (seen in the field), which lands in the same
    /// shared bucket as a missing tag.
    /// </summary>
    public static bool IsRealAlbumName(string? album) =>
        !string.IsNullOrWhiteSpace(album) &&
        !album.Trim().Equals("Unknown Album", StringComparison.OrdinalIgnoreCase);

    /// <summary>Primary display artist derived from the first credited artist token.
    /// Lazily cached like <see cref="SearchArtistKey"/>: the uncached regex-backed parse
    /// ran once per track per index rebuild, which repeats every ~1.5 s during scans.
    /// The Artist setter invalidates, covering the Merge Featured toggle rewriting
    /// Artist at runtime.</summary>
    [JsonIgnore]
    public string PrimaryArtist
    {
        get
        {
            var version = ArtistCredit.Version;
            if (_primaryArtist == null || _primaryArtistVersion != version)
            {
                _primaryArtist = GetPrimaryArtist(Artist);
                _primaryArtistVersion = version;
            }
            return _primaryArtist;
        }
    }
    private string? _primaryArtist;
    private int _primaryArtistVersion;

    /// <summary>
    /// The name the Artists section files this track under, per the "Group Artists By"
    /// setting (GitHub #51): the primary track artist, or in album-artist mode the primary
    /// album artist (a compilation's "Various Artists"), falling back to the track artist
    /// when the file carries no album-artist tag. Never empty — untagged files land on
    /// "Unknown Artist" so the index has one bucket for them.
    /// </summary>
    [JsonIgnore]
    public string GroupingArtist => GetGroupingArtist(ArtistCredit.GroupMode);

    public string GetGroupingArtist(ArtistGroupMode mode)
    {
        if (mode == ArtistGroupMode.AlbumArtist && !string.IsNullOrWhiteSpace(AlbumArtist))
        {
            var albumPrimary = GetPrimaryArtist(AlbumArtist);
            if (!string.IsNullOrWhiteSpace(albumPrimary))
                return albumPrimary;
        }

        var primary = PrimaryArtist;
        if (!string.IsNullOrWhiteSpace(primary))
            return primary;
        return string.IsNullOrWhiteSpace(Artist) ? "Unknown Artist" : Artist.Trim();
    }

    // Everything below this point is computed from the persisted fields above. All of it
    // is [JsonIgnore]d: none of these have setters, so they can never round-trip, and
    // serializing them roughly doubled the size of library.json (AudioQualityDescription
    // alone emitted a 65-character English sentence per track).

    /// <summary>Formatted duration string (m:ss or h:mm:ss).</summary>
    [JsonIgnore]
    public string DurationFormatted =>
        Duration.TotalHours >= 1
            ? Duration.ToString(@"h\:mm\:ss")
            : Duration.ToString(@"m\:ss");

    /// <summary>Formatted bitrate string.</summary>
    [JsonIgnore]
    public string BitrateFormatted => Bitrate > 0 ? $"{Bitrate} kbps" : "N/A";

    /// <summary>Formatted sample rate string.</summary>
    [JsonIgnore]
    public string SampleRateFormatted => DsdRateLabel ?? (SampleRate > 0 ? $"{SampleRate / 1000.0:#.###} kHz" : "N/A");

    /// <summary>A DSD file (.dsf / .dff): a 1-bit stream at megahertz rates, not PCM.</summary>
    [JsonIgnore]
    public bool IsDsd => IsDsdFile(FilePath, Codec);

    /// <summary>"DSD64 2.8 MHz" for a DSD track (see <see cref="FormatDsdRate"/>), else null.</summary>
    [JsonIgnore]
    public string? DsdRateLabel => IsDsd ? FormatDsdRate(SampleRate) : null;

    internal static bool IsDsdFile(string? filePath, string? codec)
    {
        var ext = Path.GetExtension(filePath.AsSpan());
        if (ext.Equals(".dsf", StringComparison.OrdinalIgnoreCase) || ext.Equals(".dff", StringComparison.OrdinalIgnoreCase))
            return true;
        var c = codec ?? string.Empty;
        return c.StartsWith("DSD", StringComparison.OrdinalIgnoreCase) || c.StartsWith("DSF", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// "DSD64 2.8 MHz" / "DSD128 5.6 MHz": how DSD rates are named (the multiple of 44.1 kHz,
    /// or of 48 kHz for that family). Null below 1 MHz (no DSD rate known).
    /// </summary>
    internal static string? FormatDsdRate(int sampleRate)
    {
        if (sampleRate < 1_000_000) return null;
        var multiple = sampleRate % 44100 == 0 ? sampleRate / 44100 : sampleRate / 48000;
        return $"DSD{multiple} {sampleRate / 1_000_000.0:0.0} MHz";
    }

    /// <summary>Date added in the user's short date format (Songs list column, GitHub #151).</summary>
    [JsonIgnore]
    public string DateAddedFormatted => DateAdded == default ? string.Empty : DateAdded.ToLocalTime().ToString("d");

    /// <summary>Formatted bits per sample string.</summary>
    [JsonIgnore]
    public string BitsPerSampleFormatted => BitsPerSample > 0 ? $"{BitsPerSample} bit" : "N/A";

    // ── Lossless detection ──

    /// <summary>
    /// Whether this track's format is lossless, determined by codec analysis.
    /// Uses the actual codec string from TagLib# for M4A/MP4 containers
    /// (ALAC = lossless, AAC = lossy), with file extension as fallback.
    /// </summary>
    [JsonIgnore]
    public bool IsLossless =>
        // DSD is the 1-bit master format SACDs carry: lossless by definition.
        IsDsd || IsLosslessCodec(Codec, Path.GetExtension(FilePath.AsSpan()));

    /// <summary>
    /// Lossless or not, from the codec the scan stored (TagLib's description, e.g. "Flac Audio",
    /// "MPEG-4 Audio (alac)") and the file's extension when the codec says nothing. The scan
    /// (MetadataService) and the library share this rule. Allocation-free: the Statistics rows,
    /// the Lossy songs list and the Songs quality filter run it over every song.
    /// </summary>
    public static bool IsLosslessCodec(string? codec, ReadOnlySpan<char> extension)
    {
        var c = codec ?? string.Empty;
        // Lossy codecs a WAV or AIFF file can carry. ADPCM's names hold "pcm" ("Intel ADPCM
        // Audio", "Microsoft Adaptive PCM Audio"); G.711 A-law / mu-law keep 8 companded bits
        // (GitHub #281: these counted as lossless and stayed out of the Lossy songs list).
        if (Has(c, "adpcm") || Has(c, "adaptive pcm") || Has(c, "alaw") || Has(c, "mulaw"))
            return false;
        // A hybrid WavPack file without its correction file (the scan marks it, see
        // MetadataService.IsWavPackHybrid).
        if (Has(c, "hybrid"))
            return false;
        // Check codec string first (most reliable for container formats like M4A)
        if (Has(c, "flac") || Has(c, "alac") || Has(c, "lossless") || Has(c, "pcm") ||
            Has(c, "wavpack") || Has(c, "monkey"))
            return true;
        // A lossy stream named by its codec wins over a lossless container's extension: an MP3
        // inside a WAV file ("ISO/MPEG Layer 3 Audio") showed under MP3 but counted as lossless.
        if (Has(c, "mpeg") || Has(c, "layer") || Has(c, "mp3") || Has(c, "aac") || Has(c, "mp4a") ||
            Has(c, "opus") || Has(c, "vorbis") || Has(c, "wma") || Has(c, "windows media"))
            return false;

        // Fall back to file extension for explicitly lossless formats. M4A/MP4 count as lossless
        // only when the codec says ALAC (checked above).
        return IsExt(extension, ".flac") || IsExt(extension, ".wav") || IsExt(extension, ".aiff") ||
               IsExt(extension, ".aif") || IsExt(extension, ".aifc") || IsExt(extension, ".ape") ||
               IsExt(extension, ".wv") || IsExt(extension, ".alac") || IsExt(extension, ".dsf") ||
               IsExt(extension, ".dff");
    }

    private static bool Has(string text, string part) => text.Contains(part, StringComparison.OrdinalIgnoreCase);

    private static bool IsExt(ReadOnlySpan<char> extension, string ext) => extension.Equals(ext, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether this track is Hi-Res Lossless, by Apple Music's tiers (Apple Newsroom, 17 May 2021,
    /// "Apple Music announces Spatial Audio with Dolby Atmos; will bring Lossless Audio to entire
    /// catalog": "Apple Music's Lossless tier starts at CD quality, which is 16 bit at 44.1 kHz,
    /// and goes up to 24 bit at 48 kHz"; "Hi-Resolution Lossless all the way up to 24 bit at
    /// 192 kHz"). So Lossless reaches 24-bit/48 kHz, and anything lossless beyond it - a sample
    /// rate above 48 kHz (88.2, 96, 176.4, 192 kHz) or more than 24 bits - is Hi-Res. 24-bit/48 kHz
    /// is standard Lossless, not Hi-Res; so is 16-bit/48 kHz.
    /// </summary>
    [JsonIgnore]
    public bool IsHiResLossless =>
        IsLossless &&
        (SampleRate > 48000 || BitsPerSample > 24);

    /// <summary>Audio quality badge text: "Lossless", "Hi-Res Lossless",
    /// or the short codec name for lossy formats (e.g. "AAC", "MP3").</summary>
    [JsonIgnore]
    public string AudioQualityBadge
    {
        get
        {
            if (IsHiResLossless) return QualityText("Statistics.HiResLossless");
            if (IsLossless) return QualityText("Statistics.Lossless");
            return CodecShortName;
        }
    }

    /// <summary>Tooltip sentence explaining the badge kind; empty when no badge.</summary>
    [JsonIgnore]
    public string AudioQualityDescription
    {
        get
        {
            if (IsLossless) return QualityText("Statistics.LosslessMeaning");
            if (CodecShortName.Length > 0) return QualityText("Statistics.LossyMeaning");
            return string.Empty;
        }
    }

    /// <summary>
    /// The title line of the desktop quality hover: none for Lossless / Hi-Res Lossless (owner
    /// 12-11: the badge the hover sits on already says it), the badge otherwise ("AAC").
    /// </summary>
    [JsonIgnore]
    public string AudioQualityHoverTitle => IsLossless ? string.Empty : AudioQualityBadge;

    private static readonly Dictionary<string, string> EnglishQualityTexts = new()
    {
        ["Statistics.Lossless"] = "Lossless",
        ["Statistics.HiResLossless"] = "Hi-Res Lossless",
        ["Statistics.LosslessMeaning"] = LosslessDescription,
        ["Statistics.LossyMeaning"] = LossyDescription,
        ["Statistics.MixedQuality"] = Noctis.Models.Album.MixedQualityBadge,
        ["Statistics.MixedMeaning"] = Noctis.Models.Album.MixedQualityDescription,
        ["Statistics.MixedQualityDetail"] = "{0} lossless · {1} lossy ({2})",
    };

    private static string EnglishQualityText(string key, object[] args) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, EnglishQualityTexts[key], args);

    private static Func<string, object[], string> s_qualityText = EnglishQualityText;

    /// <summary>
    /// How the quality badge and its tooltip read ("Lossless", "Mixed", the sentences under
    /// them): the app passes its string lookup, as Album.SetDurationText (they were English in
    /// every language, 12-06). The lookup reads the current language each time, so a switch
    /// only needs Album.NotifyCaptionChanged. Null restores English.
    /// </summary>
    public static void SetQualityText(Func<string, object[], string>? text) =>
        s_qualityText = text ?? EnglishQualityText;

    internal static string QualityText(string key, params object[] args) => s_qualityText(key, args);

    public const string LosslessDescription =
        "Lossless audio preserves more detail from the original recording.";
    public const string LossyDescription =
        "Compressed audio that balances sound quality with smaller file size.";

    /// <summary>Short codec label for badge display (e.g. "FLAC", "ALAC", "AAC", "MP3").</summary>
    [JsonIgnore]
    public string CodecShortName
    {
        get
        {
            var c = Codec ?? string.Empty;
            if (Has(c, "flac")) return "FLAC";
            if (Has(c, "alac") || Has(c, "apple lossless")) return "ALAC";
            if (Has(c, "aiff")) return "AIFF";
            if (Has(c, "wavpack")) return "WV";
            if (Has(c, "monkey")) return "APE";
            if (Has(c, "pcm") || Has(c, "wav")) return "WAV";
            if (Has(c, "layer 3") || Has(c, "mp3")) return "MP3";
            if (Has(c, "aac") || Has(c, "mp4a")) return "AAC";
            if (Has(c, "opus")) return "OPUS";
            if (Has(c, "vorbis")) return "OGG";
            if (Has(c, "wma") || Has(c, "windows media")) return "WMA";
            if (IsDsd) return "DSD";

            // Fallback to file extension when the codec string matched nothing
            var ext = Path.GetExtension(FilePath.AsSpan());
            if (IsExt(ext, ".flac")) return "FLAC";
            // M4A/MP4 containers default to lossy AAC; only a codec string
            // identifying lossless content means ALAC (mirrors IsLossless).
            if (IsExt(ext, ".m4a") || IsExt(ext, ".m4b") || IsExt(ext, ".mp4")) return Has(c, "lossless") ? "ALAC" : "AAC";
            if (IsExt(ext, ".wav")) return "WAV";
            if (IsExt(ext, ".aiff") || IsExt(ext, ".aif") || IsExt(ext, ".aifc")) return "AIFF";
            if (IsExt(ext, ".ape")) return "APE";
            if (IsExt(ext, ".wv")) return "WV";
            if (IsExt(ext, ".alac")) return "ALAC";
            if (IsExt(ext, ".mp3")) return "MP3";
            if (IsExt(ext, ".aac")) return "AAC";
            if (IsExt(ext, ".opus")) return "OPUS";
            if (IsExt(ext, ".ogg") || IsExt(ext, ".oga")) return "OGG";
            if (IsExt(ext, ".wma") || IsExt(ext, ".asf")) return "WMA";
            return "";
        }
    }

    /// <summary>Detailed audio quality info for tooltip (e.g. "16-bit/96 kHz ALAC"): the same line
    /// as the album badge's (owner 12-05: the track tooltip said "24-bit/44.1kHz", unspaced).</summary>
    [JsonIgnore]
    public string AudioQualityDetailedInfo => QualityDetailLine;

    /// <summary>
    /// The technical line the album badge's detail shows for one track: "24-bit/48 kHz ALAC",
    /// "256 kbps 44.1 kHz AAC" (bitrate only for a compressed file; bit depth and rate only when
    /// known), the codec alone when nothing else is, empty when there is no codec either.
    /// What <see cref="Album.AudioQualityDetailedInfo"/> builds for its representative track, and
    /// the phone's Now Playing quality card for the playing track.
    /// </summary>
    [JsonIgnore]
    public string QualityDetailLine
    {
        get
        {
            var parts = new List<string>();
            if (!IsLossless && Bitrate > 0)
                parts.Add($"{Bitrate} kbps");
            if (DsdRateLabel is { } dsd)
                return dsd; // "DSD64 2.8 MHz" says bit depth, rate and codec at once
            if (BitsPerSample > 0 && SampleRate > 0)
                parts.Add($"{BitsPerSample}-bit/{SampleRate / 1000.0:0.###} kHz");
            else if (BitsPerSample > 0)
                parts.Add($"{BitsPerSample}-bit");
            else if (SampleRate > 0)
                parts.Add($"{SampleRate / 1000.0:0.###} kHz");

            var codec = CodecShortName;
            if (!string.IsNullOrEmpty(codec))
                parts.Add(codec);

            return string.Join(" ", parts);
        }
    }

    /// <summary>
    /// True when a track artist line should be shown in album track rows:
    /// show for collaborations or when the track artist differs from album artist.
    /// </summary>
    [JsonIgnore]
    public bool ShouldShowArtistSubtitleInAlbum
    {
        get
        {
            // Always show the subtitle when the user wants composer visible in all views.
            if (ShowComposerInAllViews && !string.IsNullOrWhiteSpace(Composer))
                return true;

            var trackArtists = ParseArtistTokens(Artist);
            if (trackArtists.Length == 0)
                return false;

            var albumArtists = ParseArtistTokens(AlbumArtist);
            if (albumArtists.Length > 0 && TokensEqual(trackArtists, albumArtists))
                return false;

            if (trackArtists.Length > 1)
                return true;

            if (albumArtists.Length == 0)
                return false;

            return !TokensEqual(trackArtists, albumArtists);
        }
    }

    private static bool TokensEqual(string[] left, string[] right)
    {
        if (left.Length != right.Length)
            return false;

        var set = left.ToHashSet(StringComparer.OrdinalIgnoreCase);
        return set.SetEquals(right);
    }

    /// <summary>Available media kind values for the Options tab dropdown.</summary>
    public static readonly string[] AvailableMediaKinds = { "Music", "Podcast", "Audiobook", "Voice Memo", "Music Video" };

    public static string GetPrimaryArtist(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var tokens = ParseArtistTokens(value);
        return tokens.Length > 0 ? tokens[0] : value.Trim();
    }

    /// <summary>Splits a credit into its distinct names using the separators configured in
    /// Settings → Library (see <see cref="ArtistCredit"/>).</summary>
    internal static string[] ParseArtistTokens(string? value) => ArtistCredit.Split(value);

    /// <summary>
    /// Artist text to show in list views. When ShowComposerInAllViews is set and a Composer exists,
    /// returns "Artist — Composer". The credit part is <see cref="ArtistCreditDisplay"/>.
    /// </summary>
    [JsonIgnore]
    public string ArtistDisplay =>
        ShowComposerInAllViews && !string.IsNullOrWhiteSpace(Composer)
            ? $"{ArtistCreditDisplay} \u2014 {Composer}"
            : ArtistCreditDisplay;

    /// <summary>
    /// The artist credit as every surface shows it (rows, island, lyrics page, mini player,
    /// media controls, Discord): separators read as commas (<see cref="ArtistCredit.Display(string?)"/>),
    /// or the tag's text exactly as written while <see cref="ArtistCredit.ShowAsTagged"/> is on
    /// (GitHub #187). Never the composer.
    /// </summary>
    [JsonIgnore]
    public string ArtistCreditDisplay => ArtistCredit.Display(Artist, ArtistTagText);

    /// <summary>Re-reads the computed artist lines in bindings after the display mode flips
    /// (<see cref="ArtistCredit.ShowAsTagged"/>), which no property of this track notices.</summary>
    public void NotifyArtistDisplayChanged()
    {
        OnPropertyChanged(nameof(ArtistCreditDisplay));
        OnPropertyChanged(nameof(ArtistDisplay));
    }

    /// <summary>
    /// Title text to show in list views. When UseWorkAndMovement is set and a Work/Movement exists,
    /// returns "Work: Movement" (or just Work / Movement when one is missing). Falls back to Title.
    /// </summary>
    [JsonIgnore]
    public string TitleDisplay
    {
        get
        {
            if (!UseWorkAndMovement) return Title;

            var hasWork = !string.IsNullOrWhiteSpace(WorkName);
            var hasMovement = !string.IsNullOrWhiteSpace(MovementName);

            if (hasWork && hasMovement) return $"{WorkName}: {MovementName}";
            if (hasWork) return WorkName;
            if (hasMovement) return MovementName;
            return Title;
        }
    }

    /// <summary>"Title, Artist" as the row shows them. A track list row's accessible name
    /// falls back to its item's ToString(), so screen readers read the song, not the type.</summary>
    public override string ToString() => $"{TitleDisplay}, {ArtistDisplay}";
}
