using System.Security.Cryptography;
using Noctis.Services;
using SkiaSharp;

namespace Noctis.Helpers;

/// <summary>
/// How the desktop app keeps covers in its cache (12-14). The cache held each album's picture as
/// the file carried it; lossless rips carry 3000 px PNGs, so the owner's 1,341 covers took
/// 12.4 GB (9.3 MB each) and every cover load read that much. A picture that is not a JPEG
/// already, has no transparency, and is one still image is kept as a JPEG of the same size in
/// pixels: quality 92 with full colour resolution (4:4:4), measured on 24 of those covers at 78%
/// smaller, PSNR 49.7 dB median (35.9 lowest). The stored file names the picture it was made from
/// (<see cref="CoverCacheStamp"/>), so everything that asks "is this the file's picture?" still
/// gets its answer, and the song files themselves are never touched: Edit Info's Download gives
/// the original from the file.
/// </summary>
public static class CoverCacheJpeg
{
    internal const int Quality = 92;

    /// <summary>Pictures smaller than this stay as they came: nothing worth saving.</summary>
    internal const int MinSourceBytes = 100 * 1024;

    /// <summary>A re-encode must be at least this much smaller than its source to replace it.</summary>
    internal const double MaxRatio = 0.9;

    /// <summary>
    /// Native memory the re-encodes running at once may hold (<see cref="EncodeCost"/>): one
    /// 3000 px cover, or several small ones. Internal for tests.
    /// </summary>
    internal static readonly ByteBudget EncodeBudget = new(128L * 1024 * 1024);

    /// <summary>What one re-encode holds at its peak: about 10 bytes a pixel, plus the source.</summary>
    internal static long EncodeCost(int width, int height, long sourceLength) => 10L * width * height + sourceLength;

    /// <summary>
    /// What to store for a cover that came as <paramref name="source"/>: the stamped JPEG, or
    /// <paramref name="source"/> itself (same instance) when it is kept as it came.
    /// <see cref="PersistenceService.CoverCacheEncoder"/>.
    /// </summary>
    public static byte[] Encode(byte[] source)
        => source is null ? source! : Encode(source.AsMemory()) ?? source;

