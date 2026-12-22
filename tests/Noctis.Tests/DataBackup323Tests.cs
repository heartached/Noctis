using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #323 (Arshen0): "an auto backup option which backs up our settings, preferences,
/// playlists etc. ... with the option to select a folder". DataBackup writes one zip of the data
/// nothing can rebuild, and puts a backup back at the next launch: the old data or the new one,
/// never a mix, whatever happens part-way.
/// </summary>
[Collection("DataBackup")]
public class DataBackup323Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "backup323-" + Guid.NewGuid().ToString("N"));
    private string Data => Path.Combine(_root, "data");
    private string Folder => Path.Combine(_root, "backups");
    private static readonly DateTime Now = new(2026, 12, 20, 14, 5, 0, DateTimeKind.Local);

    public DataBackup323Tests()
    {
        Directory.CreateDirectory(Data);
        DataBackup.BeforeSwapStep = null;
    }

    public void Dispose()
    {
        DataBackup.BeforeSwapStep = null;
        SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, true); } catch { }
    }

    private void Put(string rel, string text)
    {
        var path = Path.Combine(Data, rel.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private string Read(string rel) => File.ReadAllText(Path.Combine(Data, rel.Replace('/', Path.DirectorySeparatorChar)));
    private bool Has(string rel) => File.Exists(Path.Combine(Data, rel.Replace('/', Path.DirectorySeparatorChar)));

    /// <summary>A library.db in WAL mode, as SqliteLibraryIndexService keeps it, with one rating.</summary>
    private void MakeLibraryDb(int rating, out SqliteConnection held)
    {
        held = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(Data, "library.db"), Pooling = false }.ToString());
        held.Open();
        using var cmd = held.CreateCommand();
        cmd.CommandText = $"PRAGMA journal_mode=WAL; CREATE TABLE IF NOT EXISTS track_user_state (id TEXT PRIMARY KEY, rating INTEGER); INSERT OR REPLACE INTO track_user_state VALUES ('t1', {rating});";
        cmd.ExecuteNonQuery();
    }

    private static int ReadRating(string dbPath)
    {
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false, Mode = SqliteOpenMode.ReadOnly }.ToString());
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT rating FROM track_user_state WHERE id='t1'";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    private void SeedData()
    {
        Put("settings.json", "{\"theme\":\"Dark\"}");
        Put("computers.json", "{\"computers\":{}}");
        Put("library.json", "[{\"id\":\"t1\"}]");
        Put("playlists.json", "[{\"name\":\"Road\"}]");
        Put("play_history.json", "[1,2,3]");
        Put("wrap_archive.json", "{}");
        Put("lyrics_store/a1.json", "{\"lrc\":\"[00:01]hi\"}");
        Put("playlist_covers/road.jpg", "JPEG");
        Put("profile/avatar.png", "PNG");
        Put("cache/lastfm_album_descriptions.json", "{\"mine\":\"edited\"}");
        // Not backed up: caches, logs, downloads, this computer's servers, temporary files.
        Put("cache/waveforms/w.bin", "wave");
        Put("artwork/a.jpg", "cover");
        Put("lyrics_cache/x.json", "{}");
        Put("animated_covers/a.mp4", "mp4");
        Put("crash.log", "log");
        Put("session.log", "log");
        Put("audit/events.jsonl", "{}");
        Put("models/ggml-tiny.bin", "model");
        Put("tools/yt-dlp.exe", "exe");
        Put("plugins/p/plugin.json", "{}");
        Put("server/users.db", "db");
        Put("sync/sync.db", "db");
        Put("indexes.json", "{}");
        Put("settings.json.bak", "{}");
        Put("settings.json.tmp", "{");
        Put("lyrics_store/a2.json.tmp", "{");
        Put("data-location.json", "{}");
    }

    private static List<string> Entries(string zip)
    {
        using var z = ZipFile.OpenRead(zip);
        return z.Entries.Select(e => e.FullName).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    [Fact]
    public void Backup_HoldsTheUsersData_AndNoCachesLogsDownloadsOrTempFiles()
    {
        SeedData();
        MakeLibraryDb(4, out var held);
        using (held)
        {
            var zip = DataBackup.Create(Data, Folder, DataBackup.BackupPrefix, automatic: true, "1.8.0", "me", Now);

            Assert.Equal(Path.Combine(Folder, "Noctis-Backup-2026-12-20-1405.zip"), zip);
            Assert.Equal(new[]
            {
                "cache/lastfm_album_descriptions.json", "computers.json", "library.db", "library.json", "lyrics_store/a1.json",
                "noctis-backup.json", "play_history.json", "playlist_covers/road.jpg", "playlists.json", "profile/avatar.png",
                "settings.json", "wrap_archive.json",
            }, Entries(zip));
            // Nothing else in the folder: no temporary file left.
            Assert.Equal(new[] { zip }, Directory.GetFiles(Folder));

            var manifest = DataBackup.ReadManifest(zip)!;
            Assert.Equal(DataBackup.FormatVersion, manifest.FormatVersion);
            Assert.Equal("1.8.0", manifest.AppVersion);
            Assert.True(manifest.Automatic);
            Assert.Equal(Now.ToUniversalTime(), manifest.CreatedUtc);
            using (var z = ZipFile.OpenRead(zip))
            using (var s = z.GetEntry(DataBackup.ManifestName)!.Open())
            {
                var files = JsonNode.Parse(s)!["files"]!.AsArray().Select(f => f!["path"]!.GetValue<string>()).ToList();
                Assert.Contains("settings.json", files);
                Assert.Contains("library.db", files);
            }

            // library.db went in through SQLite's backup while a connection held it in WAL mode:
            // a whole database, the rating included, with no WAL needed beside it.
            var outDir = Path.Combine(_root, "out");
            ZipFile.ExtractToDirectory(zip, outDir);
            Assert.Equal(4, ReadRating(Path.Combine(outDir, "library.db")));
        }
    }

    [Fact]
    public void RoundTrip_BackUp_Change_Restore_Apply_GivesTheBackupsDataBack_AndLeavesTheRestAlone()
    {
        SeedData();
        MakeLibraryDb(5, out var held);
        held.Dispose();
        var zip = DataBackup.Create(Data, Folder, DataBackup.BackupPrefix, automatic: false, "1.8.0", "me", Now);

        // The user changes things after the backup.
        Put("settings.json", "{\"theme\":\"Light\"}");
        File.Delete(Path.Combine(Data, "playlists.json"));
        Directory.Delete(Path.Combine(Data, "lyrics_store"), true);
        Put("wishlist.json", "[\"later\"]");             // not in the backup: goes
        Put("playlist_covers/new.jpg", "new");          // not in the backup's folder: goes with the folder
        MakeLibraryDb(1, out held);
        held.Dispose();
        Put("library.db-wal", "stale");                 // must never sit beside the restored db

        var manifest = DataBackup.StageRestore(zip, Data, "1.8.0", "me");
        Assert.Equal(Now.ToUniversalTime(), manifest.CreatedUtc);
        Assert.True(DataBackup.IsRestorePending(Data));
        // Staging changes nothing in use.
        Assert.Equal("{\"theme\":\"Light\"}", Read("settings.json"));

        var result = DataBackup.ApplyPendingRestore(Data)!;
        Assert.True(result.Restored);
        Assert.Equal(Now.ToUniversalTime(), result.BackupCreatedUtc);

        Assert.Equal("{\"theme\":\"Dark\"}", Read("settings.json"));
        Assert.Equal("[{\"name\":\"Road\"}]", Read("playlists.json"));
        Assert.Equal("{\"lrc\":\"[00:01]hi\"}", Read("lyrics_store/a1.json"));
        Assert.Equal("JPEG", Read("playlist_covers/road.jpg"));
        Assert.False(Has("playlist_covers/new.jpg"));
        Assert.False(Has("wishlist.json"));
        Assert.False(Has("library.db-wal"));
        Assert.Equal(5, ReadRating(Path.Combine(Data, "library.db")));
        // What a backup never holds stays as it was.
        Assert.Equal("cover", Read("artwork/a.jpg"));
        Assert.Equal("model", Read("models/ggml-tiny.bin"));
        Assert.Equal("db", Read("server/users.db"));
        Assert.False(Directory.Exists(Path.Combine(Data, DataBackup.RestoreFolderName)));
        Assert.Null(DataBackup.ApplyPendingRestore(Data));
    }

    private Dictionary<string, string> Snapshot() =>
        Directory.EnumerateFiles(Data, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(Data, f).StartsWith(DataBackup.RestoreFolderName, StringComparison.Ordinal))
            .ToDictionary(f => Path.GetRelativePath(Data, f).Replace('\\', '/'), File.ReadAllText);

    /// <summary>Old data before the backup, the backup's after it, as plain files (no library.db).</summary>
    private (Dictionary<string, string> Old, Dictionary<string, string> New) StageChangedData()
    {
        Put("settings.json", "{\"v\":\"backup\"}");
        Put("playlists.json", "[\"backup\"]");
        Put("lyrics_store/a.json", "backup");
        Put("profile/me.png", "backup");
        var zip = DataBackup.Create(Data, Folder, DataBackup.BackupPrefix, automatic: false, "1.8.0", "me", Now);
        var backup = Snapshot();

        Put("settings.json", "{\"v\":\"now\"}");
        Put("playlists.json", "[\"now\"]");
        Put("lyrics_store/a.json", "now");
        Put("lyrics_store/b.json", "now");
        Put("wishlist.json", "[\"now\"]");
        File.Delete(Path.Combine(Data, "profile", "me.png"));
        var now = Snapshot();
        DataBackup.StageRestore(zip, Data, "1.8.0", "me");
        return (now, backup);
    }

    // Artist picks (ids as the app names the files).
    private const string Photo = "11111111-aaaa-4bbb-8ccc-000000000001", Gone = "22222222-aaaa-4bbb-8ccc-000000000002",
        Deezer = "33333333-aaaa-4bbb-8ccc-000000000003", Fetched = "44444444-aaaa-4bbb-8ccc-000000000004",
        Info = "55555555-aaaa-4bbb-8ccc-000000000005", Later = "66666666-aaaa-4bbb-8ccc-000000000006";

    private void SeedArtistPicks()
    {
        Put("artist_video_picture.json", $"[\"{Photo}\"]");          // the page's Video | Picture switch
        Put($"artist_info/{Info}.mbid", "the-pinned-id");            // Search Artist Info's pick
        Put($"artist_info/{Info}.json", "facts");
        Put($"artwork/artists/{Photo}.jpg", "my photo");              // a photo the user chose
        Put($"artwork/artists/{Photo}.custom", "");
        Put($"artwork/artists/{Gone}.removed", "");                   // "no photo"
        Put($"artwork/artists/{Deezer}.jpg", "deezer photo");         // a Deezer account the user chose
        Put($"artwork/artists/{Deezer}.deezer", "27");
        Put($"artwork/artists/{Fetched}.jpg", "fetched photo");       // the app's own finds: not in a backup
        Put($"artwork/artists/{Fetched}.apple", "url");
        Put($"artwork/artists/{Fetched}.fans", "9");
    }

    /// <summary>What the user chose for an artist lives among caches, and no lookup gives it back:
    /// it goes in, the photos and facts the app fetched itself stay out.</summary>
    [Fact]
    public void Backup_HoldsTheUsersArtistPicks_NotTheFetchedPhotosOrFacts()
    {
        SeedArtistPicks();
        Put("artwork/artists/notes.custom", "");                      // not one of the app's names
        var zip = DataBackup.Create(Data, Folder, DataBackup.BackupPrefix, automatic: false, "1.8.0", "me", Now);
        Assert.Equal(new[]
        {
            $"artist_info/{Info}.mbid", "artist_video_picture.json",
            $"artwork/artists/{Photo}.custom", $"artwork/artists/{Photo}.jpg", $"artwork/artists/{Gone}.removed",
            $"artwork/artists/{Deezer}.deezer", $"artwork/artists/{Deezer}.jpg", "noctis-backup.json",
        }, Entries(zip));
        Assert.Equal(DataBackup.CheckOutcome.Ok, DataBackup.Check(zip, "1.8.0").Outcome);
    }

    /// <summary>Every pick comes back as it was, with nothing left of what replaced it (a fetched photo's
    /// source mark, another artist's facts); a pick made later for another artist and the fetched photos stay.</summary>
    [Fact]
    public void Restore_BringsTheArtistPicksBack_AndLeavesOtherArtistsAlone()
    {
        SeedArtistPicks();
        var zip = DataBackup.Create(Data, Folder, DataBackup.BackupPrefix, automatic: false, "1.8.0", "me", Now);

        File.Delete(Path.Combine(Data, "artwork", "artists", $"{Photo}.custom"));
        Put($"artwork/artists/{Photo}.jpg", "fetched since");
        Put($"artwork/artists/{Photo}.apple", "url");
        Put($"artwork/artists/{Photo}.src", "url");
        File.Delete(Path.Combine(Data, "artwork", "artists", $"{Gone}.removed"));
        Put($"artwork/artists/{Gone}.jpg", "fetched since");
        File.Delete(Path.Combine(Data, "artist_info", $"{Info}.mbid"));
        Put($"artist_info/{Info}.json", "facts of a namesake");
        File.Delete(Path.Combine(Data, "artist_video_picture.json"));
        Put($"artwork/artists/{Later}.jpg", "picked since");
        Put($"artwork/artists/{Later}.custom", "");

        DataBackup.StageRestore(zip, Data, "1.8.0", "me");
        Assert.True(DataBackup.ApplyPendingRestore(Data)!.Restored);

        Assert.Equal("my photo", Read($"artwork/artists/{Photo}.jpg"));
        Assert.True(Has($"artwork/artists/{Photo}.custom"));
        Assert.False(Has($"artwork/artists/{Photo}.apple"));
        Assert.False(Has($"artwork/artists/{Photo}.src"));
        Assert.True(Has($"artwork/artists/{Gone}.removed"));
        Assert.False(Has($"artwork/artists/{Gone}.jpg"));
        Assert.Equal("27", Read($"artwork/artists/{Deezer}.deezer"));
        Assert.Equal("the-pinned-id", Read($"artist_info/{Info}.mbid"));
        Assert.False(Has($"artist_info/{Info}.json"));                // asked for again, for the pinned artist
        Assert.Equal($"[\"{Photo}\"]", Read("artist_video_picture.json"));
        Assert.Equal("fetched photo", Read($"artwork/artists/{Fetched}.jpg"));
        Assert.Equal("picked since", Read($"artwork/artists/{Later}.jpg"));
        Assert.True(Has($"artwork/artists/{Later}.custom"));
        Assert.False(Directory.Exists(Path.Combine(Data, DataBackup.RestoreFolderName)));
    }

    /// <summary>A restore cut off or failing at every one of its steps, the artist picks' included:
    /// a crash is finished by the next launch, a failure puts the data back as it was.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EveryStep_WithArtistPicks_CrashFinishes_FailurePutsBack(bool crash)
    {
        for (var at = 1; ; at++)
        {
            if (Directory.Exists(Data)) Directory.Delete(Data, true);
            Directory.CreateDirectory(Data);
            Put("settings.json", "{\"v\":\"backup\"}");
            Put($"artwork/artists/{Photo}.jpg", "my photo");
            Put($"artwork/artists/{Photo}.custom", "");
            Put($"artist_info/{Info}.mbid", "the-pinned-id");
            var zip = DataBackup.Create(Data, Folder, DataBackup.BackupPrefix, automatic: false, "1.8.0", "me", Now);
            var backup = Snapshot();
            Put("settings.json", "{\"v\":\"now\"}");
            Put($"artwork/artists/{Photo}.jpg", "fetched since");
            File.Delete(Path.Combine(Data, "artwork", "artists", $"{Photo}.custom"));
            Put($"artwork/artists/{Photo}.apple", "url");
            Put($"artist_info/{Info}.json", "facts of a namesake");
            var now = Snapshot();
            DataBackup.StageRestore(zip, Data, "1.8.0", "me");

            var step = 0;
            var hit = false;
            DataBackup.BeforeSwapStep = _ =>
            {
                if (++step != at) return;
                hit = true;
                throw crash ? new DataBackup.SimulatedCrash() : new IOException("disk said no");
            };
            if (crash)
            {
                try { DataBackup.ApplyPendingRestore(Data); } catch (DataBackup.SimulatedCrash) { }
                DataBackup.BeforeSwapStep = null;
                DataBackup.ApplyPendingRestore(Data);
                Assert.Equal(backup, Snapshot());
            }
            else
            {
                var result = DataBackup.ApplyPendingRestore(Data)!;
                DataBackup.BeforeSwapStep = null;
                Assert.Equal(!hit, result.Restored);
                Assert.Equal(hit ? now : backup, Snapshot());
            }
            Assert.False(Directory.Exists(Path.Combine(Data, DataBackup.RestoreFolderName)));
            if (!hit) { Assert.True(at > 5, $"only {at - 1} steps"); return; }
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void Crash_PartWay_TheNextLaunchFinishes_ItIsTheBackupsData_NeverAMix(int crashAtStep)
    {
        var (_, backup) = StageChangedData();
        var step = 0;
        DataBackup.BeforeSwapStep = _ => { if (++step == crashAtStep) throw new DataBackup.SimulatedCrash(); };
        Assert.Throws<DataBackup.SimulatedCrash>(() => DataBackup.ApplyPendingRestore(Data));
        DataBackup.BeforeSwapStep = null;

        // The next launch, before anything loads.
        var result = DataBackup.ApplyPendingRestore(Data)!;
        Assert.True(result.Restored);
        Assert.Equal(backup, Snapshot());
        Assert.False(Directory.Exists(Path.Combine(Data, DataBackup.RestoreFolderName)));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public void Failure_PartWay_PutsTheOldDataBack(int failAtStep)
    {
        var (old, _) = StageChangedData();
        var step = 0;
        DataBackup.BeforeSwapStep = _ => { if (++step == failAtStep) throw new IOException("disk said no"); };

        var result = DataBackup.ApplyPendingRestore(Data)!;

        Assert.False(result.Restored);
        Assert.Equal("disk said no", result.Error);
        Assert.Equal(old, Snapshot());
        Assert.False(Directory.Exists(Path.Combine(Data, DataBackup.RestoreFolderName)));
    }

    [Fact]
    public void StagingThatNeverFinished_IsDropped_AndNothingChanges()
    {
        Put("settings.json", "{\"v\":\"now\"}");
        // A session closed while unpacking: no ready mark.
        var staged = Path.Combine(Data, DataBackup.RestoreFolderName, "new");
        Directory.CreateDirectory(staged);
        File.WriteAllText(Path.Combine(staged, "settings.json"), "{\"v\":\"half\"}");

        Assert.Null(DataBackup.ApplyPendingRestore(Data));
        Assert.Equal("{\"v\":\"now\"}", Read("settings.json"));
        Assert.False(Directory.Exists(Path.Combine(Data, DataBackup.RestoreFolderName)));
    }

    [Fact]
    public void Restore_KeepsThisComputersOwnSlot_AndTakesTheOtherComputersFromTheBackup()
    {
        Put("computers.json", "{\"computers\":{\"me\":{\"secrets\":{\"k\":\"enc:dpapi:OLD\"}},\"other\":{\"settings\":{\"x\":1}}}}");
        var zip = DataBackup.Create(Data, Folder, DataBackup.BackupPrefix, automatic: false, "1.8.0", "me", Now);
        Put("computers.json", "{\"computers\":{\"me\":{\"secrets\":{\"k\":\"enc:dpapi:NOW\"}}}}");

        DataBackup.StageRestore(zip, Data, "1.8.0", "me");
        DataBackup.ApplyPendingRestore(Data);

        var restored = JsonNode.Parse(Read("computers.json"))!["computers"]!;
        Assert.Equal("enc:dpapi:NOW", restored["me"]!["secrets"]!["k"]!.GetValue<string>());
        Assert.Equal(1, restored["other"]!["settings"]!["x"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(null, null, "2026-12-20T12:00:00Z", true)]                       // none yet
    [InlineData("Day", "2026-12-19T13:00:00Z", "2026-12-20T12:00:00Z", false)]  // 23 h
    [InlineData("Day", "2026-12-19T12:00:00Z", "2026-12-20T12:00:00Z", true)]   // 24 h
    [InlineData("Week", "2026-12-14T12:00:00Z", "2026-12-20T12:00:00Z", false)] // 6 days
    [InlineData("Week", "2026-12-13T12:00:00Z", "2026-12-20T12:00:00Z", true)]  // 7 days
    [InlineData("Bogus", "2026-12-13T12:00:00Z", "2026-12-20T12:00:00Z", true)] // unknown reads as Week
    [InlineData("Month", "2026-01-31T12:00:00Z", "2026-02-27T12:00:00Z", false)]
    [InlineData("Month", "2026-01-31T12:00:00Z", "2026-02-28T12:00:00Z", true)]
    [InlineData("Month", "2026-11-20T12:00:00Z", "2026-12-19T12:00:00Z", false)]
    [InlineData("Week", "2026-12-22T12:00:00Z", "2026-12-20T12:00:00Z", true)]  // stamped in the future: the clock went back
    public void IsDue_FollowsTheInterval_OnAnInjectedClock(string? interval, string? newest, string now, bool due)
    {
        static DateTime Utc(string s) => DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal);
        Assert.Equal(due, DataBackup.IsDue(newest is null ? null : Utc(newest), interval, Utc(now)));
    }

    [Fact]
    public void Prune_KeepsTheTenNewestAutomatic_AndNeverTouchesAnythingElse()
    {
        Put("settings.json", "{}");
        var made = new List<string>();
        for (var i = 0; i < 12; i++)
            made.Add(DataBackup.Create(Data, Folder, DataBackup.BackupPrefix, automatic: true, "1.8.0", "me", Now.AddDays(-i)));
        var manual = DataBackup.Create(Data, Folder, DataBackup.BackupPrefix, automatic: false, "1.8.0", "me", Now.AddDays(-30));
        var beforeRestore = DataBackup.Create(Data, Folder, DataBackup.BeforeRestorePrefix, automatic: false, "1.8.0", "me", Now.AddDays(-40));
        // Named like ours, but not ours: not a zip, and a zip without our manifest.
        var fake = Path.Combine(Folder, "Noctis-Backup-2020-01-01-0000.zip");
        File.WriteAllText(fake, "not a zip");
        var foreignZip = Path.Combine(Folder, "Noctis-Backup-2020-01-02-0000.zip");
        using (var z = ZipFile.Open(foreignZip, ZipArchiveMode.Create)) z.CreateEntry("photo.jpg");
        var notes = Path.Combine(Folder, "notes.txt");
        File.WriteAllText(notes, "mine");

        var deleted = DataBackup.PruneAutomatic(Folder);

        Assert.Equal(made.Skip(10).OrderBy(p => p), deleted.OrderBy(p => p));
        foreach (var keep in made.Take(10).Append(manual).Append(beforeRestore).Append(fake).Append(foreignZip).Append(notes))
            Assert.True(File.Exists(keep), keep);
        Assert.Equal(Now.ToUniversalTime(), DataBackup.NewestUtc(Folder));
    }

    [Fact]
    public void Failures_MissingDrive_FolderInsideData_LeaveNoFile()
    {
        Put("settings.json", "{}");
        // A folder under a file stands for a drive that is gone: it cannot be made.
        var blocker = Path.Combine(_root, "blocker");
        File.WriteAllText(blocker, "x");
        Assert.ThrowsAny<IOException>(() =>
            DataBackup.Create(Data, Path.Combine(blocker, "Backups"), DataBackup.BackupPrefix, true, "1.8.0", "me", Now));

        Assert.ThrowsAny<IOException>(() =>
            DataBackup.Create(Data, Path.Combine(Data, "backups"), DataBackup.BackupPrefix, true, "1.8.0", "me", Now));
        Assert.False(Directory.Exists(Path.Combine(Data, "backups")));
        Assert.True(DataBackup.IsInsideDataFolder(Data, Data));
        Assert.False(DataBackup.IsInsideDataFolder(Folder, Data));
    }

    [Fact]
    public void AFileHeldLocked_FailsTheBackupPartWay_AndLeavesNoHalfFile_AndABriefLockIsWaitedOut()
    {
        if (!OperatingSystem.IsWindows()) return; // FileShare.None is advisory elsewhere
        Put("settings.json", "{}");
        Put("library.json", "[]");
        Put("wrap_archive.json", "{}"); // after the others: the zip is part-written when it fails

        using (new FileStream(Path.Combine(Data, "wrap_archive.json"), FileMode.Open, FileAccess.Read, FileShare.None))
            Assert.ThrowsAny<IOException>(() =>
                DataBackup.Create(Data, Folder, DataBackup.BackupPrefix, true, "1.8.0", "me", Now));
        Assert.Empty(Directory.GetFiles(Folder));

        // Held for a moment (a scanner): waited out.
        var held = new FileStream(Path.Combine(Data, "wrap_archive.json"), FileMode.Open, FileAccess.Read, FileShare.None);
        _ = Task.Run(async () => { await Task.Delay(300); held.Dispose(); });
        var zip = DataBackup.Create(Data, Folder, DataBackup.BackupPrefix, true, "1.8.0", "me", Now);
        Assert.Contains("wrap_archive.json", Entries(zip));
    }

    private string MakeZip(string name, Action<ZipArchive> fill)
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, name);
        using var z = ZipFile.Open(path, ZipArchiveMode.Create);
        fill(z);
        return path;
    }

    private static void Add(ZipArchive z, string name, string text)
    {
        using var s = z.CreateEntry(name).Open();
        s.Write(Encoding.UTF8.GetBytes(text));
    }

    private static string ManifestJson(int formatVersion = 1, string app = "1.8.0", string format = DataBackup.FormatName) =>
        $"{{\"format\":\"{format}\",\"formatVersion\":{formatVersion},\"appVersion\":\"{app}\",\"createdUtc\":\"2026-12-01T10:00:00.0000000Z\",\"automatic\":false,\"files\":[]}}";

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("lyrics_store/../../evil.txt")]
    [InlineData("/etc/evil")]
    [InlineData("C:/evil.txt")]
    [InlineData("lyrics_store\\..\\..\\evil.txt")]
    [InlineData("artwork/a.jpg")]
    [InlineData("artwork/artists/a.jpg")]
    [InlineData("artwork/artists/11111111-aaaa-4bbb-8ccc-000000000001.exe")]
    [InlineData("artist_info/11111111-aaaa-4bbb-8ccc-000000000001.json")]
    [InlineData("artist_info/x/11111111-aaaa-4bbb-8ccc-000000000001.mbid")]          // a cache: never in a backup
    [InlineData("evil.dll")]
    [InlineData("Settings.json")]          // another name for settings.json on Windows
    public void ZipSlip_AndForeignEntries_AreRefused_AndNothingIsWritten(string entry)
    {
        var zip = MakeZip("Noctis-Backup-2026-12-01-1000.zip", z =>
        {
            Add(z, DataBackup.ManifestName, ManifestJson());
            Add(z, "settings.json", "{}");
            Add(z, entry, "x");
        });
        Assert.Equal(DataBackup.CheckOutcome.NotBackup, DataBackup.Check(zip, "1.8.0").Outcome);
        Assert.Throws<InvalidDataException>(() => DataBackup.StageRestore(zip, Data, "1.8.0", "me"));
        Assert.False(Directory.Exists(Path.Combine(Data, DataBackup.RestoreFolderName)));
        Assert.False(File.Exists(Path.Combine(_root, "evil.txt")));
        Assert.Empty(Directory.GetFileSystemEntries(Data));
    }

    [Fact]
    public void WrongFormat_IsNotABackup()
    {
        var noManifest = MakeZip("a.zip", z => Add(z, "settings.json", "{}"));
        var otherFormat = MakeZip("b.zip", z => Add(z, DataBackup.ManifestName, ManifestJson(format: "noctis-settings")));
        var brokenManifest = MakeZip("c.zip", z => Add(z, DataBackup.ManifestName, "{not json"));
        var notZip = Path.Combine(Folder, "d.zip");
        File.WriteAllBytes(notZip, Encoding.UTF8.GetBytes("PK but not really"));
        var settingsFile = Path.Combine(Folder, "e.json");
        File.WriteAllText(settingsFile, "{\"format\":\"noctis-settings\"}");

        foreach (var f in new[] { noManifest, otherFormat, brokenManifest, notZip, settingsFile, Path.Combine(Folder, "missing.zip") })
            Assert.Equal(DataBackup.CheckOutcome.NotBackup, DataBackup.Check(f, "1.8.0").Outcome);
    }

    [Fact]
    public void FromANewerNoctis_IsRefused_FromAnOlderOne_IsAllowed()
    {
        var newerApp = MakeZip("a.zip", z => Add(z, DataBackup.ManifestName, ManifestJson(app: "1.9.0")));
        var newerFormat = MakeZip("b.zip", z => Add(z, DataBackup.ManifestName, ManifestJson(formatVersion: 2)));
        var older = MakeZip("c.zip", z => { Add(z, DataBackup.ManifestName, ManifestJson(app: "1.7.4")); Add(z, "settings.json", "{}"); });

        var (outcome, manifest) = DataBackup.Check(newerApp, "1.8.0");
        Assert.Equal(DataBackup.CheckOutcome.Newer, outcome);
        Assert.Equal("1.9.0", manifest!.AppVersion);
        Assert.Equal(DataBackup.CheckOutcome.Newer, DataBackup.Check(newerFormat, "1.8.0").Outcome);
        Assert.Throws<InvalidDataException>(() => DataBackup.StageRestore(newerApp, Data, "1.8.0", "me"));
        Assert.Equal(DataBackup.CheckOutcome.Ok, DataBackup.Check(older, "1.8.0").Outcome);
    }

    [Fact]
    public void AnEntryInflatingPastItsDeclaredSize_NeverWritesMoreThanWasChecked()
    {
        // A zip whose entry inflates past its declared size (a zip bomb trick).
        var zip = MakeZip("bomb.zip", z =>
        {
            Add(z, DataBackup.ManifestName, ManifestJson());
            Add(z, "settings.json", new string('a', 10_000));
        });
        // Rewrite the declared sizes in the local header and the central directory down to 10 bytes.
        var bytes = File.ReadAllBytes(zip);
        var name = Encoding.ASCII.GetBytes("settings.json");
        for (var i = 0; i + 4 < bytes.Length; i++)
        {
            var sig = BitConverter.ToUInt32(bytes, i);
            if (sig == 0x04034b50 && bytes.AsSpan(i + 30, name.Length).SequenceEqual(name))
                BitConverter.GetBytes(10u).CopyTo(bytes, i + 22);
            if (sig == 0x02014b50 && bytes.AsSpan(i + 46, name.Length).SequenceEqual(name))
                BitConverter.GetBytes(10u).CopyTo(bytes, i + 24);
        }
        File.WriteAllBytes(zip, bytes);

        // The size limits were checked on the declared sizes; no more than that is ever written.
        DataBackup.StageRestore(zip, Data, "1.8.0", "me");
        var staged = Path.Combine(Data, DataBackup.RestoreFolderName, "new", "settings.json");
        Assert.True(new FileInfo(staged).Length <= 10);
        DataBackup.CancelPendingRestore(Data);
        Assert.False(Directory.Exists(Path.Combine(Data, DataBackup.RestoreFolderName)));
    }
}
