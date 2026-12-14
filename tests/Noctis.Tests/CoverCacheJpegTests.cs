using System.Security.Cryptography;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Covers kept in the cache as JPEG (12-14: the owner's cache held 1,341 embedded pictures as they
/// came, 3000 px PNGs, 12.4 GB). What must hold: a picture that loses nothing to see is stored as
/// a JPEG of the same size, everything else as it came; the stored file still says which picture
/// it was made from, so a rescan does not rewrite it (GitHub #224) and per-song covers still find
/// their picture; an existing cache is converted once, a file at a time, and shared files stay shared.
/// </summary>
[Collection("CoverCacheEncoder global")]
public class CoverCacheJpegTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "coverjpeg-" + Guid.NewGuid().ToString("N"));

    public CoverCacheJpegTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        PersistenceService.CoverCacheEncoder = null;
        HardLinks.Enabled = true;
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ── Pictures ──

    /// <summary>A photo-like picture (gradient, soft shapes, grain), as lossless rips carry.</summary>
    private static SKBitmap Photo(int size, int seed, SKAlphaType alpha = SKAlphaType.Opaque, SKColorSpace? space = null)
    {
        var rnd = new Random(seed);
        var bmp = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, alpha, space));
        using (var canvas = new SKCanvas(bmp))
        {
            using var shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(size, size),
                [new SKColor(40, 60, 120), new SKColor(220, 140, 60), new SKColor(30, 20, 40)], SKShaderTileMode.Clamp);
            using var bg = new SKPaint { Shader = shader };
            canvas.DrawRect(0, 0, size, size, bg);
            for (var i = 0; i < 12; i++)
            {
                using var p = new SKPaint { Color = new SKColor((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256)), IsAntialias = true };
                canvas.DrawCircle(rnd.Next(size), rnd.Next(size), rnd.Next(size / 20, size / 5), p);
            }
        }
        var bytes = bmp.Bytes;
        for (var i = 0; i < bytes.Length; i += 4)
        {
            var n = rnd.Next(-6, 7);
            bytes[i] = (byte)Math.Clamp(bytes[i] + n, 0, 255);
            bytes[i + 1] = (byte)Math.Clamp(bytes[i + 1] + n, 0, 255);
            bytes[i + 2] = (byte)Math.Clamp(bytes[i + 2] + n, 0, 255);
            bytes[i + 3] = 255;
        }
        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, bmp.GetPixels(), bytes.Length);
        return bmp;
    }

    private static byte[] Png(SKBitmap bmp)
    {
        using var data = bmp.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    private static byte[] PhotoPng(int seed, int size = 700)
    {
        using var bmp = Photo(size, seed);
        return Png(bmp);
    }

    private static byte[] Jpeg(int seed)
    {
        using var bmp = Photo(700, seed);
        using var data = bmp.Encode(SKEncodedImageFormat.Jpeg, 95);
        return data.ToArray();
    }

    private static (int W, int H, SKEncodedImageFormat Format) Describe(byte[] image)
    {
        using var data = SKData.CreateCopy(image);
        using var codec = SKCodec.Create(data);
        Assert.NotNull(codec);
        return (codec.Info.Width, codec.Info.Height, codec.EncodedFormat);
    }

    private static double Psnr(byte[] a, byte[] b)
    {
        using var x = SKBitmap.Decode(a);
        using var y = SKBitmap.Decode(b);
        Assert.Equal(x.Width, y.Width);
        Assert.Equal(x.Height, y.Height);
        double sum = 0;
        long n = 0;
        for (var py = 0; py < x.Height; py += 3)
        for (var px = 0; px < x.Width; px += 3)
        {
            var c = x.GetPixel(px, py);
            var d = y.GetPixel(px, py);
            sum += Math.Pow(c.Red - d.Red, 2) + Math.Pow(c.Green - d.Green, 2) + Math.Pow(c.Blue - d.Blue, 2);
            n += 3;
        }
        var mse = sum / n;
        return mse == 0 ? 99 : 10 * Math.Log10(255 * 255 / mse);
    }

    // ── The stamp ──

    [Fact]
    public void AStampedJpeg_NamesItsSource_AndStaysTheSamePicture()
    {
        var jpeg = Jpeg(1);
        var source = TrackArtwork.Fingerprint(PhotoPng(2))!;

        var stamped = CoverCacheStamp.Stamp(jpeg, source);

        Assert.Equal(source, CoverCacheStamp.Read(stamped));
        Assert.Equal(source, CoverCacheStamp.SourceFingerprint(stamped));
        Assert.True(CoverCacheStamp.IsJpeg(stamped));
        // JFIF's own header stays first, the comment comes straight after it.
        Assert.Equal(jpeg.AsSpan(0, 4).ToArray(), stamped.AsSpan(0, 4).ToArray());
        Assert.Equal(Describe(jpeg), Describe(stamped));
        Assert.Equal(99, Psnr(jpeg, stamped));

        using var stream = new MemoryStream();
        Assert.True(CoverCacheStamp.WriteStamped(stream, jpeg, source));
        Assert.Equal(stamped, stream.ToArray());
    }

    [Fact]
    public void ACoverKeptAsItCame_IsItsOwnIdentity()
    {
        var jpeg = Jpeg(3);
        var png = PhotoPng(4);
        Assert.Null(CoverCacheStamp.Read(jpeg));
        Assert.Null(CoverCacheStamp.Read(png));
        Assert.Equal(TrackArtwork.Fingerprint(jpeg), CoverCacheStamp.SourceFingerprint(jpeg));
        Assert.Equal(TrackArtwork.Fingerprint(png), CoverCacheStamp.SourceFingerprint(png));
        Assert.Null(CoverCacheStamp.SourceFingerprint(null));
        // Not a JPEG, or not a fingerprint: nothing is stamped.
        Assert.Same(png, CoverCacheStamp.Stamp(png, TrackArtwork.Fingerprint(jpeg)!));
        Assert.Same(jpeg, CoverCacheStamp.Stamp(jpeg, "abc"));
        // A comment that only looks like ours.
        var fake = CoverCacheStamp.Stamp(jpeg, new string('z', 40));
        Assert.Null(CoverCacheStamp.Read(fake));
    }

    // ── What is stored ──

    [Fact]
    public void ALosslessPhoto_IsStoredAsAJpegOfTheSameSize_NamingItsSource()
    {
        var png = PhotoPng(5);

        var stored = CoverCacheJpeg.Encode(png);

        Assert.NotSame(png, stored);
        Assert.Equal((700, 700, SKEncodedImageFormat.Jpeg), Describe(stored));
        Assert.True(stored.Length < png.Length * CoverCacheJpeg.MaxRatio, $"{stored.Length} of {png.Length}");
        Assert.Equal(TrackArtwork.Fingerprint(png), CoverCacheStamp.Read(stored));
        Assert.True(Psnr(png, stored) > 36, $"PSNR {Psnr(png, stored):F1} dB");
        // The same picture gives the same file (shared cover files compare bytes).
        Assert.Equal(stored, CoverCacheJpeg.Encode(png));
    }

    [Fact]
    public void AnRgbaPictureWithNoTransparentPixel_IsStoredAsAJpeg()
    {
        using var bmp = Photo(700, 6, SKAlphaType.Unpremul);
        var png = Png(bmp);
        using (var data = SKData.CreateCopy(png))
        using (var codec = SKCodec.Create(data))
            Assert.NotEqual(SKAlphaType.Opaque, codec.Info.AlphaType);   // the file does carry an alpha channel

        Assert.Equal(SKEncodedImageFormat.Jpeg, Describe(CoverCacheJpeg.Encode(png)).Format);
    }

    [Fact]
    public void WhatAJpegWouldChange_IsStoredAsItCame()
    {
        // A JPEG already.
        var jpeg = Jpeg(7);
        Assert.Same(jpeg, CoverCacheJpeg.Encode(jpeg));

        // Transparency.
        using var bmp = Photo(700, 8, SKAlphaType.Unpremul);
        bmp.SetPixel(10, 10, new SKColor(0, 0, 0, 0));
        var transparent = Png(bmp);
        Assert.Same(transparent, CoverCacheJpeg.Encode(transparent));

        // Small.
        var small = PhotoPng(9, 100);
        Assert.True(small.Length < CoverCacheJpeg.MinSourceBytes);
        Assert.Same(small, CoverCacheJpeg.Encode(small));

        // Not an image.
        var noise = new byte[300_000];
        new Random(10).NextBytes(noise);
        Assert.Same(noise, CoverCacheJpeg.Encode(noise));

        // Flat art a PNG already holds in less than the JPEG would take.
        using var flat = new SKBitmap(new SKImageInfo(1600, 1600, SKColorType.Rgba8888, SKAlphaType.Opaque));
        flat.Erase(new SKColor(200, 30, 30));
        var flatPng = Png(flat);
        var storedFlat = CoverCacheJpeg.Encode(flatPng);
        Assert.True(ReferenceEquals(storedFlat, flatPng) || storedFlat.Length < flatPng.Length * CoverCacheJpeg.MaxRatio);
    }

    [Fact]
    public void AWideGamutPicture_KeepsItsColourSpace_OrStaysAsItCame()
    {
        using var p3 = SKColorSpace.CreateRgb(SKColorSpaceTransferFn.Srgb, SKColorSpaceXyz.DisplayP3);
        using var bmp = Photo(700, 11, SKAlphaType.Opaque, p3);
        var png = Png(bmp);
        using var data = SKData.CreateCopy(png);
        using var codec = SKCodec.Create(data);
        Assert.False(codec.Info.ColorSpace.IsSrgb);   // the PNG carries the profile

        var stored = CoverCacheJpeg.Encode(png);

        if (ReferenceEquals(stored, png)) return;   // kept: nothing lost
        using var storedData = SKData.CreateCopy(stored);
        using var storedCodec = SKCodec.Create(storedData);
        Assert.False(storedCodec.Info.ColorSpace.IsSrgb);
        // The space the PNG's own profile reads as (a profile round trip rounds the last digits
        // of the one built above).
        Assert.True(SKColorSpace.Equal(codec.Info.ColorSpace, storedCodec.Info.ColorSpace));
        Assert.Equal(SKEncodedImageFormat.Jpeg, storedCodec.EncodedFormat);
    }

    // ── What asks "is this the file's picture?" ──

    [Fact]
    public void TheScan_SeesAReencodedCoverAsThePictureItWasMadeFrom()
    {
        var png = PhotoPng(12);
        var other = PhotoPng(13);
        var path = Path.Combine(_dir, "album.jpg");
        File.WriteAllBytes(path, CoverCacheJpeg.Encode(png));

        Assert.True(CoverCacheStamp.HoldsSource(path, png));       // #224: a rewritten file with the same picture
        Assert.False(CoverCacheStamp.HoldsSource(path, other));    // a new picture replaces it
        Assert.Equal(TrackArtwork.Fingerprint(png), CoverCacheStamp.SourceFingerprintOfFile(path));
        Assert.Equal(TrackArtwork.Fingerprint(png), CoverCacheStamp.ReadFile(path));

        // A cover stored as it came (a JPEG source, or a cache from before): its bytes decide.
        var jpeg = Jpeg(14);
        var asCame = Path.Combine(_dir, "ascame.jpg");
        File.WriteAllBytes(asCame, jpeg);
        Assert.True(CoverCacheStamp.HoldsSource(asCame, jpeg));
        Assert.False(CoverCacheStamp.HoldsSource(asCame, Jpeg(15)));
        Assert.Equal(TrackArtwork.Fingerprint(jpeg), CoverCacheStamp.SourceFingerprintOfFile(asCame));
        Assert.Null(CoverCacheStamp.ReadFile(asCame));

        Assert.False(CoverCacheStamp.HoldsSource(Path.Combine(_dir, "missing.jpg"), png));
        Assert.Null(CoverCacheStamp.SourceFingerprintOfFile(Path.Combine(_dir, "missing.jpg")));
    }

    [Fact]
    public void EditInfosDownload_GetsTheFilesOwnPicture_NotTheCachesCopy()
    {
        var png = PhotoPng(50);
        var path = Path.Combine(_dir, "album.jpg");
        File.WriteAllBytes(path, CoverCacheJpeg.Encode(png));

        Assert.Same(png, CoverCacheStamp.SourceOf(path, () => png));
        // The file carries another picture now, none, or cannot be read: the cached copy is all there is.
        Assert.Null(CoverCacheStamp.SourceOf(path, () => PhotoPng(51)));
        Assert.Null(CoverCacheStamp.SourceOf(path, () => null));
        Assert.Null(CoverCacheStamp.SourceOf(path, () => throw new IOException("in use")));
        // A cover stored as it came is the original already.
        var jpeg = Jpeg(52);
        var asCame = Path.Combine(_dir, "ascame.jpg");
        File.WriteAllBytes(asCame, jpeg);
        var asked = false;
        Assert.Null(CoverCacheStamp.SourceOf(asCame, () => { asked = true; return jpeg; }));
        Assert.False(asked);
    }

    [Fact]
    public void SavingACover_GoesThroughTheEncoder_AlbumAndPerSong()
    {
        var png = PhotoPng(16);
        var persistence = new PersistenceService(Path.Combine(_dir, "data"));
        IPersistenceService asInterface = persistence;
        var album = Guid.NewGuid();
        var track = Guid.NewGuid();

        // No encoder (the phone app, the server): as it came.
        persistence.SaveArtwork(album, png);
        Assert.Equal(png, File.ReadAllBytes(persistence.GetArtworkPath(album)));

        PersistenceService.CoverCacheEncoder = CoverCacheJpeg.Encode;
        persistence.SaveArtwork(album, png);
        asInterface.SaveTrackArtwork(track, png);

        foreach (var path in new[] { persistence.GetArtworkPath(album), asInterface.GetTrackArtworkPath(track) })
        {
            var stored = File.ReadAllBytes(path);
            Assert.Equal(SKEncodedImageFormat.Jpeg, Describe(stored).Format);
            Assert.Equal(TrackArtwork.Fingerprint(png), CoverCacheStamp.Read(stored));
            Assert.True(CoverCacheStamp.HoldsSource(path, png));
        }
        // An encoder that throws or returns nothing costs nothing: the picture is stored as it came.
        PersistenceService.CoverCacheEncoder = (_, _) => throw new InvalidOperationException();
        persistence.SaveArtwork(album, png);
        Assert.Equal(png, File.ReadAllBytes(persistence.GetArtworkPath(album)));
        PersistenceService.CoverCacheEncoder = (_, _) => false;
        persistence.SaveArtwork(album, png);
        Assert.Equal(png, File.ReadAllBytes(persistence.GetArtworkPath(album)));
    }

    [Fact]
    public void ASongWithAPictureAnotherSongsReencodedCoverHolds_SharesThatFile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "hard links: Windows only");
        var png = PhotoPng(17);
        var hash = TrackArtwork.Fingerprint(png);
        var persistence = new PersistenceService(Path.Combine(_dir, "data"));
        IPersistenceService p = persistence;
        PersistenceService.CoverCacheEncoder = CoverCacheJpeg.Encode;
        var first = new Track { Id = Guid.NewGuid(), ArtworkHash = hash };
        var second = new Track { Id = Guid.NewGuid(), ArtworkHash = hash };
        p.SaveTrackArtwork(first.Id, png);
        var firstPath = p.GetTrackArtworkPath(first.Id);
        var secondPath = p.GetTrackArtworkPath(second.Id);

        var index = new SharedCoverIndex(persistence, [first, second], new HashSet<string>(StringComparer.OrdinalIgnoreCase) { firstPath });

        Assert.True(index.TryLink(hash, secondPath));
        Assert.True(HardLinks.SameFile(firstPath, secondPath));
        // A song with another picture does not take it.
        Assert.False(index.TryLink(TrackArtwork.Fingerprint(PhotoPng(18)), Path.Combine(_dir, "other.jpg")));
    }

    // ── A cache from before ──

    private string CacheFile(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name + ".jpg");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void AnOldCache_IsConvertedOnce_SharedFilesStayShared_AndTheRestStaysAsItCame()
    {
        var png = PhotoPng(19);
        var a = CacheFile("a", png);
        var b = CacheFile("b", png);                       // the same picture under a second name
        var other = CacheFile("c", PhotoPng(20));
        var jpegBytes = Jpeg(21);
        var jpeg = CacheFile("d", jpegBytes);
        using var bmp = Photo(700, 22, SKAlphaType.Unpremul);
        bmp.SetPixel(1, 1, new SKColor(0, 0, 0, 0));
        var transparentBytes = Png(bmp);
        var transparent = CacheFile("e", transparentBytes);
        Directory.CreateDirectory(Path.Combine(_dir, "tracks"));
        var nested = Path.Combine(_dir, "tracks", "n.jpg");
        File.WriteAllBytes(nested, png);                   // a subfolder is another run's

        var result = CoverCacheMigration.Run(_dir, CancellationToken.None);

        Assert.Equal(5, result.Files);
        Assert.False(result.AlreadyComplete);
        Assert.Equal(3, result.Converted + result.Linked);
        Assert.Equal(1, result.KeptAsCame);
        Assert.True(result.BytesAfter < result.BytesBefore);
        foreach (var path in new[] { a, b })
        {
            Assert.Equal(TrackArtwork.Fingerprint(png), CoverCacheStamp.ReadFile(path));
            Assert.Equal((700, 700, SKEncodedImageFormat.Jpeg), Describe(File.ReadAllBytes(path)));
        }
        Assert.Equal(File.ReadAllBytes(a), File.ReadAllBytes(b));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(1, result.Linked);
            Assert.True(HardLinks.SameFile(a, b));
        }
        Assert.NotNull(CoverCacheStamp.ReadFile(other));
        Assert.Equal(jpegBytes, File.ReadAllBytes(jpeg));
        Assert.Equal(transparentBytes, File.ReadAllBytes(transparent));
        Assert.Equal(png, File.ReadAllBytes(nested));
        Assert.True(File.Exists(Path.Combine(_dir, CoverCacheMigration.StateFileName)));
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.tmp", SearchOption.AllDirectories));
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.sharing", SearchOption.AllDirectories));

        // Gone through to the end: the next start does not list the folder again.
        File.WriteAllBytes(other, png);
        var again = CoverCacheMigration.Run(_dir, CancellationToken.None);
        Assert.True(again.AlreadyComplete);
        Assert.Equal(png, File.ReadAllBytes(other));
    }

    [Fact]
    public void APassStoppedPartWay_GoesOnWhereItStopped_AndDoesNotDecodeAKeptCoverAgain()
    {
        using var bmp = Photo(700, 23, SKAlphaType.Unpremul);
        bmp.SetPixel(1, 1, new SKColor(0, 0, 0, 0));
        var transparentBytes = Png(bmp);
        for (var i = 0; i < 3; i++) CacheFile("t" + i, transparentBytes);
        for (var i = 0; i < 3; i++) CacheFile("z" + i, PhotoPng(30 + i));
        CoverCacheMigration.SaveEvery = 1;
        try
        {
            using var cts = new CancellationTokenSource();
            var seen = 0;
            var first = CoverCacheMigration.Run(_dir, cts.Token, () => { if (++seen == 4) cts.Cancel(); });

            Assert.Equal(4, first.Files);
            Assert.False(first.AlreadyComplete);
            Assert.Equal(3, first.KeptAsCame);
            Assert.Equal(1, first.Converted);

            var second = CoverCacheMigration.Run(_dir, CancellationToken.None);

            Assert.Equal(6, second.Files);
            Assert.Equal(3, second.KeptAsCame);     // from the list, not decoded again
            Assert.Equal(2, second.Converted);      // the two the first run did not reach
            Assert.True(CoverCacheMigration.Run(_dir, CancellationToken.None).AlreadyComplete);
            Assert.Equal(0, CoverCacheMigration.Run(Path.Combine(_dir, "missing"), CancellationToken.None).Files);
        }
        finally
        {
            CoverCacheMigration.SaveEvery = 32;
        }
    }

    [Fact]
    public void ACoverRewrittenUnderThePass_IsNotReplacedByItsOldPicture()
    {
        var path = CacheFile("a", PhotoPng(40));
        var fingerprint = CoverCacheJpeg.CandidateFingerprint(path);
        Assert.NotNull(fingerprint);
        var newer = Jpeg(41);

        // The scan stores a new cover between the pass's read and its rename.
        var converted = CoverCacheJpeg.ConvertFile(path, fingerprint, unchanged: () =>
        {
            File.WriteAllBytes(path, newer);
            return false;
        });

        Assert.False(converted);
        Assert.Equal(newer, File.ReadAllBytes(path));
        Assert.Null(CoverCacheJpeg.CandidateFingerprint(path));   // a JPEG: nothing to do
        Assert.Empty(Directory.EnumerateFiles(_dir, "*.tmp"));
    }
}

[CollectionDefinition("CoverCacheEncoder global", DisableParallelization = true)]
public class CoverCacheEncoderCollection { }
