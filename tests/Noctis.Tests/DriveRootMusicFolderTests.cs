using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// A whole drive as the music folder ("W:\", an SD card or USB drive added as a whole; 12-16, the
/// lead's live test). LibraryService.NormalizePath trimmed it to "W:", "the current folder on W:", and
/// the scan stored every song as "W:Artist\Album\song.mp3": no folder check ever found them inside
/// "W:\", so Hide Songs on Disconnected Drives never hid them. Here the drive is a seam: a drive letter
/// that is not mounted on this PC, its files kept in a temp folder (<see cref="VirtualDrive"/> lists
/// them under the root it is given the way Directory.EnumerateFiles does, and answers the drive
/// check). No real drive is touched.
/// </summary>
[Collection("MetadataServiceStatics")]
public class DriveRootMusicFolderTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "NoctisTests", "driveroot-" + Guid.NewGuid().ToString("N"));
    private readonly string _cardDir;

    public DriveRootMusicFolderTests()
    {
        _cardDir = Path.Combine(_tmp, "card");
        WriteMp3(Path.Combine(_cardDir, "Card Artist", "Away Album", "01 Card Song 1.mp3"), "S1", "Away Album", "Card Artist", 1);
        WriteMp3(Path.Combine(_cardDir, "Card Artist", "Away Album", "02 Card Song 2.mp3"), "S2", "Away Album", "Card Artist", 2);
        WriteMp3(Path.Combine(_cardDir, "Loose.mp3"), "Loose", "Loose Album", "Loose Artist", 1);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmp, recursive: true); } catch { }
    }

    private string DataDir => Path.Combine(_tmp, "data");

    private static void WriteMp3(string path, string title, string album, string artist, uint number)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var frame = new byte[417];
        frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0x90; frame[3] = 0x00;
        using (var fs = File.Create(path))
            for (int i = 0; i < 40; i++) fs.Write(frame, 0, frame.Length);
        using var f = TagLib.File.Create(path);
        f.Tag.Title = title; f.Tag.Performers = new[] { artist }; f.Tag.AlbumArtists = new[] { artist }; f.Tag.Album = album;
        f.Tag.Track = number;
        TestTagFiles.Save(f);
    }

    /// <summary>A drive letter no volume uses on this PC (the seam stands in for it), or a skip.</summary>
    private static string FreeDriveRoot()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("drive letters are Windows only");
        var used = Noctis.Helpers.MountTable.Drives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        for (var c = 'Q'; c <= 'Z'; c++)
            if (!used.Contains(c)) return c + @":\";
        Assert.Skip("no free drive letter Q-Z");
        return null!;
    }

    /// <summary>
    /// The card: <see cref="IFileSystemSource"/> and <see cref="IFolderAvailabilityProbe"/> over a temp
    /// folder at a drive letter nothing mounts. Files are named under the root as given, joined the way
    /// Directory.EnumerateFiles joins them: "Q:" gives "Q:Card Artist\…", as the lead's log
    /// showed. <see cref="Legacy"/> lists every file the way the scans before the fix stored them.
    /// </summary>
    private sealed class VirtualDrive : IFileSystemSource, IFolderAvailabilityProbe
    {
        private readonly string _real;
        public readonly string Root; // "Q:\"
        public volatile bool Connected = true;
        public bool Legacy;
        public readonly ConcurrentBag<string> RootsWalked = new();

        public VirtualDrive(string root, string realDir) { Root = root; _real = realDir; }

        private bool OnDrive(string p) => p.Length >= 2 && string.Equals(p[..2], Root[..2], StringComparison.OrdinalIgnoreCase);
        private string Real(string p) => Path.Combine(_real, p[2..].TrimStart('\\', '/'));

        public bool RootExists(string root) => Connected && OnDrive(root) && Directory.Exists(Real(root));

        public IEnumerable<ScanEntry> EnumerateAudioFiles(string root, IReadOnlyCollection<string> excludedRoots,
            IReadOnlySet<string> ignoredFolderNames, Action<string> reportFailedDirectory)
        {
            RootsWalked.Add(root);
            if (!RootExists(root)) yield break;
            var realRoot = Real(root);
            var named = Legacy ? Root[..2] : root;
            foreach (var e in new LocalFileSystemSource().EnumerateAudioFiles(realRoot, Array.Empty<string>(), ignoredFolderNames, reportFailedDirectory))
                // No local path: Q: is not there for TagLib, the tags are read through the stream.
                yield return e with { Path = Join(named, Path.GetRelativePath(realRoot, e.Path)), LocalPath = null };
        }

        // "Q:" + "Card Artist\…" is "Q:Card Artist\…": what Directory.EnumerateFiles("W:") gave the
        // scan in the lead's log ("[Scan] tags: open W:Card Artist\Away Album\01 …").
        private static string Join(string root, string relative) =>
            root.EndsWith(':') ? root + relative : Path.Combine(root, relative);

        public bool FolderExists(string folder) => Connected && OnDrive(folder) && Directory.Exists(Real(folder));
        public bool FileExists(string path) => Connected && OnDrive(path) && File.Exists(Real(path));
        public IReadOnlyCollection<string> MountedVolumes() => Connected ? new[] { Root } : Array.Empty<string>();
        public bool IsOnRemovableDrive(string folder) => true;
        public string? VolumeId(string folder) => Connected && OnDrive(folder) ? "vol:CA4D0001" : null;
        public bool HasEntries(string folder) => FolderExists(folder);
    }

    private sealed class NoOpAudit : IAuditTrailService
    {
        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default) => Task.CompletedTask;
    }

    private static LibraryService NewLibrary(PersistenceService persistence, VirtualDrive drive)
    {
        var library = new LibraryService(new MetadataService(), persistence, new SqliteLibraryIndexService(persistence), new NoOpAudit(),
            fileSystem: drive);
        library.FolderProbe = drive;
        return library;
    }

    private async Task<PersistenceService> SettingsAsync(string root, bool hide, bool skipKnown = false)
    {
        var persistence = new PersistenceService(DataDir);
        var settings = await persistence.LoadSettingsAsync();
        settings.MusicFolders = new List<string> { root };
        settings.HideSongsOnDisconnectedDrives = hide;
        settings.WatchFoldersEnabled = false;
        settings.SkipKnownSongs = skipKnown;
        settings.MetadataSchemaVersion = 1000;
        await persistence.SaveSettingsAsync(settings);
        return persistence;
    }

    private static async Task<LibraryService> ReloadedAsync(PersistenceService persistence, VirtualDrive drive)
    {
        var library = NewLibrary(persistence, drive);
        await library.LoadAsync();
        await library.BackgroundInit;
        return library;
    }

    private static Track ByTitle(IEnumerable<Track> tracks, string title) => tracks.Single(t => t.Title == title);
    private static string[] Titles(IEnumerable<Track> tracks) => tracks.Select(t => t.Title).OrderBy(t => t).ToArray();

    /// <summary>The id the scans before the fix gave a file (LibraryService.ComputeFileId of the path as walked).</summary>
    private static Guid OldId(string path) =>
        new(MD5.HashData(Encoding.UTF8.GetBytes(path.Replace('\\', '/').ToLowerInvariant())));

    // ── Roots keep their separator ──

    [Fact]
    public void RootPaths_KeepTheSeparatorARootNeeds()
    {
        Assert.Equal("/", RootPaths.TrimTrailingSeparators("/"));
        Assert.Equal("/", RootPaths.TrimTrailingSeparators("//"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"W:\", RootPaths.TrimTrailingSeparators(@"W:\"));
            Assert.Equal(@"W:\", RootPaths.TrimTrailingSeparators(@"W:\\"));
            Assert.Equal(@"W:\Music", RootPaths.TrimTrailingSeparators(@"W:\Music\"));
            Assert.Equal(@"\\server\share", RootPaths.TrimTrailingSeparators(@"\\server\share\"));
            Assert.Equal(@"W:\", LibraryService.NormalizePath(@"W:\"));
            Assert.Equal(@"W:\Music", LibraryService.NormalizePath(@"W:\Music\"));

            Assert.True(RootPaths.IsDriveRelative(@"W:Card Artist\x.mp3"));
            Assert.True(RootPaths.IsDriveRelative("W:"));
            Assert.False(RootPaths.IsDriveRelative(@"W:\Card Artist\x.mp3"));
            Assert.False(RootPaths.IsDriveRelative(@"\\server\share\x.mp3"));
            Assert.False(RootPaths.IsDriveRelative("content://media/x"));
            Assert.Equal(@"W:\Card Artist\x.mp3", RootPaths.HealDriveRelative(@"W:Card Artist\x.mp3"));
            Assert.Equal(@"W:\", RootPaths.HealDriveRelative("W:"));
            Assert.Equal(@"C:\Music\x.mp3", RootPaths.HealDriveRelative(@"C:\Music\x.mp3"));
        }
    }

    [Fact]
    public void IsUnderRoot_ADriveRoot_HoldsEverythingOnTheDrive_AndNothingElse()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("drive letters are Windows only");
        Assert.True(LibraryService.IsUnderRoot(@"W:\Card Artist\x.mp3", @"W:\"));
        Assert.True(LibraryService.IsUnderRoot(@"W:\x.mp3", @"W:\"));
        Assert.True(LibraryService.IsUnderRoot(@"W:\", @"W:\"));
        Assert.False(LibraryService.IsUnderRoot(@"X:\Card Artist\x.mp3", @"W:\"));
        Assert.True(LibraryService.IsUnderRoot(@"W:\Music\x.mp3", @"W:\Music"));
        Assert.False(LibraryService.IsUnderRoot(@"W:\Musical\x.mp3", @"W:\Music"));
        Assert.True(LibraryService.PathIsUnder(@"W:\Card Artist\x.mp3", @"W:\"));
    }

    [Fact]
    public void AddFolder_AFolderOnAWholeDriveThatIsAMusicFolder_IsCoveredByIt()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("drive letters are Windows only");
        Assert.True(Noctis.ViewModels.SettingsViewModel.IsUnder(@"W:\Music", @"W:\"));
        Assert.False(Noctis.ViewModels.SettingsViewModel.IsUnder(@"W:\", @"W:\"));
        Assert.True(Noctis.ViewModels.SettingsViewModel.IsUnder(@"W:\Music\Rock", @"W:\Music"));
        Assert.False(Noctis.ViewModels.SettingsViewModel.IsUnder(@"W:\MusicVideos", @"W:\Music"));
    }

    [Fact]
    public void FolderTree_OfADriveRoot_NamesItsFoldersFromTheRoot()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("drive letters are Windows only");
        var tracks = new List<Track>
        {
            new() { Title = "a", FilePath = @"W:\Card Artist\Away Album\01.mp3" },
            new() { Title = "b", FilePath = @"W:\Loose.mp3" },
        };
        var root = Assert.Single(FolderTreeBuilder.Build(tracks, new[] { @"W:\" }));
        Assert.Equal(@"W:\", root.FullPath);
        Assert.Equal(2, root.TotalTrackCount);
        var artist = Assert.Single(root.Children);
        Assert.Equal(@"W:\Card Artist", artist.FullPath);
        Assert.Equal(@"W:\Card Artist\Away Album", Assert.Single(artist.Children).FullPath);
        Assert.Empty(FolderTreeBuilder.WithAddedFileFolders(new[] { @"W:\" }, new[] { @"W:\Card Artist\x.mp3" }).Skip(1));
    }

    [Fact]
    public void FolderVolumes_TheFileSystemRoot_IsRememberedAcrossARestart()
    {
        var file = Path.Combine(_tmp, "volumes", FolderVolumes.FileName);
        new FolderVolumes(file).Remember("/", "uuid:1234");
        Assert.Equal("uuid:1234", new FolderVolumes(file).Get("/"));
        if (OperatingSystem.IsWindows())
        {
            // A drive root saved before the fix ("W:") and as it is now ("W:\") are one key.
            new FolderVolumes(file).Remember(@"W:\", "vol:1");
            Assert.Equal("vol:1", new FolderVolumes(file).Get("W:"));
        }
    }

    [Fact]
    public void SidecarRegistry_ADriveRelativeEntry_IsFoundAtItsFullPath()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("drive letters are Windows only");
        var file = Path.Combine(_tmp, "registry", "app_written_sidecars.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, "[\"W:Card Artist\\\\Away Album\\\\01.lrc\"]");
        var registry = new AppWrittenSidecarRegistry(file);
        Assert.True(registry.Contains(@"W:\Card Artist\Away Album\01.lrc"));
        Assert.True(registry.Remove(@"W:\Card Artist\Away Album\01.lrc"));
    }

    // ── The scan of a whole drive ──

    [Fact]
    public async Task ScanOfAWholeDrive_StoresFullPaths_WithTheIdsEveryLookupComputes()
    {
        var root = FreeDriveRoot();
        var drive = new VirtualDrive(root, _cardDir);
        var persistence = await SettingsAsync(root, hide: false);
        var library = NewLibrary(persistence, drive);

        await library.ScanAsync(new[] { root });

        Assert.Equal(new[] { "Loose", "S1", "S2" }, Titles(library.Tracks));
        Assert.All(library.Tracks, t => Assert.StartsWith(root, t.FilePath));
        Assert.Contains(Path.Combine(root, "Card Artist", "Away Album", "01 Card Song 1.mp3"), library.Tracks.Select(t => t.FilePath));
        Assert.All(library.Tracks, t => Assert.Equal(LibraryService.TrackIdForPath(t.FilePath), t.Id));
        Assert.All(drive.RootsWalked, r => Assert.Equal(root, r));
        Assert.Equal(3, library.KnownFilesUnder(root).Count);
    }

    [Fact]
    public async Task WholeDrive_SwitchOn_LeavingHidesItsSongs_ComingBackBringsThemWithTheirState()
    {
        var root = FreeDriveRoot();
        var drive = new VirtualDrive(root, _cardDir);
        var persistence = await SettingsAsync(root, hide: true);
        var library = NewLibrary(persistence, drive);
        await library.ScanAsync(new[] { root });
        var s1 = ByTitle(library.Tracks, "S1");
        s1.PlayCount = 9; s1.IsFavorite = true;
        await library.SaveAsync();
        var settings = await persistence.LoadSettingsAsync();

        var monitor = new FolderAvailabilityMonitor(drive, library.KnownFilesUnder, Fast, library.FolderVolumes);
        using var coordinator = new OfflineFoldersCoordinator(library, () => settings, () => { }, monitor: monitor);
        await coordinator.StartAsync();
        Assert.Empty(library.OfflineFolders);

        drive.Connected = false;
        coordinator.Nudge(new[] { root });
        await WaitUntilAsync(() => library.OfflineFolders.Count == 1);
        Assert.Empty(library.Tracks);
        Assert.Equal(3, library.OfflineTracks.Count);
        Assert.Same(s1, library.GetTrackById(s1.Id));

        // A scan while it is away keeps every song as it is.
        await library.ScanAsync(new[] { root });
        Assert.Equal(3, library.AllTracks.Count);
        Assert.Empty(library.Tracks);

        drive.Connected = true;
        coordinator.Nudge(new[] { root });
        await WaitUntilAsync(() => library.OfflineFolders.Count == 0 && library.Tracks.Count == 3);
        var back = ByTitle(library.Tracks, "S1");
        Assert.Equal(s1.Id, back.Id);
        Assert.Equal(9, back.PlayCount);
        Assert.True(back.IsFavorite);
    }

    [Fact]
    public async Task WholeDrive_SwitchOff_LeavingKeepsItsSongs_ComingBackRescansIt()
    {
        var root = FreeDriveRoot();
        var drive = new VirtualDrive(root, _cardDir);
        var persistence = await SettingsAsync(root, hide: false);
        var library = NewLibrary(persistence, drive);
        await library.ScanAsync(new[] { root });
        var ids = library.Tracks.Select(t => t.Id).OrderBy(i => i).ToArray();
        var settings = await persistence.LoadSettingsAsync();
        settings.WatchFoldersEnabled = true;

        var monitor = new FolderAvailabilityMonitor(drive, library.KnownFilesUnder, Fast, library.FolderVolumes);
        using var coordinator = new OfflineFoldersCoordinator(library, () => settings, () => { }, monitor: monitor);
        await coordinator.StartAsync();

        drive.Connected = false;
        coordinator.Nudge(new[] { root });
        await WaitUntilAsync(() => coordinator.Monitor.Offline.Count == 1);
        await library.ScanAsync(new[] { root });
        Assert.Equal(3, library.Tracks.Count); // off: nothing leaves the lists, nothing is dropped
        Assert.Empty(library.OfflineFolders);

        WriteMp3(Path.Combine(_cardDir, "New", "01 New.mp3"), "N1", "New Album", "Newer", 1);
        drive.Connected = true;
        coordinator.Nudge(new[] { root });
        await WaitUntilAsync(() => library.Tracks.Count == 4);
        Assert.Equal(ids, library.Tracks.Where(t => t.Title != "N1").Select(t => t.Id).OrderBy(i => i).ToArray());
        Assert.StartsWith(root, ByTitle(library.Tracks, "N1").FilePath);
    }

    // ── A library scanned before the fix heals once ──

    /// <summary>The library as a version before the fix left it: scanned from the whole drive, so every
    /// song stored as "Q:Card Artist\…" with that path's id; plays, a favorite, a rating, a play that
    /// only the journal holds, a playlist, the queue, the play log, a song link, a removed song, a hidden
    /// folder, a song's own animated cover and a play count import mark, all under those ids and paths.</summary>
    private async Task<(PersistenceService Persistence, Dictionary<string, Guid> OldIds)> LegacyLibraryAsync(
        string root, VirtualDrive drive, bool hide, bool skipKnown)
    {
        WriteMp3(Path.Combine(_cardDir, "Card Artist", "Away Album", "03 Removed.mp3"), "Removed", "Away Album", "Card Artist", 3);
        WriteMp3(Path.Combine(_cardDir, "Hidden Artist", "01 Hidden.mp3"), "Hidden", "Hidden Album", "Hidden Artist", 1);
        var persistence = await SettingsAsync(root, hide, skipKnown);
        drive.Legacy = true;
        var library = NewLibrary(persistence, drive);
        await library.ScanAsync(new[] { root });
        drive.Legacy = false;
        Assert.All(library.Tracks, t => Assert.True(RootPaths.IsDriveRelative(t.FilePath), t.FilePath));
        Assert.All(library.Tracks, t => Assert.Equal(OldId(t.FilePath), t.Id));

        var s1 = ByTitle(library.Tracks, "S1");
        var s2 = ByTitle(library.Tracks, "S2");
        s1.PlayCount = 12; s1.IsFavorite = true; s1.Rating = 4;
        s2.Lyrics = "la la la";
        await library.SaveAsync();
        // A later play recorded in the journal only (library.json still says 12).
        s1.PlayCount = 13;
        await library.SaveTrackUserStateAsync(new[] { s1 });

        var removed = ByTitle(library.Tracks, "Removed");
        await persistence.UpdateSettingsAsync(s =>
        {
            s.ExcludedFilePaths = new List<string> { removed.FilePath };
            s.HiddenLibraryFolders = new List<string> { root[..2] + "Hidden Artist" };
            s.AlbumSongLinks = new List<AlbumSongLink> { new() { AlbumId = Guid.NewGuid(), TrackId = s2.Id, DiscNumber = 1, TrackNumber = 7 } };
        });
        await persistence.SavePlaylistsAsync(new List<Playlist>
        {
            new() { Name = "Road", TrackIds = { s1.Id, s2.Id }, TrackAddedAt = { [s1.Id] = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc) } },
        });
        await persistence.SaveQueueStateAsync(new QueueState { CurrentTrackId = s1.Id, PositionSeconds = 31, UpNextIds = { s2.Id }, HistoryIds = { s2.Id } });
        var history = new PlayHistoryService(Path.Combine(DataDir, "play_history.json"));
        history.RecordPlay(s1);
        history.RecordPlay(s2);
        await history.FlushAsync();
        persistence.EnsureAnimatedCoverDir();
        await File.WriteAllTextAsync(persistence.GetAnimatedCoverPath(s1.AlbumId, s1.Id, ".mp4"), "loop");
        PlayCountImportMarks.For(DataDir).Record(new[] { (s2.Id, 0, 5) }, PlayCountImportMode.KeepHigher, DateTime.UtcNow);

        var oldIds = library.AllTracks.ToDictionary(t => t.Title, t => t.Id);
        oldIds["Removed"] = removed.Id;
        await library.RemoveTracksAsync(new[] { removed.Id });
        // RemoveTracksAsync wrote the exclusion itself; keep exactly the legacy one.
        await persistence.UpdateSettingsAsync(s => s.ExcludedFilePaths = new List<string> { root[..2] + @"Card Artist\Away Album\03 Removed.mp3" });
        return (persistence, oldIds);
    }

    [Fact]
    public async Task LegacyLibrary_HealsOnLoad_EveryIdKeyedThingFollows_AndTheNextScanChangesNothing()
    {
        var root = FreeDriveRoot();
        var drive = new VirtualDrive(root, _cardDir);
        var (persistence, oldIds) = await LegacyLibraryAsync(root, drive, hide: true, skipKnown: true);

        var library = await ReloadedAsync(persistence, drive);

        // Every song at its full path, with the id a scan, a drop or the watcher computes for it.
        Assert.Equal(new[] { "Loose", "S1", "S2" }, Titles(library.Tracks));
        Assert.All(library.AllTracks, t => Assert.StartsWith(root, t.FilePath));
        Assert.All(library.AllTracks, t => Assert.Equal(LibraryService.TrackIdForPath(t.FilePath), t.Id));
        var s1 = ByTitle(library.Tracks, "S1");
        var s2 = ByTitle(library.Tracks, "S2");
        Assert.Equal(13, s1.PlayCount);
        Assert.True(s1.IsFavorite);
        Assert.Equal(4, s1.Rating);
        Assert.Equal("la la la", s2.Lyrics);

        // The ids it had are handed out for the stores outside the library (the play log)...
        var healed = library.HealedTrackIds;
        Assert.Equal(s1.Id, healed[oldIds["S1"]]);
        Assert.Equal(s2.Id, healed[oldIds["S2"]]);
        // ...and the ones it reaches are moved already.
        var playlist = Assert.Single(await persistence.LoadPlaylistsAsync());
        Assert.Equal(new[] { s1.Id, s2.Id }, playlist.TrackIds);
        Assert.Equal(new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc), playlist.TrackAddedAt[s1.Id]);
        var queue = (await persistence.LoadQueueStateAsync())!;
        Assert.Equal(s1.Id, queue.CurrentTrackId);
        Assert.Equal(31, queue.PositionSeconds);
        Assert.Equal(new[] { s2.Id }, queue.UpNextIds);
        Assert.Equal(new[] { s2.Id }, queue.HistoryIds);
        Assert.Equal(s2.Id, Assert.Single(library.AlbumSongLinks).TrackId);
        var settings = await persistence.LoadSettingsAsync();
        Assert.Equal(s2.Id, Assert.Single(settings.AlbumSongLinks).TrackId);
        Assert.Equal(new[] { Path.Combine(root, "Card Artist", "Away Album", "03 Removed.mp3") }, settings.ExcludedFilePaths);
        Assert.Equal(new[] { Path.Combine(root, "Hidden Artist") }, settings.HiddenLibraryFolders);
        Assert.DoesNotContain(library.Tracks, t => t.Title == "Hidden");
        Assert.True(File.Exists(persistence.GetAnimatedCoverPath(s1.AlbumId, s1.Id, ".mp4")));
        Assert.NotNull(PlayCountImportMarks.For(DataDir).Get(s2.Id));

        // The app's part: the play log (MainWindowViewModel.InitializeAsync), then the note goes.
        var history = new PlayHistoryService(Path.Combine(DataDir, "play_history.json"));
        history.RemapTrackIds(healed);
        await history.FlushAsync();
        await library.ForgetHealedTrackIdsAsync();
        Assert.Equal(new[] { s1.Id, s2.Id },
            new PlayHistoryService(Path.Combine(DataDir, "play_history.json")).Events.Select(e => e.TrackId).ToArray());

        // The next scan (Skip songs you already have on) sees the same songs: nothing removed,
        // nothing added, nothing skipped, the removed song stays out.
        var added = 0;
        var skipped = 0;
        library.TracksAdded += (_, list) => added += list.Count;
        library.KnownSongsSkipped += (_, n) => skipped += n;
        await library.ScanAsync(new[] { root });
        Assert.Equal(new[] { "Loose", "S1", "S2" }, Titles(library.Tracks));
        Assert.Equal(0, added);
        Assert.Equal(0, skipped);
        Assert.Equal(s1.Id, ByTitle(library.Tracks, "S1").Id);
        Assert.Equal(13, ByTitle(library.Tracks, "S1").PlayCount);

        // Healed once: the next start finds nothing to do and keeps everything.
        var again = await ReloadedAsync(persistence, drive);
        Assert.Empty(again.HealedTrackIds);
        Assert.Equal(13, ByTitle(again.Tracks, "S1").PlayCount);
        Assert.Equal(s1.Id, ByTitle(again.Tracks, "S1").Id);
        Assert.Equal("la la la", ByTitle(again.Tracks, "S2").Lyrics);
    }

    /// <summary>The file is in the library twice, under "W:Artist" and added again under its full path:
    /// one song, with the plays, rating, favorite and lyrics of both.</summary>
    [Fact]
    public async Task LegacyLibrary_SongAlsoAtItsFullPath_BecomesOne_WithTheStateOfBoth()
    {
        var root = FreeDriveRoot();
        var drive = new VirtualDrive(root, _cardDir);
        var (persistence, _) = await LegacyLibraryAsync(root, drive, hide: false, skipKnown: false);
        var rows = await persistence.LoadLibraryAsync();
        var old = rows.Single(t => t.Title == "S1");
        var full = RootPaths.HealDriveRelative(old.FilePath);
        rows.Add(new Track
        {
            Id = LibraryService.TrackIdForPath(full), FilePath = full, Title = old.Title, Artist = old.Artist, Album = old.Album,
            AlbumArtist = old.AlbumArtist, AlbumId = old.AlbumId, Duration = old.Duration, FileSize = old.FileSize,
            LastModified = old.LastModified, PlayCount = 2,
        });
        await persistence.SaveLibraryAsync(rows);

        var library = await ReloadedAsync(persistence, drive);

        var s1 = Assert.Single(library.Tracks, t => t.Title == "S1");
        Assert.Equal(LibraryService.TrackIdForPath(full), s1.Id);
        Assert.Equal(15, s1.PlayCount);
        Assert.True(s1.IsFavorite);
        Assert.Equal(4, s1.Rating);
        Assert.Equal(15, Assert.Single((await ReloadedAsync(persistence, drive)).Tracks, t => t.Title == "S1").PlayCount);
    }

    [Fact]
    public async Task LegacyLibrary_HealsWithTheDriveAway_ItsSongsStayHidden_AndComeBackWhenItReturns()
    {
        var root = FreeDriveRoot();
        var drive = new VirtualDrive(root, _cardDir);
        var (persistence, _) = await LegacyLibraryAsync(root, drive, hide: true, skipKnown: false);

        drive.Connected = false;
        var library = await ReloadedAsync(persistence, drive);
        Assert.All(library.AllTracks, t => Assert.StartsWith(root, t.FilePath));
        Assert.Single(library.OfflineFolders);
        Assert.Empty(library.Tracks);
        Assert.Equal(13, ByTitle(library.OfflineTracks, "S1").PlayCount);

        // A scan with it away drops nothing.
        await library.ScanAsync(new[] { root });
        Assert.Equal(new[] { "Hidden", "Loose", "S1", "S2" }, Titles(library.AllTracks));

        drive.Connected = true;
        await library.SetOfflineFoldersAsync(Array.Empty<string>());
        await library.RescanFolderAsync(new[] { root }, root);
        Assert.Equal(new[] { "Loose", "S1", "S2" }, Titles(library.Tracks));
        Assert.Equal(13, ByTitle(library.Tracks, "S1").PlayCount);
    }

    [Fact]
    public async Task LegacyLibrary_SwitchOff_DriveAwayAtTheHeal_NothingIsDropped()
    {
        var root = FreeDriveRoot();
        var drive = new VirtualDrive(root, _cardDir);
        var (persistence, _) = await LegacyLibraryAsync(root, drive, hide: false, skipKnown: true);

        drive.Connected = false;
        var library = await ReloadedAsync(persistence, drive);
        await library.ScanAsync(new[] { root });
        Assert.Equal(new[] { "Loose", "S1", "S2" }, Titles(library.Tracks));
        Assert.All(library.Tracks, t => Assert.StartsWith(root, t.FilePath));

        drive.Connected = true;
        await library.ScanAsync(new[] { root });
        Assert.Equal(new[] { "Loose", "S1", "S2" }, Titles(library.Tracks));
        Assert.Equal(13, ByTitle(library.Tracks, "S1").PlayCount);
    }

    [Fact]
    public async Task Relocate_FromAnUndoLogWrittenBeforeTheFix_FindsTheSong_AndStoresTheFullPath()
    {
        if (!OperatingSystem.IsWindows()) Assert.Skip("drive letters are Windows only");
        var root = FreeDriveRoot();
        var drive = new VirtualDrive(root, _cardDir);
        var persistence = await SettingsAsync(root, hide: false);
        var library = NewLibrary(persistence, drive);
        await library.ScanAsync(new[] { root });
        var oldId = ByTitle(library.Tracks, "S1").Id;

        var from = root[..2] + @"Card Artist\Away Album\01 Card Song 1.mp3";
        var to = root[..2] + @"Card Artist\Elsewhere\01 Card Song 1.mp3";
        var remap = await library.RelocateTracksAsync(new[] { (from, to) });

        var moved = ByTitle(library.Tracks, "S1");
        Assert.Equal(Path.Combine(root, "Card Artist", "Elsewhere", "01 Card Song 1.mp3"), moved.FilePath);
        Assert.Equal(moved.Id, remap[oldId]);
        Assert.Equal(LibraryService.TrackIdForPath(moved.FilePath), moved.Id);
    }

    private static FolderAvailabilityMonitor.Options Fast => new()
    {
        PollInterval = TimeSpan.FromMilliseconds(40),
        ConfirmDelay = TimeSpan.FromMilliseconds(200),
        ProbeTimeout = TimeSpan.FromMilliseconds(250),
        OfflineRetryFirst = TimeSpan.FromMilliseconds(80),
        OfflineRetryMax = TimeSpan.FromMilliseconds(300),
        NudgeDelay = TimeSpan.FromMilliseconds(20),
        RemovableCheckInterval = TimeSpan.FromHours(1),
    };

    private static async Task WaitUntilAsync(Func<bool> condition, int ms = 8000)
    {
        var until = Environment.TickCount64 + ms;
        while (!condition() && Environment.TickCount64 < until) await Task.Delay(20);
        Assert.True(condition(), "condition not met in time");
    }
}
