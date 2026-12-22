using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Noctis.Helpers;

namespace Noctis.Services;

/// <summary>
/// GitHub #323 (Arshen0): "an auto backup option which backs up our settings, preferences,
/// playlists etc., with the option to select a folder". A backup is ONE zip,
/// <c>Noctis-Backup-yyyy-MM-dd-HHmm.zip</c>, holding the data files nothing can rebuild
/// (<see cref="DataFiles"/>, <see cref="DataFolders"/>, <see cref="ArtistPick"/>) and a manifest (<see cref="ManifestName"/>).
/// No music, no caches (covers, lyric lookups, artist pages), no logs, no downloads (speech
/// models, tools, plugins), nothing that belongs to this computer's servers (phone pairing).
///
/// Written safely while the app runs: every data file is written beside itself and renamed
/// into place (<see cref="PersistenceService"/>, <see cref="AtomicFileWriter"/>), so a file
/// opened at its final name is a whole one; it is read sharing read, write and delete, so a
/// save renaming over it is never refused. library.db (SQLite, WAL) is copied with SQLite's own
/// backup, never as bytes. The zip is built under a hidden temporary name in the backup folder
/// and renamed at the end: a failure anywhere leaves no half file.
///
/// Sign-ins go in as they are on disk: protected (DPAPI on Windows, the OS key store on macOS
/// and Linux) or, where the OS gives no store, plain in an owner-only folder; the zip is then
/// owner-only too. Nothing is decrypted into it.
///
/// Restore never writes under the running app (it holds its data in memory and saves it on
/// change and at exit). <see cref="StageRestore"/> unpacks the backup into
/// <see cref="RestoreFolderName"/> in the data folder; the next launch, before anything reads
/// the data, swaps it in (<see cref="ApplyPendingRestore"/>): the replaced data is moved aside,
/// the backup's moved in, and only then is the aside copy deleted. A crash anywhere in the swap
/// is finished by the next launch; a failure puts the old data back.
/// </summary>
public static class DataBackup
{
    /// <summary>The manifest's "format" value: a zip without it is not a Noctis backup.</summary>
    public const string FormatName = "noctis-backup";
    public const int FormatVersion = 1;
    public const string ManifestName = "noctis-backup.json";

    public const string BackupPrefix = "Noctis-Backup-";
    public const string BeforeRestorePrefix = "Noctis-Before-Restore-";
    private const string StampFormat = "yyyy-MM-dd-HHmm";
    public const string DefaultFolderName = "Noctis Backups";

    /// <summary>Automatic backups kept in the folder; older automatic ones are deleted.</summary>
    public const int KeepAutomatic = 10;

    /// <summary>In the data folder: a restore waiting for the next launch.</summary>
    public const string RestoreFolderName = ".noctis-restore";
    private const string StagedFolder = "new";
    private const string AsideFolder = "old";
    private const string ReadyFile = "ready.json";
    private const string DoneFile = "done";

    // Limits on a zip to restore: far above a real library, far below a zip bomb.
    internal const int MaxEntries = 500_000;
    internal const long MaxEntryBytes = 8L * 1024 * 1024 * 1024;
    internal const long MaxTotalBytes = 32L * 1024 * 1024 * 1024;
    private const long MaxManifestBytes = 16L * 1024 * 1024;

    /// <summary>
    /// The data folder's files that go into a backup: what the user made or chose, and what no
    /// rescan or lookup gives back.
    /// </summary>
    internal static readonly string[] DataFiles =
    {
        // Settings, and each computer's own part (window places, output device, sign-ins: GitHub #230).
        "settings.json", "computers.json",
        // The library: songs with their ids (playlists and pins name them), ratings, favourites,
        // play counts, lyric offsets, snoozes, badges (library.db's user-state journal), BPM / key.
        "library.json", "library.db",
        "playlists.json", "playlist_folders.json", "playlist_folder_order.json",
        "queue.json", "queue-position.json",
        // Listening history: Statistics, Wrap, Home; removed plays and device names; play count imports.
        "play_history.json", "play_history.recent.json", "play_history.sync.json", "play_count_import.json",
        "wrap_archive.json", "wrap_archive.days.json",
        "favorite_artists.json", "wishlist.json",
        // Choices made by hand: each song's music video, albums and artists not to fetch for.
        "music_video_choices.json", "animated_artwork_no_autofetch.json", "artist_video_no_autofetch.json",
        // The artists whose page shows the picture, not the video (the page's own switch).
        "artist_video_picture.json",
        // Which files next to the music Noctis wrote (so they can still be cleaned up).
        "app_written_sidecars.json",
        // Tidal's sign-in, protected as on disk (the other services' are in settings.json).
        "tidal-auth.json",
    };

