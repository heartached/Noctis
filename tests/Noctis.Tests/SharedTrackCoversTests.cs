using System.Security.Cryptography;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Per-song covers stored once per picture (RAM/disk pass 11-30: the dev profile's 1,703 per-song
/// cover files held 317 pictures, 10.79 GB of copies). Songs keep their own file name; songs with
/// the same picture share one file on disk (NTFS hard links), so every rule about one song's cover
/// file (removed, replaced, cleared) holds as before and leaves the other songs alone.
/// </summary>
[Collection("MetadataServiceStatics")]
public class SharedTrackCoversTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "covers-" + Guid.NewGuid().ToString("N"));

    public SharedTrackCoversTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        SharedTrackCovers.StageHook = null;
        HardLinks.Enabled = true;
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static byte[] Picture(int seed, int length = 4096)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        bytes[0] = 0x89; bytes[1] = (byte)'P'; bytes[2] = (byte)'N'; bytes[3] = (byte)'G';
        return bytes;
    }

    private string Cover(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name + ".jpg");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private Dictionary<string, string> HashEveryName() =>
        Directory.EnumerateFiles(_dir, "*.jpg").ToDictionary(p => p, p => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(p))));

    private static void SkipUnlessWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "hard links: Windows only");

    // ── One song's cover file, shared ──

    [Fact]
    public void LinkOver_SharesCoverEvenWhenBothPathsExceedMaxPath()
    {
        SkipUnlessWindows();
        var folder = _dir;
        while (folder.Length < 260)
            folder = Path.Combine(folder, "nested-album");
        Directory.CreateDirectory(folder);
        var first = Path.Combine(folder, "first.mp4");
        var second = Path.Combine(folder, "second.mp4");
        var bytes = Picture(42);
        File.WriteAllBytes(first, bytes);
        File.WriteAllBytes(second, bytes);

        Assert.True(SharedTrackCovers.LinkOver(first, second));
        Assert.True(HardLinks.SameFile(first, second));
        Assert.Equal(bytes, File.ReadAllBytes(second));
        Assert.Empty(Directory.EnumerateFiles(folder, ".*.sharing"));
    }

    [Fact]
    public void ASharedFile_SurvivesRemovingOneSongsCover_AndGoesWithTheLast()
    {
        SkipUnlessWindows();
        var picture = Picture(1);
        var a = Cover("a", picture);
        var b = Path.Combine(_dir, "b.jpg");
        Assert.True(SharedTrackCovers.LinkOver(a, b));
        Assert.True(HardLinks.SameFile(a, b));
        Assert.Equal(2u, HardLinks.Identity(a)!.Value.Links);

        File.Delete(a); // DeleteTrackArtwork: the song no longer differs from its album
        Assert.Equal(picture, File.ReadAllBytes(b));
        Assert.Equal(1u, HardLinks.Identity(b)!.Value.Links);

        File.Delete(b);
        Assert.Empty(Directory.EnumerateFiles(_dir));
    }

    [Fact]
    public void ChangingOneSongsCover_LeavesTheSongsThatSharedTheOldPicture()
    {
        SkipUnlessWindows();
        var old = Picture(1);
        var a = Cover("a", old);
        var b = Path.Combine(_dir, "b.jpg");
        Assert.True(SharedTrackCovers.LinkOver(a, b));

        var fresh = Picture(2);
        AtomicFileWriter.WriteAllBytes(a, fresh); // how every cover write lands (SaveTrackArtwork)

        Assert.Equal(fresh, File.ReadAllBytes(a));
        Assert.Equal(old, File.ReadAllBytes(b));
        Assert.False(HardLinks.SameFile(a, b));
    }

    [Fact]
    public void StorageSize_CountsASharedFileOnce()
    {
        SkipUnlessWindows();
        var picture = Picture(1);
        var a = Cover("a", picture);
        Assert.True(SharedTrackCovers.LinkOver(a, Path.Combine(_dir, "b.jpg")));
        Cover("c", Picture(2, 100));
        Assert.Equal(picture.Length + 100L, HardLinks.DiskBytes(Directory.EnumerateFiles(_dir)));
    }

    [Fact]
    public void NoLinkPossible_NothingChanges()
    {
        var a = Cover("a", Picture(1));
        var b = Cover("b", Picture(2));
        HardLinks.Enabled = false; // a volume without hard links (FAT, exFAT, a network share)
        Assert.False(SharedTrackCovers.LinkOver(a, b));
        Assert.Equal(Picture(2), File.ReadAllBytes(b));
        Assert.Empty(Directory.EnumerateFiles(_dir, ".*.sharing"));
    }

    // ── The pass over the copies already on disk ──

    [Fact]
    public void ThePass_SharesIdenticalCopies_KeepsEveryNamesBytes_AndIsIdempotent()
    {
        SkipUnlessWindows();
        var same = Picture(1);
        Cover("a", same); Cover("b", same); Cover("c", same);
        Cover("d", Picture(2));                  // same size, other bytes
        Cover("e", Picture(3, 1000));            // alone
        var before = HashEveryName();

        var first = SharedTrackCovers.Run(_dir, CancellationToken.None);

        Assert.Equal(before, HashEveryName());
        Assert.Equal(2, first.Relinked);
        Assert.Equal(2L * same.Length, first.BytesFreed);
        Assert.True(HardLinks.SameFile(Path.Combine(_dir, "a.jpg"), Path.Combine(_dir, "b.jpg")));
        Assert.True(HardLinks.SameFile(Path.Combine(_dir, "a.jpg"), Path.Combine(_dir, "c.jpg")));
        Assert.False(HardLinks.SameFile(Path.Combine(_dir, "a.jpg"), Path.Combine(_dir, "d.jpg")));

        var second = SharedTrackCovers.Run(_dir, CancellationToken.None);
        Assert.Equal(0, second.Relinked);
        Assert.Equal(0L, second.BytesFreed);
        Assert.Equal(0, second.Hashed); // nothing new: no cover read, not even "d" against "a"
        var third = SharedTrackCovers.Run(_dir, CancellationToken.None);
        Assert.Equal(0, third.Hashed);
        Assert.Equal(0, third.Relinked);
        Assert.Equal(before, HashEveryName());
    }

    [Fact]
    public void ARunWithNothingNew_OpensNoCover()
    {
        SkipUnlessWindows();
        var same = Picture(1);
        Cover("a", same); Cover("b", same);
        Cover("c", Picture(2)); Cover("d", Picture(3)); // same size, different pictures
        SharedTrackCovers.Run(_dir, CancellationToken.None);

        // Every cover locked against any open: a run that opened one would skip it and count it.
        // One lock per file on disk ("b" is "a" now).
        var locks = new[] { "a", "c", "d" }
            .Select(n => new FileStream(Path.Combine(_dir, n + ".jpg"), FileMode.Open, FileAccess.Read, FileShare.None)).ToList();
        try
        {
            var next = SharedTrackCovers.Run(_dir, CancellationToken.None);
            Assert.Equal(0, next.Hashed);
            Assert.Equal(0, next.Skipped);
        }
        finally { locks.ForEach(l => l.Dispose()); }
    }

    [Fact]
    public void ACoverChangedSinceTheLastRun_IsReadAgain_AndShared()
    {
        SkipUnlessWindows();
        var same = Picture(1);
        Cover("a", same); Cover("b", same);
        var c = Cover("c", Picture(2));
        SharedTrackCovers.Run(_dir, CancellationToken.None);

        AtomicFileWriter.WriteAllBytes(c, same); // a rescan gave "c" the shared picture
        var next = SharedTrackCovers.Run(_dir, CancellationToken.None);
        Assert.Equal(1, next.Hashed);
        Assert.Equal(1, next.Relinked);
        Assert.True(HardLinks.SameFile(Path.Combine(_dir, "a.jpg"), c));
        Assert.Equal(0, SharedTrackCovers.Run(_dir, CancellationToken.None).Hashed);
    }

    [Fact]
    public void ABrokenStateFile_OnlyCostsAReadOfTheCovers()
    {
        SkipUnlessWindows();
        var same = Picture(1);
        Cover("a", same); Cover("b", same); Cover("c", Picture(2));
        SharedTrackCovers.Run(_dir, CancellationToken.None);
        File.WriteAllText(Path.Combine(_dir, SharedTrackCovers.StateFileName), "{ not json");
        var before = HashEveryName();

        var next = SharedTrackCovers.Run(_dir, CancellationToken.None);
        Assert.Equal(0, next.Relinked);
        Assert.Equal(before, HashEveryName());
        Assert.Equal(0, SharedTrackCovers.Run(_dir, CancellationToken.None).Hashed);
    }

    [Fact]
    public void ARunStoppedPartWay_DoesNotReadAgainWhatItHashed()
    {
        SkipUnlessWindows();
        for (var i = 0; i < 6; i++) Cover("x" + i, Picture(10 + i)); // six different pictures, one size
        var was = SharedTrackCovers.SaveEvery;
        SharedTrackCovers.SaveEvery = 2;
        try
        {
            var hashedBeforeKill = 0;
            SharedTrackCovers.StageHook = null;
            using var cts = new CancellationTokenSource();
            var first = SharedTrackCovers.Run(_dir, cts.Token, () => { if (++hashedBeforeKill > 4) cts.Cancel(); });
            Assert.True(first.Hashed >= 4);
            var resumed = SharedTrackCovers.Run(_dir, CancellationToken.None);
            Assert.Equal(6 - first.Hashed, resumed.Hashed);
        }
        finally { SharedTrackCovers.SaveEvery = was; }
    }

    [Theory]
    [InlineData("linked")]   // the link made, the name not yet re-pointed
    [InlineData("replaced")] // the name re-pointed, the run stopped right after
    public void ThePass_KilledAtAnyStep_LosesNothing_AndTheNextRunFinishes(string stage)
    {
        SkipUnlessWindows();
        var same = Picture(1);
        Cover("a", same); Cover("b", same); Cover("c", same);
        var before = HashEveryName();

        SharedTrackCovers.StageHook = (s, _) => { if (s == stage) throw new OperationCanceledException("killed"); };
        Assert.ThrowsAny<OperationCanceledException>(() => SharedTrackCovers.Run(_dir, CancellationToken.None));
        SharedTrackCovers.StageHook = null;

        Assert.Equal(before, HashEveryName()); // every song still shows the same bytes
        // A real kill also skips the cleanup of the link being made: leave one behind.
        var leftover = Path.Combine(_dir, $".b.jpg.{Guid.NewGuid():N}.sharing");
        Assert.True(HardLinks.TryCreate(leftover, Path.Combine(_dir, "a.jpg")));
        var next = SharedTrackCovers.Run(_dir, CancellationToken.None);
        Assert.Equal(before, HashEveryName());
        Assert.Empty(Directory.EnumerateFiles(_dir, ".*.sharing"));
        Assert.True(HardLinks.SameFile(Path.Combine(_dir, "a.jpg"), Path.Combine(_dir, "b.jpg")));
        Assert.True(HardLinks.SameFile(Path.Combine(_dir, "a.jpg"), Path.Combine(_dir, "c.jpg")));
        Assert.Equal(3u, HardLinks.Identity(Path.Combine(_dir, "a.jpg"))!.Value.Links);
        Assert.Equal(1, next.LeftoversRemoved);
    }

    [Fact]
    public void ThePass_LeavesAFileInUse_AndOnlyTouchesCoverNames()
    {
        SkipUnlessWindows();
        var same = Picture(1);
        Cover("a", same);
        var b = Cover("b", same);
        var unrelated = Path.Combine(_dir, "notes.txt");
        File.WriteAllBytes(unrelated, same);
        var before = HashEveryName();

        // A decoder holding the file open without sharing delete: the rename is refused.
        using (new FileStream(b, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = SharedTrackCovers.Run(_dir, CancellationToken.None);
            Assert.Equal(0, result.Relinked);
            Assert.True(result.Skipped >= 1);
        }
        Assert.Equal(before, HashEveryName());
        Assert.Equal(same, File.ReadAllBytes(unrelated));
        Assert.False(HardLinks.SameFile(unrelated, b));
    }

    [Fact]
    public void ThePass_OnAMissingFolder_DoesNothing()
    {
        var result = SharedTrackCovers.Run(Path.Combine(_dir, "nope"), CancellationToken.None);
        Assert.Equal(0, result.Files);
    }

    [Fact]
    public void ASongWhoseSharedFileIsMissing_IsLeftAlone()
    {
        var persistence = new TestPersistence();
        using (persistence)
        {
            var p = (IPersistenceService)persistence;
            var gone = new Track { Id = Guid.NewGuid(), ArtworkHash = TrackArtwork.Fingerprint(Picture(1)) };
            var wants = new Track { Id = Guid.NewGuid(), ArtworkHash = gone.ArtworkHash };
            var listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { p.GetTrackArtworkPath(gone.Id) }; // listed, then deleted
            var index = new SharedCoverIndex(p, new[] { gone, wants }, listed);

            Assert.False(index.TryLink(wants.ArtworkHash, p.GetTrackArtworkPath(wants.Id)));
            Assert.False(File.Exists(p.GetTrackArtworkPath(wants.Id)));
        }
    }

    [Fact]
    public void ASharedFileHoldingAnotherPicture_IsNotUsed()
    {
        SkipUnlessWindows();
        var persistence = new TestPersistence();
        using (persistence)
        {
            var p = (IPersistenceService)persistence;
            var stale = new Track { Id = Guid.NewGuid(), ArtworkHash = TrackArtwork.Fingerprint(Picture(1)) };
            var wants = new Track { Id = Guid.NewGuid(), ArtworkHash = stale.ArtworkHash };
            var stalePath = p.GetTrackArtworkPath(stale.Id);
            Directory.CreateDirectory(Path.GetDirectoryName(stalePath)!);
            File.WriteAllBytes(stalePath, Picture(2)); // written before its song was re-read
            var index = new SharedCoverIndex(p, new[] { stale, wants }, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { stalePath });

            Assert.False(index.TryLink(wants.ArtworkHash, p.GetTrackArtworkPath(wants.Id)));
            Assert.False(File.Exists(p.GetTrackArtworkPath(wants.Id)));
        }
    }

    // ── New covers from a scan ──

    private static readonly byte[] AlbumArt = { 0xFF, 0xD8, 0xFF, 0xE0, 1, 1, 1, 1 };
    private static readonly byte[] OddArt = { 0xFF, 0xD8, 0xFF, 0xE0, 7, 7, 7, 7, 7 };

    private string Wav(string name, int trackNo, byte[] art)
    {
        var music = Path.Combine(_dir, "music");
        Directory.CreateDirectory(music);
        var path = Path.Combine(music, name);
        using (var fs = File.Create(path))
            SilentWavFile.Write(fs, seconds: 1, sampleRate: 8000, channels: 1);
        using var f = TagLib.File.Create(path);
        f.Tag.Album = "Two Pictures";
        f.Tag.Performers = new[] { "Cover Artist" };
        f.Tag.AlbumArtists = new[] { "Cover Artist" };
        f.Tag.Title = Path.GetFileNameWithoutExtension(path);
        f.Tag.Track = (uint)trackNo;
        f.Tag.Pictures = new TagLib.IPicture[]
        {
            new TagLib.Picture(new TagLib.ByteVector(art)) { Type = TagLib.PictureType.FrontCover, MimeType = "image/jpeg" }
        };
        TestTagFiles.Save(f);
        return path;
    }

    [Fact]
    public async Task AScan_GivesSongsWithTheSamePicture_OneFile_AndEachSongItsOwnName()
    {
        SkipUnlessWindows();
        Wav("1.wav", 1, AlbumArt); Wav("2.wav", 2, AlbumArt); Wav("3.wav", 3, AlbumArt);
        Wav("4.wav", 4, OddArt); Wav("5.wav", 5, OddArt);
        var persistence = new TestPersistence();
        using (persistence)
        {
            var library = new LibraryService(new MetadataService(), persistence, new SqliteLibraryIndexService(persistence), new FakeAuditTrail());
            await library.ScanAsync(new[] { Path.Combine(_dir, "music") });

            var odd = library.Tracks.Where(t => t.Title is "4" or "5").ToList();
            Assert.Equal(2, odd.Count);
            var own = odd.Select(t => ((IPersistenceService)persistence).GetTrackArtworkPath(t.Id)).ToList();
            Assert.All(own, p => Assert.Equal(OddArt, File.ReadAllBytes(p)));
            Assert.Equal(own, odd.Select(t => t.AlbumArtworkPath).ToList());
            Assert.True(HardLinks.SameFile(own[0], own[1]));
        }
    }

    [Fact]
    public async Task ScansAfterThePass_WriteNothing_AndRepointNothing()
    {
        SkipUnlessWindows();
        Wav("1.wav", 1, AlbumArt); Wav("2.wav", 2, AlbumArt); Wav("3.wav", 3, AlbumArt);
        Wav("4.wav", 4, OddArt); Wav("5.wav", 5, OddArt);
        var persistence = new TestPersistence();
        using (persistence)
        {
            var library = new LibraryService(new MetadataService(), persistence, new SqliteLibraryIndexService(persistence), new FakeAuditTrail());
            var music = Path.Combine(_dir, "music");
            await library.ScanAsync(new[] { music });
            var tracksDir = Path.GetDirectoryName(((IPersistenceService)persistence).GetTrackArtworkPath(Guid.Empty))!;
            SharedTrackCovers.Run(tracksDir, CancellationToken.None);

            (string, ulong, long)[] Snapshot() => Directory.EnumerateFiles(tracksDir).OrderBy(f => f)
                .Select(f => (Path.GetFileName(f), HardLinks.Identity(f)!.Value.Index, File.GetLastWriteTimeUtc(f).Ticks)).ToArray();
            var settled = Snapshot();

            await library.ScanAsync(new[] { music });
            Assert.Equal(settled, Snapshot());
            await library.ScanAsync(new[] { music });
            Assert.Equal(settled, Snapshot());
            var pass = SharedTrackCovers.Run(tracksDir, CancellationToken.None);
            Assert.Equal(0, pass.Relinked);
            Assert.Equal(0, pass.Hashed);
            Assert.Equal(settled, Snapshot());
        }
    }


    private sealed class TestPersistence : IPersistenceService, IDisposable
    {
        public string DataDirectory { get; }
        public AppSettings Settings { get; set; } = new() { MetadataSchemaVersion = int.MaxValue };

        public TestPersistence()
        {
            DataDirectory = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path.Combine(DataDirectory, "artwork"));
        }

        public bool LibraryLoadFailed => false;
        public string? LastCorruptFilePath => null;
        public bool SettingsLoadFailed => false;

        public Task<AppSettings> LoadSettingsAsync() => Task.FromResult(Settings);
        public Task SaveSettingsAsync(AppSettings settings) => Task.CompletedTask;
        public Task<List<Track>?> LoadLibraryAsync() => Task.FromResult<List<Track>?>(new List<Track>());
        public Task SaveLibraryAsync(List<Track> tracks) => Task.CompletedTask;
        public Task<List<Playlist>> LoadPlaylistsAsync() => Task.FromResult(new List<Playlist>());
        public Task SavePlaylistsAsync(List<Playlist> playlists) => Task.CompletedTask;
        public Task<QueueState?> LoadQueueStateAsync() => Task.FromResult<QueueState?>(null);
        public Task SaveQueueStateAsync(QueueState state) => Task.CompletedTask;
        public Task SaveQueuePositionAsync(Guid? currentTrackId, double positionSeconds) => Task.CompletedTask;
        public Task<LibraryIndexCache?> LoadIndexCacheAsync() => Task.FromResult<LibraryIndexCache?>(null);
        public Task SaveIndexCacheAsync(LibraryIndexCache cache) => Task.CompletedTask;

        public string GetArtworkPath(Guid albumId) => Path.Combine(DataDirectory, "artwork", $"{albumId}.jpg");
        public void SaveArtwork(Guid albumId, byte[] imageData) => File.WriteAllBytes(GetArtworkPath(albumId), imageData);

        public string GetAnimatedCoverPath(Guid albumId, Guid? trackId, string extension)
            => Path.Combine(DataDirectory, "animated_covers", $"{albumId}.mp4");
        public void EnsureAnimatedCoverDir() { }

        public void Dispose()
        {
            try { if (Directory.Exists(DataDirectory)) Directory.Delete(DataDirectory, true); } catch { }
        }
    }

    private sealed class FakeAuditTrail : IAuditTrailService
    {
        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default) => Task.CompletedTask;
    }

    /// <summary>
    /// 12-13: album covers are shared too (the two folders one after the other on the one
    /// background thread). An album's cover replaced afterwards (SaveArtwork, a rename) changes
    /// that album only; the album still sharing the old picture keeps it.
    /// </summary>
    [Fact]
    public void AlbumCovers_AreSharedAfterTheSongCovers_AndReplacingOneLeavesTheOther()
    {
        if (!OperatingSystem.IsWindows()) return;
        var persistence = new PersistenceService(_dir);
        var albums = Path.GetDirectoryName(persistence.GetArtworkPath(Guid.Empty))!;
        var songs = Path.GetDirectoryName(((IPersistenceService)persistence).GetTrackArtworkPath(Guid.Empty))!;
        Directory.CreateDirectory(songs);
        var disc1 = Guid.NewGuid();
        var disc2 = Guid.NewGuid();
        var picture = Picture(7, 64 * 1024);
        persistence.SaveArtwork(disc1, picture);
        persistence.SaveArtwork(disc2, picture);
        persistence.SaveArtwork(Guid.NewGuid(), Picture(8, 64 * 1024));
        File.WriteAllBytes(Path.Combine(songs, Guid.NewGuid() + ".jpg"), Picture(9));
        File.WriteAllBytes(Path.Combine(songs, Guid.NewGuid() + ".jpg"), Picture(9));

        var results = new System.Collections.Concurrent.ConcurrentQueue<(string Folder, SharedTrackCovers.Result? Result, Exception? Error)>();
        using var finished = new CountdownEvent(2);
        SharedTrackCovers.StartInBackground(new[] { songs, albums }, TimeSpan.Zero, TimeSpan.Zero, (folder, result, error) =>
        {
            results.Enqueue((folder, result, error));
            finished.Signal();
        });
        Assert.True(finished.Wait(TimeSpan.FromSeconds(30)));
        var list = results.ToList();
        Assert.Equal([songs, albums], list.Select(r => r.Folder));
        Assert.All(list, r => Assert.Null(r.Error));
        Assert.Equal(1, list[0].Result!.Relinked);
        Assert.Equal(1, list[1].Result!.Relinked);
        Assert.Equal(picture.Length, list[1].Result!.BytesFreed);
        Assert.True(HardLinks.SameFile(persistence.GetArtworkPath(disc1), persistence.GetArtworkPath(disc2)));

        var newCover = Picture(10, 32 * 1024);
        persistence.SaveArtwork(disc2, newCover);
        Assert.Equal(newCover, File.ReadAllBytes(persistence.GetArtworkPath(disc2)));
        Assert.Equal(picture, File.ReadAllBytes(persistence.GetArtworkPath(disc1)));
    }
}

