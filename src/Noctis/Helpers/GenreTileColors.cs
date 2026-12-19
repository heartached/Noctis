using System.Collections.Concurrent;
using Avalonia.Media;
using Noctis.Services;
using SkiaSharp;

namespace Noctis.Helpers;

/// <summary>
/// The Genres page's colour wall (owner's design A, 12-16): each genre tile wears a colour taken
/// from its cover, made dark enough that the tile's white name and counts read on it (WCAG AA,
/// 4.5:1 for the counts at their opacity) and light enough that the tile stands apart from a
/// black page. The cover colour is read from the FILE with SkiaSharp at a tiny decode, so it runs
/// on a worker thread; it is cached per cover path and file time, so a library update or a page
/// visit never reads a cover twice.
/// </summary>
public static class GenreTileColors
{
    /// <summary>The counts line's opacity on the tile (GenresView); the contrast rule holds for it.</summary>
    public const double CountsOpacity = 0.82;

    /// <summary>WCAG AA body text: the counts (12 px) on the tile.</summary>
    public const double MinTextContrast = 4.5;

    /// <summary>The tile never gets darker than this OKLab lightness: a black cover's tile still
    /// shows as a tile on the black page.</summary>
    public const double MinLightness = 0.34;

    /// <summary>Upper bound before the contrast walk: a pale cover's tile starts here.</summary>
    private const double MaxLightness = 0.58;

    private const int SampleSize = 24;

    private static readonly ConcurrentDictionary<string, (DateTime Stamp, Color? Color)> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The cover colour from the cache, without reading the picture (any thread); none
    /// when the file changed since (a new cover overwrites the album's file at the same path).</summary>
    public static bool TryGetCached(string path, out Color? color) => TryGetCached(path, Stamp(path), out color);

    /// <summary><see cref="TryGetCached(string, out Color?)"/> for a file time already read (<see cref="Stamp"/>).</summary>
    public static bool TryGetCached(string path, DateTime stamp, out Color? color)
    {
        color = null;
        if (!Cache.TryGetValue(path, out var hit) || hit.Stamp != stamp) return false;
        color = hit.Color;
        return true;
    }

    /// <summary>The cover file's write time: what tells a new cover at the same path (any thread).</summary>
    public static DateTime Stamp(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }

    /// <summary>
    /// The cover's colour: the heaviest hue among its vivid pixels (centre-weighted), else its
    /// plain average when it is grey, black or white. Null when the file cannot be read. Reads the
    /// file at most once per path and modification time. Worker thread.
    /// </summary>
    public static Color? CoverColor(string path)
    {
        DateTime stamp;
        try { stamp = File.GetLastWriteTimeUtc(path); }
        catch { return null; }
        if (Cache.TryGetValue(path, out var hit) && hit.Stamp == stamp) return hit.Color;
        var color = ReadCoverColor(path);
        Cache[path] = (stamp, color);
        return color;
    }

    internal static void ClearCacheForTests() => Cache.Clear();