    /// <summary>
    /// The stamped JPEG to store for a cover that came as <paramref name="source"/> (which may be
    /// part of a pooled buffer, read during the call only), or null when it is kept as it came.
    /// <see cref="PersistenceService.CoverCacheEncoder"/>.
    /// </summary>
    public static byte[]? Encode(ReadOnlyMemory<byte> source)
    {
        var bytes = source.Span;
        if (bytes.Length < MinSourceBytes || CoverCacheStamp.IsJpeg(bytes)) return null;
        try
        {
            using var data = SKData.CreateCopy(bytes);
            using var codec = SKCodec.Create(data);
            if (codec == null) return null;
            var fingerprint = TrackArtwork.FingerprintOf(bytes);
            if (fingerprint == null) return null;
            using var jpeg = EncodeCore(codec, bytes.Length);
            // Stamped straight from the encoder's output: one array, not a copy and then a stamped copy.
            return jpeg == null ? null : CoverCacheStamp.StampCopy(jpeg.AsSpan(), fingerprint);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// For a cover file already in the cache (the one-time pass over an existing cache): the
    /// fingerprint of its bytes when it could be re-encoded, null when it stays as it is without
    /// looking further (a JPEG already, small, or unreadable). Read as a stream: the 9 MB file
    /// never becomes a managed array.
    /// </summary>
    public static string? CandidateFingerprint(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            if (s.Length < MinSourceBytes) return null;
            Span<byte> head = stackalloc byte[3];
            var n = s.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            if (CoverCacheStamp.IsJpeg(head[..n])) return null;
            s.Position = 0;
            return Convert.ToHexString(SHA1.HashData(s));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Replaces the cache file at <paramref name="path"/> (whose bytes have
    /// <paramref name="fingerprint"/>) by its stamped JPEG, in one rename. False, with the file as
    /// it was, when it is kept as it came (transparent, animated, not an image, no smaller as a
    /// JPEG), when <paramref name="unchanged"/> says it was rewritten meanwhile, or on any failure.
    /// </summary>
    public static bool ConvertFile(string path, string fingerprint, Func<bool>? unchanged = null)
    {
        try
        {
            SKData? jpeg;
            using (var codec = SkiaArtworkDecoder.OpenCodec(path))
            {
                if (codec == null) return false;
                jpeg = EncodeCore(codec, new FileInfo(path).Length);
            }
            if (jpeg == null) return false;
            using (jpeg)
            {
                if (unchanged != null && !unchanged()) return false;
                var written = false;
                AtomicFileWriter.Write(path, temp =>
                {
                    using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16);
                    written = CoverCacheStamp.WriteStamped(output, jpeg.AsSpan(), fingerprint);
                    if (!written) throw new InvalidDataException("not a JPEG");
                });
                return written;
            }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The picture as a JPEG, or null when it is kept as it came.</summary>
    private static SKData? EncodeCore(SKCodec codec, long sourceLength)
    {
        var native = codec.Info;
        if (native.Width <= 0 || native.Height <= 0) return null;
        if (codec.FrameCount > 1) return null;                          // animated: every frame matters
        if (codec.EncodedOrigin != SKEncodedOrigin.TopLeft) return null; // rotated by a tag the JPEG would lose
        SkiaArtworkDecoder.NoteLargeDecode(native.Width, native.Height, codec.EncodedFormat, "(cover cache)");

        // The full-size pixels, the encoder's own working memory and the JPEG, held only for this
        // moment, but a scan or a cover rebuild runs one of these per worker. Measured 12-14 for
        // a 3000 px PNG of 7.7 MB: 97 MB of native memory at the peak of one encode (36 MB of
        // pixels, about as much again for the encoder's coefficients, the copy of the source),
        // so eight at once went past 700 MB.
        using var lease = EncodeBudget.Acquire(EncodeCost(native.Width, native.Height, sourceLength));

        // In the picture's own colour space: no conversion, and the encoder writes its profile.
        var info = new SKImageInfo(native.Width, native.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul, native.ColorSpace);
        using var bitmap = new SKBitmap();
        if (!bitmap.TryAllocPixels(info)) return null;
        if (codec.GetPixels(info, bitmap.GetPixels()) != SKCodecResult.Success) return null;
        if (native.AlphaType != SKAlphaType.Opaque && HasTransparency(bitmap)) return null;

        using var pixmap = bitmap.PeekPixels();
        var jpeg = pixmap.Encode(new SKJpegEncoderOptions(Quality, SKJpegEncoderDownsample.Downsample444, SKJpegEncoderAlphaOption.Ignore));
        if (jpeg == null) return null;
        var keep = false;
        try
        {
            if (jpeg.Size > sourceLength * MaxRatio) return null;
            // What was written must read back as the same picture: size and colour space.
            using var check = SKCodec.Create(jpeg);
            if (check == null || check.Info.Width != native.Width || check.Info.Height != native.Height) return null;
            if (!SameColorSpace(native.ColorSpace, check.Info.ColorSpace)) return null;
            keep = true;
            return jpeg;
        }
        finally
        {
            if (!keep) jpeg.Dispose();
        }
    }

    private static bool SameColorSpace(SKColorSpace? a, SKColorSpace? b)
    {
        var aSrgb = a == null || a.IsSrgb;
        var bSrgb = b == null || b.IsSrgb;
        if (aSrgb || bSrgb) return aSrgb && bSrgb;
        return SKColorSpace.Equal(a!, b!);
    }

    private static bool HasTransparency(SKBitmap bitmap)
    {
        var pixels = bitmap.GetPixelSpan();
        var rowBytes = bitmap.RowBytes;
        var rowPixels = bitmap.Width * 4;
        for (var y = 0; y < bitmap.Height; y++)
        {
            var row = pixels.Slice(y * rowBytes, rowPixels);
            for (var x = 3; x < row.Length; x += 4)
                if (row[x] != 0xFF) return true;
        }
        return false;
    }
}
