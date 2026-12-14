using System.Globalization;
using SkiaSharp;

namespace Noctis.Services.YouTube;

/// <summary>What <see cref="StillPictureCheck"/> made of a video's storyboard.</summary>
public enum StillPictureVerdict
{
    /// <summary>No storyboard, it could not be read, or too few pictures: nothing is said.</summary>
    Unknown,
    /// <summary>The picture never changes: an audio upload with a cover or a photo.</summary>
    Still,
    /// <summary>The picture changes: a music video, a lyric video.</summary>
    Moving,
}

/// <summary>A storyboard's reading: the verdict and the numbers it came from (for the log).</summary>
public readonly record struct StillPictureReading(StillPictureVerdict Verdict, int Tiles, int ChangedPairs, double MaxMean, double MaxBlock)
{
    public static readonly StillPictureReading Unknown = new(StillPictureVerdict.Unknown, 0, 0, 0, 0);

    public override string ToString() => string.Create(CultureInfo.InvariantCulture,
        $"{Verdict} tiles={Tiles} changed={ChangedPairs} max={MaxMean:0.0} block={MaxBlock:0.0}");
}

/// <summary>
/// GitHub #307 ("Video mode kinda sucks"): the automatic match was sometimes a still picture,
/// an audio upload on the artist's own channel titled like the song ("Frank Ocean - Skyline To",
/// CtkUJb22oSQ) that nothing in its title or channel gives away, and whose bitrate is that of a
/// real video. Its storyboard does: YouTube's preview tiles of a still are the same picture
/// again and again. Pure (no I/O): a sheet's bytes in, a <see cref="StillPictureReading"/> out.
/// <para>
/// Each pair of neighbouring tiles is compared in grey (mean absolute difference, 0..255) as a
/// whole and per block of a <see cref="BlockColumns"/> x <see cref="BlockRows"/> grid, so a line
/// of lyrics changing on a still background counts as a change too. A pair is changed when the
/// whole differs by more than <see cref="MeanThreshold"/> or one block by more than
/// <see cref="BlockThreshold"/>; JPEG noise of a still stays far under both (measured, see the
/// thresholds). A fade in or out of a still is a few changed pairs at most, so up to
/// <see cref="MaxChangedPairsForStill"/> are allowed. Black bars are the same in every tile and
/// change nothing; tiles past the video's end (the last sheet's blank rest) are left out by the
/// caller's tile count.
/// </para>
/// <para>
/// Measured 12-14 on 24 live storyboards (48 x 27 tiles, one sheet each, 90 pairs): 11 stills
/// (art tracks, "Official Audio", artist-channel uploads) changed 0 pairs (two "Official Audio"
/// uploads 2: a fade), their quietest pairs at most 4.9 whole / 8.3 per block; 13 videos
/// changed 11 to 90 pairs, the fewest a lyric video with small text on a still background
/// (11, its biggest pair 7.2 whole but 19.3 per block), a dark slow film 61.
/// </para>
/// </summary>
public static class StillPictureCheck
{
    public const int BlockColumns = 4;
    public const int BlockRows = 3;
    public const double MeanThreshold = 6;
    public const double BlockThreshold = 12;
    public const int MaxChangedPairsForStill = 4;
    /// <summary>Fewer tiles than this (a very short video, a broken sheet) say nothing.</summary>
    public const int MinTiles = 6;

    /// <summary>The reading of one or more sheets of a storyboard (tiles of each sheet in order,
    /// <paramref name="realTiles"/> of them per sheet). Never throws.</summary>
    public static StillPictureReading Classify(IReadOnlyList<(byte[]? Encoded, int RealTiles)> sheets, int tileWidth, int tileHeight, int rows, int columns)
    {
        var groups = new List<List<byte[]>>();
        foreach (var (encoded, real) in sheets)
        {
            var tiles = Tiles(encoded, tileWidth, tileHeight, rows, columns, real);
            if (tiles is { Count: > 0 }) groups.Add(tiles);
        }
        return Classify(groups, tileWidth, tileHeight, columns);
    }

    /// <summary>One sheet's reading.</summary>
    public static StillPictureReading Classify(byte[]? encoded, int tileWidth, int tileHeight, int rows, int columns, int realTiles) =>
        Classify(new[] { (encoded, realTiles) }, tileWidth, tileHeight, rows, columns);