    private static Color? ReadCoverColor(string path)
    {
        try
        {
            using var raw = SkiaArtworkDecoder.DecodeSubsampled(path, 96);
            if (raw == null) return null;
            using var small = raw.Resize(new SKImageInfo(SampleSize, SampleSize, SKColorType.Bgra8888, SKAlphaType.Premul), SKFilterQuality.Medium);
            if (small == null) return null;
            return FromPixels(small.Bytes, SampleSize, SampleSize, small.RowBytes);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>BGRA pixels → the tile's source colour (internal for tests).</summary>
    internal static Color FromPixels(byte[] pixels, int width, int height, int rowBytes)
    {
        const int bins = 12;
        var weight = new double[bins];
        var sumL = new double[bins];
        var sumA = new double[bins];
        var sumB = new double[bins];
        double allL = 0, allA = 0, allB = 0, allW = 0;
        double cx = (width - 1) / 2.0, cy = (height - 1) / 2.0, maxDist = Math.Sqrt(cx * cx + cy * cy);
        for (var y = 0; y < height; y++)
        {
            var row = y * rowBytes;
            for (var x = 0; x < width; x++)
            {
                var o = row + x * 4;
                var (l, a, b) = DominantColorExtractor.ToOkLab(pixels[o + 2], pixels[o + 1], pixels[o]);
                var centre = 1.0 + (1.0 - Math.Sqrt((x - cx) * (x - cx) + (y - cy) * (y - cy)) / maxDist);
                allL += l * centre; allA += a * centre; allB += b * centre; allW += centre;
                var chroma = Math.Sqrt(a * a + b * b);
                // Near-black and near-white pixels carry no usable hue.
                if (chroma < 0.04 || l < 0.12 || l > 0.97) continue;
                var hue = Math.Atan2(b, a);
                var bin = (int)((hue + Math.PI) / (2 * Math.PI) * bins) % bins;
                var w = chroma * centre;
                weight[bin] += w;
                sumL[bin] += l * w; sumA[bin] += a * w; sumB[bin] += b * w;
            }
        }
        var best = 0;
        for (var i = 1; i < bins; i++) if (weight[i] > weight[best]) best = i;
        // A grey, black or white cover (its vivid pixels weigh next to nothing): its average.
        if (weight[best] < 0.02 * width * height || allW <= 0)
            return DominantColorExtractor.FromOkLabInGamut(allL / Math.Max(allW, 1e-9), allA / Math.Max(allW, 1e-9), allB / Math.Max(allW, 1e-9));
        // The bin with its two neighbours, so a hue on a bin edge is not split in half.
        double wl = 0, wa = 0, wb = 0, ww = 0;
        for (var d = -1; d <= 1; d++)
        {
            var i = (best + d + bins) % bins;
            wl += sumL[i]; wa += sumA[i]; wb += sumB[i]; ww += weight[i];
        }
        return DominantColorExtractor.FromOkLabInGamut(wl / ww, wa / ww, wb / ww);
    }

    /// <summary>
    /// The tile's fill for a cover colour: kept between <see cref="MinLightness"/> and a pale
    /// limit, a dull colour given a little more chroma (the wall is a wall of colours), then
    /// darkened step by step until the counts line (white at <see cref="CountsOpacity"/>) reads
    /// at <see cref="MinTextContrast"/>. Pure.
    /// </summary>
    public static Color TileFill(Color cover)
    {
        var (l, a, b) = DominantColorExtractor.ToOkLab(cover.R, cover.G, cover.B);
        var chroma = Math.Sqrt(a * a + b * b);
        // Some colour to a dull hue that has one; a grey stays grey.
        if (chroma is > 0.02 and < 0.09)
        {
            var k = 0.09 / chroma;
            a *= k; b *= k;
        }
        var target = Math.Clamp(l, MinLightness, MaxLightness);
        var fill = l > target ? DominantColorExtractor.DeepenTo(cover, target) : DominantColorExtractor.FromOkLabInGamut(target, a, b);
        if (l > target && chroma is > 0.02 and < 0.09)
        {
            // DeepenTo keeps the cover's own (dull) chroma; take the boosted one at its lightness.
            var (dl, _, _) = DominantColorExtractor.ToOkLab(fill.R, fill.G, fill.B);
            fill = DominantColorExtractor.FromOkLabInGamut(dl, a, b);
        }
        while (CountsContrast(fill) < MinTextContrast)
        {
            var (fl, fa, fb) = DominantColorExtractor.ToOkLab(fill.R, fill.G, fill.B);
            if (fl <= 0.05) break;
            fill = DominantColorExtractor.FromOkLabInGamut(fl - 0.01, fa, fb);
        }
        return fill;
    }

    /// <summary>The tile's lower right end: the fill a little deeper, as the mockup's soft diagonal.</summary>
    public static Color TileShade(Color fill)
    {
        var (l, _, _) = DominantColorExtractor.ToOkLab(fill.R, fill.G, fill.B);
        return DominantColorExtractor.DeepenTo(fill, Math.Max(0.2, l - 0.08));
    }

    /// <summary>Contrast of the counts line (white at <see cref="CountsOpacity"/>) on <paramref name="fill"/>.</summary>
    public static double CountsContrast(Color fill)
    {
        var text = AlbumTintPalette.Flatten(Color.FromArgb((byte)Math.Round(255 * CountsOpacity), 255, 255, 255), fill);
        return AlbumTintPalette.Contrast(text, fill);
    }

    /// <summary>
    /// A genre without any cover: a colour of its own from its name (the same name, the same
    /// colour on every start and every computer), a quiet grey for the Unknown bucket.
    /// </summary>
    public static Color NameColor(string name, bool unknown)
    {
        if (unknown) return DominantColorExtractor.FromOkLabInGamut(0.45, 0, 0);
        // FNV-1a over the case-folded name: string.GetHashCode is randomised per process.
        uint hash = 2166136261;
        foreach (var ch in name.ToUpperInvariant())
        {
            hash ^= ch;
            hash *= 16777619;
        }
        var hue = hash % 360 * Math.PI / 180;
        return DominantColorExtractor.FromOkLabInGamut(0.55, 0.13 * Math.Cos(hue), 0.13 * Math.Sin(hue));
    }
}
