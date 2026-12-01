using System;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Data.Converters;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Noctis.Converters;

/// <summary>
/// Produces a small, heavily pre-blurred copy of an artwork bitmap for use as a
/// page backdrop, replacing a live fullscreen <c>BlurEffect</c>.
///
/// Why: an Effect is re-executed every rendered frame, and a radius-72 gaussian
/// over a fullscreen surface is the single most expensive draw on the lyrics
/// page — during the line-change scroll glide it ran every frame and dropped the
/// whole page to ~25fps under software rendering / weak GPUs (issue #11; two
/// stacked blurred layers made it worse). Blurring ONCE per artwork here makes
/// the backdrop a plain bitmap draw.
///
/// How: the art is downscaled so its long side is <see cref="WorkingSize"/> px
/// (discarding detail exactly like a heavy blur does), then convolved with a
/// separable gaussian whose sigma is chosen so the upscaled result matches the
/// old radius-72 fullscreen look. Results are cached per source bitmap, so a
/// track change costs one sub-millisecond 128px convolution.
///
/// As a multi-binding — (art, Drift on, blur %, saturation %) — it bakes the Drift
/// Blur / Saturation knobs (GitHub #111) into the same small bitmap, so they cost
/// nothing per frame either. Knobs at 100% (or Drift off) return the plain cached
/// result above, untouched; otherwise one tuned copy per source is kept and rebuilt
/// only when a knob moves, from cached 128px pixels (no re-read of the cover).
/// </summary>
public class PreBlurredArtworkConverter : IValueConverter, IMultiValueConverter
{
    private const int WorkingSize = 128;

    // radius 72 at a ~2232px-wide fullscreen ≈ radius 4.1 at 128px; BlurEffect
    // radius ≈ 2σ, and a touch extra keeps the backdrop at least as soft as the
    // live effect it replaces (the scrim sits on top either way).
    private const double Sigma = 2.4;

    private static readonly ConditionalWeakTable<Bitmap, Bitmap> Cache = new();

    /// <summary>
    /// ConverterParameter "wash": the phone's Now Playing backdrop, blurred three times as wide
    /// (<see cref="WashSigma"/>) so no shape of the cover survives - only its colours, which the
    /// page then stretches over the whole screen and shades. Its own cache, one per cover.
    /// </summary>
    public const string WashParameter = "wash";
    private const double WashSigma = Sigma * 3;
    private static readonly ConditionalWeakTable<Bitmap, Bitmap> WashCache = new();

    /// <summary>Per source: its downscaled pixels and the last tuned bitmap made from them.</summary>
    private sealed class TunedArt
    {
        public required byte[] Small;
        public required int Width;
        public required int Height;
        public int Blur = -1;
        public int Saturation = -1;
        public Bitmap? Result;
    }

    private static readonly ConditionalWeakTable<Bitmap, TunedArt> TunedCache = new();

    static PreBlurredArtworkConverter() => Noctis.Services.ArtworkCache.Disposing += OnSourceDisposing;

