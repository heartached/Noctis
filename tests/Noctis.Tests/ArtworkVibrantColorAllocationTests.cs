using Noctis.Services;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The vibrant-colour pass runs at every track change (accent, lyrics background, share card).
/// It used to copy the whole 1024² cover into a managed SKColor[] (4 MB on the large object
/// heap per call, 120 MB in a 5-minute skip session, 11-29 trace) to read every 6th pixel.
/// </summary>
public class ArtworkVibrantColorAllocationTests
{
    private static SKBitmap Cover(bool translucentCorner)
    {
        // Premultiplied BGRA like SkiaArtworkDecoder.Downscale's output: blue field, a red
        // block, a grey band, and (optionally) a half-transparent corner that must unpremultiply.
        var bmp = new SKBitmap(new SKImageInfo(1024, 1024, SKColorType.Bgra8888, SKAlphaType.Premul));
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(new SKColor(30, 60, 200));
        using var red = new SKPaint { Color = new SKColor(220, 40, 50) };
        canvas.DrawRect(new SKRect(100, 100, 400, 700), red);
        using var grey = new SKPaint { Color = new SKColor(128, 128, 128) };
        canvas.DrawRect(new SKRect(0, 800, 1024, 900), grey);
        if (translucentCorner)
        {
            using var clear = new SKPaint { Color = new SKColor(0, 200, 90, 120), BlendMode = SKBlendMode.Src };
            canvas.DrawRect(new SKRect(600, 0, 1024, 300), clear);
        }
        return bmp;
    }

    /// <summary>The rows Analyse walks hold exactly what SKBitmap.Pixels held (unpremultiplied
    /// BGRA), translucent pixels included: only where the pixels come from changed.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReadRow_MatchesThePixelsArray(bool translucentCorner)
    {
        using var art = Cover(translucentCorner);
        var all = art.Pixels;
        var row = new SKColor[art.Width];
        using var pixmap = art.PeekPixels();
        for (var y = 0; y < art.Height; y += 6)
        {
            ArtworkVibrantColor.ReadRow(pixmap, y, row);
            for (var x = 0; x < art.Width; x++)
                Assert.Equal(all[y * art.Width + x], row[x]);
        }
    }

    [Fact]
    public void Derive_DoesNotCopyTheWholeBitmap()
    {
        using var art = Cover(translucentCorner: false);
        ArtworkVibrantColor.Derive(art); // warm up (JIT, statics)
        var before = GC.GetAllocatedBytesForCurrentThread();
        ArtworkVibrantColor.Derive(art);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        // A full copy is 1024 * 1024 * 4 = 4 MB; one row buffer is 4 KB.
        Assert.True(allocated < 64 * 1024, $"allocated {allocated} bytes");
    }
}
