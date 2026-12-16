using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// JSON-file-based persistence. All data lives under %APPDATA%\Noctis\.
///
/// File layout:
///   %APPDATA%\Noctis\
///   ├── settings.json
///   ├── library.json
///   ├── playlists.json
///   ├── queue.json
///   ├── indexes.json
///   └── artwork\
///       ├── {albumId}.jpg
///       └── ...
/// </summary>
public class PersistenceService : IPersistenceService
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    // library.json is machine-only and by far the largest file we write (it is
    // re-serialized in full on every rating/favorite/play-count change). Indentation
    // roughly doubled it for no benefit, so the library uses a compact writer.
    // Reading is unaffected — the parser ignores whitespace either way.
    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() }
    };

    public string DataDirectory { get; }

    private string SettingsPath => Path.Combine(DataDirectory, "settings.json");
    private string LibraryPath => Path.Combine(DataDirectory, "library.json");
    private string PlaylistsPath => Path.Combine(DataDirectory, "playlists.json");
    private string PlaylistFoldersPath => Path.Combine(DataDirectory, "playlist_folders.json");
    private string PlaylistFolderOrderPath => Path.Combine(DataDirectory, "playlist_folder_order.json");
    private string QueuePath => Path.Combine(DataDirectory, "queue.json");
    private string QueuePositionPath => Path.Combine(DataDirectory, "queue-position.json");
    private string IndexCachePath => Path.Combine(DataDirectory, "indexes.json");
    private string ArtworkDirectory => Path.Combine(DataDirectory, "artwork");
    private string AnimatedCoverDirectory => Path.Combine(DataDirectory, "animated_covers");

    public PersistenceService()
        // Data root is %APPDATA%\Noctis by default; NOCTIS_DATA_DIR overrides
        // (used by dev builds so they don't clobber a parallel install).
        : this(Helpers.AppPaths.DataRoot)
    {
    }

    // Per-track lyric text lives here, not in library.json — see LyricsStore.
    private readonly LyricsStore _lyricsStore;
    internal LyricsStore LyricsStore => _lyricsStore;

    public void ClearLyricsStore() => _lyricsStore.Clear();

    // Test seam: points the service at an isolated data root so the real
    // save/load/protect logic is exercisable against a temp directory.
    internal PersistenceService(string dataRoot)
    {
        DataDirectory = dataRoot;
        _lyricsStore = new LyricsStore(Path.Combine(DataDirectory, "lyrics_store"));

        // Ensure directories exist
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(ArtworkDirectory);
        Directory.CreateDirectory(AnimatedCoverDirectory);

        // On macOS/Linux the credential fields in settings.json are stored in plaintext
        // (DPAPI is Windows-only), and the default umask leaves the data root at 0755 and
        // the files inside at 0644 — readable by every other local account. Tighten the
        // directory to owner-only; individual files are chmod'd after each write.
        TryRestrictToOwner(DataDirectory, isDirectory: true);
    }

    /// <summary>
    /// Best-effort chmod to owner-only (0700 for directories, 0600 for files) on Unix.
    /// No-op on Windows, where ACL inheritance from %APPDATA% already restricts access.
    /// </summary>
    internal static void TryRestrictToOwner(string path, bool isDirectory)
    {
        if (OperatingSystem.IsWindows()) return;
        try
        {
            var mode = isDirectory
                ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                : UnixFileMode.UserRead | UnixFileMode.UserWrite;
            File.SetUnixFileMode(path, mode);
        }
        catch
        {
            // Filesystem may not support Unix modes (e.g. a mounted exFAT volume).
            // Losing the hardening is not worth failing the save over.
        }
    }

    // ── Settings ──────────────────────────────────────────────

    public async Task<AppSettings> LoadSettingsAsync()
    {
        var (loaded, outcome) = await LoadJsonWithOutcomeAsync<AppSettings>(SettingsPath);

        // A parse failure used to just log to Debug.WriteLine and hand back defaults — and
        // the very next save (any settings change, or the unconditional save on window
        // close) overwrote the damaged file, destroying the only copy of the user's music
        // folders, themes, EQ and both scrobbler credentials. Move it aside first, then try
        // the rolling backup before falling back to defaults.
        if (outcome == LoadOutcome.Corrupt)
        {
            SettingsLoadFailed = true;
            var quarantined = QuarantineCorruptFile(SettingsPath);
            loaded = await TryParseAsync<AppSettings>(SettingsBackupPath);
            DebugLog.Write("Persistence",
                $"settings.json could not be parsed and was moved to " +
                $"'{Path.GetFileName(quarantined) ?? "(rename failed)"}'. " +
                (loaded is null
                    ? "No usable backup — starting from defaults."
                    : "Recovered the previous settings from settings.json.bak."));
            DebugLogger.Error(DebugLogger.Category.Error, "settings.json corrupt", quarantined);
        }

        // Defaults decide the community-plugins switch (restricted). Left null, the plugin
        // host would read them as an install that predates the switch and approve and start
        // every plugin still in the plugins folder.
        var settings = loaded ?? new AppSettings { CommunityPluginsEnabled = false };
        // GitHub #230: this computer's own slot (its window places, output device, interface
        // size and sign-ins) wins over what another computer sharing the folder saved last.
        // macOS/Linux: the key store is asked off this thread (the UI's at start), once a run.
        await Protector.PrepareKeyAsync(create: false);
        var slot = ComputerStore.ReadSlot(DataDirectory, Protector.ComputerId);
        ApplyComputerSettings(settings, slot);
        settings.ClampToValidRanges();
        settings.OpenedFromNewerVersion = !string.IsNullOrEmpty(RunningVersion) && IsNewerVersion(settings.WrittenByVersion, RunningVersion)
            ? settings.WrittenByVersion
            : null;
        // Decrypt at-rest-protected credentials (see SaveSettingsAsync).
        // Legacy plaintext values pass through unchanged.
        // GitHub #197: copies this computer cannot decrypt (another PC or Windows user shares the
        // data folder) are kept aside, and the next save writes them back untouched instead of
        // the empty value the field reads here — which used to sign the other PC out as well.
        var stored = settings.OtherComputerSecrets;
        settings.OtherComputerSecrets = null;
        settings.LastFmSessionKey = UnprotectOrKeep(settings, stored, LastFmSessionKeyField, settings.LastFmSessionKey, slot);
        settings.ListenBrainzToken = UnprotectOrKeep(settings, stored, ListenBrainzTokenField, settings.ListenBrainzToken, slot);
        settings.FanartApiKey = UnprotectOrKeep(settings, stored, FanartApiKeyField, settings.FanartApiKey, slot);
        settings.TheAudioDbApiKey = UnprotectOrKeep(settings, stored, TheAudioDbApiKeyField, settings.TheAudioDbApiKey, slot);
        foreach (var conn in settings.SourceConnections)
            conn.TokenOrPassword = UnprotectOrKeep(settings, stored, SourceConnectionField(conn.Id), conn.TokenOrPassword, slot);
        // Full paths into the data folder: after a data folder move (GitHub #165), or with the
        // folder copied from another computer, they still name the old place.
        settings.ProfileAvatarPath = Helpers.DataLocation.Rebase(settings.ProfileAvatarPath, DataDirectory, "profile") ?? "";
        settings.LyricsBackgroundMediaPath = Helpers.DataLocation.Rebase(settings.LyricsBackgroundMediaPath, DataDirectory, "lyrics_background") ?? "";
        return settings;
    }

    /// <inheritdoc />
    public bool SettingsLoadFailed { get; private set; }

    /// <summary>
    /// One boolean setting straight from <c>settings.json</c>, for the few the audio engine
    /// needs before <see cref="LoadSettingsAsync"/> has run (Program.Main warms the player while
    /// the UI starts). Missing file, missing key or a damaged file read as false.
    /// </summary>
    public static bool ReadBoolSettingAtLaunch(string dataDirectory, string propertyName)
    {
        return TryReadSettingAtLaunch(dataDirectory, propertyName, out var value) && value.ValueKind == JsonValueKind.True;
    }

    /// <summary>
    /// One string setting straight from <c>settings.json</c> — the string counterpart of
    /// <see cref="ReadBoolSettingAtLaunch"/>. Missing file, missing key or a damaged file
    /// reads as empty.
    /// </summary>
    public static string ReadStringSettingAtLaunch(string dataDirectory, string propertyName)
    {
        return TryReadSettingAtLaunch(dataDirectory, propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";
    }

    /// <summary>
    /// One integer setting straight from <c>settings.json</c>, for the few the UI needs before
    /// its first window is built (the interface size). Missing file, missing key, a
    /// non-integer or a damaged file read as <paramref name="fallback"/>.
    /// </summary>
    public static int ReadIntSettingAtLaunch(string dataDirectory, string propertyName, int fallback)
    {
        return TryReadSettingAtLaunch(dataDirectory, propertyName, out var value) &&
               value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : fallback;
    }

    /// <summary>
    /// One number setting straight from the saved settings, for the few the UI needs before
    /// its first window is shown (where the window was). Missing file, missing key, a
    /// non-number or a damaged file read as <paramref name="fallback"/>.
    /// </summary>
    public static double ReadDoubleSettingAtLaunch(string dataDirectory, string propertyName, double fallback)
    {
        return TryReadSettingAtLaunch(dataDirectory, propertyName, out var value) &&
               value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number)
            ? number
            : fallback;
    }

    /// <summary>
    /// The launch readers' shared lookup: this computer's slot in computers.json for the settings
    /// kept per computer (GitHub #230: the output device and interface size of the computer that
    /// is starting, not of the one that saved the shared folder last), else settings.json.
    /// Missing files, a missing key or a damaged file read as not found.
    /// </summary>
    private static bool TryReadSettingAtLaunch(string dataDirectory, string propertyName, out JsonElement value)
    {
        value = default;
        var key = JsonNamingPolicy.CamelCase.ConvertName(propertyName);
        try
        {
            if (ComputerLocalSettings.Contains(propertyName) &&
                ComputerStore.ReadSlot(dataDirectory, SecretProtector.Current.ComputerId)?[ComputerStore.SettingsKey]?[key] is JsonValue local)
            {
                value = JsonSerializer.SerializeToElement(local);
                return true;
            }

            var path = Path.Combine(dataDirectory, "settings.json");
            if (!File.Exists(path)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty(key, out var found))
                return false;
            value = found.Clone();
            return true;
        }
        catch
        {
            return false;
        }
    }

    private string SettingsBackupPath => SettingsPath + ".bak";

    // settings.json has several writers that each load it, change a field or two of their own
    // and save the whole file back (the library's schema stamps, artist join and hidden
    // folders, next to Settings' own saves). A save from elsewhere that landed between such a
    // load and its save was undone by the stale copy written after it: CI 10-18, the library's
    // genre pass stamped its schema version over the Inbox switch the user had just turned on.
    // One gate per file, held across UpdateSettingsAsync's load-change-save and around every
    // plain save, so no save lands inside another writer's update.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _settingsGates =
        new(StringComparer.OrdinalIgnoreCase);

    private SemaphoreSlim SettingsGate => _settingsGates.GetOrAdd(Path.GetFullPath(SettingsPath), _ => new SemaphoreSlim(1, 1));

    public async Task SaveSettingsAsync(AppSettings settings)
    {
        var gate = SettingsGate;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await SaveSettingsCoreAsync(settings).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task UpdateSettingsAsync(Action<AppSettings> change)
    {
        var gate = SettingsGate;
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var settings = await LoadSettingsAsync().ConfigureAwait(false);
            change(settings);
            await SaveSettingsCoreAsync(settings).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task SaveSettingsCoreAsync(AppSettings settings)
    {
        await Protector.PrepareKeyAsync(create: true).ConfigureAwait(false);
        // Roll the last known-good file aside before overwriting it. settings.json is
        // small and saves are debounced, so the copy is cheap next to the write itself —
        // and it is the difference between "the file got truncated" and "the user lost
        // every setting they ever chose".
        try
        {
            if (File.Exists(SettingsPath))
            {
                File.Copy(SettingsPath, SettingsBackupPath, overwrite: true);
                // The backup holds the same credential fields as the original, which are
                // plaintext everywhere DPAPI isn't available.
                TryRestrictToOwner(SettingsBackupPath, isDirectory: false);
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("Persistence", $"Could not refresh settings.json.bak: {ex.Message}");
        }

        // Protect scrobbler credentials at rest (Windows DPAPI, current user).
        // Applied to the serialized tree, not the live object, so in-memory
        // settings keep the plaintext values the services use.
        var node = JsonSerializer.SerializeToNode(settings, JsonOptions);
        if (node is JsonObject obj)
        {
            // GitHub #230: this computer's sign-ins and its own settings go to its slot in
            // computers.json first, where no other computer (nor an older Noctis) touches them.
            var ownCopies = SaveComputerSlot(settings, obj);
            // Rebuilt below from what each field keeps for the other computers.
            obj.Remove("otherComputerSecrets");
            var others = new JsonObject();
            ProtectField(obj, LastFmSessionKeyField, settings, LastFmSessionKeyField, others, ownCopies);
            ProtectField(obj, ListenBrainzTokenField, settings, ListenBrainzTokenField, others, ownCopies);
            // The artist art keys the user typed (Settings › Artwork › Artist Logos).
            ProtectField(obj, FanartApiKeyField, settings, FanartApiKeyField, others, ownCopies);
            ProtectField(obj, TheAudioDbApiKeyField, settings, TheAudioDbApiKeyField, others, ownCopies);
            // Remote-source (Navidrome/WebDAV/SMB) passwords get the same
            // at-rest protection as the scrobbler tokens.
            if (obj["sourceConnections"] is System.Text.Json.Nodes.JsonArray connections)
                foreach (var conn in connections)
                    if (conn is JsonObject connObj)
                        ProtectField(connObj, "tokenOrPassword", settings,
                            connObj["id"] is JsonValue id && id.TryGetValue<Guid>(out var connId)
                                ? SourceConnectionField(connId)
                                : null, others, ownCopies);
            if (others.Count > 0) obj["otherComputerSecrets"] = others;
            // The newest Noctis that has saved this folder: an older one opening it can tell
            // that some settings here are not its own (they are kept, see AppSettings.ExtensionData).
            var newest = IsNewerVersion(RunningVersion, settings.WrittenByVersion) ? RunningVersion : settings.WrittenByVersion;
            if (!string.IsNullOrEmpty(newest)) obj["writtenByVersion"] = newest;
        }
        await SaveJsonAsync(SettingsPath, node);
    }

    // ── Library ───────────────────────────────────────────────

    /// <inheritdoc />
    public bool LibraryLoadFailed { get; private set; }

    /// <inheritdoc />
    public string? LastCorruptFilePath { get; private set; }

    public async Task<List<Track>?> LoadLibraryAsync()
    {
        var (tracks, outcome) = await LoadLibraryWithOutcomeAsync();

        // "File absent" (first run, or the user cleared their data) is normal and must
        // stay writable. "File present but unparseable" is not: returning null there used
        // to hand back an empty library, and the very next save — a startup scan, a
        // favorite toggle, the 5s post-play debounce — overwrote the real file with it.
        if (outcome == LoadOutcome.Corrupt)
        {
            LibraryLoadFailed = true;
            LastCorruptFilePath = QuarantineCorruptFile(LibraryPath);
            DebugLog.Write("Persistence",
                $"library.json could not be parsed and was moved to " +
                $"'{Path.GetFileName(LastCorruptFilePath)}'. Library writes are disabled for " +
                "this session so the damaged file can be recovered by hand.");
            DebugLogger.Error(DebugLogger.Category.Error, "library.json corrupt",
                LastCorruptFilePath);
        }

        return tracks;
    }

    /// <summary>
    /// Library-specific load: streams the track array element by element
    /// (instead of materializing the whole list first) so the one-time lyric
    /// migration below never holds more than one track's legacy lyric strings
    /// in RAM — on a lyric-heavy 100k library the old inline fields were
    /// hundreds of MB. Each streamed track immediately moves any inline lyrics
    /// from the old JSON format into the per-track store and drops them.
    /// Mirrors LoadJsonWithOutcomeAsync's temp-promotion and corrupt handling.
    /// </summary>
    private async Task<(List<Track>? Value, LoadOutcome Outcome)> LoadLibraryWithOutcomeAsync()
    {
        var path = LibraryPath;
        var tempPath = path + ".tmp";
        if (!File.Exists(path) && File.Exists(tempPath))
        {
            if (await TryParseAsync<List<Track>>(tempPath) is not null)
            {
                try { File.Move(tempPath, path); }
                catch { /* fall through; we re-check File.Exists below */ }
            }
            else
            {
                try { File.Delete(tempPath); } catch { }
            }
        }

        if (!File.Exists(path)) return (null, LoadOutcome.Missing);

        try
        {
            var tracks = new List<Track>();
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, bufferSize: 65536, useAsync: true);
            await foreach (var track in JsonSerializer.DeserializeAsyncEnumerable<Track>(stream, JsonOptions))
            {
                if (track is null) continue;
                track.MigrateLegacyLyricsToStore(_lyricsStore);
                tracks.Add(track);
            }
            return (tracks, LoadOutcome.Ok);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[PersistenceService] Failed to load {Path.GetFileName(path)}: {ex.Message}");
            DebugLog.Write("Persistence", $"Failed to load {Path.GetFileName(path)}: {ex.Message}");
            return (null, LoadOutcome.Corrupt);
        }
    }

    public async Task SaveLibraryAsync(List<Track> tracks)
    {
        if (LibraryLoadFailed)
        {
            // Fail loud rather than silently discarding: the caller is about to persist a
            // library that was never successfully loaded.
            DebugLog.Write("Persistence",
                "Refusing to save library.json — the existing file failed to load this session.");
            return;
        }

        // Flush pending lyric edits to the per-track store BEFORE the lyric-free
        // JSON reaches disk: a crash between the two leaves the lyrics safe in
        // the store, never dropped. Runs on the pool — commits do comparison
        // reads and small writes, and only tracks whose lyric setters ran since
        // the last save do any I/O at all.
        await Task.Run(() =>
        {
            for (var i = 0; i < tracks.Count; i++)
                tracks[i].CommitLyricsToStore(_lyricsStore);
        });

        await SaveJsonAsync(LibraryPath, tracks, CompactJsonOptions);
    }

    public async Task<bool> CommitLyricsAsync(IReadOnlyCollection<Track> tracks)
    {
        await Task.Run(() =>
        {
            foreach (var track in tracks)
                track.CommitLyricsToStore(_lyricsStore);
        });
        return true;
    }

    // ── Playlists ─────────────────────────────────────────────

    /// <summary>playlists.json exists but could not be read this session (damaged, or a value a
    /// newer Noctis wrote that this one cannot parse): it is never overwritten until a restart.</summary>
    private bool _playlistsLoadFailed;

    public async Task<List<Playlist>> LoadPlaylistsAsync()
    {
        var (loaded, outcome) = await LoadJsonWithOutcomeAsync<List<Playlist>>(PlaylistsPath);
        // The empty list handed back here used to be saved over the unreadable file by the next
        // playlist change, destroying every playlist (with a shared data folder: the newer
        // computer's too). The file stays as it is instead.
        _playlistsLoadFailed = outcome == LoadOutcome.Corrupt;
        var playlists = loaded ?? new List<Playlist>();
        // Custom covers are saved as full paths into the data folder (see LoadSettingsAsync).
        foreach (var p in playlists)
            if (p is not null) p.CoverArtPath = Helpers.DataLocation.Rebase(p.CoverArtPath, DataDirectory, "playlist_covers");
        return playlists;
    }

    public async Task SavePlaylistsAsync(List<Playlist> playlists)
    {
        if (_playlistsLoadFailed)
        {
            DebugLog.Write("Persistence", "Refusing to save playlists.json — the existing file failed to load this session.");
            return;
        }
        await SaveJsonAsync(PlaylistsPath, playlists);
    }

    public async Task<List<string>> LoadPlaylistFoldersAsync()
        => await LoadJsonAsync<List<string>>(PlaylistFoldersPath) ?? new List<string>();

    public Task SavePlaylistFoldersAsync(List<string> folders)
        => SaveJsonAsync(PlaylistFoldersPath, folders);

    public async Task<Dictionary<string, int>> LoadPlaylistFolderOrderAsync()
        => await LoadJsonAsync<Dictionary<string, int>>(PlaylistFolderOrderPath) ?? new Dictionary<string, int>();

    public Task SavePlaylistFolderOrderAsync(Dictionary<string, int> order)
        => SaveJsonAsync(PlaylistFolderOrderPath, order);

    // ── Queue State ───────────────────────────────────────────

    public async Task<QueueState?> LoadQueueStateAsync()
    {
        var state = await LoadJsonAsync<QueueState>(QueuePath);
        if (state == null) return null;

        // Fold in the position checkpoint, if this host writes them (the desktop does not, so
        // the file is absent and this is a single miss). The track guard is what makes a
        // checkpoint that raced a track change harmless: it is dropped, not applied to the
        // wrong track. A checkpoint that raced a *queue* save can be up to one checkpoint
        // interval behind the queue's own position — which is exactly the bound the interval
        // already promises, so it costs nothing extra.
        var checkpoint = await LoadJsonAsync<QueuePositionState>(QueuePositionPath);
        if (checkpoint != null && checkpoint.CurrentTrackId == state.CurrentTrackId)
            state.PositionSeconds = checkpoint.PositionSeconds;
        return state;
    }

    public async Task SaveQueueStateAsync(QueueState state)
    {
        // The queue carries its own position, so any existing checkpoint is superseded. Dropped
        // *before* the write, and synchronously — so a save that has already been issued can
        // never reach back and remove a checkpoint written after it. (One DeleteFile syscall on
        // a path that normally does not exist; this runs a handful of times per session, not in
        // any loop, so it does not need the thread-pool hop SaveJsonAsync takes for the
        // serialize-and-fsync.) The write below carries the position it replaced.
        try { File.Delete(QueuePositionPath); }
        catch (Exception ex) { DebugLog.Write("Persistence", $"Could not clear the queue position checkpoint: {ex.Message}"); }
        // The checkpoint's own temp file must go too: LoadJsonWithOutcomeAsync promotes
        // "<path>.tmp" to "<path>" whenever the main file is absent and the temp parses. A
        // checkpoint write killed between its fsync and its rename leaves a complete,
        // parseable orphan .tmp — deleting only the main file above lets a later load
        // resurrect that stale checkpoint and fold a previous session's position onto the
        // current queue.
        try { File.Delete(QueuePositionPath + ".tmp"); }
        catch (Exception ex) { DebugLog.Write("Persistence", $"Could not clear the queue position checkpoint's temp file: {ex.Message}"); }
        await SaveJsonAsync(QueuePath, state);
    }

    public async Task SaveQueuePositionAsync(Guid? currentTrackId, double positionSeconds)
    {
        await SaveJsonAsync(QueuePositionPath,
            new QueuePositionState { CurrentTrackId = currentTrackId, PositionSeconds = positionSeconds });
    }

    // ── Index Cache ───────────────────────────────────────────

    public async Task<LibraryIndexCache?> LoadIndexCacheAsync()
    {
        return await LoadJsonAsync<LibraryIndexCache>(IndexCachePath);
    }

    public async Task SaveIndexCacheAsync(LibraryIndexCache cache)
    {
        await SaveJsonAsync(IndexCachePath, cache);
    }

    // ── Artwork ───────────────────────────────────────────────

    public string GetArtworkPath(Guid albumId)
    {
        return Path.Combine(ArtworkDirectory, $"{albumId}.jpg");
    }

    /// <summary>
    /// Raised (on the writing thread) after a cover file is written. The app hands it to the
    /// bitmap cache: a cover written back at a path a control found empty (Clear Artwork Cache,
    /// then the heal) keeps the same path, so nothing else tells that control to load it.
    /// </summary>
    public static event Action<string>? ArtworkSaved;

    /// <summary>
    /// Writes the form a cover is kept in to <paramref name="output"/> and returns true, or writes
    /// nothing and returns false to keep the bytes as they came. It reads <paramref name="source"/>
    /// during the call only (it may be a pooled buffer).
    /// </summary>
    public delegate bool CoverEncoder(ReadOnlyMemory<byte> source, Stream output);

    /// <summary>
    /// How a cover is kept in the cache, set once by the app that has an image codec (the desktop
    /// app: JPEG for the big lossless pictures, 12-14): a re-encoded picture carrying its source's
    /// fingerprint (<see cref="CoverCacheStamp"/>), written straight to the cache file (12-14: no
    /// copy of the JPEG in memory on the way). Null: covers are stored as they come.
    /// </summary>
    public static CoverEncoder? CoverCacheEncoder { get; set; }

    /// <summary>
    /// Set by the app beside <see cref="CoverCacheEncoder"/>: a cover a scan or a cover rebuild saves
    /// (<see cref="SaveArtworkForPass"/>) is written as it came and handed here, to be re-encoded
    /// in the background. The pass then never waits for the encoder: a 3000 px re-encode holds
    /// ~90 MB of native memory for ~0.4 s, so doing them in the pass either held 700 MB (eight at
    /// once) or made the pass two to three times slower (three at once, 12-14). Null: encoded at once.
    /// </summary>
    public static Action<string>? CoverCacheDeferral { get; set; }

    /// <summary>Writes the cover that came as <paramref name="imageData"/> to <paramref name="path"/>
    /// (atomically), in the form <see cref="CoverCacheEncoder"/> gives it, else as it came.</summary>
    internal static void WriteCover(string path, ReadOnlyMemory<byte> imageData)
    {
        // Kept as it came (or the encoder failed): written as it came.
        if (CoverCacheEncoder is { } encode && Helpers.AtomicFileWriter.TryWrite(path, temp =>
            {
                using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
                try { return encode(imageData, output); }
                catch { return false; }
            }))
            return;
        Helpers.AtomicFileWriter.WriteAllBytes(path, imageData.Span);
    }

    public void SaveArtwork(Guid albumId, byte[] imageData)
    {
        // As before: nothing to write (the write of a null array threw and was swallowed).
        if (imageData is null) return;
        SaveArtwork(albumId, imageData.AsMemory());
    }

    /// <inheritdoc />
    public void SaveArtworkForPass(Guid albumId, ReadOnlyMemory<byte> imageData)
    {
        if (CoverCacheEncoder is null || CoverCacheDeferral is not { } later)
        {
            SaveArtwork(albumId, imageData);
            return;
        }
        if (albumId == Track.UnknownAlbumBucketId) return;
        try
        {
            var path = GetArtworkPath(albumId);
            Helpers.AtomicFileWriter.WriteAllBytes(path, imageData.Span);
            ArtworkSaved?.Invoke(path);
            later(path);
        }
        catch
        {
            // Non-critical: if artwork save fails, we just won't have a cached image
        }
    }

    public void SaveArtwork(Guid albumId, ReadOnlyMemory<byte> imageData)
    {
        // The "Unknown Artist::Unknown Album" bucket is one AlbumId shared by every
        // track without a real album identity, and art cached under it shows on ALL
        // of them at once — one file's embedded or folder cover would be stamped
        // onto every untagged track in the library (and stick, since writers
        // short-circuit on File.Exists). It is not an album; never cache art for it.
        if (albumId == Track.UnknownAlbumBucketId) return;

        try
        {
            // Never in place: the grid may be decoding this file right now (GitHub #224).
            var path = GetArtworkPath(albumId);
            WriteCover(path, imageData);
            ArtworkSaved?.Invoke(path);
        }
        catch
        {
            // Non-critical: if artwork save fails, we just won't have a cached image
        }
    }

    // ── Animated Cover ────────────────────────────────────────

    public string GetAnimatedCoverPath(Guid albumId, Guid? trackId, string extension)
    {
        var ext = string.IsNullOrWhiteSpace(extension) ? ".mp4" : extension;
        if (!ext.StartsWith('.')) ext = "." + ext;
        var fileName = trackId.HasValue
            ? $"{albumId}__{trackId.Value}{ext}"
            : $"{albumId}{ext}";
        return Path.Combine(AnimatedCoverDirectory, fileName);
    }

    public string GetCachedAnimatedCoverPath(Guid albumId)
        => Path.Combine(AnimatedCoverDirectory, "cache", $"{albumId}.mp4");

    public void EnsureAnimatedCoverDir()
    {
        Directory.CreateDirectory(AnimatedCoverDirectory);
    }

    // ── Secret protection (Windows DPAPI) ─────────────────────
    // Scrobbler credentials are encrypted per-user at rest so settings.json no
    // longer holds them in plaintext. ProtectSecret is Windows DPAPI; on macOS/Linux
    // SecretProtector encrypts with a key kept in the Keychain / Secret Service, and
    // keeps plain text (owner-only folder) when that store cannot be used. Fails open on protect
    // (plaintext beats losing the session) and fails closed on unprotect (a blob
    // from another machine/user just forces a re-authentication).

    private const string ProtectedPrefix = "enc:dpapi:";

    internal const string LastFmSessionKeyField = "lastFmSessionKey";
    internal const string ListenBrainzTokenField = "listenBrainzToken";
    internal const string FanartApiKeyField = "fanartApiKey";
    internal const string TheAudioDbApiKeyField = "theAudioDbApiKey";
    internal static string SourceConnectionField(Guid id) => "sourceConnection:" + id.ToString("N");

    /// <summary>Copies kept per field for other computers; older ones beyond this are let go.</summary>
    internal const int MaxOtherComputerSecrets = 4;

    /// <summary>Who this computer is and how it protects secrets (GitHub #230). Tests act as
    /// other computers sharing one data folder by setting their own.</summary>
    internal SecretProtector Protector { get; init; } = SecretProtector.Current;

    /// <summary>The Noctis version that saves, stamped into settings.json (GitHub #230).</summary>
    internal string? RunningVersion { get; init; } = DefaultRunningVersion;

    private static readonly string? DefaultRunningVersion =
        System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3);

    /// <summary>True when <paramref name="candidate"/> is a later version than <paramref name="baseline"/>
    /// (both "1.7.0"-style; a suffix such as "-beta" or "+sha" is ignored). Unreadable reads as not newer.</summary>
    internal static bool IsNewerVersion(string? candidate, string? baseline)
    {
        if (!TryParseVersion(candidate, out var c)) return false;
        return !TryParseVersion(baseline, out var b) || c > b;

        static bool TryParseVersion(string? text, out Version version)
        {
            version = new Version();
            if (string.IsNullOrWhiteSpace(text)) return false;
            var core = text.Trim().TrimStart('v', 'V');
            var cut = core.IndexOfAny(new[] { '-', '+', ' ' });
            if (cut >= 0) core = core[..cut];
            if (!Version.TryParse(core, out var parsed)) return false;
            version = new Version(parsed.Major, parsed.Minor, Math.Max(parsed.Build, 0));
            return true;
        }
    }

    /// <summary>
    /// Settings that belong to the computer, not to the library (GitHub #230): with one data
    /// folder used from two computers each save used to put the other computer's window back
    /// where this one left it, pick an output device that computer does not have, and size its
    /// interface for this screen. Each computer keeps its own in computers.json; settings.json
    /// still holds the last saved values for computers without a slot and for older Noctis.
    /// </summary>
    internal static readonly string[] ComputerLocalSettings =
    {
        nameof(AppSettings.WindowWidth),
        nameof(AppSettings.WindowHeight),
        nameof(AppSettings.WindowX),
        nameof(AppSettings.WindowY),
        nameof(AppSettings.MainWindowState),
        nameof(AppSettings.MiniPlayerWidth),
        nameof(AppSettings.MiniPlayerHeight),
        nameof(AppSettings.MiniPlayerX),
        nameof(AppSettings.MiniPlayerY),
        // Full Artwork decides what that size shows.
        nameof(AppSettings.MiniPlayerFullArtwork),
        nameof(AppSettings.MiniPlayerFullArtworkWidth),
        nameof(AppSettings.MiniPlayerFullArtworkHeight),
        // So does Lyrics below, with its own size.
        nameof(AppSettings.MiniPlayerLyricsBelow),
        nameof(AppSettings.MiniPlayerLyricsBelowWidth),
        nameof(AppSettings.MiniPlayerLyricsBelowHeight),
        nameof(AppSettings.AudioOutputDeviceId),
        // Both follow the output device: exclusive mode opens it directly, and multichannel
        // output needs that computer's speakers.
        nameof(AppSettings.ExclusiveAudioEnabled),
        nameof(AppSettings.MultichannelOutput),
        nameof(AppSettings.UiScalePercent),
        // What the window's title bar can be depends on the computer's system.
        nameof(AppSettings.TitleBarStyle),
        // Programs on this computer's disks, and its graphics card.
        nameof(AppSettings.FfmpegPath),
        nameof(AppSettings.YtDlpPath),
        // The browser whose YouTube sign-in yt-dlp reads is one installed on this computer.
        nameof(AppSettings.MusicVideoUseBrowserCookies),
        nameof(AppSettings.MusicVideoCookiesBrowser),
        nameof(AppSettings.MusicVideoCookiesProfile),
        nameof(AppSettings.ExternalOpenAppPath),
        nameof(AppSettings.LyricsStudioUseGpu),
        // The Convert dialog's last output folder: a folder on this computer's disks.
        nameof(AppSettings.ConverterOutputFolder),
        // What this computer's processor and memory can afford for the artist page's video.
        nameof(AppSettings.ArtistVideoQuality),
        // ... and for a music video.
        nameof(AppSettings.MusicVideoQuality),
    };

    /// <summary>
    /// Per-computer settings a computer without a value of its own does not take from
    /// settings.json (what another computer saved last) but from a fresh install's: a 2160p
    /// artist video costs ~1 GB and a CPU core, so a laptop opening a desktop's data folder for
    /// the first time starts at Standard instead of inheriting it.
    /// </summary>
    internal static readonly string[] ComputerOnlySettings =
    {
        nameof(AppSettings.ArtistVideoQuality),
        nameof(AppSettings.MusicVideoQuality),
    };

    private static void ApplyComputerSettings(AppSettings settings, JsonObject? slot)
    {
        var own = slot?[ComputerStore.SettingsKey] as JsonObject;
        var defaults = new Lazy<AppSettings>(() => new AppSettings());
        foreach (var name in ComputerOnlySettings)
        {
            if (own?.ContainsKey(JsonNamingPolicy.CamelCase.ConvertName(name)) == true) continue;
            var prop = typeof(AppSettings).GetProperty(name)!;
            prop.SetValue(settings, prop.GetValue(defaults.Value));
        }
        if (own is not JsonObject local) return;
        foreach (var name in ComputerLocalSettings)
        {
            if (!local.TryGetPropertyValue(JsonNamingPolicy.CamelCase.ConvertName(name), out var node)) continue;
            var prop = typeof(AppSettings).GetProperty(name)!;
            try
            {
                if (node is null)
                {
                    if (Nullable.GetUnderlyingType(prop.PropertyType) != null) prop.SetValue(settings, null);
                    continue;
                }
                prop.SetValue(settings, node.Deserialize(prop.PropertyType, JsonOptions));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException or FormatException)
            {
                // One damaged value keeps the shared one; it is rewritten on the next save.
            }
        }
    }

    /// <summary>
    /// Writes this computer's slot in computers.json from the settings being saved: its own
    /// settings (<see cref="ComputerLocalSettings"/>) and its own sign-ins. Returns the protected
    /// copy stored for each sign-in, so settings.json can carry the same copy. Never touches
    /// another computer's slot. A failure here must not fail the settings save itself.
    /// </summary>
    private Dictionary<string, string> SaveComputerSlot(AppSettings settings, JsonObject serialized)
    {
        var ownCopies = new Dictionary<string, string>(StringComparer.Ordinal);
        var plain = new List<(string Field, string Value)>
        {
            (LastFmSessionKeyField, settings.LastFmSessionKey ?? ""),
            (ListenBrainzTokenField, settings.ListenBrainzToken ?? ""),
            (FanartApiKeyField, settings.FanartApiKey ?? ""),
            (TheAudioDbApiKeyField, settings.TheAudioDbApiKey ?? ""),
        };
        foreach (var conn in settings.SourceConnections)
            if (conn != null) plain.Add((SourceConnectionField(conn.Id), conn.TokenOrPassword ?? ""));

        try
        {
            ComputerStore.UpdateSlot(DataDirectory, Protector.ComputerId, slot =>
            {
                // The sign-ins settings.json owns are rebuilt from this save (a removed
                // connection's password goes with it); others in the slot (TIDAL) stay.
                if (slot[ComputerStore.SecretsKey] is JsonObject secrets)
                    foreach (var key in secrets.Select(p => p.Key).Where(IsSettingsSecretField).ToList())
                        if (!plain.Any(p => p.Field == key)) secrets.Remove(key);
                foreach (var (field, value) in plain)
                {
                    var stored = ComputerStore.WriteSecret(slot, field, value, Protector);
                    if (stored.Length > 0) ownCopies[field] = stored;
                }

                var local = new JsonObject();
                foreach (var name in ComputerLocalSettings)
                {
                    var key = JsonNamingPolicy.CamelCase.ConvertName(name);
                    local[key] = serialized[key]?.DeepClone();
                }
                slot[ComputerStore.SettingsKey] = local;
            });
        }
        catch (Exception ex)
        {
            ownCopies.Clear();
            DebugLog.Write("Persistence", $"Could not save this computer's part of {ComputerStore.FileName}: {ex.Message}");
        }
        return ownCopies;

        static bool IsSettingsSecretField(string key) =>
            key == LastFmSessionKeyField || key == ListenBrainzTokenField ||
            key == FanartApiKeyField || key == TheAudioDbApiKeyField ||
            key.StartsWith("sourceConnection:", StringComparison.Ordinal);
    }

    /// <summary>
    /// The value of <paramref name="field"/> on this computer: the field itself, else the first
    /// copy from <paramref name="stored"/> (the other computers' copies, GitHub #197) this computer
    /// can decrypt, else this computer's own copy in computers.json (GitHub #230). Protected copies
    /// it cannot decrypt read as nothing here and are remembered in
    /// <see cref="AppSettings.OtherComputerSecrets"/>, so the save puts them back untouched.
    /// </summary>
    private string UnprotectOrKeep(AppSettings settings, Dictionary<string, List<string>>? stored, string field, string value, JsonObject? slot)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrEmpty(value)) candidates.Add(value);
        if (stored != null && stored.TryGetValue(field, out var extra) && extra != null)
            candidates.AddRange(extra.Where(e => !string.IsNullOrEmpty(e)));

        string result = string.Empty;
        List<string>? unreadable = null;
        foreach (var candidate in candidates.Distinct(StringComparer.Ordinal))
        {
            var raw = Protector.Unprotect(candidate);
            if (raw.Length > 0)
            {
                if (result.Length == 0) result = raw;
                continue;
            }
            if (SecretProtector.IsProtectedValue(candidate))
                (unreadable ??= new()).Add(candidate);
        }

        // GitHub #230: settings.json may hold another computer's copy (it is left there for
        // Noctis 1.6.7-1.6.9, which look nowhere else) or none at all after an older Noctis
        // saved; this computer's own copy is in its slot.
        if (result.Length == 0)
            result = ComputerStore.ReadSecret(slot, field, Protector);

        if (unreadable != null)
        {
            (settings.OtherComputerSecrets ??= new(StringComparer.Ordinal))[field] =
                unreadable.Take(MaxOtherComputerSecrets).ToList();
            DebugLog.Write("Persistence",
                $"{field}: {unreadable.Count} saved cop{(unreadable.Count == 1 ? "y" : "ies")} from another computer or Windows user " +
                "cannot be decrypted here; kept untouched for that computer" +
                (result.Length == 0 ? ", so this one reads signed out." : "."));
        }
        return result;
    }

    /// <summary>
    /// Protects <paramref name="propertyName"/> in the serialized tree. GitHub #197: with no value
    /// on this computer (never signed in here) the first copy kept for another computer goes back
    /// into the field unchanged, instead of the empty value that signed that computer out; the
    /// rest of the kept copies go to <paramref name="others"/> under <paramref name="field"/>.
    /// GitHub #230: the same happens when this computer IS signed in but its own copy is safe in
    /// computers.json (<paramref name="ownCopies"/>): the field is the only place Noctis 1.6.7-1.6.9
    /// look, so leaving the other computer's copy there keeps an older Noctis on that computer
    /// signed in too, instead of handing it this computer's copy it cannot decrypt.
    /// </summary>
    private void ProtectField(JsonObject obj, string propertyName, AppSettings settings, string? field, JsonObject others,
        IReadOnlyDictionary<string, string> ownCopies)
    {
        if (obj[propertyName] is not JsonValue value || !value.TryGetValue<string>(out var raw)) return;

        var kept = field != null && settings.OtherComputerSecrets is { } map && map.TryGetValue(field, out var list) && list != null
            ? list.Where(b => !string.IsNullOrEmpty(b)).Distinct(StringComparer.Ordinal).ToList()
            : new List<string>();
        string? ownCopy = null;
        var ownCopySaved = !string.IsNullOrEmpty(raw) && field != null && ownCopies.TryGetValue(field, out ownCopy);

        if (kept.Count > 0 && (string.IsNullOrEmpty(raw) || ownCopySaved))
        {
            obj[propertyName] = kept[0];
            kept.RemoveAt(0);
        }
        else if (ownCopySaved)
        {
            obj[propertyName] = ownCopy;
        }
        else
        {
            var protectedValue = Protector.Protect(raw);
            if (!ReferenceEquals(protectedValue, raw))
                obj[propertyName] = protectedValue;
        }

        if (field != null && kept.Count > 0)
            others[field] = new System.Text.Json.Nodes.JsonArray(
                kept.Take(MaxOtherComputerSecrets).Select(b => (JsonNode?)JsonValue.Create(b)).ToArray());
    }

    internal static string ProtectSecret(string value)
    {
        if (string.IsNullOrEmpty(value) || !OperatingSystem.IsWindows() ||
            value.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            return value;
        try
        {
            var bytes = System.Security.Cryptography.ProtectedData.Protect(
                System.Text.Encoding.UTF8.GetBytes(value), null,
                System.Security.Cryptography.DataProtectionScope.CurrentUser);
            return ProtectedPrefix + Convert.ToBase64String(bytes);
        }
        catch
        {
            return value;
        }
    }

    internal static string UnprotectSecret(string value)
    {
        if (string.IsNullOrEmpty(value) || !value.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
            return value;
        if (!OperatingSystem.IsWindows())
            return string.Empty;
        try
        {
            var bytes = Convert.FromBase64String(value[ProtectedPrefix.Length..]);
            var raw = System.Security.Cryptography.ProtectedData.Unprotect(
                bytes, null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            return System.Text.Encoding.UTF8.GetString(raw);
        }
        catch
        {
            return string.Empty;
        }
    }

    // ── Helpers ───────────────────────────────────────────────

    private enum LoadOutcome
    {
        /// <summary>File parsed successfully (the value may still be null JSON).</summary>
        Ok,
        /// <summary>No file on disk — first run, or the user cleared their data.</summary>
        Missing,
        /// <summary>File exists but could not be parsed. Callers must not overwrite it.</summary>
        Corrupt
    }

    private static async Task<T?> LoadJsonAsync<T>(string path) where T : class
        => (await LoadJsonWithOutcomeAsync<T>(path)).Value;

    private static async Task<(T? Value, LoadOutcome Outcome)> LoadJsonWithOutcomeAsync<T>(string path)
        where T : class
    {
        // If the main file doesn't exist but the temp does, a previous save crashed
        // mid-write. Only promote the temp if it actually parses — a temp from a crash
        // *during* serialization is by definition incomplete, and blindly renaming it
        // turned "main file missing" into "main file corrupt".
        var tempPath = path + ".tmp";
        if (!File.Exists(path) && File.Exists(tempPath))
        {
            if (await TryParseAsync<T>(tempPath) is not null)
            {
                try { File.Move(tempPath, path); }
                catch { /* fall through; we re-check File.Exists below */ }
            }
            else
            {
                try { File.Delete(tempPath); } catch { }
            }
        }

        if (!File.Exists(path)) return (null, LoadOutcome.Missing);

        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, bufferSize: 65536, useAsync: true);
            return (await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions), LoadOutcome.Ok);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine(
                $"[PersistenceService] Failed to load {Path.GetFileName(path)}: {ex.Message}");
            DebugLog.Write("Persistence", $"Failed to load {Path.GetFileName(path)}: {ex.Message}");
            return (null, LoadOutcome.Corrupt);
        }
    }

    /// <summary>Parses a file without side effects. Returns null when it can't be read.</summary>
    private static async Task<T?> TryParseAsync<T>(string path) where T : class
    {
        try
        {
            await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, bufferSize: 65536, useAsync: true);
            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Renames an unparseable file aside so the next save can't destroy it. Returns the new
    /// path, or null when the rename itself failed.
    /// </summary>
    private static string? QuarantineCorruptFile(string path)
    {
        try
        {
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var target = $"{path}.corrupt-{stamp}";
            File.Move(path, target, overwrite: true);
            return target;
        }
        catch (Exception ex)
        {
            DebugLog.Write("Persistence", $"Could not quarantine {Path.GetFileName(path)}: {ex.Message}");
            return null;
        }
    }

    // One writer per target file: two overlapping saves share the fixed ".tmp"
    // name (opened FileShare.None), so the loser threw a sharing violation —
    // unobserved on fire-and-forget paths — or the temp was renamed mid-write.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _writeGates =
        new(StringComparer.OrdinalIgnoreCase);

    // Serializing large payloads (library.json) is CPU-heavy, and awaits inside
    // SaveJsonSerializedAsync would otherwise resume on the calling (UI) thread —
    // fire-and-forget saves from the play path measurably stalled rendering.
    // Task.Run keeps the serialize-and-fsync on the thread pool.
    //
    // The gate is entered HERE, on the calling thread, before that hop: SemaphoreSlim
    // serves async waiters first-in first-out, so saves to one file land in the order
    // they were issued. Entering it inside the Task.Run let two back-to-back saves race
    // for the gate, and the older snapshot could be written last (a stale queue.json
    // over the newer one). ConfigureAwait(false) keeps the continuation off the UI thread.
    private static async Task SaveJsonAsync<T>(string path, T data, JsonSerializerOptions? options = null)
    {
        var gate = _writeGates.GetOrAdd(path, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await Task.Run(() => SaveJsonSerializedAsync(path, data, options ?? JsonOptions)).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static async Task SaveJsonSerializedAsync<T>(string path, T data, JsonSerializerOptions options)
    {
        // Write to temp file first, then rename — prevents data loss on crash
        var tempPath = path + ".tmp";
        try
        {
            await using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write,
                FileShare.None, bufferSize: 65536, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, data, options);

                // Force the data pages out before the rename. Without this the rename's
                // metadata can reach disk first, so a power loss leaves the destination
                // present but truncated — which reads back as a corrupt library.
                await stream.FlushAsync();
                stream.Flush(flushToDisk: true);
            }

            // Owner-only before the file is visible at its final name (Unix; no-op on Windows).
            TryRestrictToOwner(tempPath, isDirectory: false);

            // Atomic rename (on NTFS this is atomic for same-volume moves)
            await ReplaceAsync(tempPath, path);
        }
        catch (Exception ex)
        {
            // Clean up temp file on failure
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }

            // Propagate the error so callers know the save failed.
            // Previously this was silently swallowed, causing data loss
            // (library, playlists, settings) without any notification.
            System.Diagnostics.Debug.WriteLine($"[PersistenceService] Failed to save {Path.GetFileName(path)}: {ex.Message}");
            throw;
        }
    }

    // Waits between rename attempts once the first one was refused (see ReplaceAsync).
    private static readonly int[] ReplaceRetryDelaysMs = [10, 25, 50, 100, 200, 400];

    /// <summary>
    /// Renames the written temp file over <paramref name="path"/>. Windows refuses to replace
    /// a file while any handle on it is open, and every load holds one while it reads: a save
    /// landing on such a moment threw "Access to the path is denied" and was lost (Settings
    /// saving settings.json while a library pass or another page was reading it). A read lasts
    /// milliseconds, so a refused rename is retried briefly before the save gives up.
    /// </summary>
    private static async Task ReplaceAsync(string tempPath, string path)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                File.Move(tempPath, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (IsFileInUse(ex) && attempt < ReplaceRetryDelaysMs.Length)
            {
                await Task.Delay(ReplaceRetryDelaysMs[attempt]);
            }
        }
    }

    /// <summary>What a rename over a file something has open throws: access denied, or a
    /// sharing violation. A missing file or folder is not worth a retry.</summary>
    private static bool IsFileInUse(Exception ex) =>
        ex is UnauthorizedAccessException ||
        (ex is IOException && ex is not FileNotFoundException && ex is not DirectoryNotFoundException);
}