    /// <summary>Files below a cache folder that hold the user's own edits.</summary>
    internal static readonly string[] NestedFiles =
    {
        // Album descriptions: the user's own overrides live in this cache file.
        "cache/lastfm_album_descriptions.json",
    };

    /// <summary>Folders that go in whole.</summary>
    internal static readonly string[] DataFolders =
    {
        "playlist_covers",       // the user's playlist pictures
        "profile",               // the avatar
        "lyrics_background",     // pictures / videos picked for the lyrics page
        "lyrics_store",          // each song's lyrics as saved in Noctis (found, edited)
        "lyrics_studio_drafts",  // Lyrics Studio work in progress
        LibraryService.LinkedReleaseCoverFolder, // kept releases' covers: no file can give them back
        "plugin-data",           // what plugins saved (their settings are in settings.json)
    };

    /// <summary>
    /// What the user chose for one artist, kept by artist id among the photos and facts the app
    /// fetched itself: their own photo (.custom and the .jpg), "no photo" (.removed), a Deezer
    /// account (.deezer and its .jpg), and Search Artist Info's pick (.mbid). No lookup gives these
    /// back, so they go in one by one; the fetched files around them stay out.
    /// </summary>
    private static readonly Regex ArtistPick = new(
        @"^(?:(?<key>artwork/artists/[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})\.(?:custom|removed|deezer|jpg)"
        + @"|(?<key>artist_info/[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})\.mbid)\z",
        RegexOptions.CultureInvariant);

    /// <summary>The files that say what an artist shows. A restored pick replaces them all: a fetched
    /// photo's marks (.src, .apple) or the facts of another artist beside it would undo the pick.</summary>
    private static readonly string[] ArtistPhotoFiles = { ".jpg", ".custom", ".removed", ".deezer", ".src", ".apple" };
    private static readonly string[] ArtistInfoFiles = { ".mbid", ".json" };

    /// <summary>The <see cref="ArtistPick"/> files in <paramref name="dataDirectory"/>, as backup entries.</summary>
    private static IEnumerable<string> ArtistPicksIn(string dataDirectory)
    {
        foreach (var dir in new[] { "artist_info", "artwork/artists" })
        {
            var root = Path.Combine(dataDirectory, ToLocal(dir));
            if (!Directory.Exists(root)) continue;
            foreach (var file in Directory.EnumerateFiles(root))
            {
                var rel = dir + "/" + Path.GetFileName(file);
                if (!ArtistPick.IsMatch(rel)) continue;
                // A photo only with the mark that says the user chose it.
                if (rel.EndsWith(".jpg", StringComparison.Ordinal)
                    && !File.Exists(Path.ChangeExtension(file, ".custom")) && !File.Exists(Path.ChangeExtension(file, ".deezer")))
                    continue;
                yield return rel;
            }
        }
    }

    /// <summary>Put aside with library.db when a restore replaces it: a stale WAL beside
    /// another database would damage it. Never in a backup (the snapshot is whole).</summary>
    private static readonly string[] ReplacedWithLibraryDb = { "library.db-wal", "library.db-shm" };

