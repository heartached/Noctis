using System.Text.Json.Serialization;

namespace Noctis.Models;

/// <summary>
/// Application settings, persisted to settings.json in %APPDATA%\Noctis\.
/// </summary>
public class AppSettings : IJsonOnDeserializing
{
    /// <summary>Directories to scan for music files.</summary>
    public List<string> MusicFolders { get; set; } = new();

    /// <summary>Phone: albums the user pinned from the long-press sheet (Library → Pinned rail).
    /// Playlists pin through Playlist.IsPinned instead.</summary>
    public List<Guid> PinnedAlbumIds { get; set; } = new();

    /// <summary>Phone: artists pinned to Library → Pinned, by name (artists have no stable id
    /// across rescans).</summary>
    public List<string> PinnedArtistNames { get; set; } = new();

    /// <summary>Phone: songs pinned to Library → Pinned.</summary>
    public List<Guid> PinnedTrackIds { get; set; } = new();

    /// <summary>Phone: the Library tab's list rows (Playlists, Artists, Albums, Songs, Favorites,
    /// Downloaded) in the order the user arranged them under Edit. Each entry is a row key; a
    /// leading "-" marks a row switched off ("-Favorites"). Empty = the default set. Keys this
    /// build does not know are skipped, and rows missing from the list (added by a later build)
    /// follow the listed ones in their default order and state.</summary>
    public List<string> PhoneLibraryRows { get; set; } = new();

    /// <summary>Phone: which songs the Library's lists show (Discord #mobile-beta, 11-17): "Phone"
    /// (the phone's own files), "Computer" (the signed-in computer's songs) or empty for all of
    /// them. Unknown values read as all.</summary>
    public string PhoneLibrarySource { get; set; } = "";

    /// <summary>Phone: Settings › Music Folders › Find All Music Automatically. The library also
    /// takes every song Android's media index knows (MediaStore), besides the folders.</summary>
    public bool PhoneAllMusic { get; set; }

    /// <summary>Phone, Settings › Library › Scan Library: how often a start rescans while
    /// <see cref="ScanOnStartup"/> is on, "" (every start, the default), "Daily" or "Weekly"
    /// (Mobile ScanSchedules). ScanOnStartup off is Manual Only.</summary>
    public string PhoneScanSchedule { get; set; } = "";

    /// <summary>Phone: when the last library scan finished (UTC), started or asked for; Daily and
    /// Weekly count from it, Settings › Rescan Library shows it.</summary>
    public DateTime? PhoneLastScanUtc { get; set; }

    /// <summary>GitHub #71: whether files/folders dropped onto Noctis are moved into the
    /// managed "Noctis Imports" folder and added to the library (true, the original
    /// behaviour) or played/queued from where they are without touching the library.
    /// Off on a new install (2026-11-14): a song dragged in from Downloads vanished from there
    /// (File.Move); off, the drop zones say what happens (Play now / Add to library, files stay
    /// where they are / New playlist). A settings.json saved before the setting existed keeps
    /// it on (<see cref="OnDeserializing"/>).</summary>
    public bool ImportDroppedMedia { get; set; }

    /// <summary>GitHub #74: playlist page furniture, each opt-out. Album run headers
    /// above each same-album run, the NEW badge on tracks added in the last 7 days,
    /// and the Added / Favorite columns.</summary>
    public bool PlaylistShowAlbumHeaders { get; set; } = true;
    public bool PlaylistShowNewBadge { get; set; } = true;

    /// <summary>How many days a track stays NEW on a playlist page (11-23; it was always 7).
    /// One of <see cref="PlaylistNewBadgeDayChoices"/>.</summary>
    public int PlaylistNewBadgeDays { get; set; } = 7;

    /// <summary>The NEW badge lengths Settings offers, in days.</summary>
    public static IReadOnlyList<int> PlaylistNewBadgeDayChoices { get; } = new[] { 1, 3, 7, 14, 30 };

    /// <summary>The nearest of <see cref="PlaylistNewBadgeDayChoices"/>: a hand-edited value snaps.</summary>
    public static int SnapPlaylistNewBadgeDays(int days) =>
        PlaylistNewBadgeDayChoices.MinBy(c => Math.Abs((long)c - days));
    public bool PlaylistShowAddedColumn { get; set; } = true;
    public bool PlaylistShowFavoriteColumn { get; set; } = true;

    /// <summary>The Featured Artists / Suggested rail on the right of a playlist page
    /// (Discord, DendyAly 11-02). Off hides it and skips its artist pictures and the
    /// suggestion scan; the track list takes the width.</summary>
    public bool PlaylistShowSideRail { get; set; } = true;

    /// <summary>Album pages show a clickable heart on every song row, faint until favorited
    /// (Discord 11-24, sina: favoriting from an album took the "..." menu). Off shows the
    /// heart only on favorited songs and it can't be clicked, the old look. On for a new
    /// install; a settings.json saved before the setting existed keeps it off
    /// (<see cref="OnDeserializing"/>).</summary>
    public bool AlbumShowSongHearts { get; set; } = true;

    /// <summary>Album pages list, under the songs, the songs of a partly owned album the library
    /// does not have (Discord 12-15, Otter; off for Duckyvictus). Looked up on Deezer when an
    /// album page opens, only for an album the tags show is incomplete, cached 30 days, and
    /// never while Deezer is switched off under Metadata providers; on by default.</summary>
    public bool AlbumShowMissingSongs { get; set; } = true;

    /// <summary>File paths explicitly removed from the library. Skipped during rescans.</summary>
    public List<string> ExcludedFilePaths { get; set; } = new();

    /// <summary>Persistent include/exclude rules for scanning.</summary>
    public List<FolderRule> FolderRules { get; set; } = new();

    /// <summary>Folders (any level) the user hid from the library in the Folders view. Their
    /// tracks stay scanned and in library.json, with their play counts, favorites and ratings,
    /// but drop out of every other view until the folder is shown again. No rescan either way.</summary>
    public List<string> HiddenLibraryFolders { get; set; } = new();

    /// <summary>Directory names to ignore while scanning (case-insensitive).</summary>
    public List<string> IgnoredFolderNames { get; set; } = new() { ".git", "node_modules", "$recycle.bin", "system volume information" };

    /// <summary>Current theme: "Gray", "Dark", "Light", "Midnight", "Ink", "Smoke", "System",
    /// "Custom:&lt;id&gt;" or "Pack:&lt;key&gt;". An older "MidnightBlack" value is migrated at load.
    /// "System" follows the OS: <see cref="SystemDarkTheme"/> in dark mode, Light in light mode.</summary>
    public string Theme { get; set; } = "Gray";

    /// <summary>Built-in dark theme used while <see cref="Theme"/> is "System" and the OS is dark.</summary>
    public string SystemDarkTheme { get; set; } = "Gray";

    /// <summary>UI language: a culture name shipped in Localization/ ("es") or "" to follow the OS.</summary>
    public string Language { get; set; } = "";

    /// <summary>Plugin ids (plugin.json "id"; the folder name for a legacy plugin without one)
    /// the user switched off in Settings → Plugins. Older builds stored folder names; the
    /// plugin host rewrites those to ids on load.</summary>
    public List<string> DisabledPlugins { get; set; } = new();

    /// <summary>Plugin ids whose screens the user took off the sidebar (Settings → Plugins → the
    /// plugin's "Show in sidebar", or the row's Hide from sidebar). Every other running plugin
    /// that adds a screen gets a sidebar entry.</summary>
    public List<string> SidebarHiddenPlugins { get; set; } = new();

    /// <summary>
    /// "Community plugins" switch (Settings → Plugins). False = restricted mode: no
    /// third-party plugin code is loaded. Null = never decided (a settings.json from before
    /// this switch existed): the plugin host sets it on first load, ON when plugins were
    /// already installed (they ran before this switch existed), OFF for everyone else.
    /// Defaults the app creates itself (no usable settings file, Reset) set it to false.
    /// </summary>
    public bool? CommunityPluginsEnabled { get; set; }

    /// <summary>Plugin id → the permissions the user approved when enabling it. A plugin
    /// whose plugin.json asks for more (after an update) waits for approval again.</summary>
    public Dictionary<string, List<string>> PluginPermissionGrants { get; set; } = new();

    /// <summary>Plugin id → setting key → value (invariant text) for settings declared in plugin.json.</summary>
    public Dictionary<string, Dictionary<string, string>> PluginSettingValues { get; set; } = new();

    /// <summary>Plugin id → "version|zip sha256|payload hash" of an installed copy whose zip matched
    /// its official listing (plugins/index.json, author Noctis) at install time; the payload hash is
    /// of the files installed (PluginPayloadHash), checked at every load. A fourth part "pinned"
    /// marks a payload hash taken at first load from a record written by 1.7.3 or older, until the
    /// listed zip confirms it. Only these show the verified mark in Settings → Plugins; written by
    /// the plugin host on install, dropped on remove.</summary>
    public Dictionary<string, string> VerifiedOfficialPlugins { get; set; } = new();

    /// <summary>
    /// Marker for the v2 theme migration. In v1, "Dark" denoted today's Gray colours.
    /// On first load post-upgrade, a stored "Dark" with this flag false is rewritten to "Gray"
    /// so existing users keep their visual; future explicit "Dark" picks set this true and
    /// are honoured as the new dark theme.
    /// </summary>
    public bool ThemeV2Migrated { get; set; } = false;

    /// <summary>Display name shown in the Settings profile section.</summary>
    public string ProfileName { get; set; } = string.Empty;

    /// <summary>Absolute path to the user's avatar image, or empty for the default placeholder.</summary>
    public string ProfileAvatarPath { get; set; } = string.Empty;

    /// <summary>Accent preset name ("Crimson", "Sunset", ..., or "Custom").</summary>
    public string AccentPresetName { get; set; } = "Crimson";

    /// <summary>Active accent colour as #RRGGBB hex (mirrors the preset; honoured when preset is "Custom").</summary>
    public string AccentColorHex { get; set; } = "#E74856";

    /// <summary>The accent (#RRGGBB) in effect before a custom theme put its own in: deleting that
    /// theme while it is active puts this one back (it went to Crimson). Null when unknown.</summary>
    public string? AccentBeforeCustomThemeHex { get; set; }

    /// <summary>The preset name that went with <see cref="AccentBeforeCustomThemeHex"/>.</summary>
    public string? AccentBeforeCustomThemeName { get; set; }

    /// <summary>Accent recolours from the playing track's cover; the chosen accent returns when nothing plays.</summary>
    public bool AccentFollowsArtwork { get; set; }

    /// <summary>GitHub #125: artist, album and genre names in song lists take the accent colour.
    /// Off shows them in the plain text colour.</summary>
    public bool AccentTrackLinks { get; set; } = true;

    /// <summary>Discord 12-19 (Andre): a song row clicked (or double-clicked to play) stays marked.
    /// Off: a row picked by a plain click shows no mark; Ctrl / Shift / key selections still do.</summary>
    public bool HighlightClickedSong { get; set; } = true;

    /// <summary>Discord 12-19 (Luwi): how song lists mark the playing song: "FullRow" (the accent
    /// fill) or "TitleOnly" (no fill, the title in the accent colour).</summary>
    public string PlayingSongHighlight { get; set; } = "FullRow";

    /// <summary>GitHub #240: the window and page background take a subtle shade of the accent
    /// colour (App.SetAccent via AccentWindowTint). Off keeps the theme's own colours.</summary>
    public bool TintWindowWithAccent { get; set; }

    /// <summary>Discord 12-15 (Halil): Settings › Appearance › Borders, how strong the outlines
    /// round the player bar, the sidebar, pop-ups, menus and the glass panels are: "None",
    /// "Subtle", "Normal" (the themes as drawn) or "Strong" (App.SetBorders via BorderStrength).</summary>
    public string Borders { get; set; } = "Normal";

    /// <summary>Settings › Appearance › App Icon: id of the window/taskbar/tray icon
    /// ("classic", "blush", "sky", ...). Unknown ids fall back to classic.</summary>
    public string AppIcon { get; set; } = "classic";

    /// <summary>Phone: "System" (follow Android's dark/light), "Dark" (the dark theme in
    /// <see cref="Theme"/>) or "Light".</summary>
    public string MobileAppearance { get; set; } = "System";

    /// <summary>Phone, Settings › Theme: the dark theme ("Ink", "Smoke", "Dark", "Midnight" or a
    /// colour theme named after its background, "forest"), shown when <see cref="MobileAppearance"/>
    /// is "Dark", or "System" on a dark phone. Empty until the phone first starts with themes: it
    /// is then migrated from <see cref="Theme"/> and <see cref="MobileBackground"/> (PhoneThemes).</summary>
    public string MobileThemeName { get; set; } = "";

    /// <summary>Phone, Settings › Accent › Match Theme: a colour theme's own accent is used instead
    /// of <see cref="AccentColorHex"/>. Themes without one (Light, the dark styles) keep the accent.</summary>
    public bool MobileAccentFollowsTheme { get; set; } = true;

    /// <summary>Phone, Settings › Accent › Match Artwork: the accent takes the playing song's cover
    /// colour; <see cref="AccentColorHex"/> stays the chosen one, worn when nothing plays or the
    /// cover is grey. The phone's own (the desktop has <see cref="AccentFollowsArtwork"/>).</summary>
    public bool MobileAccentFollowsArtwork { get; set; }

    /// <summary>Phone: the lyrics page's text size on top of the system font scale (0.8-1.6).</summary>
    public double MobileLyricsTextScale { get; set; } = 1.0;

    /// <summary>Phone, Settings › Listening History › Keep History: days of plays kept (older ones are
    /// dropped when the app starts and when this changes). 0 keeps them forever.</summary>
    public int MobileKeepHistoryDays { get; set; }

    /// <summary>Phone, Settings › Listening History › Share with Computer: the plays of the computer's
    /// songs are sent to it (as scrobbles, on the next sync). Off keeps them on the phone.</summary>
    public bool MobileShareHistory { get; set; } = true;

    /// <summary>Phone, Settings › Pick Up on Computer: the phone's queue and place are sent to the
    /// computer, which offers to continue from them. Off by default.</summary>
    public bool MobilePickUpOnComputer { get; set; }

    /// <summary>Phone, Settings › Appearance › Player Bar: the mini player's elapsed part filled in
    /// the cover's colour. Off (the default) leaves the capsule plain glass, as Apple's.</summary>
    public bool MobilePlayerBarProgressFill { get; set; }

    /// <summary>Phone, Settings › Appearance › Player Bar: the bright progress line along the mini
    /// player's bottom edge. Off by default.</summary>
    public bool MobilePlayerBarProgressLine { get; set; }

    /// <summary>Phone, Settings › Appearance › Album Colours: album and artist pages painted in a
    /// deep shade of the cover's colour. Off, they keep the theme's plain pages. On by default.</summary>
    public bool MobileArtworkPageColors { get; set; } = true;

    /// <summary>Phone, Settings › Library › Show in Song Rows: the small mark at the end of a song
    /// row's artist line, "Off", "Ratings" (stars on rated songs; the default) or "Favorites" (a heart).</summary>
    public string MobileSongRowMark { get; set; } = "Ratings";
    /// <summary>Phone, Settings › Appearance › Now Playing Artwork: the cover as it is (Cover, the
    /// default), or printed on a spinning record (Vinyl) or disc (CD). Saved by name; anything
    /// unknown reads as Cover.</summary>
    public string MobileNowPlayingArtwork { get; set; } = "Cover";

    /// <summary>Phone: Settings › Appearance › Animated Covers, "Off", "WifiOnly" (the default) or
    /// "Always": when Now Playing's cover moves and the computer's loops may download.</summary>
    public string MobileAnimatedCovers { get; set; } = "WifiOnly";

    /// <summary>Phone: the sort each list was left in, by list ("Nav.Songs", "Nav.Playlists",
    /// "Playlist:{id}"): a sort name, with " desc" when reversed. A list in its own order has no
    /// entry; a name the phone does not know reads as its own order.</summary>
    public Dictionary<string, string> MobileListSorts { get; set; } = new();

    /// <summary>Phone: Search's Recent Searches, newest first, each once (ignoring case), at most
    /// ten. A search is kept once a result is opened or the keyboard's Search key is pressed.</summary>
    public List<string> MobileRecentSearches { get; set; } = new();