/// <summary>The thumbnail cache keys a cover by its size and write time: a re-pointed name takes the
/// kept file's write time, so each shared song's thumbnail is decoded again, once.</summary>
[Collection("ArtworkCache")]
public class SharedTrackCoversThumbnailTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "covers-" + Guid.NewGuid().ToString("N"));
    public SharedTrackCoversThumbnailTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }
    private static void SkipUnlessWindows() => Assert.SkipUnless(OperatingSystem.IsWindows(), "hard links: Windows only");

    [Fact]
    public void AThumbnail_IsMadeAgainOnce_ForASongWhoseNameWasRepointed()
    {
        SkipUnlessWindows();
        var thumbs = Path.Combine(_dir, "thumbs");
        ArtworkThumbnailCache.Enable(thumbs);
        try
        {
            var png = CoverPng(1200);
            var a = Path.Combine(_dir, "a.jpg");
            var b = Path.Combine(_dir, "b.jpg");
            File.WriteAllBytes(a, png);
            File.SetLastWriteTimeUtc(a, DateTime.UtcNow.AddHours(-1));
            File.WriteAllBytes(b, png);
            using (ArtworkThumbnailCache.DecodeToWidth(b, 256)) { }
            var made = Directory.GetFiles(thumbs).Length;
            Assert.Equal(1, made);

            Assert.True(SharedTrackCovers.Run(_dir, CancellationToken.None).Relinked == 1);
            Assert.True(HardLinks.SameFile(a, b));

            // "b" now has "a"'s write time: its thumbnail is made again, once.
            using (ArtworkThumbnailCache.DecodeToWidth(b, 256)) { }
            Assert.Equal(made + 1, Directory.GetFiles(thumbs).Length);
            for (var i = 0; i < 3; i++)
                using (ArtworkThumbnailCache.DecodeToWidth(b, 256)) { }
            Assert.Equal(made + 1, Directory.GetFiles(thumbs).Length);
        }
        finally { ArtworkThumbnailCache.Disable(); }
    }

    private static byte[] CoverPng(int size)
    {
        using var bitmap = new SkiaSharp.SKBitmap(size, size);
        using (var canvas = new SkiaSharp.SKCanvas(bitmap))
            canvas.Clear(new SkiaSharp.SKColor(200, 40, 60));
        using var data = bitmap.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
