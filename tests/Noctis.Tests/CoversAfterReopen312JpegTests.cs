using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #312 with the 1.8.0 cover cache as the app runs it: covers kept as JPEG
/// (<see cref="CoverCacheJpeg"/>, re-encoded in the background by <see cref="CoverCacheConverter"/>),
/// the one-time pass over an older cache (<see cref="CoverCacheMigration"/>) and the shared-file pass
/// (<see cref="SharedTrackCovers"/>) that run on a later start, in a data folder whose path has
/// Spanish letters in it (a Windows account named "Jesús Peña"). Every album must still point at a
/// cover the app's own decoder reads, at every start.
/// </summary>
[Collection("CoverCacheEncoder global")]
public class CoversAfterReopen312JpegTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "covers312jpeg", Guid.NewGuid().ToString("N"));
    private string DataDir => Path.Combine(_root, "Jesús Peña", "AppData", "Noctis");
    private string MusicDir => Path.Combine(_root, "Música");

    public CoversAfterReopen312JpegTests() => Directory.CreateDirectory(MusicDir);

    public void Dispose()
    {
        PersistenceService.CoverCacheEncoder = null;
        PersistenceService.CoverCacheDeferral = null;
        CoverCacheConverter.WaitIdle(TimeSpan.FromSeconds(10));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    /// <summary>A lossless photo-like cover (gradient and grain) of several hundred KB, as rips carry.</summary>
    private static byte[] PhotoPng(int seed)
    {
        var rnd = new Random(seed);
        using var bmp = new SKBitmap(new SKImageInfo(600, 600, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(bmp))
        {
            using var shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(600, 600),
                [new SKColor((byte)(seed * 37), 60, 120), new SKColor(220, 140, 60)], SKShaderTileMode.Clamp);
            using var paint = new SKPaint { Shader = shader };
            canvas.DrawRect(0, 0, 600, 600, paint);
        }
        var bytes = bmp.Bytes;
        for (var i = 0; i < bytes.Length; i += 4)
        {
            var n = rnd.Next(-6, 7);
            for (var c = 0; c < 3; c++) bytes[i + c] = (byte)Math.Clamp(bytes[i + c] + n, 0, 255);
            bytes[i + 3] = 255;
        }
        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, bmp.GetPixels(), bytes.Length);
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private Track Song(string album, int number, byte[] picture)
    {
        var path = Path.Combine(MusicDir, album, $"{number:00}.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var fs = File.Create(path))
            SilentWavFile.Write(fs, seconds: 1, sampleRate: 8000, channels: 1);
        using (var f = TagLib.File.Create(path))
        {
            f.Tag.Album = album;
            f.Tag.Performers = ["Artista"];
            f.Tag.AlbumArtists = ["Artista"];
            f.Tag.Track = (uint)number;
            f.Tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector(picture)) { Type = TagLib.PictureType.FrontCover, MimeType = "image/png" }];
            TestTagFiles.Save(f);
        }
        var info = new FileInfo(path);
        return new Track
        {
            Id = Guid.NewGuid(), FilePath = path, Title = $"Canción {number}", Artist = "Artista", AlbumArtist = "Artista",
            Album = album, AlbumId = Track.ComputeAlbumId("Artista", album), TrackNumber = number,
            Duration = TimeSpan.FromSeconds(1), FileSize = info.Length, LastModified = info.LastWriteTimeUtc,
            DateAdded = DateTime.UtcNow, SourceType = SourceType.Local,
        };
    }

    private async Task<LibraryService> RunSessionAsync()
    {
        var persistence = new PersistenceService(DataDir);
        var library = new LibraryService(new MetadataService(), persistence, new SqliteLibraryIndexService(persistence),
            new NoctisAccountLibraryTests.NoOpAudit());
        await library.LoadAsync();
        if (library.BackgroundInit is { } init) await init;
        Assert.True(CoverCacheConverter.WaitIdle(TimeSpan.FromSeconds(30)));
        // indexes.json is written in the background after a rebuild.
        await Task.Delay(500);
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        return library;
    }

    /// <summary>The startup passes of MainWindowViewModel, run to the end (they start two minutes in).</summary>
    private void RunStartupCoverPasses()
    {
        var artwork = Path.Combine(DataDir, "artwork");
        var tracks = Path.Combine(artwork, "tracks");
        foreach (var folder in new[] { tracks, artwork })
            CoverCacheMigration.Run(folder, CancellationToken.None);
        foreach (var folder in new[] { tracks, artwork })
            SharedTrackCovers.Run(folder, CancellationToken.None);
    }

    private static void AssertEveryAlbumShowsItsCover(LibraryService library, int albums)
    {
        Assert.Equal(albums, library.Albums.Count);
        foreach (var album in library.Albums)
        {
            Assert.False(string.IsNullOrEmpty(album.ArtworkPath), $"{album.Name}: no cover path");
            using var tile = SkiaArtworkDecoder.DecodeToWidth(album.ArtworkPath, 200);
            Assert.NotNull(tile);
            Assert.Equal(200, tile.Width);
        }
    }

    [Fact]
    public async Task CoversKeptAsJpeg_ThroughTheStartupPasses_ShowAtEveryStart_InAFolderWithSpanishLetters()
    {
        PersistenceService.CoverCacheEncoder = CoverCacheJpeg.Encode;
        PersistenceService.CoverCacheDeferral = CoverCacheConverter.Enqueue;
        var shared = PhotoPng(3);
        var tracks = new List<Track> { Song("Uno", 1, PhotoPng(1)), Song("Uno", 2, PhotoPng(1)), Song("Dos", 1, shared), Song("Tres", 1, shared) };
        var persistence = new PersistenceService(DataDir);
        await persistence.SaveSettingsAsync(new AppSettings { MetadataSchemaVersion = int.MaxValue });
        await persistence.SaveLibraryAsync(tracks);

        var first = await RunSessionAsync();
        AssertEveryAlbumShowsItsCover(first, 3);
        // Stored as it came by the heal, then re-encoded in the background: a stamped JPEG now.
        Assert.All(first.Albums, a => Assert.NotNull(CoverCacheStamp.ReadFile(a.ArtworkPath!)));

        for (var start = 0; start < 2; start++)
        {
            var next = await RunSessionAsync();
            RunStartupCoverPasses();
            AssertEveryAlbumShowsItsCover(next, 3);
        }
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(DataDir, "artwork"), "*.tmp"));
    }

    /// <summary>
    /// A cache written by 1.7.x (pictures as they came) meets 1.8.0's one-time conversion on the next
    /// start while a cover is open in the app (a decode holding the file without sharing delete):
    /// that cover is left as it is, the others are converted, and every album still shows its cover.
    /// </summary>
    [Fact]
    public async Task AnOlderCache_ConvertedWhileACoverIsOpen_KeepsEveryCover()
    {
        var tracks = new List<Track> { Song("Uno", 1, PhotoPng(4)), Song("Dos", 1, PhotoPng(5)) };
        var persistence = new PersistenceService(DataDir);
        await persistence.SaveSettingsAsync(new AppSettings { MetadataSchemaVersion = int.MaxValue });
        await persistence.SaveLibraryAsync(tracks);

        // 1.7.x: no encoder, covers stored byte for byte.
        var old = await RunSessionAsync();
        AssertEveryAlbumShowsItsCover(old, 2);
        Assert.All(old.Albums, a => Assert.Null(CoverCacheStamp.ReadFile(a.ArtworkPath!)));

        // 1.8.0 starts: the conversion runs while the first cover is held open.
        PersistenceService.CoverCacheEncoder = CoverCacheJpeg.Encode;
        PersistenceService.CoverCacheDeferral = CoverCacheConverter.Enqueue;
        var next = await RunSessionAsync();
        var held = next.Albums[0].ArtworkPath!;
        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
            CoverCacheMigration.Run(Path.Combine(DataDir, "artwork"), CancellationToken.None);
        SharedTrackCovers.Run(Path.Combine(DataDir, "artwork"), CancellationToken.None);
        AssertEveryAlbumShowsItsCover(next, 2);
        // Only Windows refuses to replace a file that is open; elsewhere the held cover is converted too.
        if (OperatingSystem.IsWindows()) Assert.Null(CoverCacheStamp.ReadFile(held));
        Assert.NotNull(CoverCacheStamp.ReadFile(next.Albums[1].ArtworkPath!));

        var last = await RunSessionAsync();
        AssertEveryAlbumShowsItsCover(last, 2);
    }
}