    /// <summary>Phone, Settings › Appearance › Now Playing Background: how dark the wash behind
    /// Now Playing is, -50 (darker) to 50 (brighter); 0, the default, is the stock shade.</summary>
    public int MobileNowPlayingBrightness { get; set; }

    /// <summary>Phone, Settings › Appearance › Now Playing Background: "Wash" (the default, the
    /// cover's colours) or "BlurredCover" (the cover itself, blurred, under a black tint). Saved by
    /// name; anything unknown reads as Wash.</summary>
    public string MobileNowPlayingBackground { get; set; } = "Wash";

    /// <summary>Phone, Blurred Cover's Blur, 0-100 (50, the default, is a medium-strong blur).</summary>
    public int MobileNowPlayingBlur { get; set; } = 50;

    /// <summary>Phone, Blurred Cover's Dim: the black tint over it, 0-60 percent (15 by default).</summary>
    public int MobileNowPlayingDim { get; set; } = 15;

    /// <summary>Phone, Settings › Appearance › Liquid Glass Tab Pill: the selected tab's pill stays
    /// clear glass instead of the dark tinted pill. Off by default.</summary>
    public bool MobileGlassTabPill { get; set; }

    /// <summary>Phone, Settings › Appearance › Reduce Glass (beta testers 11-22): the menus, the
    /// floating bars and the header buttons draw a plain fill instead of Liquid Glass (no backdrop
    /// blur or lens). Off by default.</summary>
    public bool MobileReduceGlass { get; set; }

    /// <summary>Phone, Settings › Tab Bar (beta testers 11-17): the tabs on the bottom bar, in order,
    /// by name ("Home", "Songs", ...). Empty (the default, and what a settings file without the field
    /// reads as) = Home, Favorites, Playlists, Library, Search. Names this build does not know are
    /// skipped; Library is always kept.</summary>
    public List<string> MobileTabBar { get; set; } = new();

    /// <summary>Phone, Settings › Listening › Played Songs in Queue: the Queue page keeps the songs
    /// already played in a History section above the current track (a tap plays one again). Off by
    /// default: played songs leave the Queue page, as they always have.</summary>
    public bool MobileQueueShowHistory { get; set; }

    /// <summary>Phone, Settings › Account › Show Remote on Home (Discord beta 11-22): a Remote button
    /// next to the profile picture on Home, while signed in. On by default (a settings file without
    /// the field reads as on; a saved false stays off).</summary>
    public bool MobileHomeRemote { get; set; } = true;

    /// <summary>Phone, Settings › Downloads › Download on Wi-Fi Only: the phone fetches songs from the
    /// computer only on an unmetered network (Wi-Fi), never over mobile data. On by default.</summary>
    public bool MobileDownloadWifiOnly { get; set; } = true;

    /// <summary>Phone, Android 13 and later (GitHub #316): the start's note on notifications was
    /// answered (Allow Notifications or Not Now), so it is not shown again. Settings › Library ›
    /// Downloads › Notifications stays the way back.</summary>
    public bool MobileNotificationsAnswered { get; set; }

    /// <summary>Phone, Account › Only Songs on This Phone (Discord #mobile-beta 12-08, 12-10): the
    /// computer's songs the phone has not downloaded stay off the phone's library, while playlists,
    /// favorites and plays still sync for the songs it has. Off by default.</summary>
    public bool MobilePhoneSongsOnly { get; set; }

    /// <summary>Phone, Settings › Appearance › Smooth Motion: the app asks the screen for its fastest
    /// refresh rate (up to 120 Hz on phones that have it); off, it asks for 60 Hz, which uses less
    /// battery. On by default.</summary>
    public bool MobileSmoothMotion { get; set; } = true;

    /// <summary>Phone, Settings › Background: the page background. "Off" (the default, and what a
    /// settings file without the field reads as) is the plain theme colour; "Artwork" a mesh of
    /// the playing cover's colours; otherwise the id of a Neutral or Colour mesh ("ash", "ember").</summary>
    public string MobileBackground { get; set; } = "Off";

    /// <summary>Phone, Settings › Background › Slow Motion: the mesh's colours drift gently.
    /// Off by default; it also stays still while Android's Battery Saver is on.</summary>
    public bool MobileBackgroundMotion { get; set; }

    /// <summary>Phone, Settings › Background › Strength: how strong the colour wash is, 0.2-1.</summary>
    public double MobileBackgroundStrength { get; set; } = 0.6;

    /// <summary>Phone scrobbling route: false = through the computer (plays queue for it on sync),
    /// true = the phone sends plays to Last.fm / ListenBrainz itself. A play goes one way only,
    /// decided when it is counted.</summary>
    public bool MobileScrobbleFromPhone { get; set; } = false;

    /// <summary>Phone, From This Phone: send plays to the connected services.</summary>
    public bool MobileScrobbleSendPlays { get; set; } = true;

    /// <summary>Phone, From This Phone: tell the connected services what is playing now.</summary>
    public bool MobileScrobbleNowPlaying { get; set; } = true;

    /// <summary>User-defined custom themes selectable from the Themes row.</summary>
    public List<CustomThemeDefinition> CustomThemes { get; set; } = new();

    /// <summary>Last volume level (0–100).</summary>
    public int Volume { get; set; } = 75;

    /// <summary>Whether to scan for new/changed music files on startup.</summary>
    public bool ScanOnStartup { get; set; } = true;

    /// <summary>
    /// Whether to continuously watch the media folders and update the library in
    /// near-real-time as files are added/removed/changed (FileSystemWatcher).
    /// </summary>
    public bool WatchFoldersEnabled { get; set; } = true;

    /// <summary>
    /// Hide songs when their drive is disconnected (Discord, jfoifs): a music folder on an SD
    /// card, USB drive or share that is away takes its songs out of every list, nothing
    /// deleted; back, they return and that folder alone is scanned. Which folders are away is
    /// never saved. Off by default: off, a folder that is away leaves its songs listed and a scan
    /// is abandoned, as before.
    /// </summary>
    public bool HideSongsOnDisconnectedDrives { get; set; }

    /// <summary>
    /// "Skip songs you already have" (owner 12-16): a file a scan, the folder watcher or a drop
    /// finds for the first time stays out of the library when it is the same song on the same
    /// release as one already in it (<see cref="Services.DuplicateMatcher.IsSameSong"/>). No file
    /// is moved, changed or deleted, and songs already in the library stay. Off by default, so
    /// nobody's library changes by itself; off again, the next scan brings the skipped files in.
    /// </summary>
    public bool SkipKnownSongs { get; set; }

    /// <summary>
    /// Inbox for new music (Discord request, MusicBee's Inbox): songs a scan or the folder
    /// watcher finds for the first time in a music folder that already holds songs wait in
    /// the Inbox, out of the library views, until added to the library or deleted. A new
    /// folder's songs (and a fresh library's first scan) are an import and skip it. Off by
    /// default; turning it off moves everything waiting into the library.
    /// </summary>
    public bool InboxEnabled { get; set; }

    /// <summary>
    /// Whether album covers may be read from the artwork embedded in each file's
    /// tags (ID3 APIC / FLAC picture / MP4 covr). Off = folder images only.
    /// </summary>
    public bool UseEmbeddedArtwork { get; set; } = true;

    /// <summary>
    /// Folder/filename template for the auto-organize tool. Tokens:
    /// {AlbumArtist} {Artist} {Album} {Title} {TrackNo} {DiscNo} {Year} {Genre}.
    /// </summary>
    public string OrganizePattern { get; set; } = "{AlbumArtist}/{Album}/{TrackNo} {Title}";

    /// <summary>Destination root for organized files. Empty = first media folder.</summary>
    public string OrganizeTargetRoot { get; set; } = string.Empty;

    /// <summary>When true, the in-app updater also offers GitHub pre-releases. Off = stable channel only.</summary>
    public bool IncludePrereleaseUpdates { get; set; } = false;

    /// <summary>Opt-in: download new releases in the background and install them at the next launch
    /// (Windows Inno install, Linux AppImage/tarball; macOS downloads only). Off = manual Update button.</summary>
    public bool AutoInstallUpdates { get; set; } = false;

    /// <summary>GitHub #323: Settings › Advanced › Automatic Backup (DataBackup). Off = backups only by hand.</summary>
    public bool AutoBackupEnabled { get; set; } = false;

    /// <summary>GitHub #323: where backups go. Empty = Documents/Noctis Backups (DataBackup.DefaultFolder).</summary>
    public string BackupFolder { get; set; } = string.Empty;

    /// <summary>GitHub #323: how often an automatic backup is made: "Day", "Week" or "Month".</summary>
    public string BackupInterval { get; set; } = "Week";

    /// <summary>Shows the Developer section (version manager + debug logs) in Settings → About.</summary>
    public bool DeveloperMode { get; set; } = false;

    /// <summary>Default page index (0=Home, 1=Songs, 2=Albums, 3=Artists, 4=Genres, 5=Playlists, 6=Favorites).</summary>
    public int DefaultPageIndex { get; set; } = 0;

    /// <summary>Configured remote/local source connections.</summary>
    public List<SourceConnection> SourceConnections { get; set; } = new();

    /// <summary>Window dimensions and position for restore on next launch.</summary>
    public double WindowWidth { get; set; } = 1280;
    public double WindowHeight { get; set; } = 800;
    public double WindowX { get; set; } = 100;
    public double WindowY { get; set; } = 100;
    public string MainWindowState { get; set; } = "Normal";

    /// <summary>
    /// Mini player size (DIPs) and screen position (pixels), reapplied every time it is
    /// reopened so it comes back where it was left instead of the top-right corner.
    /// Null until the mini player has been opened once — that's what selects the
    /// first-run placement, so these stay nullable rather than carrying magic defaults.
    /// </summary>
    public double? MiniPlayerWidth { get; set; }
    public double? MiniPlayerHeight { get; set; }
    public double? MiniPlayerX { get; set; }
    public double? MiniPlayerY { get; set; }

    /// <summary>The mini player's Full Artwork mode ("…" menu): the whole cover at any window
    /// size. Per computer, like the placement. While it is on, MiniPlayerWidth / Height keep the
    /// size it was entered from (what turning it off goes back to, after a restart too) and its
    /// own size is kept below.</summary>
    public bool MiniPlayerFullArtwork { get; set; } = false;
    public double? MiniPlayerFullArtworkWidth { get; set; }
    public double? MiniPlayerFullArtworkHeight { get; set; }

    /// <summary>The mini player's lyrics below the controls ("…" menu ▸ Lyrics below, GitHub #272): a
    /// tall panel the user sizes freely. Per computer, like Full Artwork: while it is on,
    /// MiniPlayerWidth / Height keep the size it was entered from and its own size is kept below.</summary>
    public bool MiniPlayerLyricsBelow { get; set; } = false;
    public double? MiniPlayerLyricsBelowWidth { get; set; }
    public double? MiniPlayerLyricsBelowHeight { get; set; }

    // ── Playback settings ──

    /// <summary>Whether crossfade between tracks is enabled.</summary>
    public bool CrossfadeEnabled { get; set; }

    /// <summary>Crossfade duration in seconds (1–12, fractional allowed).</summary>
    public double CrossfadeDuration { get; set; } = 6;

    /// <summary>GitHub #73: fade the level out before a pause lands and back in after a
    /// resume (off = the hard cut), over <see cref="PlayPauseFadeMs"/> milliseconds. On for new
    /// installs (2026-10-18); a settings.json saved before the toggle existed keeps it off
    /// (<see cref="OnDeserializing"/>).</summary>
    public bool PlayPauseFadeEnabled { get; set; } = true;

    public int PlayPauseFadeMs { get; set; } = 300;

    /// <summary>Skip Silence (Discord, Spark 11-23): a song starts at its first sound and ends
    /// after its last one; the silence at both ends is measured in the background (ffmpeg or libVLC),
    /// files are never changed. Off by default.</summary>
    public bool SkipSilenceEnabled { get; set; }

    /// <summary>Skip Silence level in dBFS: anything quieter counts as silence
    /// (<see cref="SkipSilenceThresholdMin"/> to <see cref="SkipSilenceThresholdMax"/>).</summary>
    public int SkipSilenceThresholdDb { get; set; } = SkipSilenceThresholdDefault;

    public const int SkipSilenceThresholdDefault = -50;
    public const int SkipSilenceThresholdMin = -80;
    public const int SkipSilenceThresholdMax = -20;

    /// <summary>GitHub #101: how much of a song (percent) has to be heard before the play
    /// counts (play count, Last Played, the play log). 0 = as soon as it starts, the old
    /// behaviour; otherwise one of <see cref="PlayCountThresholdChoices"/>. Half the song on a
    /// new install (2026-11-14): counted at the start, skipping through a shuffle filled Home,
    /// Stats and Wrapped with songs never heard (what #101 was about). A settings.json saved
    /// before the setting existed keeps 0 (<see cref="OnDeserializing"/>).</summary>
    public int PlayCountThresholdPercent { get; set; } = 50;

    /// <summary>The Settings picker's choices for <see cref="PlayCountThresholdPercent"/>.</summary>
    public static IReadOnlyList<int> PlayCountThresholdChoices { get; } = new[] { 0, 25, 50, 75, 90 };

    /// <summary>The nearest of <see cref="PlayCountThresholdChoices"/>: a hand-edited value snaps.</summary>
    public static int SnapPlayCountThreshold(int percent) =>
        PlayCountThresholdChoices.MinBy(c => Math.Abs((long)c - percent));

    /// <summary>Master toggle for Apple-style song transitions (drives AutoMixTransitionMode).</summary>
    public bool SongTransitionsEnabled { get; set; }
    /// <summary>Transition style when enabled: "AutoMix" (key/tempo aware) or "Crossfade" (fixed duration).</summary>
    public string TransitionStyle { get; set; } = "Crossfade";
    /// <summary>AutoMix strength: "Subtle", "Balanced", or "Extended".</summary>
    public string SongTransitionStrength { get; set; } = "Balanced";
    /// <summary>Whether AutoMix beat-matches when BPM/key metadata is available.</summary>
    public bool SongTransitionBeatMatch { get; set; } = true;

    /// <summary>Whether loudness normalization (Sound Check) is enabled.</summary>
    public bool SoundCheckEnabled { get; set; }

    /// <summary>Windows only: WASAPI exclusive-mode output for bit-perfect playback.</summary>
    public bool ExclusiveAudioEnabled { get; set; }

    /// <summary>Windows only: MMDevice endpoint id Noctis plays to (Settings → Output →
    /// Output Device). Empty = follow the Windows default. Exclusive Mode opens this
    /// endpoint directly, so bit-perfect output follows the in-app selection instead of
    /// breaking when the system default changes.</summary>
    public string AudioOutputDeviceId { get; set; } = "";

    /// <summary>Gapless playback: natural track changes hand off to a pre-decoded
    /// standby player instead of an audible stop/start. On by default.</summary>
    public bool GaplessPlaybackEnabled { get; set; } = true;

    /// <summary>Autoplay: when the queue is exhausted by a natural track end, playback
    /// continues with similar tracks from the library (same genre as the just-ended
    /// track, then same primary artist). Off by default — continuing playback the
    /// user didn't queue is opt-in.</summary>
    public bool AutoplayEnabled { get; set; }

    /// <summary>Keep played songs in the queue (GitHub #124): the queue lists what played above
    /// Now Playing and the last song stays loaded when the queue ends. Off by default.</summary>
    public bool KeepPlayedInQueue { get; set; }

    /// <summary>Keep Shuffle On (Discord 11-23): while Shuffle is on, playing an album, playlist or
    /// song list keeps it on and shuffles the new music. Off by default (a new list plays in order
    /// and turns Shuffle off).</summary>
    public bool KeepShuffleOn { get; set; }

    /// <summary>Previous Restarts the Song (Discord 12-16): after the song's first 3 seconds the
    /// first press of Previous starts it over. Off, Previous always goes to the song before (and
    /// starts the song over only when there is none). On by default, as it always was.</summary>
    public bool PreviousRestartsSong { get; set; } = true;

    /// <summary>Show Where Music Plays From (Discord 11-24, sina): the queue drawer's "Playing from …"
    /// link to the page the queue was started from. On by default (it is not on the island).</summary>
    public bool ShowPlaySource { get; set; } = true;

