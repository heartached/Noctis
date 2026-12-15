using System.Diagnostics;
using System.Runtime;
using System.Text;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Measurement harness (12-14), not a regression test: a first scan, an unchanged rescan and a
/// cover rebuild of a library whose songs carry big distinct lossless pictures, with the real
/// scan, tag reader and cover cache (JPEG encoder on). Samples private bytes, the managed heap,
/// the large object heap, gen2 collections, bytes allocated and LibraryUpdated publishes.
/// Runs only with NOCTIS_SCANMEM_PROBE set to a scratch folder (the fixture is a few GB):
/// NOCTIS_SCANMEM_ALBUMS (default 64) albums of NOCTIS_SCANMEM_TRACKS (default 5) FLACs, each
/// album with its own 3000 px PNG of 5-12 MB. Results go to results.txt in that folder.
/// </summary>
[Collection("CoverCacheEncoder global")]
public class ScanCoverMemoryProbe
{
    [Fact]
    public async Task FirstScanRescanAndCoverRebuild()
    {
        var root = Environment.GetEnvironmentVariable("NOCTIS_SCANMEM_PROBE");
        if (string.IsNullOrWhiteSpace(root)) return;
        var albums = int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_SCANMEM_ALBUMS"), out var a) ? a : 64;
        var perAlbum = int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_SCANMEM_TRACKS"), out var t) ? t : 5;
        var label = Environment.GetEnvironmentVariable("NOCTIS_SCANMEM_LABEL") ?? "run";

        var music = Path.Combine(root, $"music-{albums}x{perAlbum}");
        EnsureFixture(music, albums, perAlbum);

        var data = Path.Combine(root, "data-" + Guid.NewGuid().ToString("N"));
        var report = new StringBuilder();
        report.AppendLine($"== {label} {DateTime.Now:yyyy-MM-dd HH:mm:ss} albums={albums} tracks/album={perAlbum} " +
                          $"cpus={Environment.ProcessorCount} fixture={DirSizeMb(music)} MB encodeBudget={CoverCacheJpeg.EncodeBudget.Capacity / 1048576} MB");
        PersistenceService.CoverCacheEncoder = CoverCacheJpeg.Encode;
        // As the app wires it, unless NOCTIS_SCANMEM_INLINE=1 (every cover encoded in the pass).
        var inline = Environment.GetEnvironmentVariable("NOCTIS_SCANMEM_INLINE") == "1";
        PersistenceService.CoverCacheDeferral = inline ? null : CoverCacheConverter.Enqueue;
        report.AppendLine($"   covers re-encoded {(inline ? "in the pass" : "after it, in the background")}");
        try
        {
            var persistence = new PersistenceService(data);
            var settings = new AppSettings();
            settings.MusicFolders.Add(music);
            await persistence.SaveSettingsAsync(settings);
            var metadata = new CountingMetadata();
            var library = new LibraryService(metadata, persistence, new SqliteLibraryIndexService(persistence), new NullAudit());
            var publishes = 0;
            library.LibraryUpdated += (_, _) => Interlocked.Increment(ref publishes);

            async Task Phase(string name, Func<Task> run)
            {
                metadata.Reset();
                Volatile.Write(ref publishes, 0);
                ScanSpans.Reset();
                ScanSpans.Enabled = true;
                var line = await Measure(run);
                ScanSpans.Enabled = false;
                report.AppendLine($"{name,-14} {line} publishes={Volatile.Read(ref publishes)} " +
                                  $"tagReads={metadata.TagReads} albumArtReads={metadata.AlbumArtReads} embeddedReads={metadata.EmbeddedReads} " +
                                  $"covers={CountFiles(Path.Combine(data, "artwork"))}");
                report.AppendLine($"    spans: {ScanSpans.Report()}");
            }

            await Phase("first-scan", () => library.ScanAsync(new[] { music }));
            await Phase("rescan", () => library.ScanAsync(new[] { music }));
            foreach (var f in Directory.GetFiles(Path.Combine(data, "artwork"))) File.Delete(f);
            await Phase("cover-rebuild", () => library.BackfillMissingArtworkAsync());
        }
        finally
        {
            PersistenceService.CoverCacheEncoder = null;
            PersistenceService.CoverCacheDeferral = null;
            File.AppendAllText(Path.Combine(root, "results.txt"), report.ToString());
            try { Directory.Delete(data, true); } catch { }
        }
    }