    /// <summary>
    /// A cover the cache is disposing (the song moved on and nothing shows it any more): its
    /// blurred copies go with it. They were left to the finalizer, one 128 px native bitmap per
    /// song for as long as no full collection happened to run. Every surface that showed one
    /// binds the player's current cover, so it already shows the next song's copy. Disposed on
    /// the UI thread after the render that may still hold the old one. The phone's washes are
    /// left as they were: they are shown from their own caches.
    /// </summary>
    private static void OnSourceDisposing(Bitmap source)
    {
        Bitmap? blurred = null, tuned = null;
        if (Cache.TryGetValue(source, out var b)) { blurred = b; Cache.Remove(source); }
        if (TunedCache.TryGetValue(source, out var t)) { tuned = t.Result; t.Result = null; TunedCache.Remove(source); }
        if (blurred is null && tuned is null) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            blurred?.Dispose();
            tuned?.Dispose();
        }, Avalonia.Threading.DispatcherPriority.Background);
    }

    public object? Convert(IList<object?> values, Type targetType, object? parameter, CultureInfo culture)
    {
        var art = values.Count > 0 ? values[0] : null;
        if (values.Count < 4 || values[1] is not true || values[2] is not int blur || values[3] is not int saturation
            || (blur == 100 && saturation == 100))
            return Convert(art, targetType, parameter, culture);
        if (art is not Bitmap src) return null;
        try
        {
            var tuned = TunedCache.GetValue(src, static s =>
            {
                var small = ReadDownscaled(s, out var w, out var h);
                return new TunedArt { Small = small, Width = w, Height = h };
            });
            if (tuned.Result is null || tuned.Blur != blur || tuned.Saturation != saturation)
            {
                var previous = tuned.Result;
                tuned.Result = ToBitmap(Tune(tuned.Small, tuned.Width, tuned.Height, blur, saturation), tuned.Width, tuned.Height);
                tuned.Blur = blur;
                tuned.Saturation = saturation;
                // The copy for the old knob values was left to the finalizer: one native bitmap per
                // step of a Blur/Saturation slider drag. The lyrics page, the lyrics panel and the
                // mini player share it and each re-converts on the same knob change, so it is freed
                // once those synchronous updates have run, not here.
                if (previous != null)
                    Avalonia.Threading.Dispatcher.UIThread.Post(previous.Dispose, Avalonia.Threading.DispatcherPriority.Background);
            }
            return tuned.Result;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[PreBlurredArtwork] {ex.Message}");
            return null;
        }
    }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not Bitmap src) return null;
        try
        {
            return parameter is WashParameter ? WashCache.GetValue(src, CreateWash) : Cache.GetValue(src, CreateBlurred);
        }
        catch (Exception ex)
        {
            // A throwing IValueConverter surfaces as a binding failure rather than a
            // graceful fallback, and CopyPixels rejects some bitmap implementations
            // outright (see the note in ReadDownscaled). No backdrop beats a broken bind.
            System.Diagnostics.Debug.WriteLine($"[PreBlurredArtwork] {ex.Message}");
            return null;
        }
    }

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static Bitmap CreateBlurred(Bitmap source)
    {
        var pixels = ReadDownscaled(source, out var w, out var h);

        // Separable gaussian, clamp-to-edge. Channel-order agnostic: every byte
        // channel is blurred independently, so BGRA vs RGBA needs no branching.
        Blur(pixels, w, h, Sigma);
        return ToBitmap(pixels, w, h);
    }

    private static Bitmap CreateWash(Bitmap source)
    {
        var pixels = ReadDownscaled(source, out var w, out var h);
        MakeWash(pixels, w, h);
        var wash = ToBitmap(pixels, w, h);
        WashToneCache.AddOrUpdate(wash, new StrongBox<WashTones>(MeasureTones(pixels)));
        return wash;
    }

    /// <summary>The Vivify and blur a wash is made of, on a cover's downscaled pixels (in place).</summary>
    internal static void MakeWash(byte[] pixels, int w, int h)
    {
        Vivify(pixels);
        Blur(pixels, w, h, WashSigma);
    }

    /// <summary>A wash's brightest pixel as a dark page shows it (over black) and its darkest as a
    /// light page shows it (over white): all the phone's Colour Wash needs of its pixels.</summary>
    public readonly record struct WashTones(Color Brightest, Color Darkest);

    // Each wash's tones, measured while its pixels are in hand. Its pixels used to be kept instead
    // (64 KB a cover, for as long as the cover stayed decoded), as a WriteableBitmap "could not be
    // read back": that is the headless test platform's bitmap stub, which hands every Lock a fresh
    // native buffer and frees it after (MobileWashCacheTests); Skia, the phone's, reads back fine.
    private static readonly ConditionalWeakTable<Bitmap, StrongBox<WashTones>> WashToneCache = new();

    /// <summary>The "wash" this converter already made of <paramref name="source"/>, or null: a
    /// caller that makes washes off the UI thread shows a known one at once.</summary>
    public static Bitmap? CachedWash(Bitmap source) => WashCache.TryGetValue(source, out var wash) ? wash : null;

    /// <summary>The <see cref="WashTones"/> of a bitmap this converter made as a "wash"; null for any other bitmap.</summary>
    public static WashTones? WashTonesOf(Bitmap wash) => WashToneCache.TryGetValue(wash, out var tones) ? tones.Value : null;

    /// <summary>The <see cref="WashTones"/> of premultiplied BGRA pixels: as they are, a pixel over
    /// black; plus the rest of white, over white.</summary>
    internal static WashTones MeasureTones(byte[] pixels)
    {
        // Every 128 px pixel, for each wash: DominantColorExtractor's relative luminance from a
        // table, not six Math.Pow calls a pixel.
        var lin = LinearTable;
        Color brightest = Colors.Black, darkest = Colors.White;
        double most = -1, least = 2;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            byte r = pixels[i + 2], g = pixels[i + 1], b = pixels[i];
            var clear = 255 - pixels[i + 3];
            byte wr = (byte)Math.Min(255, r + clear), wg = (byte)Math.Min(255, g + clear), wb = (byte)Math.Min(255, b + clear);
            var lb = 0.2126 * lin[r] + 0.7152 * lin[g] + 0.0722 * lin[b];
            var lw = 0.2126 * lin[wr] + 0.7152 * lin[wg] + 0.0722 * lin[wb];
            if (lb > most) { most = lb; brightest = Color.FromRgb(r, g, b); }
            if (lw < least) { least = lw; darkest = Color.FromRgb(wr, wg, wb); }
        }
        return new WashTones(brightest, darkest);
    }

    // DominantColorExtractor.GetRelativeLuminance's linearisation of each 8-bit channel value.
    private static readonly double[] LinearTable = BuildLinearTable();

    private static double[] BuildLinearTable()
    {
        var table = new double[256];
        for (var c = 0; c < 256; c++)
        {
            var v = c / 255.0;
            table[c] = v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        return table;
    }

    // A pixel counts as vivid from this much chroma (max - min channel, 0..255) and brightness
    // (max channel) up; the share of a cover's pixels that must be vivid for it to have a colour
    // worth showing; and how far a dull pixel goes toward that colour.
    private const int VividChroma = 64;
    private const int VividValue = 90;
    private const double VividMinShare = 0.04;
    private const double VividFill = 0.85;
    private const int HueBins = 24;

    /// <summary>
    /// Phone beta 2 ("the background almost always prefers a very dark colour"): blurred as it
    /// was, a cover of 60% black and 40% bright red averaged to a dark maroon, and the page's
    /// shade then took it near black. Here, before the blur, the cover's dull pixels (near
    /// black, grey, washed out) are pulled toward its strongest vivid colour (<see
    /// cref="VividAccent"/>), each by how dull it is; vivid pixels keep their own colour, so a
    /// cover's colours still sit where they are. A cover with no meaningful colour (fewer than
    /// <see cref="VividMinShare"/> of its pixels vivid) is left as it is: dark stays dark.
    /// Premultiplied BGRA, opaque or not (the mix keeps each pixel's alpha).
    /// </summary>
    internal static void Vivify(byte[] pixels)
    {
        if (VividAccent(pixels) is not var (ab, ag, ar)) return;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            int b = pixels[i], g = pixels[i + 1], r = pixels[i + 2], a = pixels[i + 3];
            if (a == 0) continue;
            var max = Math.Max(r, Math.Max(g, b));
            var chroma = max - Math.Min(r, Math.Min(g, b));
            // 0 = fully vivid (keeps its colour), 1 = fully dull (takes the accent at VividFill).
            var vivid = Math.Min(1.0, chroma / (double)VividChroma) * Math.Min(1.0, max / (double)VividValue);
            var t = VividFill * (1 - vivid);
            if (t <= 0) continue;
            var scale = a / 255.0;   // the accent, premultiplied by this pixel's alpha
            pixels[i] = (byte)Math.Round(b + (ab * scale - b) * t);
            pixels[i + 1] = (byte)Math.Round(g + (ag * scale - g) * t);
            pixels[i + 2] = (byte)Math.Round(r + (ar * scale - r) * t);
        }
    }

    /// <summary>
    /// The cover's strongest vivid colour (B, G, R), or null when it has none worth showing.
    /// Vivid pixels are binned by hue, each weighted by its chroma (a bright red outweighs a
    /// dusty one); the heaviest hue (with half its neighbours' weight, so a hue split across a
    /// bin edge is not halved) wins, and its pixels' chroma-weighted average is the colour.
    /// Near-black and grey pixels never vote, however many there are.
    /// </summary>
    internal static (byte B, byte G, byte R)? VividAccent(byte[] pixels)
    {
        var weight = new double[HueBins];
        var sumB = new double[HueBins];
        var sumG = new double[HueBins];
        var sumR = new double[HueBins];
        int vividCount = 0, total = 0;
        for (var i = 0; i < pixels.Length; i += 4)
        {
            int a = pixels[i + 3];
            if (a < 128) continue;
            total++;
            // Un-premultiply, so a half-transparent edge reads as its own colour.
            double b = pixels[i] * 255.0 / a, g = pixels[i + 1] * 255.0 / a, r = pixels[i + 2] * 255.0 / a;
            var max = Math.Max(r, Math.Max(g, b));
            var min = Math.Min(r, Math.Min(g, b));
            var chroma = max - min;
            if (chroma < VividChroma || max < VividValue) continue;
            vividCount++;
            double hue;
            if (max == r) hue = (g - b) / chroma;
            else if (max == g) hue = 2 + (b - r) / chroma;
            else hue = 4 + (r - g) / chroma;
            var bin = (int)((hue + 6) % 6 / 6 * HueBins) % HueBins;
            weight[bin] += chroma;
            sumB[bin] += b * chroma;
            sumG[bin] += g * chroma;
            sumR[bin] += r * chroma;
        }
        if (total == 0 || vividCount < total * VividMinShare) return null;

        var best = 0;
        var bestScore = -1.0;
        for (var k = 0; k < HueBins; k++)
        {
            var score = weight[k] + 0.5 * (weight[(k + HueBins - 1) % HueBins] + weight[(k + 1) % HueBins]);
            if (score > bestScore) { bestScore = score; best = k; }
        }
        double wSum = 0, bSum = 0, gSum = 0, rSum = 0;
        foreach (var k in new[] { (best + HueBins - 1) % HueBins, best, (best + 1) % HueBins })
        {
            wSum += weight[k]; bSum += sumB[k]; gSum += sumG[k]; rSum += sumR[k];
        }
        return ((byte)Math.Round(bSum / wSum), (byte)Math.Round(gSum / wSum), (byte)Math.Round(rSum / wSum));
    }

    /// <summary>
    /// The Drift knobs applied to downscaled pixels (a new array; <paramref name="small"/> is
    /// kept): blur at <paramref name="blurPercent"/> of the stock sigma (0 = none), then
    /// saturation at <paramref name="saturationPercent"/> (0 = grey, 100 = unchanged). 100/100
    /// gives exactly what <see cref="CreateBlurred"/> draws.
    /// </summary>
    internal static byte[] Tune(byte[] small, int w, int h, int blurPercent, int saturationPercent)
    {
        var pixels = (byte[])small.Clone();
        if (blurPercent > 0) Blur(pixels, w, h, Sigma * (blurPercent / 100.0));
        if (saturationPercent != 100) Saturate(pixels, saturationPercent / 100.0);
        return pixels;
    }

    /// <summary>
    /// The phone's Blurred Cover background (Settings › Appearance › Now Playing Background): the
    /// cover's <see cref="WorkingSize"/> px downscale blurred at <paramref name="blurPercent"/> of
    /// the stock sigma (<see cref="Tune"/>), as a new bitmap the caller owns and disposes. Touches
    /// no cache, so it may run off the UI thread while the caller keeps the source alive.
    /// </summary>
    public static Bitmap BlurredCopy(Bitmap source, int blurPercent) => BlurredCopy(source, blurPercent, out _);

    /// <summary><see cref="BlurredCopy(Bitmap, int)"/>, and the blurred copy's brightest pixel as
    /// it shows over black (premultiplied), measured from its pixels while they are in hand.</summary>
    public static Bitmap BlurredCopy(Bitmap source, int blurPercent, out Color brightest)
    {
        var small = ReadDownscaled(source, out var w, out var h);
        var pixels = Tune(small, w, h, Math.Max(0, blurPercent), 100);
        brightest = MeasureTones(pixels).Brightest;
        return ToBitmap(pixels, w, h);
    }

    private static void Blur(byte[] pixels, int w, int h, double sigma)
    {
        var kernel = BuildKernel(sigma);
        var tmp = new byte[pixels.Length];
        ConvolveHorizontal(pixels, tmp, w, h, kernel);
        ConvolveVertical(tmp, pixels, w, h, kernel);
    }

    // Each pixel moves toward (s < 1) or away from (s > 1) its own luma — the same mix and
    // weights as Kawarp's shader (KawarpShader). Premultiplied BGRA: a channel is clamped
    // to its alpha so the result stays a valid premultiplied colour.
    private static void Saturate(byte[] pixels, double s)
    {
        for (var i = 0; i < pixels.Length; i += 4)
        {
            double b = pixels[i], g = pixels[i + 1], r = pixels[i + 2];
            var a = pixels[i + 3];
            var luma = 0.299 * r + 0.587 * g + 0.114 * b;
            pixels[i] = (byte)Math.Clamp(luma + (b - luma) * s + 0.5, 0, a);
            pixels[i + 1] = (byte)Math.Clamp(luma + (g - luma) * s + 0.5, 0, a);
            pixels[i + 2] = (byte)Math.Clamp(luma + (r - luma) * s + 0.5, 0, a);
        }
    }

    private static Bitmap ToBitmap(byte[] pixels, int w, int h)
    {
        var stride = w * 4;
        var result = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var fb = result.Lock())
        {
            for (var y = 0; y < h; y++)
                Marshal.Copy(pixels, y * stride, fb.Address + y * fb.RowBytes, stride);
        }
        return result;
    }

    /// <summary>The source's pixels, area-averaged down to <see cref="WorkingSize"/> on the long side.</summary>
    internal static byte[] ReadDownscaled(Bitmap source, out int w, out int h)
    {
        // Read the source pixels at native size: CreateScaledBitmap only accepts
        // some bitmap implementations ("Invalid source bitmap type" for e.g.
        // WriteableBitmap), so the downscale is done here instead.
        var sw = source.PixelSize.Width;
        var sh = source.PixelSize.Height;
        var scale = Math.Min(1.0, WorkingSize / (double)Math.Max(sw, sh));
        w = Math.Max(1, (int)Math.Round(sw * scale));
        h = Math.Max(1, (int)Math.Round(sh * scale));
        return Downscale(source, sw, sh, w, h);
    }

    // Area-average downscale: each destination pixel averages its whole source
    // cell, so no source detail is skipped (point sampling would alias and the
    // gaussian below is sized for the small image, not for hiding aliasing).
    //
    // The source is read one band of rows at a time (the rows of one destination row) into a
    // pooled buffer. Reading the whole cover first was a 4.6 MB array for a phone's 1080 px
    // Now Playing cover: a large-object allocation per cover per page at every skip, on the
    // UI thread, which is what brings on a phone's long full collections.
    private static byte[] Downscale(Bitmap source, int sw, int sh, int dw, int dh)
    {
        var dst = new byte[dw * dh * 4];
        var stride = sw * 4;
        // Destination rows per band: as many as fit in BandBytes (at least one), so a cover is
        // read in a handful of copies, each into the same pooled buffer.
        var rowsPerDst = (sh + dh - 1) / dh + 1;
        var dstPerBand = Math.Max(1, BandBytes / (stride * rowsPerDst));
        var band = System.Buffers.ArrayPool<byte>.Shared.Rent(stride * rowsPerDst * dstPerBand);
        var handle = GCHandle.Alloc(band, GCHandleType.Pinned);
        try
        {
            var address = handle.AddrOfPinnedObject();
            for (var first = 0; first < dh; first += dstPerBand)
            {
                var last = Math.Min(dh, first + dstPerBand) - 1;
                var bandY = first * sh / dh;
                var bandEnd = BandEnd(last, sh, dh);
                source.CopyPixels(new PixelRect(0, bandY, sw, bandEnd - bandY), address, stride * (bandEnd - bandY), stride);
                for (var dy = first; dy <= last; dy++)
                {
                    var y0 = dy * sh / dh;
                    var y1 = BandEnd(dy, sh, dh);
                    for (var dx = 0; dx < dw; dx++)
                    {
                        var x0 = dx * sw / dw;
                        var x1 = Math.Max(x0 + 1, (dx + 1) * sw / dw);
                        long b = 0, g = 0, r = 0, a = 0;
                        for (var y = y0; y < y1; y++)
                        {
                            var row = (y - bandY) * stride;
                            for (var x = x0; x < x1; x++)
                            {
                                var i = row + x * 4;
                                b += band[i];
                                g += band[i + 1];
                                r += band[i + 2];
                                a += band[i + 3];
                            }
                        }
                        var n = (y1 - y0) * (x1 - x0);
                        var di = (dy * dw + dx) * 4;
                        dst[di] = (byte)(b / n);
                        dst[di + 1] = (byte)(g / n);
                        dst[di + 2] = (byte)(r / n);
                        dst[di + 3] = (byte)(a / n);
                    }
                }
            }
        }
        finally
        {
            handle.Free();
            System.Buffers.ArrayPool<byte>.Shared.Return(band);
        }
        return dst;

        static int BandEnd(int dy, int sh, int dh) => Math.Max(dy * sh / dh + 1, (dy + 1) * sh / dh);
    }

    /// <summary>Most source bytes read per copy in <see cref="Downscale"/> (a pooled buffer).</summary>
    private const int BandBytes = 512 * 1024;

    private static double[] BuildKernel(double sigma)
    {
        var radius = (int)Math.Ceiling(sigma * 3);
        var kernel = new double[radius * 2 + 1];
        double sum = 0;
        for (var i = -radius; i <= radius; i++)
        {
            var v = Math.Exp(-(i * i) / (2 * sigma * sigma));
            kernel[i + radius] = v;
            sum += v;
        }
        for (var i = 0; i < kernel.Length; i++) kernel[i] /= sum;
        return kernel;
    }

    private static void ConvolveHorizontal(byte[] src, byte[] dst, int w, int h, double[] kernel)
    {
        var radius = kernel.Length / 2;
        for (var y = 0; y < h; y++)
        {
            var row = y * w * 4;
            for (var x = 0; x < w; x++)
            {
                double b = 0, g = 0, r = 0, a = 0;
                for (var k = -radius; k <= radius; k++)
                {
                    var sx = Math.Clamp(x + k, 0, w - 1);
                    var idx = row + sx * 4;
                    var kv = kernel[k + radius];
                    b += src[idx] * kv;
                    g += src[idx + 1] * kv;
                    r += src[idx + 2] * kv;
                    a += src[idx + 3] * kv;
                }
                var di = row + x * 4;
                dst[di] = (byte)(b + 0.5);
                dst[di + 1] = (byte)(g + 0.5);
                dst[di + 2] = (byte)(r + 0.5);
                dst[di + 3] = (byte)(a + 0.5);
            }
        }
    }

    private static void ConvolveVertical(byte[] src, byte[] dst, int w, int h, double[] kernel)
    {
        var radius = kernel.Length / 2;
        for (var x = 0; x < w; x++)
        {
            for (var y = 0; y < h; y++)
            {
                double b = 0, g = 0, r = 0, a = 0;
                for (var k = -radius; k <= radius; k++)
                {
                    var sy = Math.Clamp(y + k, 0, h - 1);
                    var idx = (sy * w + x) * 4;
                    var kv = kernel[k + radius];
                    b += src[idx] * kv;
                    g += src[idx + 1] * kv;
                    r += src[idx + 2] * kv;
                    a += src[idx + 3] * kv;
                }
                var di = (y * w + x) * 4;
                dst[di] = (byte)(b + 0.5);
                dst[di + 1] = (byte)(g + 0.5);
                dst[di + 2] = (byte)(r + 0.5);
                dst[di + 3] = (byte)(a + 0.5);
            }
        }
    }
}