    /// <summary>Song Title Opens Where It Plays From (Discord 11-24, sina): the island title's click
    /// opens the page the song plays from at the song, instead of its album. Off by default.</summary>
    public bool TitleOpensPlaySource { get; set; }

    /// <summary>Missing Songs (GitHub #154): a queued song whose file is gone is taken off the
    /// queue when playback passes over it; off (the default) keeps it there, marked missing.</summary>
    public bool RemoveMissingFromQueue { get; set; }

    /// <summary>Queue panel width in DIPs (GitHub #147): its left edge drags, Settings ▸ Player ▸
    /// Queue has a slider. See <see cref="QueuePanelMetrics"/> for the range.</summary>
    public double QueuePanelWidth { get; set; } = QueuePanelMetrics.Default;

    /// <summary>What Queue panel rows show (GitHub #147), as <see cref="QueueRowField"/> names:
    /// line 1 and line 2 each a field plus an optional extra one ("None"), and the right slot as a
    /// <see cref="QueueRowSide"/> name. Read through <see cref="QueueRowLayout.FromSettings"/>;
    /// the defaults are the rows from before the setting existed.</summary>
    public string QueueRowLine1 { get; set; } = nameof(QueueRowField.Title);
    public string QueueRowLine1Extra { get; set; } = nameof(QueueRowField.None);
    public string QueueRowLine2 { get; set; } = nameof(QueueRowField.Artist);
    public string QueueRowLine2Extra { get; set; } = nameof(QueueRowField.None);
    public string QueueRowRight { get; set; } = nameof(QueueRowSide.Position);

    /// <summary>Whether long playback-bar track titles should scroll while playing.</summary>
    public bool TrackTitleMarqueeEnabled { get; set; } = true;

    /// <summary>Whether long playback-bar artist names should scroll while playing.</summary>
    public bool ArtistMarqueeEnabled { get; set; } = true;

    /// <summary>Whether long track titles in the CoverFlow view should scroll.</summary>
    public bool CoverFlowMarqueeEnabled { get; set; } = true;

    /// <summary>Whether long artist names in the CoverFlow view should scroll.</summary>
    public bool CoverFlowArtistMarqueeEnabled { get; set; } = true;

    /// <summary>Whether long album titles in the CoverFlow view should scroll.</summary>
    public bool CoverFlowAlbumMarqueeEnabled { get; set; } = true;

    /// <summary>Whether animated cover art (looping MP4/WebM) plays for the currently playing track.</summary>
    public bool EnableAnimatedCovers { get; set; } = true;

    /// <summary>The full-size cover (album page cover click) plays the album's animated cover
    /// when it has one and <see cref="EnableAnimatedCovers"/> is on. The viewer's own
    /// play/pause button flips it, and the choice sticks for the next album (Discord ask).</summary>
    public bool ArtworkViewerAnimated { get; set; } = true;

    /// <summary>GitHub #167: look up an album's animated cover (clear matches only) when its
    /// page opens, and keep it in a size-capped cache. Off by default: it asks Apple about
    /// every album opened.</summary>
    public bool AnimatedArtworkAutoFetch { get; set; }

    /// <summary>Settings › Artwork › Artist videos: play an artist's Apple Music motion video
    /// behind their page's header when one exists (only while <see cref="EnableAnimatedCovers"/>
    /// is on), kept in the same size-capped cache as the album loops. Off by default: it asks
    /// Apple about every artist page opened.</summary>
    public bool ArtistVideos { get; set; }

    /// <summary>Settings › Artwork › Artist Video Quality: the stream artist videos are saved and
    /// shown at, one of <see cref="ArtistVideoQualities.All"/>. Per computer (its processor and
    /// memory pay for it, PersistenceService.ComputerOnlySettings): a computer without its own
    /// value starts at <see cref="ArtistVideoQualities.Standard"/>, what the app did before. Each
    /// quality has its own cache file, so two computers sharing a data folder keep theirs.</summary>
    public string ArtistVideoQuality { get; set; } = ArtistVideoQualities.Default;

    /// <summary>Settings › Artwork › Artist Logos (Discord 12-15): where the artist page's
    /// lettering of the name comes from, one of <see cref="ArtistArtSources.All"/>; also the wide
    /// header image where Apple Music has none. Apple Music by default.</summary>
    public string ArtistLogoSource { get; set; } = ArtistArtSources.DefaultMain;

    /// <summary>The source asked only when <see cref="ArtistLogoSource"/> has nothing for the
    /// artist. None by default, so nothing changes by itself.</summary>
    public string ArtistLogoFallback { get; set; } = ArtistArtSources.DefaultFallback;

    /// <summary>The user's own fanart.tv personal API key (sent as client_key). Protected at
    /// rest and kept per computer like the scrobbler tokens (PersistenceService).</summary>
    public string FanartApiKey { get; set; } = "";

    /// <summary>The user's own TheAudioDB API key (its free key may only be used for
    /// development). Protected at rest and kept per computer like <see cref="FanartApiKey"/>.</summary>
    public string TheAudioDbApiKey { get; set; } = "";

    /// <summary>Settings › Artwork › Artist Picture (Discord 12-15, Duckyvictus): the artist
    /// page shows the picture as a circle (Apple Music's look, the default) or across the whole
    /// header when there is no wide image, one of <see cref="ArtistPictureStyles.All"/>.</summary>
    public string ArtistPictureStyle { get; set; } = ArtistPictureStyles.Default;

    /// <summary>Settings › Artwork › Artist Page Colour: the artist page takes on its picture's
    /// colour, as Apple Music's does. On by default (owner 12-17, design A; never in a release
    /// before that).</summary>
    public bool ArtistPageTintEnabled { get; set; } = true;

    /// <summary>The cap of that cache in MB; one of <see cref="AnimatedArtworkCacheSizeChoices"/>.</summary>
    public int AnimatedArtworkCacheMb { get; set; } = 1024;

    /// <summary>The cache sizes Settings offers, in MB.</summary>
    public static IReadOnlyList<int> AnimatedArtworkCacheSizeChoices { get; } = new[] { 250, 500, 1024, 2048, 5120, 10240 };

    /// <summary>The nearest of <see cref="AnimatedArtworkCacheSizeChoices"/>: a hand-edited value snaps.</summary>
    public static int SnapAnimatedArtworkCacheMb(int mb) =>
        AnimatedArtworkCacheSizeChoices.MinBy(c => Math.Abs((long)c - mb));

    /// <summary>GitHub #185: the loop quality the fetch on opening an album and Find Animated
    /// Artwork download, "1080p" or "2160p" (<see cref="AnimatedArtworkQualities"/>). 2160p falls
    /// back to the 1080p loop when an album has none.</summary>
    public string AnimatedArtworkQuality { get; set; } = AnimatedArtworkQualities.Default;

    /// <summary>Album pages take their background colour from the cover's edge colour,
    /// Apple-Music style, with the page text flipping dark on light covers. Ships on
    /// (2026-10-18; a settings.json saved before the toggle existed keeps it off, see
    /// <see cref="OnDeserializing"/>); the Appearance toggle turns it off for users who want
    /// the flat theme page.</summary>
    public bool AlbumPageTintEnabled { get; set; } = true;

    /// <summary>Fresh-install value of <see cref="AlbumPageTintStrength"/>: the full cover
    /// colour, the look the album page had before the slider existed. Double-tapping the
    /// slider in Settings snaps back to it.</summary>
    public const int AlbumPageTintStrengthDefault = 100;

    /// <summary>How strongly a tinted album page takes on its cover colour, in percent
    /// (0–100). Below 100 the cover colour is blended into the theme's own page colour, so
    /// the page reads calmer and its buttons stand further apart from it (Discord ask).</summary>
    public int AlbumPageTintStrength { get; set; } = AlbumPageTintStrengthDefault;

    /// <summary>Fresh-install value of <see cref="AlbumPageTintWholePage"/>.</summary>
    public const bool AlbumPageTintWholePageDefault = true;

    /// <summary>A tinted album page carries the cover colour under Other Versions / More By
    /// too, with no viewport-tall padding between the tracks and those rows (Discord
    /// "Album Page Redesign" mockup). Off keeps the tint on the album block alone.</summary>
    public bool AlbumPageTintWholePage { get; set; } = AlbumPageTintWholePageDefault;

    /// <summary>While a tinted album page is open, the window around the sidebar and
    /// player islands takes the same colour (Discord 1v1ctus). Off by default.</summary>
    public bool AlbumPageTintWholeWindow { get; set; }

    /// <summary>Minimizing the main window hides it to the system tray.</summary>
    public bool MinimizeToTray { get; set; }

    /// <summary>Closing the main window hides it to the system tray instead of exiting.</summary>
    public bool CloseToTray { get; set; }

    /// <summary>When launched at login, start hidden in the system tray instead of
    /// showing the window. Only honored when launch-at-startup is on and the tray
    /// initializes successfully (so the app can never start completely invisible).</summary>
    public bool StartMinimizedToTray { get; set; }

    /// <summary>GitHub #289: the main window opens in full screen (the state F11 gives) on the
    /// screen it was last on. The saved size, position and maximized state stay what leaving
    /// full screen returns to.</summary>
    public bool OpenInFullScreen { get; set; }

    /// <summary>Restore the last-played track (paused, where you left off) into the
    /// playbar when Noctis reopens.</summary>
    public bool RestoreLastTrackOnStartup { get; set; } = true;

    /// <summary>Whether the local-network web remote is enabled (off by default).</summary>
    public bool WebRemoteEnabled { get; set; }

    /// <summary>TCP port for the web remote.</summary>
    public int WebRemotePort { get; set; } = 9420;

    /// <summary>Local automation API on 127.0.0.1 (/api/v1, docs/LOCAL-API.md). Off by default.
    /// The token lives in local-api.json, never here.</summary>
    public bool LocalApiEnabled { get; set; }

    /// <summary>Preferred TCP port for the Local API (a free one is used when it's taken;
    /// local-api.json records the real one).</summary>
    public int LocalApiPort { get; set; } = 9421;

    /// <summary>Built-in Noctis server (OpenSubsonic API over HTTPS for phones and other clients). Off by default.</summary>
    public bool NoctisServerEnabled { get; set; }

    /// <summary>Port the Noctis server listens on.</summary>
    public int NoctisServerPort { get; set; } = 4747;

    /// <summary>
    /// The computer's public address ("https://music.example.com"; 12-12), empty for none: an
    /// https reverse proxy the owner runs in front of Noctis. The pairing QR code carries it,
    /// so a phone away from home can reach the library (Services.Server.PublicServerAddress).
    /// </summary>
    public string NoctisServerPublicUrl { get; set; } = string.Empty;

    // ── Account & Sync ──

    /// <summary>Sync favorites / ratings / play counts / playlists with devices that log into the Noctis server.</summary>
    public bool SyncEnabled { get; set; }

    /// <summary>The user switched sync off: letting phones connect again later leaves it off.</summary>
    public bool SyncTurnedOffByUser { get; set; }

    /// <summary>How this computer shows up in other devices' sync status. Empty = machine name.</summary>
    public string SyncDeviceName { get; set; } = string.Empty;

    /// <summary>Stable id of this installation in the sync ledger (created on first use).</summary>
    public string SyncDeviceId { get; set; } = string.Empty;

    // ── Multi-channel upmix (Settings → Audio, Windows gapless engine) ──

    /// <summary>"Off" | "Duplicate" | "Surround" — see <see cref="Services.UpmixMode"/>.</summary>
    public string UpmixMode { get; set; } = "Off";

    /// <summary>Settings → Audio: 5.1/7.1 files play binaurally (VLC's headphone mode) instead of
    /// a plain stereo downmix. Stereo and mono pass untouched. Read at launch (VLC takes it as an
    /// instance option), so a change applies the next time Noctis starts.</summary>
    public bool HeadphoneSurround { get; set; }

    /// <summary>Settings → Audio (Windows, GitHub #200): on a 4–8 channel device, 5.1/7.1 files play
    /// discretely on every speaker instead of a stereo downmix; stereo stays on FL/FR unless the
    /// upmix is on. Read at launch (the engine's channel count is fixed for the session), so a change
    /// applies the next time Noctis starts. Headphone surround wins when both are on.</summary>
    public bool MultichannelOutput { get; set; }

    /// <summary>Settings → Audio: Mono Audio, left and right averaged onto both channels (hearing
    /// in one ear, a single earbud). Bypassed in Exclusive Mode.</summary>
    public bool MonoAudio { get; set; }

    /// <summary>Settings → Audio: left/right balance, -100 (left only) … 0 (centre) … +100 (right
    /// only). Linear balance law, see ChannelMixProvider. Bypassed in Exclusive Mode.</summary>
    public int AudioBalance { get; set; }

    /// <summary>Settings → Player: the sleep timer fades playback out over its last N seconds
    /// (and "stop after current track" over the end of the track). 0 = off; 10, 30 or 60.
    /// 30 on a new install; a settings file from before the setting reads as off
    /// (<see cref="OnDeserializing"/>).</summary>
    public int SleepTimerFadeSeconds { get; set; } = 30;

    /// <summary>The Fade Out choices; anything else snaps to the nearest.</summary>
    public static int SnapSleepTimerFadeSeconds(int seconds)
    {
        int[] options = [0, 10, 30, 60];
        var best = options[0];
        foreach (var o in options)
            if (Math.Abs(o - seconds) < Math.Abs(best - seconds)) best = o;
        return best;
    }

    /// <summary>The phone's Sleep Timer › Custom: the last length set with its − and + (Discord
    /// #mobile-beta, 12-07: 15 minutes was the shortest choice). 1 to 240 minutes.</summary>
    public int MobileSleepTimerCustomMinutes { get; set; } = 20;

    // ── YouTube downloads ──

    /// <summary>Legacy (unused since 10-29): where "Add from YouTube" saved downloads before it became
    /// the official plugin, which keeps its own folder choice. Kept so older settings.json files
    /// load and round-trip unchanged.</summary>
    public string YouTubeDownloadFolder { get; set; } = string.Empty;

    /// <summary>Override path to yt-dlp for the lyrics background videos. Empty = the copy Noctis
    /// installs, then PATH. No longer shown in Settings (10-08); the "Add from YouTube" plugin has
    /// its own setting.</summary>
    public string YtDlpPath { get; set; } = string.Empty;

    // ── Lyrics Studio ──

    /// <summary>Whisper model. Only Medium is offered (09-29); older values (Tiny, Base, Small) are read as Medium.</summary>
    public string LyricsStudioModel { get; set; } = "Medium";

    /// <summary>ISO 639-1 language for the speech model, or "auto".</summary>
    public string LyricsStudioLanguage { get; set; } = "auto";

    /// <summary>Write word-level (ELRC) timings; false = line-level LRC.</summary>
    public bool LyricsStudioWordTimings { get; set; } = true;

    /// <summary>Skip songs that already carry the format being written (ELRC vs LRC are distinct).</summary>
    public bool LyricsStudioSkipAlreadyTimed { get; set; } = true;

    /// <summary>Also embed the plain lyrics in the audio file's tags when saving.</summary>
    public bool LyricsStudioEmbedTags { get; set; }

    /// <summary>Songs with no lyrics at all: look the plain text up online (LRCLIB, then Genius while it is on) before falling back to transcription.</summary>
    public bool LyricsStudioOnlineLyrics { get; set; } = true;

    /// <summary>Also save the timings as a .ttml sidecar, for players that read TTML but not ELRC (Discord: Light Cone).</summary>
    public bool LyricsStudioSaveTtml { get; set; }

    /// <summary>Lyrics Studio's files for word-timed lyrics: a <see cref="Models.LyricsStudioFiles"/> name
    /// (ELRC and LRC, ELRC only, LRC only).</summary>
    public string LyricsStudioFiles { get; set; } = nameof(Models.LyricsStudioFiles.ElrcAndLrc);

    /// <summary>The Studio's live preview pane beside the review is open (10-14).</summary>
    public bool LyricsStudioLivePreview { get; set; } = true;

    /// <summary>Experimental: run the speech model on the graphics card (Vulkan) where this build carries it. Off by default.</summary>
    public bool LyricsStudioUseGpu { get; set; }

