using Noctis.Helpers;
using Noctis.Services;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #270 / #283: a song change asks for the new cover from several places at once (the
/// player's cover, the lyrics page's cover, the accent and page colours, the media overlay's
/// thumbnail), and every one of them decoded the file at its full size: library covers are
/// mostly 3000-5000 px PNGs, which cannot shrink while decoding, so a song with a new cover
/// cost up to five 36-100 MB decodes on top of each other, and the CPU time of each. Requests
/// that overlap now share one full-size decode; each still gets exactly the pixels it got
/// before, and nothing is kept once the last of them is done.
/// </summary>
public class SharedCoverDecodeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("noctis-shared-decode").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>A noisy <paramref name="size"/> px PNG (PNG cannot be decoded smaller than it is).</summary>
    private string Png(int size, bool alpha = false)
    {
        var path = Path.Combine(_dir, $"cover-{size}-{alpha}.png");
        using var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Rgba8888, alpha ? SKAlphaType.Unpremul : SKAlphaType.Opaque));
        var rnd = new Random(size);
        var px = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var i = (y * size + x) * 4;
            px[i] = (byte)(x * 255 / size ^ rnd.Next(32));
            px[i + 1] = (byte)(y * 255 / size ^ rnd.Next(32));
            px[i + 2] = (byte)rnd.Next(256);
            px[i + 3] = alpha ? (byte)(128 + rnd.Next(128)) : (byte)255;
        }
        System.Runtime.InteropServices.Marshal.Copy(px, 0, bitmap.GetPixels(), px.Length);
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        File.WriteAllBytes(path, data.ToArray());
        return path;
    }

    [Fact]
    public void OverlappingRequestsForOneCover_DecodeItOnce()
    {
        var path = Png(2400);
        var before = SkiaArtworkDecoder.FullSizeDecodeCount;
        using var start = new Barrier(4);
        var results = new object?[4];
        var work = new Func<object?>[]
        {
            () => SkiaArtworkDecoder.DecodeToWidth(path, 512),
            () => SkiaArtworkDecoder.DecodeToWidth(path, 731),
            () => SkiaArtworkDecoder.DecodeSubsampled(path, 512),
            () => ArtworkVibrantColor.LoadArtwork(path),
        };
        var threads = Enumerable.Range(0, 4).Select(i => new Thread(() =>
        {
            start.SignalAndWait();
            results[i] = work[i]();
        })).ToArray();
        foreach (var t in threads) t.Start();
        foreach (var t in threads) t.Join();

        Assert.All(results, r => Assert.NotNull(r));
        Assert.Equal(1, SkiaArtworkDecoder.FullSizeDecodeCount - before);
        foreach (var r in results) (r as IDisposable)?.Dispose();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SharedDecode_GivesEachCallerThePixelsItGotBefore(bool alpha)
    {
        var path = Png(1700, alpha);

        // What each call made before (11-30): its own full decode (the codec's own colour type
        // for the accent's 8192-bounded read, BGRA otherwise), then its own shrink.
        using var native = Decode(path, null);
        using var bgra = Decode(path, SKColorType.Bgra8888);
        using var expectWidth = SkiaArtworkDecoder.Downscale(bgra, new SKImageInfo(512, 512, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var expectSub = bgra.Resize(new SKImageInfo(425, 425, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.Medium);
        using var expectAccent = SkiaArtworkDecoder.Downscale(native, new SKImageInfo(1024, 1024));

        using var width = SkiaArtworkDecoder.DecodeToWidth(path, 512);
        using var sub = SkiaArtworkDecoder.DecodeSubsampled(path, 425);
        using var accent = ArtworkVibrantColor.LoadArtwork(path);

        Assert.Equal(expectWidth.Bytes, width!.Bytes);
        Assert.Equal(expectSub.Bytes, sub!.Bytes);
        Assert.Equal(expectAccent.Bytes, accent!.Bytes);
    }

    private static SKBitmap Decode(string path, SKColorType? type)
    {
        using var codec = SKCodec.Create(path);
        var info = codec.Info;
        if (type is { } t) info = new SKImageInfo(info.Width, info.Height, t, SKAlphaType.Premul);
        else if (info.AlphaType == SKAlphaType.Unpremul) info.AlphaType = SKAlphaType.Premul;
        var bitmap = new SKBitmap(info);
        Assert.Equal(SKCodecResult.Success, codec.GetPixels(bitmap.Info, bitmap.GetPixels()));
        return bitmap;
    }

    /// <summary>Why the shared decode is marked immutable: Skia copies a mutable bitmap's pixels
    /// into every image made of it (a second 36 MB for a 3000 px cover, per shrink).</summary>
    [Fact]
    public void AnImageOfAMutableBitmap_CopiesItsPixels_AnImmutableOneDoesNot()
    {
        using var bitmap = new SKBitmap(64, 64);
        using (var copy = SKImage.FromBitmap(bitmap))
            Assert.NotEqual(bitmap.GetPixels(), copy.PeekPixels().GetPixels());
        bitmap.SetImmutable();
        using var shared = SKImage.FromBitmap(bitmap);
        Assert.Equal(bitmap.GetPixels(), shared.PeekPixels().GetPixels());
    }
}
