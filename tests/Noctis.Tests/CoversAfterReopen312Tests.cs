using Noctis.Models;
using Noctis.Services;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #312: "album covers stop loading when I reopen the app, restarting does not help, only
/// deleting the data folder does". Each test runs the real cycle on a throwaway data folder: a
/// library whose songs carry their cover, one app session, the services let go, and new ones
/// opened on the same folder the way the next start does (library load, the startup passes),
/// asserting that every album points at a cover file that decodes.
/// </summary>
[Collection("MetadataServiceStatics")]
public class CoversAfterReopen312Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "covers312", Guid.NewGuid().ToString("N"));
    private string DataDir => Path.Combine(_root, "data");
    private string MusicDir => Path.Combine(_root, "music");

    public CoversAfterReopen312Tests() => Directory.CreateDirectory(MusicDir);

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static byte[] PicturePng(byte shade)
    {
        using var bmp = new SKBitmap(new SKImageInfo(64, 64, SKColorType.Rgba8888, SKAlphaType.Opaque));
        bmp.Erase(new SKColor(shade, 40, 90));
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>A real WAV whose tag carries <paramref name="picture"/> as its front cover.</summary>
    private Track Song(string album, int number, byte[]? picture)
    {
        var path = Path.Combine(MusicDir, album, $"{number:00}.wav");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var fs = File.Create(path))
            SilentWavFile.Write(fs, seconds: 1, sampleRate: 8000, channels: 1);
        using (var f = TagLib.File.Create(path))
        {
            f.Tag.Album = album;
            f.Tag.Performers = ["Artist 312"];
            f.Tag.AlbumArtists = ["Artist 312"];
            f.Tag.Track = (uint)number;
            if (picture != null)
                f.Tag.Pictures = [new TagLib.Picture(new TagLib.ByteVector(picture)) { Type = TagLib.PictureType.FrontCover, MimeType = "image/png" }];
            TestTagFiles.Save(f);
        }
        var info = new FileInfo(path);
        return new Track
        {
            Id = Guid.NewGuid(),
            FilePath = path,
            Title = $"Song {number}",
            Artist = "Artist 312",
            AlbumArtist = "Artist 312",
            Album = album,
            AlbumId = Track.ComputeAlbumId("Artist 312", album),
            TrackNumber = number,
            Duration = TimeSpan.FromSeconds(1),
            FileSize = info.Length,
            LastModified = info.LastWriteTimeUtc,
            DateAdded = DateTime.UtcNow,
            SourceType = SourceType.Local,
        };
    }

    private async Task SetUpLibraryAsync(IEnumerable<Track> tracks)
    {
        var persistence = new PersistenceService(DataDir);
        // Schema current: the one-time tag re-reads of an older library stay out of these sessions.
        await persistence.SaveSettingsAsync(new AppSettings { MetadataSchemaVersion = int.MaxValue });
        await persistence.SaveLibraryAsync(tracks.ToList());
    }

    /// <summary>One app session on the data folder: load, then the startup passes.</summary>
    private sealed class Session
    {
        public required PersistenceService Persistence { get; init; }
        public required LibraryService Library { get; init; }
    }

    private Session Open()
    {
        var persistence = new PersistenceService(DataDir);
        var library = new LibraryService(new MetadataService(), persistence, new SqliteLibraryIndexService(persistence),
            new NoctisAccountLibraryTests.NoOpAudit());
        return new Session { Persistence = persistence, Library = library };
    }

    private async Task RunAsync(Session s)
    {
        await s.Library.LoadAsync();
        if (s.Library.BackgroundInit is { } init) await init;
        await WaitForIndexCacheWritesAsync();
    }

    /// <summary>indexes.json is written in the background after each rebuild; the next session
    /// must see the last one, as the next launch would.</summary>
    private async Task WaitForIndexCacheWritesAsync()
    {
        var path = Path.Combine(DataDir, "indexes.json");
        var last = DateTime.MinValue;
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(50);
            var now = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
            if (now == last && i >= 4) break;
            last = now;
        }
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    private static void AssertEveryAlbumShowsItsCover(LibraryService library, int albums)
    {
        Assert.Equal(albums, library.Albums.Count);
        foreach (var album in library.Albums)
        {
            Assert.False(string.IsNullOrEmpty(album.ArtworkPath), $"{album.Name}: no cover path");
            using var bmp = SKBitmap.Decode(album.ArtworkPath);
            Assert.NotNull(bmp);
            Assert.All(album.Tracks, t => Assert.Equal(album.ArtworkPath, t.AlbumArtworkPath));
        }
    }

    [Fact]
    public async Task Baseline_CoversExtractedInOneSession_ShowAfterEveryReopen()
    {
        await SetUpLibraryAsync([Song("One", 1, PicturePng(10)), Song("One", 2, PicturePng(10)), Song("Two", 1, PicturePng(200))]);

        await RunAsync(Open());
        for (var restart = 0; restart < 2; restart++)
        {
            var s = Open();
            await RunAsync(s);
            AssertEveryAlbumShowsItsCover(s.Library, 2);
        }
    }

    /// <summary>
    /// A cover file left empty (the computer lost power right after a cover was written: the
    /// rename was on disk, its bytes were not). It counted as a cover, so no pass ever wrote it
    /// again. The next start writes it again from the song.
    /// </summary>
    [Fact]
    public async Task AnEmptyCoverFile_IsWrittenAgainFromTheSong_AtTheNextStart()
    {
        await SetUpLibraryAsync([Song("One", 1, PicturePng(10)), Song("Two", 1, PicturePng(200))]);
        var first = Open();
        await RunAsync(first);
        AssertEveryAlbumShowsItsCover(first.Library, 2);
        var emptied = first.Library.Albums[0].ArtworkPath!;
        File.WriteAllBytes(emptied, []);

        var next = Open();
        await RunAsync(next);
        AssertEveryAlbumShowsItsCover(next.Library, 2);
        Assert.True(new FileInfo(emptied).Length > 0);
    }

    /// <summary>
    /// A cover file that is there but holds no picture the decoder reads: the app reports it when a
    /// tile fails to decode it (ArtworkCache.Undecodable) and the library writes it again from the
    /// song. A song whose own picture cannot be decoded either is not rewritten again and again.
    /// </summary>
    [Fact]
    public async Task ADamagedCoverFile_IsWrittenAgainFromTheSong_WhenRepaired()
    {
        await SetUpLibraryAsync([Song("One", 1, PicturePng(10))]);
        var s = Open();
        await RunAsync(s);
        var path = s.Library.Albums.Single().ArtworkPath!;
        File.WriteAllBytes(path, new byte[4096]);   // zero-filled: a write the disk never finished

        Assert.True(await s.Library.RepairCoverAsync(path));
        AssertEveryAlbumShowsItsCover(s.Library, 1);
        // The cover now holds what the song holds: nothing to repair.
        Assert.False(await s.Library.RepairCoverAsync(path));
        // Not an album cover of this library: left alone.
        Assert.False(await s.Library.RepairCoverAsync(Path.Combine(DataDir, "artwork", $"{Guid.NewGuid()}.jpg")));
        Assert.False(await s.Library.RepairCoverAsync(Path.Combine(_root, "elsewhere.jpg")));
        await WaitForIndexCacheWritesAsync();
    }

    /// <summary>
    /// The app closed while the startup artwork heal was saving covers (the covers fill in live
    /// while it runs). The cover files were on disk, but indexes.json still said "no cover" for
    /// those albums: the launch fast path took that word without looking at the folder, and the
    /// heal skips every album whose cover file exists, so nothing rebuilt the index. Every later
    /// start showed those albums without a cover, until the data folder was deleted.
    /// </summary>
    [Fact]
    public async Task ClosedWhileTheHealSavedACover_TheCoverShowsAtEveryLaterStart()
    {
        await SetUpLibraryAsync([Song("One", 1, PicturePng(10)), Song("One", 2, PicturePng(10))]);

        // Session 1: the app closes right after the heal wrote the album's cover.
        var first = Open();
        var coverDir = Path.Combine(DataDir, "artwork");
        void CloseApp(string path)
        {
            if (path.StartsWith(coverDir, StringComparison.OrdinalIgnoreCase))
                _ = first.Library.PauseActiveScanForShutdownAsync(TimeSpan.Zero);
        }
        PersistenceService.ArtworkSaved += CloseApp;
        try { await RunAsync(first); }
        finally { PersistenceService.ArtworkSaved -= CloseApp; }
        var albumId = first.Library.Albums.Single().Id;
        Assert.True(File.Exists(first.Persistence.GetArtworkPath(albumId)), "the heal saved the cover before the close");

        for (var restart = 0; restart < 2; restart++)
        {
            var s = Open();
            await RunAsync(s);
            AssertEveryAlbumShowsItsCover(s.Library, 1);
        }
    }
}