    // ── Songs page optional columns ──
    // All six were the original set, chosen from the column-header dropdown.
    public bool ShowArtworkColumn { get; set; } = true;
    public bool ShowGenreColumn { get; set; } = true;
    public bool ShowRatingColumn { get; set; } = true;
    /// <summary>Settings › Library › Show Star Ratings (Discord 11-24, Halil): off hides the stars on
    /// album rows, the Songs page Rating column and the Rate menu item for people who never rate.
    /// Ratings stay in the library and in Edit Info. ShowRatingColumn keeps its own value.</summary>
    public bool ShowStarRatings { get; set; } = true;
    public bool ShowBpmColumn { get; set; }
    public bool ShowBitrateColumn { get; set; }
    public bool ShowSampleRateColumn { get; set; }

    // Columns that used to be unconditionally visible. They became hideable when the
    // chooser moved into View Options — a list of five permanently-checked entries
    // reads as broken. Default true so existing libraries look unchanged on upgrade.
    public bool ShowTimeColumn { get; set; } = true;
    public bool ShowArtistColumn { get; set; } = true;
    public bool ShowAlbumColumn { get; set; } = true;
    public bool ShowFavoritesColumn { get; set; } = true;
    public bool ShowPlaysColumn { get; set; } = true;

    // GitHub #151: more fields to pick from the header menu / View Options. Off by default.
    public bool ShowYearColumn { get; set; }
    public bool ShowAlbumArtistColumn { get; set; }
    public bool ShowComposerColumn { get; set; }
    public bool ShowFormatColumn { get; set; }
    public bool ShowDateAddedColumn { get; set; }
    // The file's REPLAYGAIN_TRACK_GAIN (Track.ReplayGainTrackDb). Off by default.
    public bool ShowReplayGainColumn { get; set; }

    /// <summary>Songs list column order (GitHub #151): column keys, comma-separated; empty =
    /// the default order. Read through <c>ColumnLayout.Load</c>, which drops unknown keys.</summary>
    public string SongsColumnOrder { get; set; } = string.Empty;

    /// <summary>Songs list widths the user dragged (GitHub #151): "Key=width" pairs,
    /// comma-separated. Columns not listed keep their automatic width.</summary>
    public string SongsColumnWidths { get; set; } = string.Empty;

    // ── Songs page sort / filter ──
    // Previously view-model-only, so every launch reset the list to Date Added ▼
    // while the column choices beside them persisted. Defaults reproduce that
    // former startup state exactly.

    /// <summary>Active Songs sort field, matching the column keys understood by
    /// <c>LibrarySongsViewModel.BuildFilteredAndSortedTracks</c>.</summary>
    public string SongsSortColumn { get; set; } = "Date Added";

    /// <summary>Songs sort direction. False (descending) puts newest additions first.</summary>
    public bool SongsSortAscending { get; set; }

    /// <summary>Whether the Songs list is filtered to favorites only.</summary>
    public bool SongsShowOnlyFavorites { get; set; }

    // ── Albums grid sort ──

    /// <summary>Albums grid sort: "default", "title", "dateadded", "mostplayed",
    /// "albumartist" or "year".</summary>
    public string AlbumSortMode { get; set; } = "default";

    /// <summary>Albums page layout (GitHub #149): "grid" (tiles, the default) or "carousel"
    /// (one album at a time, Cover Flow style).</summary>
    public string AlbumViewMode { get; set; } = "grid";

    /// <summary>Artist page Albums tab layout (GitHub #149): "grid" or "carousel". One
    /// setting for every artist, like the release sort.</summary>
    public string ArtistAlbumsViewMode { get; set; } = "grid";

    /// <summary>Artist page Singles &amp; EPs and Live Albums tab layouts: "grid" or "carousel".
    /// Each tab keeps its own choice (one for every artist), so the Albums tab's carousel
    /// doesn't switch the other tabs.</summary>
    public string ArtistSinglesViewMode { get; set; } = "grid";
    public string ArtistLiveViewMode { get; set; } = "grid";

    /// <summary>How albums are dressed in the album carousel: "Cover" (default), "JewelCase",
    /// "Vinyl" or "Cassette" (<see cref="AlbumCarouselStyles.Parse"/>). Shared by both carousels.</summary>
    public string AlbumCarouselStyle { get; set; } = AlbumCarouselStyles.DefaultSetting;

    /// <summary>GitHub #233: a soft glow in the cover's colour behind the carousel's centred album.</summary>
    public bool AlbumCarouselGlow { get; set; } = true;

    /// <summary>GitHub #233: albums wearing their own carousel style whatever
    /// <see cref="AlbumCarouselStyle"/> is: album id (Guid "N", stable across rescans) →
    /// style name. Set from the album menu's Carousel Style ▸; never pruned automatically.</summary>
    public Dictionary<string, string>? AlbumCarouselStyleOverrides { get; set; }

    /// <summary>Built-in feature switch (Settings › Plugins › Built-in Features): the album
    /// carousel and its cases. Off shows the grid on the Albums page and the artist page and
    /// hides the way to the carousel; <see cref="AlbumViewMode"/> is kept for when it returns.</summary>
    public bool AlbumCarouselEnabled { get; set; } = true;

    /// <summary>Artists grid sort: "name", "songs" (track count), "albums" (album count),
    /// "time" (total length) or "genre".</summary>
    public string ArtistSortMode { get; set; } = "name";

    /// <summary>Artists grid sort direction.</summary>
    public bool ArtistSortAscending { get; set; } = true;

    /// <summary>Artists page layout: "grid" (portrait tiles, the default) or "list" (rows
    /// with Albums / Songs / Time / Genre columns, like the Songs page).</summary>
    public string ArtistViewMode { get; set; } = "grid";

    /// <summary>Genres page sort: "name", "songs", "albums" or "time" (total length).</summary>
    public string GenreSortMode { get; set; } = "name";

    /// <summary>Genres page sort direction.</summary>
    public bool GenreSortAscending { get; set; } = true;

    /// <summary>Genres page layout: "grid" (the colour wall of tiles, the default) or "list"
    /// (rows with Albums / Songs / Time columns).</summary>
    public string GenreViewMode { get; set; } = "grid";

    /// <summary>GitHub #233: leave artists with fewer than <see cref="SmallArtistMinSongs"/>
    /// songs out of the Artists page (search and artist links still reach them). Off by default.</summary>
    public bool HideSmallArtists { get; set; }

    /// <summary>The song count an artist needs to stay on the Artists page while
    /// <see cref="HideSmallArtists"/> is on: 2, 3, 5 or 10.</summary>
    public int SmallArtistMinSongs { get; set; } = 3;

    /// <summary>Artists list view columns (GitHub #151): order, dragged widths and hidden
    /// columns, in the same comma-separated forms as <see cref="SongsColumnOrder"/>.</summary>
    public string ArtistListColumnOrder { get; set; } = string.Empty;
    public string ArtistListColumnWidths { get; set; } = string.Empty;
    public string ArtistListHiddenColumns { get; set; } = string.Empty;

    /// <summary>Artist page Albums / Singles &amp; EPs tab order (GitHub #100): "newest"
    /// (release date), "oldest" (undated releases last) or "name" (A–Z). One setting for
    /// both tabs and every artist.</summary>
    public string ArtistReleaseSortMode { get; set; } = "newest";
    /// <summary>Artist page, Songs tab order: "plays", "newest", "added", "title" or "album"
    /// (grouped, an album line above its songs). One setting for every artist.</summary>
    public string ArtistSongSortMode { get; set; } = "plays";

    /// <summary>Whether the artist page Overview's "Similar Artists" section shows its
    /// tiles (Luwi, Discord 10-04). One setting for every artist; defaults to expanded,
    /// the pre-feature layout.</summary>
    public bool ArtistSimilarExpanded { get; set; } = true;

    /// <summary>The artist page Overview shows every album, EP, single, live album and
    /// compilation instead of one row of each (Discord 12-08, jfoifs: a large collection
    /// gets "lost" behind See All). One setting for every artist; off by default.</summary>
    public bool ArtistOverviewShowAllReleases { get; set; }

    /// <summary>Album page "Other Versions" / "More By {Artist}" fold state, one setting each
    /// for every album (10-05); default expanded, the pre-feature layout.</summary>
    public bool AlbumOtherVersionsExpanded { get; set; } = true;
    public bool AlbumMoreByExpanded { get; set; } = true;

    /// <summary>Folders track-pane sort (GitHub #89): "default" (folder order),
    /// "modified-newest" or "modified-oldest" (file last-modified time).</summary>
    public string FoldersSortMode { get; set; } = "default";

    /// <summary>GitHub #285: the order of the playlists on the Playlists page, in the Add to
    /// Playlist dialog and in the sidebar (PlaylistOrder): "default" (the user's own order),
    /// "name", "created", "modified" or "tracks". Unknown values load as "default".</summary>
    public string PlaylistsSortMode { get; set; } = "default";

    /// <summary>Albums sort direction. Only meaningful outside "default"; each mode
    /// starts in its natural direction (see LibraryAlbumsViewModel.IsDescendingByDefault).</summary>
    public bool AlbumSortAscending { get; set; } = true;

    /// <summary>GitHub #106: under the "albumartist" sort, list each artist's releases
    /// newest first instead of chronologically.</summary>
    public bool AlbumSortNewestFirst { get; set; }

    /// <summary>Albums grid release Type filter: "album", "single", "ep", "live",
    /// "compilation" (GitHub #122), "other", or ""
    /// for All. Unknown values load as All.</summary>
    public string AlbumReleaseTypeFilter { get; set; } = "";

    // ── Home (owner 12-18, Home design E) ──

    /// <summary>Settings toggle (Appearance): show the "Heavy rotation" row on Home at all.</summary>
    public bool HomeShowHeavyRotation { get; set; } = true;

    /// <summary>Home's sections top to bottom by key (<see cref="Services.HomeSections"/>), as
    /// each section's Move up / Move down left them; empty is the default order. Read through
    /// <see cref="Services.HomeSections.NormalizeOrder"/>: unknown keys are dropped.</summary>
    public List<string> HomeSectionOrder { get; set; } = new();

    /// <summary>The Home sections hidden with their menu's Hide (keys of
    /// <see cref="Services.HomeSections"/>); Settings › Home shows them again.</summary>
    public List<string> HomeHiddenSections { get; set; } = new();

    /// <summary>Songs Home's Most Played list shows; one of <see cref="HomeMostPlayedChoices"/>.</summary>
    public int HomeMostPlayedCount { get; set; } = 12;

    /// <summary>Settings toggle: Home shows the yearly story card in its season (December and
    /// January, owner 12-19). Off: never.</summary>
    public bool HomeShowStoryCard { get; set; } = true;

    /// <summary>The last season (story year) whose Home card was played or put away with its x:
    /// it stays away until next December. 0: none.</summary>
    public int HomeStoryCardDoneYear { get; set; }

    /// <summary>The Home story card's Later: hidden until this local time (a week after).</summary>
    public DateTime? HomeStoryCardLaterUntil { get; set; }

    /// <summary>The counts Most Played's Show pill offers.</summary>
    public static IReadOnlyList<int> HomeMostPlayedChoices { get; } = new[] { 12, 24 };

    /// <summary>The nearest of <see cref="HomeMostPlayedChoices"/>: a hand-edited value snaps.</summary>
    public static int SnapHomeMostPlayedCount(int count) =>
        HomeMostPlayedChoices.MinBy(c => Math.Abs((long)c - count));

    /// <summary>Opacity of the playback bar's glass fill (0 = fully transparent, 1 = solid).
    /// Controls only the background, not the bar's text/controls. Default 0.4 matches the
    /// original #66 alpha glass look. Shown as "Glass Opacity" (GitHub #104): with Liquid Glass
    /// on it also tints the queue drawer and the island's menus. Key kept so looks carry over.</summary>
    public double PlaybackBarBackgroundOpacity { get; set; } = 0.4;

    /// <summary>Background Blur (owner 10-08): how strongly the app behind a pop-up (the
    /// metadata editor) and the Settings sheet is blurred, 0 = off (dim only) to 1 = the
    /// strongest, shown as a percent like the opacity sliders. Default 10% (owner 10-08), a
    /// light blur. (The first build stored a 0–10 step as "BackgroundBlur"; a new
    /// key so that value is never read as a fraction.)</summary>
    public double BackgroundBlurAmount { get; set; } = BackgroundBlurAmountDefault;
    public const double BackgroundBlurAmountDefault = 0.1;
    /// <summary>Below this the slider reads Off and no blur is drawn (the thumb at the far left).</summary>
    public const double BackgroundBlurOffBelow = 0.005;

    /// <summary>Interface Size (GitHub #145): the whole UI drawn at this percent of normal, on
    /// every platform (the OS text-size settings never reach the app). One of
    /// <see cref="UiScaleChoices"/>; 100 = unchanged.</summary>
    public int UiScalePercent { get; set; } = 100;

    /// <summary>The Settings picker's choices for <see cref="UiScalePercent"/>. Down to 60% for
    /// small screens and dense layouts (Discord, Major D ark); UiScale.MinFactor stays below.</summary>
    public static IReadOnlyList<int> UiScaleChoices { get; } = new[] { 60, 70, 75, 80, 90, 100, 110, 125, 150, 175, 200 };

    /// <summary>The nearest of <see cref="UiScaleChoices"/>: a hand-edited value snaps.</summary>
    public static int SnapUiScale(int percent) =>
        UiScaleChoices.MinBy(c => Math.Abs((long)c - percent));

    /// <summary>The main window's title bar (Discord 12-15): <see cref="TitleBarStyleSettings"/>
    /// names, "Default" = the system's bar. Per computer: what a platform can draw differs.</summary>
    public string TitleBarStyle { get; set; } = TitleBarStyleSettings.DefaultSetting;

    /// <summary>Opacity of the white track box (song info card) inside the playback bar
    /// (0 = no box, 1 = solid white). Default 0.07 is the reference LCD's soft lift.</summary>
    public double PlaybackBarTrackBoxOpacity { get; set; } = 0.07;

    /// <summary>Opacity of the mini player card's glass fill (0 = fully transparent,
    /// 1 = solid). Background only — the artwork wash, sheen and contents are unaffected.
    /// Default 0.35 keeps the card distinctly see-through (iOS Live-Activity glass);
    /// the artwork wash and scrim layers carry text legibility over bright wallpapers.</summary>
    public double MiniPlayerBackgroundOpacity { get; set; } = 0.35;

    /// <summary>Settings toggle (Mini Player, Windows only, GitHub #76): the mini player asks
    /// the OS for a blur-behind backdrop, so the desktop behind the card reads frosted.
    /// Off by default.</summary>
    public bool MiniPlayerFrostedBackground { get; set; } = false;

    /// <summary>Settings toggle (Mini Player, Discord 12-08): in Full Artwork and the lyrics forms
    /// the title, buttons and seek bar grow and shrink with the window (between 0.8x and 1.6x of
    /// their size at the mode's default window) instead of staying one size. Off by default: the
    /// mini player looks as it always did.</summary>
    public bool MiniPlayerScaleControls { get; set; } = false;

    /// <summary>The mini player's pin (Windows only): it survives Show desktop / Minimize all
    /// and re-asserts always-on-top when another window (e.g. a borderless game) takes the
    /// foreground. Written by the mini player itself, like its placement. Off by default.</summary>
    public bool MiniPlayerPinned { get; set; } = false;

    /// <summary>Where the mini player sits among other windows (GitHub #272): OnTop (default,
    /// what the pin builds on), Normal, or Desktop (behind every app window). Stored by name;
    /// written by the mini player itself, like the pin.</summary>
    public string MiniPlayerLayer { get; set; } = MiniPlayerLayerSettings.DefaultSetting;

    /// <summary>User-chosen width of the floating playback bar island, set by dragging its
    /// edges (double-click a grip resets). 536 is the full layout (626 with the old long
    /// track info, 590 before the favorite heart); 340 is the smallest proven layout (the
    /// lyrics-page compact pill). The window clamps the upper end live, so only a sanity
    /// ceiling is stored.</summary>
    public double PlaybackBarWidth { get; set; } = 536;
    /// <summary>Bounds of <see cref="PlaybackBarWidth"/>: the grip drag, the Settings slider
    /// and the load-time clamp all use these.</summary>
    public const double PlaybackBarMinWidth = 340;
    public const double PlaybackBarMaxWidth = 4096;