    private static readonly Regex BackupName = new(@"^Noctis-Backup-(\d{4}-\d{2}-\d{2}-\d{4})\.zip$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly JsonSerializerOptions s_json = new() { WriteIndented = true };

    /// <summary>Documents/Noctis Backups (the platform's documents folder; the home folder without one).</summary>
    public static string DefaultFolder()
    {
        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        // Some Linux setups answer the home folder itself for "documents": use ~/Documents when it is there.
        if (string.IsNullOrEmpty(docs) || (home.Length > 0 && DataLocation.SamePath(docs, home)))
        {
            var documents = Path.Combine(home, "Documents");
            docs = Directory.Exists(documents) ? documents : home;
        }
        return Path.Combine(docs, DefaultFolderName);
    }

    /// <summary>True when <paramref name="folder"/> is the data folder or inside it (refused:
    /// a restore would move the backups away with the data they replace).</summary>
    public static bool IsInsideDataFolder(string folder, string dataDirectory) =>
        DataLocation.SamePath(folder, dataDirectory) || DataLocation.IsInside(folder, dataDirectory);

    // ── Back up ───────────────────────────────────────────────

    /// <summary>The backup's file name for <paramref name="nowLocal"/>.</summary>
    public static string FileNameFor(string prefix, DateTime nowLocal) =>
        prefix + nowLocal.ToString(StampFormat, CultureInfo.InvariantCulture) + ".zip";

    /// <summary>
    /// Writes a backup of <paramref name="dataDirectory"/> into <paramref name="folder"/> (made when
    /// missing) and returns its path. Throws when it could not be written; nothing is left then.
    /// </summary>
    public static string Create(string dataDirectory, string folder, string prefix, bool automatic,
        string? appVersion, string? computerId, DateTime nowLocal, CancellationToken ct = default)
    {
        if (IsInsideDataFolder(folder, dataDirectory))
            throw new IOException("The backup folder is inside the Noctis data folder.");
        Directory.CreateDirectory(folder);
        // A backup cut off by the app's exit left its hidden temporary file: never a backup.
        foreach (var stale in Directory.EnumerateFiles(folder, ".Noctis-*.tmp"))
        {
            try { if (File.GetLastWriteTimeUtc(stale) < DateTime.UtcNow.AddHours(-1)) File.Delete(stale); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        var name = FileNameFor(prefix, nowLocal);
        var path = Path.Combine(folder, name);
        var temp = Path.Combine(folder, $".{name}.{Guid.NewGuid():N}.tmp");
        var files = new JsonArray();
        try
        {
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
                {
                    foreach (var rel in DataFiles.Concat(NestedFiles))
                    {
                        ct.ThrowIfCancellationRequested();
                        var source = Path.Combine(dataDirectory, ToLocal(rel));
                        if (!File.Exists(source)) continue;
                        var bytes = rel == "library.db" ? AddSqlite(zip, rel, source) : AddFile(zip, rel, source);
                        files.Add(new JsonObject { ["path"] = rel, ["bytes"] = bytes });
                    }
                    foreach (var dir in DataFolders)
                    {
                        var root = Path.Combine(dataDirectory, dir);
                        if (!Directory.Exists(root)) continue;
                        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                        {
                            ct.ThrowIfCancellationRequested();
                            var fileName = Path.GetFileName(file);
                            // Another writer's temporary file: the finished one is beside it.
                            if (fileName.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                            var rel = dir + "/" + Path.GetRelativePath(root, file).Replace('\\', '/');
                            if (!IsAllowedEntry(rel)) continue;
                            try
                            {
                                var bytes = AddFile(zip, rel, file);
                                files.Add(new JsonObject { ["path"] = rel, ["bytes"] = bytes });
                            }
                            catch (FileNotFoundException) { /* deleted while listed */ }
                            catch (DirectoryNotFoundException) { }
                        }
                    }
                    foreach (var rel in ArtistPicksIn(dataDirectory))
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            var bytes = AddFile(zip, rel, Path.Combine(dataDirectory, ToLocal(rel)));
                            files.Add(new JsonObject { ["path"] = rel, ["bytes"] = bytes });
                        }
                        catch (FileNotFoundException) { /* picked anew while listed */ }
                    }
                    var manifest = new JsonObject
                    {
                        ["format"] = FormatName,
                        ["formatVersion"] = FormatVersion,
                        ["appVersion"] = appVersion ?? "",
                        ["createdUtc"] = nowLocal.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                        ["automatic"] = automatic,
                        ["computer"] = computerId ?? "",
                        ["files"] = files,
                    };
                    var entry = zip.CreateEntry(ManifestName, CompressionLevel.Optimal);
                    using var stream = entry.Open();
                    JsonSerializer.Serialize(stream, manifest, s_json);
                }
                output.Flush(flushToDisk: true);
            }
            // Sign-ins kept plain on disk (no OS key store) stay owner-only, as the data folder is.
            PersistenceService.TryRestrictToOwner(temp, isDirectory: false);
            File.Move(temp, path, overwrite: true);
            return path;
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
        }
    }

    // Waits between attempts at a file something holds without sharing (a scanner, a sync tool).
    private static readonly int[] LockedRetryDelaysMs = [100, 250, 500, 1000, 2000];

    // A few data files are written over in place (tidal-auth.json, the album descriptions):
    // a JSON file read part-way through such a write does not parse, and is read again.
    private const long JsonCheckMaxBytes = 64L * 1024 * 1024;
    private static readonly int[] TornRetryDelaysMs = [100, 250, 500, 1000];

    private static long AddFile(ZipArchive zip, string rel, string source)
    {
        if (rel.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && new FileInfo(source).Length <= JsonCheckMaxBytes)
        {
            var bytes = ReadWholeJson(source);
            var json = zip.CreateEntry(rel, CompressionLevel.Optimal);
            json.LastWriteTime = SafeZipTime(File.GetLastWriteTime(source));
            using var jsonOut = json.Open();
            jsonOut.Write(bytes);
            return bytes.Length;
        }
        using var input = OpenShared(source);
        var entry = zip.CreateEntry(rel, CompressionLevel.Optimal);
        entry.LastWriteTime = SafeZipTime(File.GetLastWriteTime(source));
        using var output = entry.Open();
        input.CopyTo(output);
        return input.Length;
    }

    private static byte[] ReadWholeJson(string source)
    {
        for (var attempt = 0; ; attempt++)
        {
            byte[] bytes;
            using (var input = OpenShared(source))
            using (var copy = new MemoryStream())
            {
                input.CopyTo(copy);
                bytes = copy.ToArray();
            }
            if (bytes.Length == 0 || attempt >= TornRetryDelaysMs.Length) return bytes;
            try
            {
                using var _ = JsonDocument.Parse(bytes);
                return bytes;
            }
            catch (JsonException)
            {
                Thread.Sleep(TornRetryDelaysMs[attempt]);
            }
        }
    }

    /// <summary>Opens a data file for reading, sharing everything (a save renaming over it is
    /// never refused); a file something holds without sharing is tried again a few times.
    /// Only the open is retried: nothing has gone into the zip yet.</summary>
    internal static FileStream OpenShared(string source)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            }
            catch (IOException ex) when (ex is not FileNotFoundException and not DirectoryNotFoundException
                                         && attempt < LockedRetryDelaysMs.Length)
            {
                Thread.Sleep(LockedRetryDelaysMs[attempt]);
            }
        }
    }

    // Zip times start in 1980; a file stamped earlier (or broken) would throw.
    private static DateTimeOffset SafeZipTime(DateTime t) =>
        t.Year is < 1980 or > 2107 ? new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero) : t;

    /// <summary>library.db through SQLite's online backup: a consistent copy even while the app
    /// writes (WAL), never torn pages.</summary>
    private static long AddSqlite(ZipArchive zip, string rel, string source)
    {
        var snapshot = Path.Combine(Path.GetTempPath(), $"noctis-backup-{Guid.NewGuid():N}.db");
        try
        {
            using (var from = new SqliteConnection(new SqliteConnectionStringBuilder
                       { DataSource = source, Mode = SqliteOpenMode.ReadWrite, Pooling = false }.ToString()))
            using (var to = new SqliteConnection(new SqliteConnectionStringBuilder
                       { DataSource = snapshot, Pooling = false }.ToString()))
            {
                from.Open();
                to.Open();
                from.BackupDatabase(to);
                // One file, no WAL beside it: the copy is whole on its own.
                using var cmd = to.CreateCommand();
                cmd.CommandText = "PRAGMA journal_mode=DELETE;";
                cmd.ExecuteNonQuery();
            }
            return AddFile(zip, rel, snapshot);
        }
        finally
        {
            try { if (File.Exists(snapshot)) File.Delete(snapshot); } catch { }
        }
    }

    // ── The folder ────────────────────────────────────────────

    /// <summary>A backup's manifest, read back.</summary>
    public sealed record Manifest(int FormatVersion, string AppVersion, DateTime CreatedUtc, bool Automatic, string Computer);

    /// <summary>The manifest of <paramref name="zipPath"/>; null when it is not a Noctis backup
    /// (another file, damaged, or no manifest).</summary>
    public static Manifest? ReadManifest(string zipPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            return ReadManifest(zip);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                   or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }

    private static Manifest? ReadManifest(ZipArchive zip)
    {
        var entry = zip.GetEntry(ManifestName);
        if (entry is null || entry.Length <= 0 || entry.Length > MaxManifestBytes) return null;
        try
        {
            using var stream = entry.Open();
            if (JsonNode.Parse(stream) is not JsonObject root
                || root["format"] is not JsonValue format || !format.TryGetValue<string>(out var name)
                || !string.Equals(name, FormatName, StringComparison.Ordinal)
                || root["formatVersion"] is not JsonValue v || !v.TryGetValue<int>(out var version))
                return null;
            var created = root["createdUtc"] is JsonValue c && c.TryGetValue<string>(out var cs)
                && DateTime.TryParse(cs, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
                ? parsed : DateTime.MinValue;
            var app = root["appVersion"] is JsonValue a && a.TryGetValue<string>(out var av) ? av : "";
            var auto = root["automatic"] is JsonValue au && au.TryGetValue<bool>(out var ab) && ab;
            var computer = root["computer"] is JsonValue cp && cp.TryGetValue<string>(out var cps) ? cps : "";
            return new Manifest(version, app, created, auto, computer);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or IOException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    /// <summary>The Noctis backups (by name and manifest) in <paramref name="folder"/>, newest first.</summary>
    public static IReadOnlyList<(string Path, Manifest Manifest)> List(string folder)
    {
        var found = new List<(string, Manifest)>();
        if (!Directory.Exists(folder)) return found;
        foreach (var file in Directory.EnumerateFiles(folder, BackupPrefix + "*.zip"))
        {
            if (!BackupName.IsMatch(Path.GetFileName(file))) continue;
            if (ReadManifest(file) is { } m) found.Add((file, m));
        }
        return found.OrderByDescending(f => f.Item2.CreatedUtc).ThenByDescending(f => f.Item1, StringComparer.Ordinal).ToList();
    }

    /// <summary>When the newest backup in <paramref name="folder"/> was made; null when there is none.</summary>
    public static DateTime? NewestUtc(string folder) =>
        List(folder) is { Count: > 0 } list ? list[0].Manifest.CreatedUtc : null;

    /// <summary>"Day", "Week" or "Month"; anything else reads as the default, Week.</summary>
    public static string NormalizeInterval(string? interval) =>
        interval is "Day" or "Month" ? interval : "Week";

    /// <summary>True when an automatic backup is due: none yet, or the newest is at least one
    /// <paramref name="interval"/> old (or stamped in the future: the clock was moved back).</summary>
    public static bool IsDue(DateTime? newestUtc, string? interval, DateTime nowUtc)
    {
        if (newestUtc is not { } newest) return true;
        if (newest > nowUtc.AddDays(1)) return true;
        var next = NormalizeInterval(interval) switch
        {
            "Day" => newest.AddDays(1),
            "Month" => newest.AddMonths(1),
            _ => newest.AddDays(7),
        };
        return nowUtc >= next;
    }

    /// <summary>
    /// Deletes the automatic backups past the <paramref name="keep"/> newest. Only files named as
    /// a backup AND carrying an automatic backup's manifest: never a hand-made backup, a
    /// before-restore one, or anything else in the folder. Returns the deleted paths.
    /// </summary>
    public static IReadOnlyList<string> PruneAutomatic(string folder, int keep = KeepAutomatic)
    {
        var deleted = new List<string>();
        foreach (var (path, _) in List(folder).Where(b => b.Manifest.Automatic).Skip(keep))
        {
            try
            {
                File.Delete(path);
                deleted.Add(path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DebugLog.Write("Backup", $"could not delete old backup {Path.GetFileName(path)}: {ex.Message}");
            }
        }
        return deleted;
    }

    // ── Restore ───────────────────────────────────────────────

    public enum CheckOutcome
    {
        Ok,
        /// <summary>Not a Noctis backup, damaged, too big, or holding a path it must not.</summary>
        NotBackup,
        /// <summary>Made by a newer Noctis: its files may not load here.</summary>
        Newer,
    }

    /// <summary>Whether <paramref name="zipPath"/> is a backup this Noctis can restore.</summary>
    public static (CheckOutcome Outcome, Manifest? Manifest) Check(string zipPath, string? runningVersion)
    {
        try
        {
            using var zip = ZipFile.OpenRead(zipPath);
            return Check(zip, runningVersion);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                                   or NotSupportedException or ArgumentException)
        {
            return (CheckOutcome.NotBackup, null);
        }
    }

    private static (CheckOutcome, Manifest?) Check(ZipArchive zip, string? runningVersion)
    {
        if (zip.Entries.Count > MaxEntries) return (CheckOutcome.NotBackup, null);
        if (ReadManifest(zip) is not { } manifest) return (CheckOutcome.NotBackup, null);
        if (manifest.FormatVersion > FormatVersion
            || (!string.IsNullOrEmpty(runningVersion) && PersistenceService.IsNewerVersion(manifest.AppVersion, runningVersion)))
            return (CheckOutcome.Newer, manifest);
        if (manifest.FormatVersion < 1) return (CheckOutcome.NotBackup, null);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var entry in zip.Entries)
        {
            if (entry.FullName == ManifestName) continue;
            if (!IsAllowedEntry(entry.FullName) || !seen.Add(entry.FullName)
                || entry.Length < 0 || entry.Length > MaxEntryBytes)
                return (CheckOutcome.NotBackup, null);
            total += entry.Length;
            if (total > MaxTotalBytes) return (CheckOutcome.NotBackup, null);
        }
        return (CheckOutcome.Ok, manifest);
    }

    /// <summary>
    /// An entry a backup may hold: one of <see cref="DataFiles"/> / <see cref="NestedFiles"/>, a
    /// file below one of <see cref="DataFolders"/>, or an <see cref="ArtistPick"/>. Plain relative names only: no rooted path,
    /// no "." or "..", no backslash or drive, so nothing can land outside the data folder.
    /// </summary>
    internal static bool IsAllowedEntry(string name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 1024 || name.Contains('\\') || name.Contains(':')
            || name.Contains('\0') || name.StartsWith('/') || name.EndsWith('/'))
            return false;
        var parts = name.Split('/');
        if (parts.Any(p => p.Length == 0 || p == "." || p == ".." || p.Trim().Length == 0)) return false;
        if (parts.Length == 1) return DataFiles.Contains(name, StringComparer.Ordinal);
        if (NestedFiles.Contains(name, StringComparer.Ordinal) || ArtistPick.IsMatch(name)) return true;
        return DataFolders.Contains(parts[0], StringComparer.Ordinal);
    }

    /// <summary>The top-level data entries a restore manages: every one is replaced by the
    /// backup's, or put aside when the backup has none. Of the artists' files only those of the
    /// artists the backup holds a pick for; every other artist keeps what they show now.</summary>
    private static IEnumerable<string> ManagedPaths(IEnumerable<string> inBackup) =>
        DataFiles.Concat(NestedFiles).Concat(DataFolders).Concat(ReplacedWithLibraryDb)
            .Concat(inBackup.Select(rel => ArtistPick.Match(rel)).Where(m => m.Success)
                .Select(m => m.Groups["key"].Value).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)
                .SelectMany(key => (key.StartsWith("artist_info/", StringComparison.Ordinal) ? ArtistInfoFiles : ArtistPhotoFiles)
                    .Select(ext => key + ext)));

    /// <summary>
    /// Unpacks <paramref name="zipPath"/> into the data folder's <see cref="RestoreFolderName"/>,
    /// for <see cref="ApplyPendingRestore"/> at the next launch. This computer's own slot in
    /// computers.json (its sign-ins, window places, output device) stays as it is now: the
    /// backup's copy for this computer is used only when it has none. Throws when the zip is not
    /// a backup this Noctis can restore, or on any IO failure (the staging is removed then).
    /// </summary>
    public static Manifest StageRestore(string zipPath, string dataDirectory, string? runningVersion, string? computerId)
    {
        var root = Path.Combine(dataDirectory, RestoreFolderName);
        if (Directory.Exists(Path.Combine(root, AsideFolder)) || File.Exists(Path.Combine(root, DoneFile)))
            throw new IOException("An earlier restore has not finished. Restart Noctis first.");
        DeleteDirectory(root);
        var staged = Path.Combine(root, StagedFolder);
        try
        {
            Manifest manifest;
            var present = new List<string>();
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                var (outcome, m) = Check(zip, runningVersion);
                if (outcome != CheckOutcome.Ok || m is null)
                    throw new InvalidDataException(outcome == CheckOutcome.Newer ? "newer" : "not a backup");
                manifest = m;
                Directory.CreateDirectory(staged);
                var stagedFull = Path.GetFullPath(staged) + Path.DirectorySeparatorChar;
                foreach (var entry in zip.Entries)
                {
                    if (entry.FullName == ManifestName) continue;
                    var target = Path.GetFullPath(Path.Combine(staged, ToLocal(entry.FullName)));
                    if (!target.StartsWith(stagedFull, StringComparison.Ordinal))
                        throw new InvalidDataException("not a backup");
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    using (var input = entry.Open())
                    using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
                        CopyAtMost(input, output, entry.Length);
                    var top = TopLevelManaged(entry.FullName);
                    if (!present.Contains(top)) present.Add(top);
                }
            }

            MergeThisComputer(dataDirectory, staged, computerId, present);

            var ready = new JsonObject
            {
                ["createdUtc"] = manifest.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
                ["paths"] = new JsonArray(present.Select(p => (JsonNode)JsonValue.Create(p)!).ToArray()),
            };
            AtomicFileWriter.WriteAllBytes(Path.Combine(root, ReadyFile), JsonSerializer.SerializeToUtf8Bytes(ready, s_json));
            return manifest;
        }
        catch
        {
            DeleteDirectory(root);
            throw;
        }
    }

    /// <summary>True when a restore waits for the next launch.</summary>
    public static bool IsRestorePending(string dataDirectory) =>
        File.Exists(Path.Combine(dataDirectory, RestoreFolderName, ReadyFile));

    /// <summary>Drops a staged restore that has not started (the user changed their mind).</summary>
    public static void CancelPendingRestore(string dataDirectory)
    {
        var root = Path.Combine(dataDirectory, RestoreFolderName);
        if (Directory.Exists(Path.Combine(root, AsideFolder)) || File.Exists(Path.Combine(root, DoneFile))) return;
        DeleteDirectory(root);
    }

    // The managed name an entry falls under: the file itself, or its folder.
    private static string TopLevelManaged(string entryName) =>
        NestedFiles.Contains(entryName, StringComparer.Ordinal) || ArtistPick.IsMatch(entryName) || !entryName.Contains('/')
            ? entryName
            : entryName[..entryName.IndexOf('/')];

    private static void CopyAtMost(Stream input, Stream output, long declared)
    {
        var buffer = new byte[1 << 16];
        long copied = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            copied += read;
            // The size the zip declares is what was checked: more is not this backup.
            if (copied > declared) throw new InvalidDataException("not a backup");
            output.Write(buffer, 0, read);
        }
    }

    private static void MergeThisComputer(string dataDirectory, string staged, string? computerId, List<string> present)
    {
        if (string.IsNullOrEmpty(computerId)) return;
        var current = ReadJsonObject(Path.Combine(dataDirectory, ComputerStore.FileName));
        if (current?["computers"]?[computerId] is not JsonObject slot) return;
        var stagedPath = Path.Combine(staged, ComputerStore.FileName);
        var merged = ReadJsonObject(stagedPath) ?? new JsonObject();
        if (merged["computers"] is not JsonObject computers)
            merged["computers"] = computers = new JsonObject();
        computers[computerId] = slot.DeepClone();
        File.WriteAllText(stagedPath, merged.ToJsonString(s_json));
        if (!present.Contains(ComputerStore.FileName)) present.Add(ComputerStore.FileName);
    }

    private static JsonObject? ReadJsonObject(string path)
    {
        try { return File.Exists(path) ? JsonNode.Parse(File.ReadAllText(path)) as JsonObject : null; }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>What the launch did with a staged restore.</summary>
    public sealed record ApplyResult(bool Restored, DateTime BackupCreatedUtc, string? Error);

    /// <summary>This launch's <see cref="ApplyPendingRestore"/> outcome (Program sets it; Settings shows it).</summary>
    public static ApplyResult? LastApply { get; set; }

    /// <summary>Test seam: runs before each step of the swap. An IOException there is a failure
    /// (rolled back); <see cref="SimulatedCrash"/> stops the swap where it is, as a killed process would.</summary>
    internal static Action<string>? BeforeSwapStep { get; set; }

    /// <summary>Thrown by tests through <see cref="BeforeSwapStep"/>: the process "dies" there.</summary>
    internal sealed class SimulatedCrash : Exception;

    /// <summary>
    /// At launch, before anything reads the data folder: swaps a staged restore in. Each managed
    /// entry is moved aside, then the backup's moved in; once every one is in place a "done" mark
    /// is written and the aside copies are deleted. Every step can run again: a crash (power,
    /// kill) part-way is finished by the next launch, so the app never loads a mix. A failure
    /// puts every entry moved aside back and drops the staged copy. Null when nothing was staged.
    /// </summary>
    public static ApplyResult? ApplyPendingRestore(string dataDirectory)
    {
        var root = Path.Combine(dataDirectory, RestoreFolderName);
        if (!Directory.Exists(root)) return null;
        var readyPath = Path.Combine(root, ReadyFile);
        var ready = ReadJsonObject(readyPath);
        if (ready is null)
        {
            if (File.Exists(Path.Combine(root, DoneFile)))
            {
                // Finished; only the clean-up was cut short.
                DeleteDirectory(root);
                return null;
            }
            // Unpacking never finished (the app closed or crashed while staging): nothing was swapped.
            if (!Directory.Exists(Path.Combine(root, AsideFolder))) DeleteDirectory(root);
            return null;
        }
        var created = ready["createdUtc"] is JsonValue c && c.TryGetValue<string>(out var cs)
            && DateTime.TryParse(cs, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed : DateTime.MinValue;
        var inBackup = new HashSet<string>(
            (ready["paths"] as JsonArray ?? new JsonArray()).Select(n => n?.GetValue<string>() ?? "").Where(n => n.Length > 0),
            StringComparer.Ordinal);
        var staged = Path.Combine(root, StagedFolder);
        var aside = Path.Combine(root, AsideFolder);

        if (!File.Exists(Path.Combine(root, DoneFile)))
        {
            try
            {
                foreach (var rel in ManagedPaths(inBackup))
                {
                    var live = Path.Combine(dataDirectory, ToLocal(rel));
                    var asidePath = Path.Combine(aside, ToLocal(rel));
                    var stagedPath = Path.Combine(staged, ToLocal(rel));
                    if (inBackup.Contains(rel))
                    {
                        if (!Exists(stagedPath)) continue; // already in place
                        BeforeSwapStep?.Invoke(rel);
                        PutAside(live, asidePath);
                        Move(stagedPath, live);
                    }
                    else if (Exists(live))
                    {
                        BeforeSwapStep?.Invoke(rel);
                        PutAside(live, asidePath);
                    }
                }
                File.WriteAllText(Path.Combine(root, DoneFile), "");
            }
            catch (Exception ex) when (ex is not SimulatedCrash)
            {
                DebugLog.Write("Backup", $"restore failed, putting the data back: {ex.Message}");
                try
                {
                    RollBack(dataDirectory, staged, aside, inBackup);
                    DeleteDirectory(root);
                }
                catch (Exception rollbackEx)
                {
                    // The aside copies stay; the next launch finishes the restore instead.
                    DebugLog.Write("Backup", $"restore roll-back failed: {rollbackEx.Message}");
                }
                return new ApplyResult(false, created, ex.Message);
            }
        }

        try { DeleteDirectory(root); }
        catch (Exception ex) { DebugLog.Write("Backup", $"restore clean-up: {ex.Message}"); }
        DebugLog.Write("Backup", "restored a backup from " + created.ToString("O", CultureInfo.InvariantCulture));
        return new ApplyResult(true, created, null);
    }

    // The live entry goes aside; one already aside is the original (a launch before this one
    // moved it), so what is live now came later and is dropped.
    private static void PutAside(string live, string asidePath)
    {
        if (!Exists(live)) return;
        if (Exists(asidePath)) Delete(live);
        else Move(live, asidePath);
    }

    private static void RollBack(string dataDirectory, string staged, string aside, HashSet<string> inBackup)
    {
        foreach (var rel in ManagedPaths(inBackup))
        {
            var live = Path.Combine(dataDirectory, ToLocal(rel));
            var asidePath = Path.Combine(aside, ToLocal(rel));
            // The backup's copy was moved in: it goes.
            if (inBackup.Contains(rel) && !Exists(Path.Combine(staged, ToLocal(rel))) && Exists(live))
                Delete(live);
            if (Exists(asidePath))
            {
                if (Exists(live)) Delete(live);
                Move(asidePath, live);
            }
        }
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static readonly int[] MoveRetryDelaysMs = [50, 200, 500];

    private static void Move(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                if (Directory.Exists(from)) Directory.Move(from, to);
                else File.Move(from, to);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       && ex is not FileNotFoundException and not DirectoryNotFoundException
                                       && attempt < MoveRetryDelaysMs.Length)
            {
                // A virus scanner or indexer holding the file for a moment.
                Thread.Sleep(MoveRetryDelaysMs[attempt]);
            }
        }
    }

    private static void Delete(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else if (File.Exists(path)) File.Delete(path);
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
    }

    private static string ToLocal(string rel) => rel.Replace('/', Path.DirectorySeparatorChar);
}