    /// <summary>Wall time and peak private bytes of 16 re-encodes at each concurrency.</summary>
    [Fact]
    public void EncodeConcurrency()
    {
        var root = Environment.GetEnvironmentVariable("NOCTIS_SCANMEM_PROBE");
        if (string.IsNullOrWhiteSpace(root)) return;
        var md = new MetadataService();
        var pictures = Directory.EnumerateFiles(root, "01.flac", SearchOption.AllDirectories).Take(16)
            .Select(f => md.ExtractEmbeddedArt(f)!).ToArray();
        var report = new StringBuilder($"== encode concurrency {DateTime.Now:HH:mm:ss} pictures={pictures.Length} avg={pictures.Average(p => p.Length) / 1048576.0:0.0}MB\n");
        var saved = CoverCacheJpeg.EncodeBudget;
        try
        {
            CoverCacheJpeg.EncodeBudget = new ByteBudget(long.MaxValue / 4);
            CoverCacheJpeg.Encode(pictures[0]);
            foreach (var c in new[] { 1, 2, 4, 6, 8 })
            {
                FullCompact();
                using var p = Process.GetCurrentProcess();
                p.Refresh();
                var basePrivate = p.PrivateMemorySize64;
                long peak = basePrivate;
                var stop = false;
                var sampler = new Thread(() =>
                {
                    using var q = Process.GetCurrentProcess();
                    while (!Volatile.Read(ref stop)) { q.Refresh(); peak = Math.Max(peak, q.PrivateMemorySize64); Thread.Sleep(2); }
                });
                sampler.Start();
                var sw = Stopwatch.StartNew();
                Parallel.ForEach(pictures, new ParallelOptions { MaxDegreeOfParallelism = c }, pic => CoverCacheJpeg.Encode(pic));
                sw.Stop();
                Volatile.Write(ref stop, true);
                sampler.Join();
                report.AppendLine($"  c={c} t={sw.ElapsedMilliseconds}ms peakPrivate+={(peak - basePrivate) / 1048576.0:0}MB");
            }
        }
        finally
        {
            CoverCacheJpeg.EncodeBudget = saved;
        }
        File.AppendAllText(Path.Combine(root, "results.txt"), report.ToString());
    }