    /// <summary>Album cover sizing mode for the Albums/Favorites grids. True (default) keeps
    /// the classic layout — five covers per row, covers scale with the window — so existing
    /// installs look unchanged. False derives the column count from
    /// <see cref="AlbumTileTargetSize"/> instead, so covers stay near the chosen size on any
    /// window width (the ultrawide fix).</summary>
    public bool AlbumTileSizeAuto { get; set; } = true;

    /// <summary>Target artwork edge (px) for album covers when <see cref="AlbumTileSizeAuto"/>
    /// is off. The grid picks however many columns land nearest this size and stretches tiles
    /// to fill the row. 220 mirrors the classic five-per-row look at a typical window width.</summary>
    public double AlbumTileTargetSize { get; set; } = 220;

    /// <summary>GitHub #213: the Albums grid stacks covers per column by their real height
    /// (Masonry) instead of in rows. Off keeps the row grid.</summary>
    public bool AlbumGridMasonry { get; set; }

    /// <summary>The album grids (Albums, Favorites, Home, artist page) keep GitHub #210's
    /// spacing: 18px between covers and Albums rows sized to their own captions. Off (default)
    /// is 1.6.9's look: 8px between covers and one row height for every Albums row.</summary>
    public bool AlbumGridWideSpacing { get; set; }

    /// <summary>GitHub #258: album cards (Albums grid, Home, artist page, More By Artist) end
    /// their caption with the album's song count ("Artist · 1982 · 12 songs"). On by default.</summary>
    public bool ShowAlbumSongCount { get; set; } = true;

    /// <summary>GitHub #218: in the Albums grid the hovered album grows a little with a soft
    /// glow; no other album moves (GitHub #250). Off by default.</summary>
    public bool AlbumHoverZoom { get; set; }

    /// <summary>How the large now-playing cover on the Lyrics page is dressed: "Cover"
    /// (default, the plain square), "CompactDisc", "Vinyl" or "Cassette" — see
    /// <see cref="ArtworkMedium"/>. Stored as a string like the other style pickers so an
    /// unknown value from a newer build falls back to the cover instead of failing to load.</summary>
    public string NowPlayingArtworkStyle { get; set; } = ArtworkMediums.DefaultSetting;

    /// <summary>Disc scratching (Discord, Mistery): the CD / vinyl record on the Lyrics page and
    /// the Sleeve mini player can be grabbed and turned to move through the song like a DJ.
    /// Off by default.</summary>
    public bool DiscScratching { get; set; }

    /// <summary>Mini player design: "Classic" (the size-morphing card), "Pill" or "Sleeve";
    /// see <see cref="MiniPlayerStyle"/>. Stored by name like the other style pickers.</summary>
    public string MiniPlayerStyle { get; set; } = MiniPlayerStyles.DefaultSetting;

    /// <summary>Built-in feature switch: the mini player. Off closes it, hides its island
    /// button and makes the album-art click and shortcut do nothing.</summary>
    public bool MiniPlayerEnabled { get; set; } = true;

    /// <summary>Layout of the Albums → Cover Flow page: "Carousel" (default, the classic row),
    /// "Cascade" (tilted diagonal path with the track text beside it) or "Collage" (mosaic) —
    /// see <see cref="CoverFlowLayout"/>. Also stepped by the top-bar pill segment.</summary>
    public string CoverFlowLayout { get; set; } = CoverFlowLayouts.DefaultSetting;

    /// <summary>What the Cover Flow page shows: "UpNext" (default, the queue) or "Albums" (the
    /// library's albums); see <see cref="CoverFlowSource"/>. Set from its View menu.</summary>
    public string CoverFlowSource { get; set; } = CoverFlowSources.DefaultSetting;

    /// <summary>Player island extras (Settings → Appearance → Player Island Buttons) for
    /// podcast / audiobook listening: skip back/forward by <see cref="PlaybackBarSkipSeconds"/>,
    /// a playback-speed button and a sleep-timer button. All off by default so the bar stays
    /// the music-first transport.</summary>
    public bool PlaybackBarShowSkipButtons { get; set; }

    /// <summary>Seconds the island's skip buttons jump: 10, 15 or 30.</summary>
    public int PlaybackBarSkipSeconds { get; set; } = 15;

    public bool PlaybackBarShowPlaybackSpeed { get; set; }

    public bool PlaybackBarShowSleepTimer { get; set; }

    /// <summary>GitHub #59: a shuffle button on the island, after Repeat. Off by default —
    /// shuffle already lives in the Queue panel header.</summary>
    public bool PlaybackBarShowShuffle { get; set; }

    /// <summary>GitHub #94: an EQ on/off button on the island, after Shuffle. Off by
    /// default like the other extras (the switch also lives in Settings → Audio).</summary>
    public bool PlaybackBarShowEqualizer { get; set; }

    /// <summary>Repeat (after Next) and the favorite heart (right cluster) on the island.
    /// Off by default since the track-box layout: the stock bar mirrors the Apple-Music
    /// reference — transport, track box, lyrics / queue / volume.</summary>
    public bool PlaybackBarShowRepeat { get; set; }

    public bool PlaybackBarShowFavorite { get; set; }

    /// <summary>GitHub #80: the mini player button in the island's right cluster. On by
    /// default so the mini player is discoverable; like the heart it adds 36px when shown.</summary>
    public bool PlaybackBarShowMiniPlayer { get; set; } = true;

    /// <summary>GitHub #183: the lyrics button in the island's right cluster. On by default;
    /// off hides it on the main bar (the lyrics page's own bar keeps it as its way out) and
    /// the lyrics page stays reachable from the shortcut or a click on the artwork.</summary>
    public bool PlaybackBarShowLyrics { get; set; } = true;

    /// <summary>GitHub #183: what a click on the island's artwork opens — "MiniPlayer"
    /// (default, the behaviour before), "LyricsPage" or "FullScreenLyrics". See
    /// <see cref="IslandArtworkClicks.Parse"/>.</summary>
    public string PlaybackBarArtworkClick { get; set; } = IslandArtworkClicks.DefaultSetting;

    /// <summary>GitHub #186: a Move to Trash button in the island's right cluster (off by default).</summary>
    public bool PlaybackBarShowTrash { get; set; }

    /// <summary>GitHub #186: where the Move to Trash button moves the playing song. Empty (the
    /// default), or a folder that's gone, sends it to the Recycle Bin / Trash instead.</summary>
    public string PlaybackBarTrashFolder { get; set; } = string.Empty;

    /// <summary>GitHub #302: where new lyrics files are saved: Beside (default), Subfolder or
    /// CentralMirrored (see <see cref="Noctis.Services.LyricsLocationMode"/>).</summary>
    public string LyricsLocationMode { get; set; } = "Beside";

    /// <summary>Folder name inside each song's folder in Subfolder mode.</summary>
    public string LyricsSubfolderName { get; set; } = "lyrics";

    /// <summary>The central folder in the CentralMirrored mode.</summary>
    public string LyricsFolder { get; set; } = string.Empty;

    /// <summary>GitHub #186: a Quick Add to Playlist button in the island's right cluster (off by default).</summary>
    public bool PlaybackBarShowQuickPlaylist { get; set; }

    /// <summary>Discord "Chapter Button in Player Island": a Chapters button in the island's right
    /// cluster, opening the "…" menu's chapter list; shown only while the track has chapters.
    /// Off by default, like the #186 buttons.</summary>
    public bool PlaybackBarShowChapters { get; set; }

    /// <summary>Discord (Major D ark): a Stop button after Play/Pause that halts playback and
    /// releases the audio device (Exclusive Mode). Off by default.</summary>
    public bool PlaybackBarShowStop { get; set; }

    /// <summary>Show the Stop button only while Exclusive Mode is on (saves island room).</summary>
    public bool PlaybackBarStopOnlyInExclusiveMode { get; set; }

    /// <summary>GitHub #186: the quick playlists' ids, one per slot (at most three;
    /// <see cref="Guid.Empty"/> = an empty slot).</summary>
    public List<Guid> PlaybackBarQuickPlaylistIds { get; set; } = new();

    /// <summary>GitHub #92: the "Nothing playing · Queue" pill that stands in for the island
    /// while nothing is loaded. Off by default (owner, 2026-09-24).</summary>
    public bool PlaybackBarShowIdlePill { get; set; }

    /// <summary>Discord (Luwi, 2026-09-21): elapsed / remaining time of the current title in
    /// the island's track box, stacked beside the title. Off by default — the stock LCD
    /// carries no time labels.</summary>
    public bool PlaybackBarShowTime { get; set; }

    /// <summary>Discord 11-23: clicking the island's time swaps its lower line between the time
    /// left ("-2:41", the default) and the song's total length ("4:05").</summary>
    public bool PlaybackBarTimeShowsTotal { get; set; }

    /// <summary>Discord 11-23: the island shows a small volume slider next to its Volume button
    /// all the time instead of popping one up (the button then mutes on click). Off by default.</summary>
    public bool PlaybackBarInlineVolume { get; set; }

    /// <summary>Spreads the island's three control groups across its full width instead of
    /// keeping them bunched in the middle. Off by default.</summary>
    public bool PlaybackBarSpreadControls { get; set; }

    /// <summary>GitHub #93: the island and mini player seek bars draw the track's waveform
    /// (decoded in the background with ffmpeg, cached under cache/waveforms). Off by
    /// default — when off nothing is decoded and the plain seek line stays.</summary>
    public bool WaveformSeekBarEnabled { get; set; }

    /// <summary>GitHub #181: the lyrics page's progress bar draws the same waveform (same
    /// background decode and cache as <see cref="WaveformSeekBarEnabled"/>). Off by default
    /// — when off the lyrics page keeps its plain bar.</summary>
    public bool LyricsWaveformSeekBarEnabled { get; set; }

    /// <summary>Whether tracks marked explicit (ITUNESADVISORY=1) may play automatically.
    /// On by default. When off they are skipped on queue advance, excluded from shuffle,
    /// Autoplay and Radio, and pruned from the queue — but a track the user plays
    /// directly still plays (this is a playback filter, not a library filter).</summary>
    public bool AllowExplicitContent { get; set; } = true;

    /// <summary>Whether the sidebar expands on hover (with its slide animation). When false the
    /// sidebar stays in the icon-only rail and never expands. Off by default: the rail should
    /// not move unless the user asks it to.</summary>
    public bool SidebarHoverExpand { get; set; } = false;

    /// <summary>Keeps the sidebar pinned open at its full width at all times, so the labels
    /// stay readable without hovering. Overrides <see cref="SidebarHoverExpand"/> while on.
    /// Off by default to preserve the compact icon rail.</summary>
    public bool SidebarAlwaysExpanded { get; set; } = false;

    /// <summary>Width of the expanded sidebar in DIPs (Discord 11-27): its right edge drags.
    /// See <see cref="SidebarWidthMetrics"/> for the range.</summary>
    public double SidebarExpandedWidth { get; set; } = SidebarWidthMetrics.Default;

    /// <summary>GitHub #233: the sidebar is hidden entirely (the page takes the full width) and
    /// slides in over the page while the pointer is at the left window edge or on it. Off by
    /// default. Settings greys it out while <see cref="SidebarAlwaysExpanded"/> is on, and
    /// the other way round.</summary>
    public bool SidebarAutoHide { get; set; }

    /// <summary>New Playlist and Folder Position (Discord 11-24, sina): new playlists and New
    /// Folder… folders go first in the sidebar list instead of last. Off (Bottom) by default.</summary>
    public bool NewPlaylistsAtTop { get; set; }

    /// <summary>Remove Empty Folders (Discord 11-24, sina): a sidebar folder whose last playlist is
    /// moved out or deleted is removed too, instead of staying empty. Off by default.</summary>
    public bool RemoveEmptyPlaylistFolders { get; set; }

    /// <summary>Sidebar page keys ("home", "songs", …) in the order the user arranged them in
    /// Settings › General › Sidebar (GitHub #199). Empty = the built-in order; a page missing
    /// from the list keeps its built-in place.</summary>
    public List<string> SidebarPageOrder { get; set; } = new();

    /// <summary>Sidebar page keys the user hid (GitHub #199). Settings can never be hidden.
    /// A hidden page stays reachable from shortcuts, menus and links.</summary>
    public List<string> SidebarHiddenPages { get; set; } = new();

    /// <summary>The Genres page is hidden by default (owner 11-14). False on a new profile, on
    /// Reset and on a profile from before 1.7.0: the page is hidden once, then the user's
    /// choice in Settings › General › Pages stands.</summary>
    public bool SidebarGenresDefaultApplied { get; set; }

    /// <summary>Page Noctis opens on (a sidebar page key). Falls back to "home" when the page is
    /// hidden or not available (GitHub #199).</summary>
    public string StartPage { get; set; } = "home";

    /// <summary>Executable the "Open in …" track context-menu item launches with the audio
    /// file (e.g. an audio editor or analyzer). Empty by default: on Windows the item falls
    /// back to the native "Open with" picker; elsewhere it is hidden until a path is set.</summary>
    public string ExternalOpenAppPath { get; set; } = "";

    /// <summary>Liquid Glass appearance: the main window renders on a translucent
    /// acrylic/blur backdrop (Apple Music-style frosted glass) and the structural
    /// surfaces (window background, sidebar, content panels) switch to translucent
    /// tints so the blur shows through. Main window only — dialogs keep their opaque
    /// surfaces. Off by default; when off, rendering is identical to before.</summary>
    public bool LiquidGlassEnabled { get; set; } = false;

    /// <summary>When true, the album grids collapse multiple editions/issues of the same release
    /// (same album-artist + normalized base title) into a single representative tile. Hidden
    /// editions remain reachable via the album page's "Other Versions" section. Default off.</summary>
    public bool CollapseAlbumEditions { get; set; } = false;

    /// <summary>GitHub #193: songs without an Album Artist tag that share an album name in one
    /// folder are one album (GitHub #178, AlbumGrouping). On by default; off puts every grouped
    /// song back on its own album on the next index rebuild (LibraryService.SetAlbumGroupingAsync).</summary>
    public bool AlbumGroupingEnabled { get; set; } = true;

    /// <summary>GitHub #190: also write the grouped album's Album Artist (and album name) into the
    /// files the grouping re-keyed, so other players show the same album. Off by default; only
    /// acts while <see cref="AlbumGroupingEnabled"/> is on.</summary>
    public bool AlbumGroupingWriteTags { get; set; }

    /// <summary>Albums that also list another album's songs (Link Tracks From, a deluxe edition
    /// borrowing the original's tracks). Read by LibraryService when it builds albums.</summary>
    public List<AlbumLink> AlbumLinks { get; set; } = new();

    /// <summary>Single songs an album lists from another release (<see cref="AlbumSongLink"/>).
    /// Read by LibraryService when it builds albums.</summary>
    public List<AlbumSongLink> AlbumSongLinks { get; set; } = new();

    /// <summary>Releases kept by their song links after their last own file went (Link &amp; Save
    /// Space, <see cref="LinkedRelease"/>). Read by LibraryService when it builds albums.</summary>
    public List<LinkedRelease> LinkedReleases { get; set; } = new();

    /// <summary>GitHub #193: the one-time re-read of songs a 1.6.8 grouping re-keyed without
    /// keeping their own album artist (LibraryService.ResolveUngroupedAlbumsAsync) has run.</summary>
    public bool AlbumGroupingOriginalsRead { get; set; }

    /// <summary>Windows only (GitHub #53): paint the current song's progress on the app's
    /// taskbar button. Off by default — it is a visible change to the taskbar the user
    /// should opt into.</summary>
    public bool TaskbarProgressEnabled { get; set; } = false;

    /// <summary>Windows only: Previous / Play-Pause / Forward / Favorite buttons under the
    /// taskbar thumbnail (the preview when you hover the app's taskbar icon). On by default,
    /// as they always were before the toggle existed.</summary>
    public bool TaskbarMediaControlsEnabled { get; set; } = true;

