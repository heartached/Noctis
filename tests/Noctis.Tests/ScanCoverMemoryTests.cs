using System.Buffers;
using System.Collections.Concurrent;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-14 (GitHub #270 / #283 / #286, RAM): a first scan or a cover rebuild of a big lossless
/// library went to about 1 GB. TagLib# loads every FLAC picture block whatever the ReadStyle and
/// copies it about six times (62 MB allocated to read one song carrying a 7.7 MB PNG), the scan
/// read every song's picture to fingerprint it, each picture was a fresh large-object-heap array,
/// eight 3000 px re-encodes ran at once (97 MB of native memory each) and the cover pass published
/// LibraryUpdated every 1.5 s whether or not a cover had arrived. Measured with
/// <see cref="ScanCoverMemoryProbe"/>; these hold the parts that can be checked quickly.
/// In the non-parallel collection: the allocation counts are process-wide.
/// </summary>
[Collection("CoverCacheEncoder global")]
public class ScanCoverMemoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "scanmem-" + Guid.NewGuid().ToString("N"));

    public ScanCoverMemoryTests()
    {
        Directory.CreateDirectory(_root);
        MetadataService.UseEmbeddedArtwork = true;
    }

    public void Dispose()
    {
        PersistenceService.CoverCacheEncoder = null;
        try { Directory.Delete(_root, true); } catch { }
    }

    private static byte[] RandomBytes(int length, int seed)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private static TagLib.IPicture Picture(byte[] data, TagLib.PictureType type, string mime = "image/png")
        => new TagLib.Picture(new TagLib.ByteVector(data)) { Type = type, MimeType = mime };

    private string Flac(string dir, string name, string album, params TagLib.IPicture[] pictures)
    {
        Directory.CreateDirectory(dir);
        var scratch = Path.Combine(_root, "scratch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        var path = Path.Combine(dir, name);
        File.Move(ReplayGainWriteTests.CreateFlac(scratch), path);
        Directory.Delete(scratch);
        using var f = TagLib.File.Create(path);
        f.Tag.Title = Path.GetFileNameWithoutExtension(name);
        f.Tag.Album = album;
        f.Tag.Performers = new[] { "Scan Memory" };
        f.Tag.AlbumArtists = new[] { "Scan Memory" };
        f.Tag.Pictures = pictures;
        TestTagFiles.Save(f);
        return path;
    }

    private static ScanEntry Entry(string path)
    {
        var info = new FileInfo(path);
        return new ScanEntry(path, info.Name, info.Length, info.LastWriteTimeUtc, path, () => File.OpenRead(path));
    }

    // ── The FLAC fast path gives exactly what TagLib# gave ──

    [Fact]
    public void FlacPictures_ReadWithoutTagLibLoadingThem_AreTheOnesTagLibPicks()
    {
        var other = RandomBytes(300_000, 1);
        var smallFront = RandomBytes(200_000, 2);
        var bigFront = RandomBytes(250_000, 3);
        var path = Flac(Path.Combine(_root, "a"), "01.flac", "Fast Path",
            Picture(other, TagLib.PictureType.Other), Picture(smallFront, TagLib.PictureType.FrontCover),
            Picture(bigFront, TagLib.PictureType.FrontCover), Picture(RandomBytes(1, 4), TagLib.PictureType.BackCover));
        var md = new MetadataService();

        // A front cover wins over a larger picture of another kind; the largest front cover wins.
        Assert.Equal(bigFront, md.ExtractEmbeddedArt(path));
        Assert.Equal(bigFront, md.ExtractAlbumArt(path));
        var track = md.ReadTrackMetadata(path, out var art);
        Assert.Equal(bigFront, art);
        Assert.Equal("01", track!.Title);
        Assert.Equal("Fast Path", track.Album);

        // The scan's read: the fingerprint of every song, the bytes only when asked for.
        IMetadataService scan = md;
        var pool = ArrayPool<byte>.Create();
        var t1 = scan.ReadTrackMetadata(Entry(path), _ => false, pool, out var none, out var fingerprint);
        Assert.Null(none);
        Assert.Equal(TrackArtwork.Fingerprint(bigFront), fingerprint);
        Assert.Equal("Fast Path", t1!.Album);
        var t2 = scan.ReadTrackMetadata(Entry(path), _ => true, pool, out var wanted, out var fingerprint2);
        using (wanted)
        {
            Assert.Equal(bigFront, wanted!.Memory.ToArray());
            Assert.Equal(fingerprint, fingerprint2);
            Assert.Equal(t1.AlbumId, t2!.AlbumId);
        }
        using (var pooled = scan.ExtractAlbumArt(path, pool))
            Assert.Equal(bigFront, pooled!.Memory.ToArray());
    }

    [Fact]
    public void FlacWithoutFrontCover_GivesItsLargestPicture_AndOneWithoutPictures_GivesNone()
    {
        var small = RandomBytes(100_000, 5);
        var large = RandomBytes(150_000, 6);
        var withTwo = Flac(Path.Combine(_root, "b"), "01.flac", "No Front",
            Picture(small, TagLib.PictureType.Artist), Picture(large, TagLib.PictureType.Media));
        var bare = Flac(Path.Combine(_root, "c"), "01.flac", "Bare");
        var md = new MetadataService();

        Assert.Equal(large, md.ExtractEmbeddedArt(withTwo));
        Assert.Null(md.ExtractEmbeddedArt(bare));
        Assert.Null(md.ExtractAlbumArt(bare));
        Assert.NotNull(md.ReadTrackMetadata(bare, out var art));
        Assert.Null(art);
        IMetadataService scan = md;
        Assert.NotNull(scan.ReadTrackMetadata(Entry(bare), _ => true, ArrayPool<byte>.Create(), out var none, out var fingerprint));
        Assert.Null(none);
        Assert.Null(fingerprint);
    }

    [Fact]
    public void ReadingAFlacSong_AllocatesAboutOneCopyOfItsPicture_NotSix()
    {
        const int size = 4 * 1024 * 1024;
        var picture = RandomBytes(size, 7);
        var path = Flac(Path.Combine(_root, "d"), "01.flac", "Allocations", Picture(picture, TagLib.PictureType.FrontCover));
        var md = new MetadataService();
        IMetadataService scan = md;
        var pool = ArrayPool<byte>.Create(64 * 1024 * 1024, 2);

        long Allocated(Action read)
        {
            read(); // warm
            var before = GC.GetAllocatedBytesForCurrentThread();
            read();
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }

        // Before: 62 MB for a 7.7 MB picture (TagLib#'s copies, then two more from ByteVector.Data).
        Assert.InRange(Allocated(() => md.ReadTrackMetadata(path, out _)), 0, size * 3 / 2);
        Assert.InRange(Allocated(() => md.ExtractAlbumArt(path)), 0, size * 3 / 2);
        Assert.InRange(Allocated(() => md.ExtractEmbeddedArt(path)), 0, size * 3 / 2);
        // The scan's read of a song whose album already has its cover: the picture is only hashed.
        Assert.InRange(Allocated(() => scan.ReadTrackMetadata(Entry(path), _ => false, pool, out _, out _)), 0, size / 4);
        // Into a pooled buffer: nothing new once the pool has one.
        Assert.InRange(Allocated(() => { using var p = scan.ExtractAlbumArt(path, pool); }), 0, size / 4);
    }

    // ── A scan of big pictures ──

    [Fact]
    public async Task FirstScanAndCoverRebuild_OfBigPictures_StayBounded_AndStoreTheSameCovers()
    {
        PersistenceService.CoverCacheEncoder = CoverCacheJpeg.Encode;
        const int albums = 6, perAlbum = 3;
        var music = Path.Combine(_root, "music");
        var pictures = new byte[albums][];
        for (var a = 0; a < albums; a++)
        {
            // About 1.5-2.5 MB each: noise compresses badly, as the real 3000 px PNGs do.
            pictures[a] = ScanCoverMemoryProbe.NoisyPng(seed: a, amplitude: 64, size: 900);
            for (var n = 1; n <= perAlbum; n++)
                Flac(Path.Combine(music, $"Album {a}"), $"{n:00}.flac", $"Album {a}", Picture(pictures[a], TagLib.PictureType.FrontCover));
        }
        var totalPictureBytes = pictures.Sum(p => (long)p.Length);
        var persistence = new PersistenceService(Path.Combine(_root, "data"));
        var library = new LibraryService(new MetadataService(), persistence, new SqliteLibraryIndexService(persistence), new NullAudit());

        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        await library.ScanAsync(new[] { music });
        var scanned = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.Equal(albums * perAlbum, library.Tracks.Count);
        // Same covers as before for the same pictures: what the encoder makes of each picture.
        foreach (var album in library.Albums)
        {
            var a = int.Parse(album.Name.Split(' ')[1]);
            Assert.Equal(CoverCacheJpeg.Encode(pictures[a]), File.ReadAllBytes(persistence.GetArtworkPath(album.Id)));
        }
        Assert.All(library.Tracks, t => Assert.Equal(TrackArtwork.Fingerprint(pictures[int.Parse(t.Album.Split(' ')[1])]), t.ArtworkHash));
        // Before: every song's picture read whole, about eight times over (18 songs × 8 copies);
        // now one picture per album, pooled, plus each stored JPEG. Generous for the rest of the scan.
        Assert.InRange(scanned, 0, 3 * totalPictureBytes + 48L * 1024 * 1024);

        // A cover rebuild (Settings > Clear Artwork Cache, then the heal).
        foreach (var f in Directory.GetFiles(Path.Combine(_root, "data", "artwork"))) File.Delete(f);
        GC.Collect();
        before = GC.GetTotalAllocatedBytes(precise: true);
        Assert.Equal(albums, await library.BackfillMissingArtworkAsync());
        var rebuilt = GC.GetTotalAllocatedBytes(precise: true) - before;
        foreach (var album in library.Albums)
            Assert.Equal(CoverCacheJpeg.Encode(pictures[int.Parse(album.Name.Split(' ')[1])]), File.ReadAllBytes(persistence.GetArtworkPath(album.Id)));
        Assert.InRange(rebuilt, 0, 2 * totalPictureBytes + 32L * 1024 * 1024);

        // No re-encode is left holding its share of the budget.
        Assert.Equal(0, CoverCacheJpeg.EncodeBudget.InUse);
    }

    [Fact]
    public async Task CoversStoredAsTheyCameByAScan_AreReencodedInTheBackground_ToTheSameBytes()
    {
        PersistenceService.CoverCacheEncoder = CoverCacheJpeg.Encode;
        PersistenceService.CoverCacheDeferral = CoverCacheConverter.Enqueue;
        try
        {
            const int albums = 4;
            var music = Path.Combine(_root, "deferred-music");
            var pictures = new byte[albums][];
            for (var a = 0; a < albums; a++)
            {
                pictures[a] = ScanCoverMemoryProbe.NoisyPng(seed: 40 + a, amplitude: 64, size: 800);
                for (var n = 1; n <= 2; n++)
                    Flac(Path.Combine(music, $"Album {a}"), $"{n:00}.flac", $"Album {a}", Picture(pictures[a], TagLib.PictureType.FrontCover));
            }
            var persistence = new PersistenceService(Path.Combine(_root, "deferred-data"));
            var library = new LibraryService(new MetadataService(), persistence, new SqliteLibraryIndexService(persistence), new NullAudit());

            await library.ScanAsync(new[] { music });
            // Every album has its cover when the scan ends; the JPEGs follow.
            Assert.All(library.Albums, a => Assert.True(File.Exists(persistence.GetArtworkPath(a.Id))));
            Assert.True(CoverCacheConverter.WaitIdle(TimeSpan.FromSeconds(60)), "the background re-encodes did not finish");
            foreach (var album in library.Albums)
            {
                var path = persistence.GetArtworkPath(album.Id);
                Assert.Equal(CoverCacheJpeg.Encode(pictures[int.Parse(album.Name.Split(' ')[1])]), File.ReadAllBytes(path));
                Assert.True(CoverCacheStamp.HoldsSource(path, pictures[int.Parse(album.Name.Split(' ')[1])]));
            }

            // A cover rebuild the same way.
            foreach (var f in Directory.GetFiles(Path.Combine(_root, "deferred-data", "artwork"), "*.jpg")) File.Delete(f);
            Assert.Equal(albums, await library.BackfillMissingArtworkAsync());
            Assert.True(CoverCacheConverter.WaitIdle(TimeSpan.FromSeconds(60)), "the background re-encodes did not finish");
            foreach (var album in library.Albums)
                Assert.Equal(CoverCacheJpeg.Encode(pictures[int.Parse(album.Name.Split(' ')[1])]), File.ReadAllBytes(persistence.GetArtworkPath(album.Id)));
        }
        finally
        {
            PersistenceService.CoverCacheDeferral = null;
        }
    }

    // ── LibraryUpdated during the cover pass ──

    /// <summary>Slow cover reads, one at a time: a pass long enough for the publisher to tick.</summary>
    private sealed class SlowArtMetadata : MetadataService, IMetadataService
    {
        public byte[]? Answer;
        public long FirstRead, LastRead;
        public int Reads;

        byte[]? IMetadataService.ExtractAlbumArt(string filePath)
        {
            Interlocked.CompareExchange(ref FirstRead, Environment.TickCount64, 0);
            Interlocked.Increment(ref Reads);
            Thread.Sleep(300);
            Volatile.Write(ref LastRead, Environment.TickCount64);
            return Answer;
        }

        PictureBytes? IMetadataService.ExtractAlbumArt(string filePath, ArrayPool<byte> pool)
            => PictureBytes.Of(((IMetadataService)this).ExtractAlbumArt(filePath));
    }

    private (string Music, LibraryService Library, PersistenceService Persistence, ConcurrentQueue<int> Publishes) WavLibrary(
        IMetadataService metadata, int albums, string name = "wav")
    {
        var music = Path.Combine(_root, name + "-music");
        for (var a = 0; a < albums; a++)
        {
            var dir = Path.Combine(music, $"Album {a}");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "01.wav");
            using (var fs = File.Create(path))
                Noctis.Services.SilentWavFile.Write(fs, seconds: 1, sampleRate: 8000, channels: 1);
            using var f = TagLib.File.Create(path);
            f.Tag.Album = $"Album {a}";
            f.Tag.Performers = new[] { "Publisher" };
            TestTagFiles.Save(f);
        }
        var persistence = new PersistenceService(Path.Combine(_root, name + "-data"));
        var library = new LibraryService(metadata, persistence, new SqliteLibraryIndexService(persistence), new NullAudit());
        // Each publish notes how many cover reads the pass had made by then.
        var publishes = new ConcurrentQueue<int>();
        library.LibraryUpdated += (_, _) => publishes.Enqueue((metadata as SlowArtMetadata)?.Reads ?? -1);
        return (music, library, persistence, publishes);
    }

    [Fact]
    public async Task CoverPass_PublishesNothing_WhileNoCoverArrives_AndAtMostOneAFewSeconds_WhenTheyDo()
    {
        var threads = Environment.GetEnvironmentVariable("NOCTIS_SCAN_THREADS");
        Environment.SetEnvironmentVariable("NOCTIS_SCAN_THREADS", "1");
        try
        {
            // Albums without any art: the pass reads each (slowly) and finds nothing.
            var bare = new SlowArtMetadata();
            var (music, library, _, publishes) = WavLibrary(bare, albums: 8, "bare");
            await library.ScanAsync(new[] { music });
            Assert.Equal(8, bare.Reads);
            // Before: one every 1.5 s of a 2.4 s pass, though nothing had changed.
            Assert.Equal(0, publishes.Count(reads => reads is > 0 and < 8));

            // Every read gives a cover: covers still come in while the pass runs, a few seconds apart.
            var covered = new SlowArtMetadata { Answer = RandomBytes(4096, 9) };
            var (music2, library2, persistence2, publishes2) = WavLibrary(covered, albums: 8, "covered");
            await library2.ScanAsync(new[] { music2 });
            Assert.Equal(8, covered.Reads);
            Assert.All(library2.Albums, a => Assert.True(File.Exists(persistence2.GetArtworkPath(a.Id))));
            var window = covered.LastRead - covered.FirstRead;
            Assert.InRange(publishes2.Count(reads => reads is > 0 and < 8), 0, 1 + window / LibraryService.ArtworkPublishMs);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NOCTIS_SCAN_THREADS", threads);
        }
    }

    // ── GitHub #286: a song without art is not opened again at the next scan ──

    private sealed class CountingArtMetadata : MetadataService, IMetadataService
    {
        public int Reads;

        byte[]? IMetadataService.ExtractAlbumArt(string filePath)
        {
            Interlocked.Increment(ref Reads);
            return ExtractAlbumArt(filePath);
        }

        PictureBytes? IMetadataService.ExtractAlbumArt(string filePath, ArrayPool<byte> pool)
        {
            Interlocked.Increment(ref Reads);
            return ExtractAlbumArt(filePath, pool);
        }
    }

    [Fact]
    public async Task ASongWithoutArt_IsOpenedForItsCoverAtMostOnce_AcrossTwoScans()
    {
        // The #286 log: the same six cover-less files opened twice within a second at every start.
        var metadata = new CountingArtMetadata();
        var (music, library, _, _) = WavLibrary(metadata, albums: 3);
        await library.ScanAsync(new[] { music });
        await library.ScanAsync(new[] { music });
        Assert.InRange(metadata.Reads, 0, 3);

        // And a later start over the same data folder.
        var persistence = new PersistenceService(Path.Combine(_root, "wav-data"));
        var next = new LibraryService(metadata, persistence, new SqliteLibraryIndexService(persistence), new NullAudit());
        await next.LoadAsync();
        await next.BackgroundInit;
        await next.ScanAsync(new[] { music });
        Assert.InRange(metadata.Reads, 0, 3);
    }

    // ── The byte budget ──

    [Fact]
    public void ByteBudget_NeverHoldsMoreThanItsCapacity_ButLetsAnOversizeItemRunAlone()
    {
        var budget = new ByteBudget(100);
        var sizes = new[] { 30, 60, 90, 10, 40, 250, 20, 70 };
        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            var size = sizes[i % sizes.Length];
            using var lease = budget.Acquire(size);
            var now = budget.InUse;
            Assert.True(now <= budget.Capacity || now == size, $"held {now} with an item of {size}");
            Thread.SpinWait(2000);
        });
        Assert.Equal(0, budget.InUse);
        Assert.Equal(250, budget.PeakInUse);
    }

    [Fact]
    public void PictureBufferPool_HoldsNoMoreThanItsCapacity_OutAndKept_AndReusesWhatFits()
    {
        const int Mb = 1024 * 1024;
        var pool = new PictureBufferPool(48L * Mb);
        var sizes = new[] { 5 * Mb, 11 * Mb, 7 * Mb, 9 * Mb + 1, 12 * Mb, 6 * Mb };
        Parallel.For(0, 120, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            var size = sizes[i % sizes.Length];
            var buffer = pool.Rent(size);
            Assert.True(buffer.Length >= size);
            Assert.InRange(pool.Held, 0, pool.Capacity);
            Thread.SpinWait(5000);
            pool.Return(buffer);
        });
        Assert.InRange(pool.PeakHeld, 0, pool.Capacity);
        // A free buffer large enough is handed out again rather than a new one.
        var fresh = new PictureBufferPool(48L * Mb);
        var a = fresh.Rent(10 * Mb);
        fresh.Return(a);
        Assert.Same(a, fresh.Rent(9 * Mb));
        // One picture larger than the whole pool is still read, on its own.
        var quiet = new PictureBufferPool(4L * Mb);
        Assert.True(quiet.Rent(20 * Mb).Length >= 20 * Mb);
    }

    private sealed class NullAudit : IAuditTrailService
    {
        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default) => Task.CompletedTask;
    }
}