    /// <summary>The reading of grey tiles (<paramref name="tileWidth"/> x <paramref name="tileHeight"/>
    /// bytes each, row by row from a sheet's top left), compared within each group (a sheet) and
    /// within a row of <paramref name="columns"/> only: the next row starts at another phase of
    /// the sheet's JPEG blocks (27 px rows), which made a still's row-to-row pairs differ by up
    /// to 7.8 against 4.9 within a row (measured 12-14).</summary>
    internal static StillPictureReading Classify(IReadOnlyList<List<byte[]>> groups, int tileWidth, int tileHeight, int columns)
    {
        var count = groups.Sum(g => g.Count);
        if (count < MinTiles || tileWidth < BlockColumns || tileHeight < BlockRows) return StillPictureReading.Unknown;
        int changed = 0;
        double maxMean = 0, maxBlock = 0;
        foreach (var g in groups)
        {
            for (var i = 1; i < g.Count; i++)
            {
                if (columns > 1 && i % columns == 0) continue;
                var (mean, block) = Compare(g[i - 1], g[i], tileWidth, tileHeight);
                maxMean = Math.Max(maxMean, mean);
                maxBlock = Math.Max(maxBlock, block);
                if (mean > MeanThreshold || block > BlockThreshold) changed++;
            }
        }
        var verdict = changed > MaxChangedPairsForStill ? StillPictureVerdict.Moving : StillPictureVerdict.Still;
        return new StillPictureReading(verdict, count, changed, maxMean, maxBlock);
    }

    /// <summary>Mean absolute grey difference of two tiles, as a whole and of their most changed block.</summary>
    internal static (double Mean, double MaxBlock) Compare(byte[] a, byte[] b, int w, int h)
    {
        long total = 0;
        double maxBlock = 0;
        for (var by = 0; by < BlockRows; by++)
        {
            int y0 = by * h / BlockRows, y1 = (by + 1) * h / BlockRows;
            for (var bx = 0; bx < BlockColumns; bx++)
            {
                int x0 = bx * w / BlockColumns, x1 = (bx + 1) * w / BlockColumns;
                long sum = 0;
                for (var y = y0; y < y1; y++)
                {
                    var row = y * w;
                    for (var x = x0; x < x1; x++) sum += Math.Abs(a[row + x] - b[row + x]);
                }
                total += sum;
                var n = (y1 - y0) * (x1 - x0);
                if (n > 0) maxBlock = Math.Max(maxBlock, (double)sum / n);
            }
        }
        return ((double)total / (w * h), maxBlock);
    }

    /// <summary>The first <paramref name="realTiles"/> tiles of a sheet in grey (row by row), or
    /// null when it does not decode. Tiles that fall outside the picture are left out.</summary>
    internal static List<byte[]>? Tiles(byte[]? encoded, int w, int h, int rows, int columns, int realTiles)
    {
        if (encoded is not { Length: > 0 } || w <= 0 || h <= 0 || rows <= 0 || columns <= 0) return null;
        try
        {
            using var decoded = SKBitmap.Decode(encoded);
            if (decoded is null) return null;
            using var bitmap = decoded.ColorType == SKColorType.Rgba8888 ? null : decoded.Copy(SKColorType.Rgba8888);
            var src = bitmap ?? decoded;
            if (src.ColorType != SKColorType.Rgba8888) return null;
            var pixels = src.GetPixelSpan();
            var stride = src.RowBytes;
            var tiles = new List<byte[]>();
            var n = Math.Min(realTiles, rows * columns);
            for (var k = 0; k < n; k++)
            {
                int x0 = k % columns * w, y0 = k / columns * h;
                if (x0 + w > src.Width || y0 + h > src.Height) break;
                var tile = new byte[w * h];
                for (var y = 0; y < h; y++)
                {
                    var p = (y0 + y) * stride + x0 * 4;
                    for (var x = 0; x < w; x++, p += 4)
                        tile[y * w + x] = (byte)((pixels[p] * 77 + pixels[p + 1] * 150 + pixels[p + 2] * 29) >> 8);
                }
                tiles.Add(tile);
            }
            return tiles;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