    /// <summary>When true (default), "feat./ft." credits found in track titles — or file names,
    /// which stand in for the title on untagged files — are merged into the artist credit at
    /// scan time so collaborations show the full credit. Off: artist tags are used exactly as
    /// written. Flipping the toggle re-applies to already-indexed tracks right away
    /// (LibraryService.ApplyMergeFeaturedFromTitlesAsync).</summary>
    public bool MergeFeaturedFromTitles { get; set; } = true;

    /// <summary>GitHub #187: show every artist line (rows, tiles, queue, player island, lyrics
    /// page, mini player, media controls, Discord) exactly as the artist tag writes it ("Kraak
    /// &amp; Smaak", "A feat. B", "A x B") instead of with separators read as commas. Display
    /// only: the Artists section and artist links split credits as before. Off by default.</summary>
    public bool ShowArtistsAsTagged { get; set; }

    /// <summary>Which tag the Artists section groups by (GitHub #51): "Artist" (default, the
    /// first credited track artist) or "AlbumArtist". Parsed by name via ArtistGroupModes.Parse.</summary>
    public string ArtistGroupMode { get; set; } = ArtistGroupModes.DefaultSetting;

    /// <summary>Separators that split a multi-artist tag into credited names ("/", ",", "feat.").
    /// Applies to both artist and album-artist tags; see ArtistCredit.DefaultSeparators.</summary>
    public List<string> ArtistTagSeparators { get; set; } = ArtistCredit.DefaultSeparators.ToList();

    /// <summary>"Keep these names together": artist names never cut apart by the separators
    /// ("Tyler, The Creator", "AC/DC"). Settings saved before the list existed load the
    /// built-ins (ArtistCredit.DefaultProtectedNames); an emptied list stays empty.</summary>
    public List<string> ArtistProtectedNames { get; set; } = ArtistCredit.DefaultProtectedNames.ToList();

    /// <summary>GitHub #260: separators that split one genre tag into several genres ("Rock, Pop"),
    /// on top of ';', which always splits. Read-time only (grouping and display); files keep their
    /// genre text. Settings saved before the list existed load GenreSeparators.Defaults (","); an
    /// emptied list stays empty.</summary>
    public List<string> GenreTagSeparators { get; set; } = GenreSeparators.Defaults.ToList();

    /// <summary>Discord (Halil, 12-17): genre renames and merges made on the Genres page, oldest
    /// first ("Hip Hop" shows as "Hip-Hop"). Read-time only (<see cref="GenreRules"/>): files keep
    /// their genre text.</summary>
    public List<GenreAlias> GenreAliases { get; set; } = new();

    /// <summary>Discord (Halil, 12-17): genres that differ only in hyphens, spaces and case are one
    /// genre, shown in the spelling most songs use (<see cref="GenreRules.MergeSpellings"/>). Off by default.</summary>
    public bool MergeGenreSpellings { get; set; }

    /// <summary>The join (ArtistCredit.JoinText) the indexed artist credits were read with —
    /// multi-value artist tags are joined with it. Every build before GitHub #117 used ", ".
    /// When the active join differs, LibraryService.ApplyArtistCreditJoinAsync re-reads the
    /// affected tracks' tags so their credits split under the current separators.</summary>
    public string ArtistCreditJoin { get; set; } = ", ";

    /// <summary>GitHub #99: the Artists grid's name sort skips a leading word from
    /// <see cref="ArtistSortIgnoredWords"/> ("The Beatles" sorts under B). On for new installs
    /// (2026-10-18); a settings.json saved before the toggle existed keeps it off
    /// (<see cref="OnDeserializing"/>).</summary>
    public bool IgnoreLeadingWordsInArtistSort { get; set; } = true;

    /// <summary>Leading words skipped while <see cref="IgnoreLeadingWordsInArtistSort"/> is on;
    /// see ArtistSortWords.SortKey for the matching rule.</summary>
    public List<string> ArtistSortIgnoredWords { get; set; } = ArtistSortWords.DefaultWords.ToList();

    /// <summary>Whether long track titles in the Lyrics page should scroll.</summary>
    public bool LyricsTitleMarqueeEnabled { get; set; } = true;

    /// <summary>Whether long artist/album names in the Lyrics page should scroll.</summary>
    public bool LyricsArtistMarqueeEnabled { get; set; } = true;

    /// <summary>Whether long track titles in the mini player should scroll.</summary>
    public bool MiniPlayerTitleMarqueeEnabled { get; set; } = true;

    /// <summary>Whether the long artist line in the mini player should scroll (the name says
    /// album; the mini player shows the artist there, and the key stays for saved settings).</summary>
    public bool MiniPlayerAlbumMarqueeEnabled { get; set; } = true;

    // ── Equalizer settings ──

    /// <summary>Whether the advanced equalizer is enabled.</summary>
    public bool EqualizerEnabled { get; set; } = true;

    /// <summary>Selected EQ preset index. -1 = Custom, 0+ = VLC built-in preset.</summary>
    public int EqualizerPresetIndex { get; set; } = 0; // 0 = VLC "Flat" preset

    /// <summary>Legacy 10-band graphic amplitudes in dB (-12 to +12). Still read to
    /// migrate pre-parametric settings and written as a downgrade-safe mirror of
    /// the applied curve; <see cref="ParametricEqBands"/> is the source of truth.</summary>
    public float[] EqualizerBands { get; set; } = new float[10];

    /// <summary>Parametric EQ bands (frequency / gain / Q). Null on settings files
    /// written before the parametric EQ existed — migrated from
    /// <see cref="EqualizerBands"/> on first load.</summary>
    public List<ParametricEqBand>? ParametricEqBands { get; set; }

    /// <summary>EQ pre-amp in dB relative to native level (0 = unchanged). Applied
    /// before the EQ curve, so a negative value creates the headroom that keeps
    /// boosted bands from clipping — the post-mix volume slider cannot.</summary>
    public double EqPreampDb { get; set; } = 0.0;

    /// <summary>GitHub #95: user-saved presets (parametric bands + pre-amp), listed after
    /// the built-ins in the preset dropdown.</summary>
    public List<UserEqPreset> UserEqPresets { get; set; } = new();

    /// <summary>GitHub #95: built-in preset names the user deleted. Hidden from the
    /// dropdown rather than removed, so "Restore built-in presets" can bring them back.</summary>
    public List<string> HiddenEqPresets { get; set; } = new();

    /// <summary>The selected user preset, by name. Null when a built-in or Custom is
    /// selected (see <see cref="EqualizerPresetIndex"/>, which is -1 while this is set).</summary>
    public string? SelectedUserEqPreset { get; set; }

    // ── Integration settings ──

    /// <summary>Whether Discord Rich Presence is enabled.</summary>
    public bool DiscordRichPresenceEnabled { get; set; }

    /// <summary>Whether the Discord card shows the album name under the artist (the large
    /// image's hover text). Off drops that line for a leaner card (Discord ask, 2026-09-03).</summary>
    public bool DiscordShowAlbum { get; set; } = true;

    /// <summary>GitHub #294: a paused song keeps its Discord card, marked paused with the
    /// position as text. Off by default: a pause then clears the card, as before.</summary>
    public bool DiscordShowWhenPaused { get; set; }

    /// <summary>Owner 12-13: an album's animated cover shows moving on the Discord card (a small
    /// GIF made from the loop, see DiscordMotionCovers). Off by default: the GIF is some hundred
    /// KB to a few MB up the user's line where a still cover is under 100 KB.</summary>
    public bool DiscordAnimatedArtwork { get; set; }

    /// <summary>What Discord's status line reads after "Listening to": "Artist", "Title" or
    /// "AppName" (see <see cref="Models.DiscordStatusDisplay"/>). Discord ask, 2026-10-14.</summary>
    public string DiscordStatusDisplay { get; set; } = nameof(Models.DiscordStatusDisplay.Artist);

    /// <summary>Discord ask 12-13 (Riri): the top of the card reads "Listening to [artist]" (or the
    /// song title, whichever <see cref="DiscordStatusDisplay"/> picks) instead of "Listening to
    /// Noctis": the activity goes out under that name. Off by default.</summary>
    public bool DiscordSongInfoAsCardTitle { get; set; }

    /// <summary>Loon server URL for Discord cover art (e.g. "wss://loon.example.com").</summary>
    public string LoonServerUrl { get; set; } = "https://noctis-loon.duckdns.org";

    /// <summary>Whether Last.fm scrobbling is enabled. Off until an account is connected —
    /// scrobbling is gated on IsAuthenticated anyway, so defaulting it on only produced a
    /// toggle that read "active" while nothing was ever sent. Connecting turns it on.</summary>
    public bool LastFmScrobblingEnabled { get; set; } = false;

    /// <summary>Last.fm session key for authenticated API calls.</summary>
    public string LastFmSessionKey { get; set; } = "";

    /// <summary>GitHub #197: protected credentials this data folder holds that the computer which
    /// saved it cannot decrypt — Windows DPAPI copies made by another computer or Windows user
    /// sharing the folder (e.g. a data folder on a music drive used by two PCs). Keyed like the
    /// field they belong to ("lastFmSessionKey", "listenBrainzToken", "sourceConnection:{id}").
    /// Each computer decrypts the copy it made and keeps the others untouched, so signing in on
    /// one computer (or not being signed in there at all) no longer signs the other one out.
    /// Managed by PersistenceService on load and save; nothing else writes it.</summary>
    public Dictionary<string, List<string>>? OtherComputerSecrets { get; set; }

    /// <summary>True when <paramref name="field"/> has a credential saved on another computer or
    /// Windows user that this one cannot read (see <see cref="OtherComputerSecrets"/>).</summary>
    public bool HasOtherComputerSecret(string field) =>
        OtherComputerSecrets?.TryGetValue(field, out var blobs) == true && blobs.Count > 0;

    /// <summary>Last.fm username (populated after successful auth).</summary>
    public string LastFmUsername { get; set; } = "";

    /// <summary>GitHub #177: Home's "From your Last.fm" mixes and Discover, read from the
    /// connected account. On by default: they only show while an account is connected, and
    /// connecting is the opt-in; this lets a connected user turn them off.</summary>
    public bool LastFmTasteEnabled { get; set; } = true;

    /// <summary>GitHub #222: where the Statistics page's listening figures come from: "Library"
    /// (the play log, default) or "LastFm" (the connected account's charts; offered only while an
    /// account is connected, and the library is used whenever none is).</summary>
    public string StatisticsSource { get; set; } = "Library";

    /// <summary>GitHub #160: how an imported play count combines with Noctis's count:
    /// "KeepHigher" (default, never lowers a count) or "Replace" (PlayCountImportMode).</summary>
    public string PlayCountImportMode { get; set; } = "KeepHigher";

    /// <summary>GitHub #160: "Keep play counts in sync" under Last.fm. Off by default: when on,
    /// the play count import runs in the background on every startup, when turned on and on
    /// connecting, reading only what was scrobbled since the last sync (GitHub #182).</summary>
    public bool LastFmPlayCountSync { get; set; }

    /// <summary>When the last Last.fm play count sync (or Import) finished; null = never.</summary>
    public DateTime? LastFmPlayCountSyncedUtc { get; set; }

    /// <summary>GitHub #160: "Keep play counts in sync" under ListenBrainz; see <see cref="LastFmPlayCountSync"/>.</summary>
    public bool ListenBrainzPlayCountSync { get; set; }

    /// <summary>When the last ListenBrainz play count sync (or Import) finished; null = never.</summary>
    public DateTime? ListenBrainzPlayCountSyncedUtc { get; set; }

    /// <summary>Whether ListenBrainz scrobbling is enabled (independent of Last.fm).
    /// Off until a token is validated, matching <see cref="LastFmScrobblingEnabled"/>.</summary>
    public bool ListenBrainzScrobblingEnabled { get; set; } = false;

    /// <summary>Songs, albums and artists never sent to Last.fm or ListenBrainz (nor to plugins'
    /// scrobble hook): "track:{id}", "album:{id}", "artist:{name}"; see
    /// Helpers.ScrobbleExclusionKeys. Plays still count in Noctis itself.</summary>
    public List<string>? ScrobbleExcludedKeys { get; set; }

    /// <summary>GitHub #291, "Scrobble after": how much of a song (percent) has to be heard before
    /// it is sent to Last.fm and ListenBrainz. 50 is Last.fm's own rule (half the song or 4
    /// minutes), which is also the least it can be; above it the song has to reach that share
    /// (Helpers.ScrobblePlayClock.ShouldScrobble). One of <see cref="ScrobbleThresholdChoices"/>.
    /// The phone has its own value (its settings are its own).</summary>
    public int ScrobbleThresholdPercent { get; set; } = 50;

    /// <summary>The picker's choices for <see cref="ScrobbleThresholdPercent"/>.</summary>
    public static IReadOnlyList<int> ScrobbleThresholdChoices { get; } = new[] { 50, 75, 90 };

    /// <summary>The nearest of <see cref="ScrobbleThresholdChoices"/>: a hand-edited value snaps.</summary>
    public static int SnapScrobbleThreshold(int percent) =>
        ScrobbleThresholdChoices.MinBy(c => Math.Abs((long)c - percent));

    /// <summary>GitHub #291: tell Last.fm and ListenBrainz what is playing now, from this
    /// computer's own playback. Off: only finished plays are sent. (The phone's own switch is
    /// <see cref="MobileScrobbleNowPlaying"/>.)</summary>
    public bool ScrobbleNowPlaying { get; set; } = true;

    /// <summary>ListenBrainz user token (single-string credential pasted by the user from listenbrainz.org/profile/).</summary>
    public string ListenBrainzToken { get; set; } = "";

    /// <summary>ListenBrainz username (populated after a successful validate-token call).</summary>
    public string ListenBrainzUsername { get; set; } = "";

    /// <summary>ListenBrainz-compatible API URL for self-hosted servers (Koito, Maloja, …).
    /// Empty = the official api.listenbrainz.org (GitHub #118).</summary>
    public string ListenBrainzApiUrl { get; set; } = "";

    /// <summary>
    /// Internal metadata schema version used for one-time library backfills
    /// when parsing rules are improved (for example explicit tag detection).
    /// </summary>
    public int MetadataSchemaVersion { get; set; }

    /// <summary>The one-time play count repair that ran on this library (<see cref="Services.PlayCountRepair"/>);
    /// 0 in older files: it runs once.</summary>
    public int PlayCountRepairVersion { get; set; }

    // ── Cache / Offline ──

    /// <summary>Enable stream-first on-demand cache.</summary>
    public bool StreamFirstEnabled { get; set; } = true;

    /// <summary>Enable automatic caching of recently streamed tracks.</summary>
    public bool AutoCacheEnabled { get; set; } = true;

    /// <summary>Maximum cache size in MB before eviction starts.</summary>
    public int OfflineCacheLimitMb { get; set; } = 4096;

    // ── Lyrics view ──

    /// <summary>Custom background color hex for lyrics view (empty = auto from album art).</summary>
    public string LyricsBackgroundColorHex { get; set; } = "";

    /// <summary>When true, the lyrics page shows the blurred album artwork as background.
    /// When false, the chosen solid/gradient color shows through instead.</summary>
    public bool LyricsShowArtworkBackground { get; set; } = true;

    /// <summary>With the artwork background off: Gradient (true) or Solid. A picked swatch says
    /// it too, but Auto saves none, so without this Gradient on Auto came back as Solid.</summary>
    public bool LyricsBackgroundGradient { get; set; }

    /// <summary>Whether the blurred artwork background drifts and pulses with the beat
    /// behind the lyrics (page, side panel and mini player; issue #22). Only applies
    /// while the artwork mode is active.
    /// Ships off: animated artwork is the only Appearance extra that defaults on.</summary>
    public bool LyricsFlowingLightEnabled { get; set; }

    /// <summary>Which flowing background draws when <see cref="LyricsFlowingLightEnabled"/> is on:
    /// <see cref="FlowingStyles.Drift"/> (built in) or the name of a plugin visual layer (e.g. "Kawarp").
    /// An absent plugin falls back to Drift at render time; the choice is kept for when it returns.</summary>
    public string LyricsFlowingStyle { get; set; } = FlowingStyles.Drift;

    /// <summary>Kawarp styles: 0–3, how far the cover is pushed around (GitHub #58).</summary>
    public double LyricsKawarpWarp { get; set; } = 1.0;

