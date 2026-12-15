using System.Diagnostics;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// What the cover cache would save if new covers were stored capped and as JPEG (12-13, the owner's
/// "3000-5000 px PNGs, 10.1 GB" album covers): synthetic 3000 and 5000 px covers, photo-like
/// (gradients, soft shapes, grain) and flat graphic art, encoded as the cache keeps them today
/// (PNG, the downloaded bytes) against JPEG quality 92 at full size and at a 2000 px longest side,
/// with the PSNR of the JPEG against its source. Explicit only: NOCTIS_COVER_PROBE=1.
/// </summary>
public class CoverStorageProbe
{
    private readonly ITestOutputHelper _o;
    public CoverStorageProbe(ITestOutputHelper o) => _o = o;

    private void Log(string line)
    {
        _o.WriteLine(line);
        var path = Environment.GetEnvironmentVariable("NOCTIS_MEMORY_OUT");
        if (!string.IsNullOrEmpty(path)) File.AppendAllText(path, line + Environment.NewLine);
    }

    private static SKBitmap Photo(int size, int seed)
    {
        var rnd = new Random(seed);
        var bmp = new SKBitmap(size, size, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using (var canvas = new SKCanvas(bmp))
        {
            using var shader = SKShader.CreateLinearGradient(new SKPoint(0, 0), new SKPoint(size, size),
                [new SKColor(40, 60, 120), new SKColor(220, 140, 60), new SKColor(30, 20, 40)], SKShaderTileMode.Clamp);
            using var bg = new SKPaint { Shader = shader };
            canvas.DrawRect(0, 0, size, size, bg);
            for (var i = 0; i < 25; i++)
            {
                using var blur = SKImageFilter.CreateBlur(size / 60f, size / 60f);
                using var p = new SKPaint { Color = new SKColor((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256), 160), ImageFilter = blur, IsAntialias = true };
                canvas.DrawCircle(rnd.Next(size), rnd.Next(size), rnd.Next(size / 20, size / 4), p);
            }
        }
        // Film grain, as scanned and photographed covers have.
        var bytes = bmp.Bytes;
        for (var i = 0; i < bytes.Length; i += 4)
        {
            var n = rnd.Next(-6, 7);
            bytes[i] = (byte)Math.Clamp(bytes[i] + n, 0, 255);
            bytes[i + 1] = (byte)Math.Clamp(bytes[i + 1] + n, 0, 255);
            bytes[i + 2] = (byte)Math.Clamp(bytes[i + 2] + n, 0, 255);
        }
        System.Runtime.InteropServices.Marshal.Copy(bytes, 0, bmp.GetPixels(), bytes.Length);
        return bmp;
    }

    private static SKBitmap Flat(int size, int seed)
    {
        var rnd = new Random(seed);
        var bmp = new SKBitmap(size, size, SKColorType.Rgba8888, SKAlphaType.Opaque);
        using var canvas = new SKCanvas(bmp);
        canvas.Clear(new SKColor(245, 236, 220));
        for (var i = 0; i < 12; i++)
        {
            using var p = new SKPaint { Color = new SKColor((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256)), IsAntialias = true };
            canvas.DrawRect(rnd.Next(size), rnd.Next(size), rnd.Next(size / 10, size / 2), rnd.Next(size / 10, size / 2), p);
        }
        using var font = new SKFont(SKTypeface.Default, size / 8f);
        using var text = new SKPaint { Color = SKColors.Black, IsAntialias = true };
        canvas.DrawText("ALBUM", size * 0.1f, size * 0.5f, font, text);
        return bmp;
    }

    private static byte[] Encode(SKBitmap bmp, SKEncodedImageFormat format, int quality)
    {
        using var data = bmp.Encode(format, quality);
        return data.ToArray();
    }

    private static SKBitmap Scaled(SKBitmap src, int longSide)
    {
        var dst = new SKBitmap(longSide, longSide, src.ColorType, src.AlphaType);
        src.ScalePixels(dst, new SKSamplingOptions(SKCubicResampler.Mitchell));
        return dst;
    }

    private static double Psnr(SKBitmap a, byte[] jpeg)
    {
        using var b = SKBitmap.Decode(jpeg);
        double sum = 0;
        long n = 0;
        for (var y = 0; y < a.Height; y += 3)
            for (var x = 0; x < a.Width; x += 3)
            {
                var p = a.GetPixel(x, y);
                var q = b.GetPixel(x, y);
                double dr = p.Red - q.Red, dg = p.Green - q.Green, db = p.Blue - q.Blue;
                sum += dr * dr + dg * dg + db * db;
                n += 3;
            }
        var mse = sum / n;
        return mse == 0 ? 99 : 10 * Math.Log10(255.0 * 255.0 / mse);
    }

    [Fact]
    public void Probe_PngVersusCappedJpeg()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("NOCTIS_COVER_PROBE") == "1", "set NOCTIS_COVER_PROBE=1");
        foreach (var size in new[] { 3000, 5000 })
            foreach (var (kind, make) in new (string, Func<int, int, SKBitmap>)[] { ("photo-like", Photo), ("flat art", Flat) })
            {
                using var src = make(size, size);
                var sw = Stopwatch.StartNew();
                var png = Encode(src, SKEncodedImageFormat.Png, 100);
                var pngMs = sw.ElapsedMilliseconds;
                sw.Restart();
                var jpegFull = Encode(src, SKEncodedImageFormat.Jpeg, 92);
                var jpegMs = sw.ElapsedMilliseconds;
                using var small = Scaled(src, 2000);
                sw.Restart();
                var jpeg2000 = Encode(small, SKEncodedImageFormat.Jpeg, 92);
                var capMs = sw.ElapsedMilliseconds;
                Log($"{size} px {kind}: PNG {png.Length / 1048576.0:0.00} MB ({pngMs} ms) | JPEG q92 full size {jpegFull.Length / 1048576.0:0.00} MB, PSNR {Psnr(src, jpegFull):0.0} dB ({jpegMs} ms) " +
                    $"| JPEG q92 at 2000 px {jpeg2000.Length / 1048576.0:0.00} MB, PSNR vs 2000 px {Psnr(small, jpeg2000):0.0} dB ({capMs} ms) " +
                    $"| saved {100 - 100.0 * jpegFull.Length / png.Length:0}% / {100 - 100.0 * jpeg2000.Length / png.Length:0}%");
            }
    }
}
