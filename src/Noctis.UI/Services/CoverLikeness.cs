using SkiaSharp;

namespace Noctis.Services;

/// <summary>
/// Whether two pictures are the same cover, for the automatic animated artwork (12-14): an album
/// matched by name can be another edition with another picture ("Daughter from Hell (Deluxe)":
/// the files' cover is red, the store's loop a close-up of a face), and the album page then
/// showed a cover the Albums grid did not. Each picture is shrunk to an 8x8 grid of colours and
/// the grids are compared: the same cover from another master, a little cropped or with a
/// sticker scores under 15, those two covers 64.7. Pure; nothing is cached.
/// </summary>
internal static class CoverLikeness
{
    private const int Grid = 8;

    /// <summary>Mean difference per colour value (0-255) above which two pictures are different covers.</summary>
    internal const double DifferentAbove = 40;

    /// <summary>The picture's 8x8 colour grid (192 values), or null when it cannot be decoded.</summary>
    internal static byte[]? Signature(byte[] encoded)
    {
        try
        {
            using var bitmap = SKBitmap.Decode(encoded);
            return bitmap is null ? null : Signature(bitmap);
        }
        catch { return null; }
    }

    /// <summary>As <see cref="Signature(byte[])"/>, from a file.</summary>
    internal static byte[]? SignatureOfFile(string path)
    {
        try
        {
            using var bitmap = SKBitmap.Decode(path);
            return bitmap is null ? null : Signature(bitmap);
        }
        catch { return null; }
    }

    private static byte[]? Signature(SKBitmap bitmap)
    {
        if (bitmap.Width < 1 || bitmap.Height < 1) return null;
        // Drawn onto opaque black, so a transparent corner is a colour like any other.
        using var small = new SKBitmap(new SKImageInfo(Grid, Grid, SKColorType.Rgba8888, SKAlphaType.Opaque));
        using (var canvas = new SKCanvas(small))
        using (var image = SKImage.FromBitmap(bitmap))
        using (var paint = new SKPaint { IsAntialias = true })
        {
            canvas.Clear(SKColors.Black);
            canvas.DrawImage(image, new SKRect(0, 0, Grid, Grid), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
        }
        var signature = new byte[Grid * Grid * 3];
        for (var y = 0; y < Grid; y++)
            for (var x = 0; x < Grid; x++)
            {
                var c = small.GetPixel(x, y);
                var i = (y * Grid + x) * 3;
                signature[i] = c.Red;
                signature[i + 1] = c.Green;
                signature[i + 2] = c.Blue;
            }
        return signature;
    }

    /// <summary>Mean difference per colour value of two signatures.</summary>
    internal static double Distance(byte[] a, byte[] b)
    {
        if (a.Length != b.Length || a.Length == 0) return 255;
        long sum = 0;
        for (var i = 0; i < a.Length; i++) sum += Math.Abs(a[i] - b[i]);
        return (double)sum / a.Length;
    }

    /// <summary>False only when both pictures were read and are clearly different covers.</summary>
    internal static bool MayBeSame(byte[]? a, byte[]? b) => a is null || b is null || Distance(a, b) <= DifferentAbove;
}