    /// <summary>Kawarp styles: 1–16 box-blur passes on the cover before warping; more = dreamier.</summary>
    public int LyricsKawarpBlur { get; set; } = 6;

    /// <summary>Fresh-install value of the three Drift knobs below (GitHub #111): 100% is the
    /// look Drift had before they existed. Double-tapping a slider in Settings snaps back to it.</summary>
    public const int LyricsDriftKnobDefault = 100;

    /// <summary>Drift styles: how fast the cover copies drift and turn, in percent of the stock
    /// speed (0–300). 0 holds them still; the beat pulse is the style's own choice.</summary>
    public int LyricsDriftMovement { get; set; } = LyricsDriftKnobDefault;

    /// <summary>Drift styles: colour saturation of the blurred cover, in percent (0–200; 0 = grey).</summary>
    public int LyricsDriftSaturation { get; set; } = LyricsDriftKnobDefault;

    /// <summary>Drift styles: blur strength of the cover, in percent of the stock blur (0–200).</summary>
    public int LyricsDriftBlur { get; set; } = LyricsDriftKnobDefault;

    /// <summary>Live audio visualizer (spectrum) drawn behind the lyrics on the lyrics page.
    /// Reads the samples the app renders, so it needs an output chain with a sample tap
    /// (the Windows engines); elsewhere it rests flat. Ships off like the other extras.</summary>
    public bool LyricsVisualizerEnabled { get; set; }

    /// <summary>Built-in feature switch: the audio visualizer. Off removes the Visualizer page
    /// from the sidebar and stops the lyrics-page visualizer, whatever
    /// <see cref="LyricsVisualizerEnabled"/> says (kept for when it returns).</summary>
    public bool VisualizerEnabled { get; set; } = true;

    /// <summary>Visualizer look: a <see cref="VisualizerStyle"/> name ("Bars", "Mirror", "Wave").</summary>
    public string LyricsVisualizerStyle { get; set; } = VisualizerStyles.DefaultSetting;

    /// <summary>Visualizer bars take the current artwork's colour (default) instead of white/accent.</summary>
    public bool LyricsVisualizerArtworkColor { get; set; } = true;

    /// <summary>GitHub #205: the visualizer's bars weighted like a studio analyser (tilted up toward
    /// the treble, deeper floor) so the quiet top octave shows. Off by default: the stock look.</summary>
    public bool LyricsVisualizerFullSpectrum { get; set; }

    /// <summary>Optional looping video/GIF the lyrics page paints behind the lyrics
    /// (copied into the data root by Settings → Appearance). Empty = none; the blurred
    /// artwork background shows as usual.</summary>
    public string LyricsBackgroundMediaPath { get; set; } = "";

    /// <summary>Discord 12-17 (Halil): the Lyrics Background pop-up's Video mode. Off keeps
    /// <see cref="LyricsBackgroundMediaPath"/> (so switching back to Video restores it) while the
    /// page shows the Artwork / Solid / Gradient choice instead. True in older files: a chosen
    /// video kept showing, as it did before the mode existed. Per-song and per-album clips are
    /// not affected. Kept on this computer with the file it describes.</summary>
    public bool LyricsBackgroundMediaOn { get; set; } = true;

    /// <summary>Per-song / per-album lyrics background clips: "track:{id}" or "album:{id}"
    /// → a copy under the data root (see Helpers.LyricsBackgroundOverrides). A song's own
    /// clip beats its album's, which beats <see cref="LyricsBackgroundMediaPath"/>.</summary>
    public Dictionary<string, string>? LyricsBackgroundMediaOverrides { get; set; }

    /// <summary>Per-song choice for the song's own clip (Discord 11-29): "track:{id}" → "sync"
    /// (plays in step with the song, as its music video) or "loop". A song with no entry is
    /// decided by the clip's length (Helpers.LyricsVideoSync). Album and default clips loop.</summary>
    public Dictionary<string, string>? LyricsBackgroundSyncModes { get; set; }

    /// <summary>The ⋯ menu's Video offset for a song's LOCAL music video (12-13): "track:{id}" →
    /// the clip (beside the song, or the song's own lyrics background clip in step) and how far
    /// it runs ahead of the song. A YouTube video keeps its offset on its music video choice
    /// instead. Kept for that clip only; missing (older files): 0.</summary>
    public Dictionary<string, LocalMusicVideoOffset>? LocalMusicVideoOffsets { get; set; }

    /// <summary>Freeze the lyrics background video while playback is paused (off = keep looping).</summary>
    public bool LyricsBackgroundPausesWithPlayback { get; set; }

    /// <summary>Read a local video that follows the song into memory (Discord 12-08: on a slow
    /// hard drive every open and seek waited for the disk). Off by default: it costs up to
    /// 256 MB while such a video plays.</summary>
    public bool LyricsBackgroundPreloadsVideo { get; set; }

    /// <summary>Share Lyrics › Lyrics Page: the user's own background image/clip (empty = none).</summary>
    public string ShareLyricsPageBackgroundPath { get; set; } = "";

    /// <summary>Share Lyrics › Lyrics Page: readability tint strength, 0–100.</summary>
    public int ShareLyricsPageBackgroundStrength { get; set; } = 70;

    /// <summary>The listening story's mute button / M: the next story and the next run open with it.</summary>
    public bool RecapMusicMuted { get; set; }

    /// <summary>No longer read (the Share Lyrics watermark option was removed 12-13; cards carry
    /// no wordmark). Kept so older settings files load and save unchanged.</summary>
    public bool ShareLyricsShowWordmark { get; set; } = true;

    /// <summary>Share Lyrics: the dialog opens following playback (off = the user turned Follow
    /// playback off, by its box or by picking a line; it stays off until they tick it again).</summary>
    public bool ShareLyricsFollowPlayback { get; set; } = true;

    /// <summary>Show a music video found next to the song (same name, or a videos folder) in place of the cover on the lyrics page.</summary>
    public bool MusicVideosEnabled { get; set; } = true;

    /// <summary>Music video frame: rounded like the cover (true) or flat (false).</summary>
    public bool MusicVideoRoundedCorners { get; set; } = true;

    /// <summary>A song with a music video plays the clip's own audio instead of the song file
    /// (decided at each song start; the song file is the fallback). Off by default.</summary>
    public bool MusicVideoUseVideoAudio { get; set; }

    /// <summary>The music video fills the lyrics page behind the lyrics (muted, dimmed, in step
    /// with the song) instead of replacing the cover. Off by default.</summary>
    public bool MusicVideoAsBackground { get; set; }

    /// <summary>Discord #feedback 11-25: a song without a music video of its own gets one found
    /// on YouTube (yt-dlp search), streamed muted behind the lyrics. Off by default: it sends
    /// the song's artist and title to YouTube.</summary>
    public bool MusicVideoAutoFind { get; set; }

    /// <summary>11-25: yt-dlp reads the YouTube sign-in (cookies) of <see cref="MusicVideoCookiesBrowser"/>
    /// for the music video lookups, past YouTube's "confirm you're not a bot". Off by default.</summary>
    public bool MusicVideoUseBrowserCookies { get; set; }

    /// <summary>yt-dlp's <c>--cookies-from-browser</c> name ("firefox", "chrome", "edge"…).</summary>
    public string MusicVideoCookiesBrowser { get; set; } = "firefox";

    /// <summary>12-01 (Halil uses Helium, a Chromium browser yt-dlp does not list): an optional
    /// profile folder of <see cref="MusicVideoCookiesBrowser"/>, passed as yt-dlp's
    /// <c>--cookies-from-browser BROWSER:PROFILE</c>. Empty: the browser's own profiles.</summary>
    public string MusicVideoCookiesProfile { get; set; } = string.Empty;

    /// <summary>Discord 12-01: the tallest YouTube stream a music video is asked for and the size
    /// it is decoded at, one of <see cref="MusicVideoQualities.All"/>. Per computer (its processor
    /// and memory pay for it, PersistenceService.ComputerOnlySettings).</summary>
    public string MusicVideoQuality { get; set; } = MusicVideoQualities.Default;

    /// <summary>Discord 12-01: the music video holds its frame while Noctis is not the active
    /// window (another app has the focus). Off by default: many keep Noctis on a second screen
    /// while they work elsewhere. Minimized, hidden to the tray or under the Settings sheet it
    /// always holds (VideoBackdrop.IsOutOfView); covered by another app's window but not
    /// minimized, it holds only with this on (Noctis is then not the active window).</summary>
    public bool MusicVideoPauseInBackground { get; set; }

    /// <summary>12-01 (Duckyvictus): only videos saved with "Save this video" play; no YouTube
    /// lookups at all. Off by default.</summary>
    public bool MusicVideoOnlySaved { get; set; }

    /// <summary>Opt-in fullscreen focus — dims everything but the active line and its
    /// closest neighbors while the lyrics page is fullscreen.</summary>
    public bool LyricsFullScreenFocusEnabled { get; set; }

    /// <summary>GitHub #211: the full-screen lyrics page hides the player island (its buttons);
    /// the progress line under the song stays, and keyboard shortcuts keep controlling
    /// playback. Windowed, the island shows as always. Off by default.</summary>
    public bool LyricsFullScreenHideIsland { get; set; }

    /// <summary>Discord 12-08: in full screen, on the lyrics page and in Cover Flow, the mouse
    /// pointer hides after about 3 s without movement and comes back on any move, like a video
    /// player. On by default.</summary>
    public bool FullScreenHideIdlePointer { get; set; } = true;

    /// <summary>Fresh-install value of <see cref="LyricsMinLineOpacity"/>; double-tapping the
    /// slider thumb in Settings snaps back to it.</summary>
    public const int LyricsMinLineOpacityDefault = 15;

    /// <summary>Floor for the dimmed lyric lines, in percent (0–60). At 0 the ramp runs as
    /// designed: lines far from the current one fade out completely and stop taking clicks.
    /// Anything above keeps every line faintly visible and clickable, so a listener can
    /// jump to any part of the song from its lyrics.</summary>
    public int LyricsMinLineOpacity { get; set; } = LyricsMinLineOpacityDefault;

    /// <summary>Whether a word split across several timed TTML spans renders as one
    /// unbroken word ("compromise", not "com pro mise" — issue #32). The sweep still
    /// follows each syllable's own timing. Ships off, keeping the authored spacing.</summary>
    public bool LyricsJoinSplitWords { get; set; }

    /// <summary>Apple Music word motion on word-synced lyrics: sung words float up and held
    /// notes swell and glow letter by letter. Ships on; off keeps the words still (the
    /// sweep alone marks the vocal).</summary>
    public bool LyricsGlowAndLift { get; set; } = true;

    /// <summary>The plugin renderer that draws the lyric lines (plugin API 1.8, Settings → Lyrics →
    /// Lyrics Renderer), as "&lt;plugin id&gt;/&lt;renderer name&gt;"; empty (the default) is
    /// Noctis's own. Kept while that plugin is off or gone: Noctis draws its own lines meanwhile,
    /// and the choice comes back with the plugin.</summary>
    public string LyricsRenderer { get; set; } = "";

    /// <summary>The full-screen lyrics page slides the cover, track info and controls to the
    /// middle when the song has no lyrics (none found, instrumental, or marked as none),
    /// instead of leaving the lyrics half empty. Ships on.</summary>
    public bool LyricsCenterWhenNoLyrics { get; set; } = true;

    /// <summary>The lyrics page follows the sung line again a few seconds after the user
    /// scrolled away (on, as it always did); off keeps the view where it was scrolled until
    /// the Follow pill is pressed (11-23 feedback).</summary>
    public bool LyricsAutoReturnToLine { get; set; } = true;

    /// <summary>Discord 12-08: the lyrics side panel stays docked at the right while the user
    /// browses (the page makes room for it), and is open again at the next start when it was
    /// open at exit (<see cref="LyricsPanelOpen"/>). Off by default: the panel floats over the
    /// page and closes on the album, artist and genre pages, as it always did.</summary>
    public bool LyricsPanelDocked { get; set; }

    /// <summary>Whether the kept-open lyrics panel (<see cref="LyricsPanelDocked"/>) was open when
    /// last seen: its X and the island's Lyrics Panel item close it, that item and turning the
    /// setting on open it. Read only while the setting is on.</summary>
    public bool LyricsPanelOpen { get; set; }

    /// <summary>Discord 12-08: the lyrics side panel's width in DIPs; its left edge drags. See
    /// <see cref="LyricsPanelMetrics"/> for the range.</summary>
    public double LyricsPanelWidth { get; set; } = LyricsPanelMetrics.Default;

    /// <summary>Discord (f7uh): the lyrics page hides the lyrics and shows the centred player
    /// even when the song has lyrics (island ⋯ ▸ Lyrics Display ▸ Hide Lyrics). The lyrics
    /// stay loaded; only the page's lyrics column goes. Off by default.</summary>
    public bool LyricsPageHideLyrics { get; set; }

    /// <summary>GitHub #184: the lyrics page's background (blurred cover, flowing style,
    /// background video, colour) reaches the window's left edge under the sidebar rail, so
    /// the rail sits on the artwork instead of a dark column. On by default since Discord
    /// 12-17 (Mistery): the plain strip beside the moving background read as a bug.</summary>
    public bool LyricsBackgroundBehindSidebar { get; set; } = true;

    /// <summary>False in settings from while <see cref="LyricsBackgroundBehindSidebar"/> was off by
    /// default: it is turned on once, then the user's choice stands.</summary>
    public bool LyricsBehindSidebarDefaultApplied { get; set; }

    /// <summary>Discord 12-08: the lyrics side panel paints the theme's drawer colour behind its
    /// lyrics: no artwork, colour, gradient, flowing motion or blur, so only the lyrics move.
    /// Off by default (the panel matches the lyrics page's background).</summary>
    public bool LyricsPanelPlainBackground { get; set; }

    /// <summary>Show a TTML file's translation under each lyric line (issue #78).</summary>
    public bool LyricsShowTranslations { get; set; } = true;

    /// <summary>Show a TTML file's romanization under each lyric line (issue #78).</summary>
    public bool LyricsShowRomanization { get; set; } = true;

    /// <summary>Show the background-vocal (adlib) row under lyric lines.</summary>
    public bool LyricsShowBackgroundVocals { get; set; } = true;

    /// <summary>Where saved lyrics go: "Sidecar" (.lrc / .elrc files beside the song, the default),
    /// "Embedded" (the audio file's tags) or "Both". See <see cref="LyricsSaveOptions.ParseTarget"/> (GitHub #135).</summary>
    public string LyricsSaveTarget { get; set; } = nameof(Models.LyricsSaveTarget.Sidecar);

    /// <summary>Search online by itself when the lyrics view opens on a song with no lyrics (GitHub #135).</summary>
    public bool LyricsAutoDownload { get; set; }

    /// <summary>What an automatic online pick keeps: "WordSynced" (the richest, the default),
    /// "LineSynced" or "Plain". See <see cref="LyricsSaveOptions.ParsePreferredType"/> (GitHub #135).</summary>
    public string LyricsPreferredType { get; set; } = nameof(Models.LyricsPreferredType.WordSynced);

    /// <summary>GitHub #194: when a lyrics view opens on a song with plain lyrics only and the preferred
    /// type is synced, look for synced lyrics and save them if found; otherwise the plain lyrics stay.</summary>
    public bool LyricsUpgradePlain { get; set; }

    /// <summary>GitHub #326: with <see cref="LyricsUpgradePlain"/> on and word-synced preferred, line-synced
    /// lyrics are looked up too and replaced only by word-synced ones. Off (and absent in older files): plain only.</summary>
    public bool LyricsUpgradeLineSynced { get; set; }

    /// <summary>GitHub #195: songs new to the library go through a background bulk lyrics run.</summary>
    public bool LyricsAutoFindNew { get; set; }

    /// <summary>GitHub #217: the Find Lyrics dialog's options as last ticked ("Also upgrade songs with
    /// plain or line-synced lyrics", "Look again at songs an earlier run already checked", "Review
    /// what's found before saving"), so the next run starts with them.</summary>
    public bool BulkLyricsUpgrade { get; set; }
    public bool BulkLyricsRecheck { get; set; }
    public bool BulkLyricsReviewFirst { get; set; }