    /// <summary>Managed bytes allocated by each step of reading one song's picture.</summary>
    [Fact]
    public void AllocationPerStep()
    {
        var root = Environment.GetEnvironmentVariable("NOCTIS_SCANMEM_PROBE");
        if (string.IsNullOrWhiteSpace(root)) return;
        var file = Directory.EnumerateFiles(root, "01.flac", SearchOption.AllDirectories).First();
        var size = new FileInfo(file).Length;
        var report = new StringBuilder($"== steps {DateTime.Now:HH:mm:ss} file={size / 1048576.0:0.0}MB\n");
        void Step(string name, Action run)
        {
            run(); // warm
            var before = GC.GetTotalAllocatedBytes(true);
            run();
            report.AppendLine($"  {name,-40} {(GC.GetTotalAllocatedBytes(true) - before) / 1048576.0:0.0} MB");
        }
        var md = new MetadataService();
        Step("File.Create(Average|PictureLazy)", () => { using var f = TagLib.File.Create(file, TagLib.ReadStyle.Average | TagLib.ReadStyle.PictureLazy); });
        Step("File.Create(default)", () => { using var f = TagLib.File.Create(file); });
        Step("..+ Pictures", () => { using var f = TagLib.File.Create(file, TagLib.ReadStyle.Average | TagLib.ReadStyle.PictureLazy); _ = f.Tag.Pictures; });
        Step("..+ Pictures[0].Data", () => { using var f = TagLib.File.Create(file, TagLib.ReadStyle.Average | TagLib.ReadStyle.PictureLazy); _ = f.Tag.Pictures[0].Data; });
        Step("..+ Pictures[0].Data.Data", () => { using var f = TagLib.File.Create(file, TagLib.ReadStyle.Average | TagLib.ReadStyle.PictureLazy); _ = f.Tag.Pictures[0].Data.Data; });
        Step("ReadTrackMetadata(path, out art)", () => md.ReadTrackMetadata(file, out _));
        Step("ExtractAlbumArt", () => md.ExtractAlbumArt(file));
        Step("ExtractEmbeddedArt", () => md.ExtractEmbeddedArt(file));
        var art = md.ExtractEmbeddedArt(file)!;
        Step("TrackArtwork.Fingerprint", () => TrackArtwork.Fingerprint(art));
        Step("CoverCacheJpeg.Encode", () => CoverCacheJpeg.Encode(art));
        {
            FullCompact();
            using var p = Process.GetCurrentProcess();
            p.Refresh();
            var basePrivate = p.PrivateMemorySize64;
            long peak = basePrivate;
            var stop = false;
            var sampler = new Thread(() =>
            {
                using var q = Process.GetCurrentProcess();
                while (!Volatile.Read(ref stop)) { q.Refresh(); peak = Math.Max(peak, q.PrivateMemorySize64); Thread.Sleep(2); }
            });
            sampler.Start();
            for (var i = 0; i < 5; i++) CoverCacheJpeg.Encode(art);
            Volatile.Write(ref stop, true);
            sampler.Join();
            report.AppendLine($"  {"Encode peak private above base",-40} {(peak - basePrivate) / 1048576.0:0.0} MB");
        }

        // The same picture in an MP3 (ID3v2) and an M4A.
        var scratch = Path.Combine(root, "steps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(scratch);
        try
        {
            var mp3 = ReplayGainWriteTests.CreateMp3WithId3v2Only(scratch);
            var m4a = Path.Combine(scratch, "a.m4a");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Audio", "alac_96k_tiny.m4a"), m4a);
            foreach (var path in new[] { mp3, m4a })
            {
                using (var f = TagLib.File.Create(path))
                {
                    f.Tag.Album = "Steps";
                    f.Tag.Pictures = new TagLib.IPicture[]
                    {
                        new TagLib.Picture(new TagLib.ByteVector(art)) { Type = TagLib.PictureType.FrontCover, MimeType = "image/png" }
                    };
                    TestTagFiles.Save(f);
                }
                var ext = Path.GetExtension(path);
                Step(ext + " ReadTrackMetadata(path, out art)", () => md.ReadTrackMetadata(path, out _));
                Step(ext + " ExtractAlbumArt", () => md.ExtractAlbumArt(path));
            }
        }
        finally
        {
            try { Directory.Delete(scratch, true); } catch { }
        }
        File.AppendAllText(Path.Combine(root, "results.txt"), report.ToString());
    }

    private static async Task<string> Measure(Func<Task> run)
    {
        FullCompact();
        using var proc = Process.GetCurrentProcess();
        proc.Refresh();
        var basePrivate = proc.PrivateMemorySize64;
        var baseHeap = GC.GetTotalMemory(false);
        var gen2 = GC.CollectionCount(2);
        var alloc = GC.GetTotalAllocatedBytes(true);
        var baseCommitted = GC.GetGCMemoryInfo().TotalCommittedBytes;
        long peakPrivate = basePrivate, peakHeap = baseHeap, peakLoh = 0, peakCommitted = baseCommitted;
        var stop = false;
        var sampler = new Thread(() =>
        {
            using var p = Process.GetCurrentProcess();
            while (!Volatile.Read(ref stop))
            {
                p.Refresh();
                peakPrivate = Math.Max(peakPrivate, p.PrivateMemorySize64);
                peakHeap = Math.Max(peakHeap, GC.GetTotalMemory(false));
                var info = GC.GetGCMemoryInfo();
                if (info.GenerationInfo.Length > 3) peakLoh = Math.Max(peakLoh, info.GenerationInfo[3].SizeBeforeBytes);
                peakCommitted = Math.Max(peakCommitted, info.TotalCommittedBytes);
                Thread.Sleep(20);
            }
        }) { IsBackground = true };
        sampler.Start();
        var sw = Stopwatch.StartNew();
        await run();
        var passMs = sw.ElapsedMilliseconds;
        // The background re-encodes the pass handed on count too (time and memory).
        CoverCacheConverter.WaitIdle(TimeSpan.FromMinutes(10));
        sw.Stop();
        Volatile.Write(ref stop, true);
        sampler.Join();
        proc.Refresh();
        var endPrivate = proc.PrivateMemorySize64;
        var allocated = GC.GetTotalAllocatedBytes(true) - alloc;
        var gen2s = GC.CollectionCount(2) - gen2;
        FullCompact();
        proc.Refresh();
        const double Mb = 1048576.0;
        var gcInfo = GC.GetGCMemoryInfo();
        return $"t={passMs}ms (re-encoded by {sw.ElapsedMilliseconds}ms) basePrivate={basePrivate / Mb:0}MB peakPrivate+={(peakPrivate - basePrivate) / Mb:0}MB " +
               $"endPrivate+={(endPrivate - basePrivate) / Mb:0}MB afterCompact+={(proc.PrivateMemorySize64 - basePrivate) / Mb:0}MB " +
               $"(gcCommitted={gcInfo.TotalCommittedBytes / Mb:0}MB heap={gcInfo.HeapSizeBytes / Mb:0}MB) " +
               $"peakHeap+={(peakHeap - baseHeap) / Mb:0}MB peakCommitted+={(peakCommitted - baseCommitted) / Mb:0}MB peakLoh={peakLoh / Mb:0}MB alloc={allocated / Mb:0}MB gen2={gen2s}";
    }

    private static void FullCompact()
    {
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
    }

    private static int CountFiles(string dir) => Directory.Exists(dir) ? Directory.GetFiles(dir).Length : 0;

    private static long DirSizeMb(string dir) =>
        Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1048576;

    /// <summary>Albums of FLACs, each album's songs carrying the same distinct 3000 px PNG.</summary>
    internal static void EnsureFixture(string music, int albums, int perAlbum)
    {
        var done = Path.Combine(music, "fixture.done");
        if (File.Exists(done)) return;
        if (Directory.Exists(music)) Directory.Delete(music, true);
        Directory.CreateDirectory(music);
        Parallel.For(0, albums, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, i =>
        {
            var dir = Path.Combine(music, $"Album {i:000}");
            Directory.CreateDirectory(dir);
            // 5-12 MB: the noise amplitude sets how badly it compresses.
            var png = NoisyPng(seed: i, amplitude: 3 + i % 8);
            for (var n = 1; n <= perAlbum; n++)
            {
                var scratch = Path.Combine(dir, "scratch" + n);
                Directory.CreateDirectory(scratch);
                var path = Path.Combine(dir, $"{n:00}.flac");
                File.Move(ReplayGainWriteTests.CreateFlac(scratch), path);
                Directory.Delete(scratch);
                using var f = TagLib.File.Create(path);
                f.Tag.Title = $"Song {n}";
                f.Tag.Performers = new[] { $"Artist {i:000}" };
                f.Tag.AlbumArtists = new[] { $"Artist {i:000}" };
                f.Tag.Album = $"Album {i:000}";
                f.Tag.Track = (uint)n;
                f.Tag.Pictures = new TagLib.IPicture[]
                {
                    new TagLib.Picture(new TagLib.ByteVector(png)) { Type = TagLib.PictureType.FrontCover, MimeType = "image/png" }
                };
                TestTagFiles.Save(f);
            }
        });
        File.WriteAllText(done, "ok");
    }

    internal static byte[] NoisyPng(int seed, int amplitude, int size = 3000)
    {
        var rng = new Random(seed);
        using var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, SKAlphaType.Opaque));
        var buffer = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var o = (y * size + x) * 4;
                buffer[o] = (byte)Math.Min(255, x * 200 / size + rng.Next(amplitude) + seed % 40);
                buffer[o + 1] = (byte)Math.Min(255, y * 200 / size + rng.Next(amplitude));
                buffer[o + 2] = (byte)Math.Min(255, (x + y) * 100 / size + rng.Next(amplitude));
                buffer[o + 3] = 255;
            }
        }
        System.Runtime.InteropServices.Marshal.Copy(buffer, 0, bitmap.GetPixels(), buffer.Length);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>Counts every file open the scan and the cover passes make for tags or pictures.</summary>
    private sealed class CountingMetadata : MetadataService, IMetadataService
    {
        public int TagReads, AlbumArtReads, EmbeddedReads;

        public void Reset() { TagReads = 0; AlbumArtReads = 0; EmbeddedReads = 0; }

        Track? IMetadataService.ReadTrackMetadata(string filePath, out byte[]? embeddedArt)
        {
            Interlocked.Increment(ref TagReads);
            return ReadTrackMetadata(filePath, out embeddedArt);
        }

        Track? IMetadataService.ReadTrackMetadata(ScanEntry entry, out byte[]? embeddedArt)
        {
            Interlocked.Increment(ref TagReads);
            return ReadTrackMetadata(entry, out embeddedArt);
        }

        Track? IMetadataService.ReadTrackMetadata(ScanEntry entry, Func<Track, bool> wantArt, System.Buffers.ArrayPool<byte> pool,
            out PictureBytes? embeddedArt, out string? artFingerprint)
        {
            Interlocked.Increment(ref TagReads);
            return ReadTrackMetadata(entry, wantArt, pool, out embeddedArt, out artFingerprint);
        }

        byte[]? IMetadataService.ExtractAlbumArt(string filePath)
        {
            Interlocked.Increment(ref AlbumArtReads);
            return ExtractAlbumArt(filePath);
        }

        PictureBytes? IMetadataService.ExtractAlbumArt(string filePath, System.Buffers.ArrayPool<byte> pool)
        {
            Interlocked.Increment(ref AlbumArtReads);
            return ExtractAlbumArt(filePath, pool);
        }

        byte[]? IMetadataService.ExtractEmbeddedArt(string filePath)
        {
            Interlocked.Increment(ref EmbeddedReads);
            return ExtractEmbeddedArt(filePath);
        }
    }

    private sealed class NullAudit : IAuditTrailService
    {
        public Task AppendAsync(AuditEvent auditEvent, CancellationToken ct = default) => Task.CompletedTask;
    }
}