    /// <summary>GitHub #267: the Get Genres from Discogs dialog's options as last set. Source is
    /// "Styles" (the default), "Genres" or "StylesAndGenres"; MaxGenres 0 = all; the master release
    /// unless UseRelease; the found genres replace the album's unless AddToExisting.</summary>
    public string DiscogsGenreSource { get; set; } = "Styles";
    public int DiscogsMaxGenres { get; set; }
    public bool DiscogsUseRelease { get; set; }
    public bool DiscogsAddToExisting { get; set; }

    /// <summary>GitHub #219: every song without synced lyrics is looked up gradually in the background
    /// (and new songs as they arrive); misses are asked again after a month. Off by default.</summary>
    public bool LyricsAutoFindLibrary { get; set; }

    // ── Lyrics providers ──

    /// <summary>Whether LRCLIB online lyrics search is enabled.</summary>
    public bool LrcLibEnabled { get; set; } = true;

    /// <summary>Whether NetEase Cloud Music online lyrics search is enabled.</summary>
    public bool NetEaseEnabled { get; set; } = true;

    /// <summary>Whether Musixmatch (anonymous app token, word-synced richsync) is searched
    /// automatically. Off on fresh installs: its token endpoint answers a captcha after a burst
    /// of requests (issue #113 testing). Always available in the Search Lyrics source picker.</summary>
    public bool MusixmatchEnabled { get; set; }

    /// <summary>Whether Kugou (word-synced KRC lyrics) is searched automatically.</summary>
    public bool KugouEnabled { get; set; } = true;

    /// <summary>Whether lrc.red (TTML: word-synced with duet voices, else line-synced or plain) is
    /// searched automatically. Off on fresh installs: its word-synced files carry Apple Music's
    /// agent ids and fields, and Apple Music lyrics stay plugin-only (#119); opt in here
    /// (2026-10-17). Always available in the Search Lyrics source picker.</summary>
    public bool LrcRedEnabled { get; set; }

    /// <summary>Whether Unison (Better Lyrics' community lyrics, mostly word-synced TTML) is searched
    /// automatically. On: keyless, documented for third-party reads (120 a minute per IP), two
    /// small requests per lookup.</summary>
    public bool UnisonEnabled { get; set; } = true;

    /// <summary>GitHub #219: whether lrcmux (lrcmux.dev: Deezer, KuGou, YouTube Music and Musixmatch
    /// relayed, keyless, 60 requests a minute) is searched automatically, after the other sources.
    /// Off: a third-party relay whose loose match often credits the composer, so fewer answers validate.</summary>
    public bool LrcMuxEnabled { get; set; }

    /// <summary>GitHub #265: whether Genius (genius.com, keyless) is searched automatically for plain
    /// lyrics. Never synced, so it only fills songs no timed source has — often rarer artists —
    /// and gives Lyrics Studio words to time. Two requests per lookup (search, song page).</summary>
    public bool GeniusEnabled { get; set; } = true;

    /// <summary>Whether YouTube Music (line-synced) is searched automatically. Off on fresh
    /// installs: three round trips and ~1 MB of responses per lookup, on pinned client versions.</summary>
    public bool YouTubeMusicLyricsEnabled { get; set; }

    // ── Metadata providers ──

    /// <summary>Whether Deezer is used as the primary tag source (keyless).</summary>
    public bool DeezerEnabled { get; set; } = true;

    /// <summary>Whether MusicBrainz is used as the fallback tag source.</summary>
    public bool MusicBrainzEnabled { get; set; } = true;

    /// <summary>Whether the metadata editor's Search Metadata asks Apple Music (the keyless
    /// iTunes Search API) — covers, copyright, explicit flags, track/disc counts.</summary>
    public bool AppleMusicMetadataEnabled { get; set; } = true;

    // ── Audio Converter ──

    /// <summary>Override path to ffmpeg. Empty = auto-detect (app dir, then PATH).</summary>
    public string FfmpegPath { get; set; } = string.Empty;

    /// <summary>The Convert dialog's options as of the last conversion started, so the next one
    /// opens with them (Discord request 11-21). Checked against the dialog's choices on open: a
    /// value it no longer offers falls back to its default. "Overwrite existing files" is not
    /// kept: it replaces files on disk and stays a per-run choice.</summary>
    public string ConverterFormat { get; set; } = "mp3";
    public int ConverterBitrateKbps { get; set; } = 320;
    public string ConverterBitDepth { get; set; } = "Auto";
    /// <summary>WAV / AIFF depth as last used for one of them; empty = follow the source (24-bit
    /// for a 24-bit source, else 16).</summary>
    public string ConverterPcmBitDepth { get; set; } = string.Empty;
    public string ConverterDsdRate { get; set; } = "DSD64";
    /// <summary>Empty = next to each source file. A folder on this computer's disks (computers.json).</summary>
    public string ConverterOutputFolder { get; set; } = string.Empty;
    public string ConverterFilenamePattern { get; set; } = "%artist% - %title%";
    public bool ConverterCopyTags { get; set; } = true;
    public bool ConverterEmbedArtwork { get; set; } = true;
    public bool ConverterAddToLibrary { get; set; } = true;

    // ── ReplayGain ──

    /// <summary>"Off", "Track", "Album", or "Auto" (album when same-album sequence else track).
    /// Off on fresh installs: ReplayGain only does anything when the files carry
    /// REPLAYGAIN_* tags, which most libraries lack until the scanner is run — so defaulting
    /// it on produced a toggle that read "active" while bypassing every track. Stored
    /// values are respected, and switching the toggle back on restores "Auto".</summary>
    public string ReplayGainMode { get; set; } = "Off";

    /// <summary>Pre-amp in dB applied on top of the RG tag value.</summary>
    public double ReplayGainPreampDb { get; set; } = 0.0;

    /// <summary>The phone's Prevent Clipping (Settings › Listening › ReplayGain): a boost stops at
    /// the song's peak headroom (ReplayGainLevel). The desktop does not read it.</summary>
    public bool ReplayGainPreventClipping { get; set; } = true;

    /// <summary>GitHub #148: measure new files (found by the folder watcher or a library scan)
    /// and write ReplayGain tags into them once their album has finished copying. Off by
    /// default: it rewrites the user's files.</summary>
    public bool AutoReplayGainScanEnabled { get; set; } = false;

    // ── Audio analysis (BPM / key) ──

    /// <summary>Whether background BPM + musical-key analysis runs (scan-time + backfill).
    /// Off on fresh installs: it is real CPU across the whole library on the first scan,
    /// and the features that consume it (AutoMix beat-matching, Track Radio) are themselves
    /// off by default.</summary>
    public bool BpmKeyAnalysisEnabled { get; set; } = false;

    /// <summary>When true, computed BPM/key are also written to file tags (TBPM/TKEY). Off by default.</summary>
    public bool WriteAnalysisToTags { get; set; } = false;

    // ── Shortcuts ──
    /// <summary>
    /// Rebound keyboard shortcuts, keyed by <see cref="ShortcutAction"/> name with the
    /// gesture as Avalonia's <c>KeyGesture</c> string ("Ctrl+Right"). Only overrides are
    /// stored; an empty string means the user unbound that action. Null = all defaults.
    /// </summary>
    public Dictionary<string, string>? Shortcuts { get; set; }

    /// <summary>
    /// Clamps the numeric fields whose bounds were previously enforced only by the
    /// Settings UI. A hand-edited (or partially corrupt) settings.json could otherwise
    /// hand the app a volume of 400, a port of 0 — which throws inside the web-remote
    /// start — or a pre-amp the slider can't even render. Called once on load, so every
    /// reader sees an in-range value.
    /// </summary>
    public void ClampToValidRanges()
    {
        Volume = Math.Clamp(Volume, 0, 100);
        // Below 1024 needs privileges on Unix; 65535 is the top of the port space.
        WebRemotePort = WebRemotePort is >= 1024 and <= 65535 ? WebRemotePort : 9420;
        LocalApiPort = LocalApiPort is >= 1024 and <= 65535 ? LocalApiPort : 9421;
        NoctisServerPort = NoctisServerPort is >= 1024 and <= 65535 ? NoctisServerPort : 4747;
        ReplayGainPreampDb = Math.Clamp(ReplayGainPreampDb, -12, 12);
        EqPreampDb = Math.Clamp(EqPreampDb, Services.ParametricEqMath.EqPreampMinDb, Services.ParametricEqMath.EqPreampMaxDb);
        CrossfadeDuration = Math.Clamp(CrossfadeDuration, 1, 12);
        PlayPauseFadeMs = Math.Clamp(PlayPauseFadeMs, 100, 2000);
        SkipSilenceThresholdDb = Math.Clamp(SkipSilenceThresholdDb, SkipSilenceThresholdMin, SkipSilenceThresholdMax);
        AudioBalance = Math.Clamp(AudioBalance, -100, 100);
        SleepTimerFadeSeconds = SnapSleepTimerFadeSeconds(SleepTimerFadeSeconds);
        PlayCountThresholdPercent = SnapPlayCountThreshold(PlayCountThresholdPercent);
        ScrobbleThresholdPercent = SnapScrobbleThreshold(ScrobbleThresholdPercent);
        UiScalePercent = SnapUiScale(UiScalePercent);
        HomeMostPlayedCount = SnapHomeMostPlayedCount(HomeMostPlayedCount);
        HomeSectionOrder = Services.HomeSections.NormalizeOrder(HomeSectionOrder).SequenceEqual(Services.HomeSections.DefaultOrder)
            ? new() : Services.HomeSections.NormalizeOrder(HomeSectionOrder);
        HomeHiddenSections = Services.HomeSections.NormalizeHidden(HomeHiddenSections);
        PlaybackBarBackgroundOpacity = Math.Clamp(PlaybackBarBackgroundOpacity, 0, 1);
        BackgroundBlurAmount = double.IsFinite(BackgroundBlurAmount)
            ? Math.Clamp(BackgroundBlurAmount, 0, 1)
            : BackgroundBlurAmountDefault;
        PlaybackBarTrackBoxOpacity = double.IsFinite(PlaybackBarTrackBoxOpacity)
            ? Math.Clamp(PlaybackBarTrackBoxOpacity, 0, 1)
            : 0.07;
        // IsFinite first: Math.Clamp propagates NaN, and NaN here would erase the card fill.
        MiniPlayerBackgroundOpacity = double.IsFinite(MiniPlayerBackgroundOpacity)
            ? Math.Clamp(MiniPlayerBackgroundOpacity, 0, 1)
            : 0.35;
        // IsFinite first: a NaN target would poison the album-grid column math.
        AlbumTileTargetSize = double.IsFinite(AlbumTileTargetSize)
            ? Math.Clamp(AlbumTileTargetSize, Helpers.AlbumGridMetrics.MinTargetSize, Helpers.AlbumGridMetrics.MaxTargetSize)
            : 220;
        // IsFinite first: Math.Clamp propagates NaN, and a NaN width would wedge the bar.
        PlaybackBarWidth = double.IsFinite(PlaybackBarWidth)
            ? Math.Clamp(PlaybackBarWidth, PlaybackBarMinWidth, PlaybackBarMaxWidth)
            : 536;
        // 1.4.8: the bar grew a favorite heart (+36px) and its default went 590 → 626. A
        // stored 590 is the untouched OLD default, not a choice — move it along so existing
        // installs keep the full layout instead of dropping to the narrowed "bar-mid" shape.
        if (PlaybackBarWidth == 590) PlaybackBarWidth = 626;
        // Track-box layout: the default went 626 → 536 (short LCD-style box, heart and
        // dots no longer in the right cluster). Same rule: a stored 626 is the untouched
        // old default, so it follows the new one instead of leaving a stretched pill.
        if (PlaybackBarWidth == 626) PlaybackBarWidth = 536;
        PlaybackBarSkipSeconds = PlaybackBarSkipSeconds is 10 or 15 or 30 ? PlaybackBarSkipSeconds : 15;
        QueuePanelWidth = QueuePanelMetrics.Clamp(QueuePanelWidth);
        SidebarExpandedWidth = SidebarWidthMetrics.Clamp(SidebarExpandedWidth);
        LyricsPanelWidth = LyricsPanelMetrics.Clamp(LyricsPanelWidth);
    }

    /// <summary>
    /// Runs when a stored settings file is read, after the initializers and before the file's
    /// own values go in. Defaults that went from off to on after release (2026-10-18) start
    /// back at their old value here: a key the file has still wins, and a file without the
    /// key was saved by a build that predates the setting, so that user never saw it and keeps
    /// the old behaviour. Only a brand-new install (and Reset, both <c>new AppSettings()</c>)
    /// gets the new default. Every save writes every key, so this only matters once per file.
    /// </summary>
    public void OnDeserializing()
    {
        AlbumPageTintEnabled = false;
        PlayPauseFadeEnabled = false;
        IgnoreLeadingWordsInArtistSort = false;
        // Sleep timer Fade Out (2026-10-29): the timer used to pause outright.
        SleepTimerFadeSeconds = 0;
        // New-install defaults of 2026-11-14: plays counted at the start, drops moved in.
        PlayCountThresholdPercent = 0;
        ImportDroppedMedia = true;
        // Album song-row hearts (2026-11-24): favorited songs only, not clickable.
        AlbumShowSongHearts = false;
    }

    // ── One data folder, several Noctis versions (GitHub #230) ──

    /// <summary>
    /// Settings this build does not know, read from a file a newer Noctis saved, written back
    /// unchanged on every save. Noctis 1.6.9 and older dropped them: opening a shared data
    /// folder with an older build lost every setting it did not have yet.
    /// </summary>
    [JsonExtensionData]
    public Dictionary<string, System.Text.Json.JsonElement>? ExtensionData { get; set; }

    /// <summary>The newest Noctis version that has saved this file (empty before 1.7.0).
    /// PersistenceService stamps it on every save; it never goes down.</summary>
    public string WrittenByVersion { get; set; } = "";

    /// <summary>The newer version the "saved by a newer Noctis" notice was last shown for,
    /// so it shows once per newer version rather than on every start.</summary>
    public string NewerVersionNoticeShownFor { get; set; } = "";

    /// <summary>The last version whose What's new (Settings › About) was opened. Empty until the
    /// first load sets it: to this version on a new profile (no dot), to the version that last
    /// saved the settings after an update (the dot shows until What's new is opened).</summary>
    public string WhatsNewSeenVersion { get; set; } = "";

    /// <summary>Set on load when <see cref="WrittenByVersion"/> is newer than this build:
    /// that version. Not saved.</summary>
    [JsonIgnore]
    public string? OpenedFromNewerVersion { get; set; }
}

/// <summary>A song's local music video and its Video offset (<see cref="AppSettings.LocalMusicVideoOffsets"/>).</summary>
public sealed class LocalMusicVideoOffset
{
    /// <summary>The clip the offset belongs to (full path); another clip for the song starts at 0.</summary>
    public string Clip { get; set; } = string.Empty;

    /// <summary>How far the clip runs ahead of the song, in ms (positive skips an intro that long).</summary>
    public int OffsetMs { get; set; }
}

/// <summary>Names of the flowing-lyrics-background styles. Plugins add their own by layer name.</summary>
public static class FlowingStyles
{
    /// <summary>The built-in drifting, beat-pulsing blurred cover (FlowingArtworkAnimator).</summary>
    public const string Drift = "Drift";

    /// <summary>Built-in liquid warp of the cover that swells on the beat (Controls/KawarpBackground).</summary>
    public const string Kawarp = "Kawarp";

    /// <summary>Kawarp without the beat swell — same flow, no bounce.</summary>
    public const string KawarpCalm = "KawarpCalm";

    /// <summary>Drift without the beat pulse (Discord, aaron/Mistery 2026-09-21): the cover
    /// still drifts and rotates, but the backdrop scale and glow never swell.</summary>
    public const string DriftCalm = "DriftCalm";

    public static bool IsKawarp(string? value) => value is Kawarp or KawarpCalm;

    /// <summary>Either built-in Drift flavour (the FlowingArtworkAnimator layers).</summary>
    public static bool IsDrift(string? value) => value is Drift or DriftCalm;

    /// <summary>False for the "(no beat)" flavours, whose motion ignores the beat meter.</summary>
    public static bool IsBeatReactive(string? value) => value is not (KawarpCalm or DriftCalm);

    public static string Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? Drift : value.Trim();
}
