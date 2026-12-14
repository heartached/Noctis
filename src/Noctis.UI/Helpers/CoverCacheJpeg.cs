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
    /// Native memory the re-encodes running at once may hold (<see cref="EncodeCost"/>): a quarter
    /// of the memory free when it is first needed, between 128 MB (one 3000 px cover at a time) and
    /// 288 MB (three). Measured 12-14, 16 covers of 10.6 MB: one at a time 8.4 s and +112 MB, two
    /// 3.4 s / +211 MB, four 1.7 s / +401 MB, eight 1.0 s / +784 MB. Internal for tests.
    /// </summary>
    internal static ByteBudget EncodeBudget
    {
        get => _encodeBudget ??= new ByteBudget(BudgetFor(FreeMemoryBytes()));
        set => _encodeBudget = value;
    }
    private static ByteBudget? _encodeBudget;

    internal const long MinBudget = 128L * 1024 * 1024;
    internal const long MaxBudget = 288L * 1024 * 1024;

    /// <summary>A quarter of <paramref name="freeBytes"/>, kept between <see cref="MinBudget"/> and <see cref="MaxBudget"/>.</summary>
    internal static long BudgetFor(long freeBytes) => Math.Clamp(freeBytes / 4, MinBudget, MaxBudget);

    // Physical memory not in use, as the runtime last saw it; 0 when it has not looked yet.
    private static long FreeMemoryBytes()
    {
        try
        {
            var info = GC.GetGCMemoryInfo();
            return Math.Max(0, info.TotalAvailableMemoryBytes - info.MemoryLoadBytes);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>What one re-encode holds at its peak: about 10 bytes a pixel (the decoded pixels, 4,
    /// and the encoder's coefficients for its optimised Huffman tables, 6). The source is not copied.</summary>
    internal static long EncodeCost(int width, int height) => 10L * width * height;

    /// <summary>
    /// What to store for a cover that came as <paramref name="source"/>: the stamped JPEG, or
    /// <paramref name="source"/> itself (same instance) when it is kept as it came.
    /// </summary>
    public static byte[] Encode(byte[] source)
        => source is null ? source! : Encode(source.AsMemory()) ?? source;

    /// <summary>
    /// The stamped JPEG to store for a cover that came as <paramref name="source"/>, or null when
    /// it is kept as it came.
    /// </summary>
    public static byte[]? Encode(ReadOnlyMemory<byte> source)
    {
        try
        {
            using var jpeg = ToJpeg(source, out var fingerprint);
            // Stamped straight from the encoder's output: one array, not a copy and then a stamped copy.
            return jpeg == null ? null : CoverCacheStamp.StampCopy(jpeg.AsSpan(), fingerprint!);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// <see cref="PersistenceService.CoverCacheEncoder"/>: the stamped JPEG of a cover that came as
    /// <paramref name="source"/> (which may be part of a pooled buffer, read during the call only),
    /// written straight from the encoder's output to <paramref name="output"/>; false, with nothing
    /// written, when it is kept as it came. Same bytes as <see cref="Encode(ReadOnlyMemory{byte})"/>.
    /// </summary>
    public static bool Encode(ReadOnlyMemory<byte> source, Stream output)
    {
        using var jpeg = ToJpeg(source, out var fingerprint);
        return jpeg != null && CoverCacheStamp.WriteStamped(output, jpeg.AsSpan(), fingerprint!);
    }

    /// <summary>The re-encoded picture (unstamped) and the fingerprint of <paramref name="source"/>;
    /// null when it is kept as it came.</summary>
    private static SKData? ToJpeg(ReadOnlyMemory<byte> source, out string? fingerprint)
    {
        fingerprint = null;
        var bytes = source.Span;
        if (bytes.Length < MinSourceBytes || CoverCacheStamp.IsJpeg(bytes)) return null;
        try
        {
            fingerprint = TrackArtwork.FingerprintOf(bytes);
            if (fingerprint == null) return null;
            // Decoded where the bytes are (pinned for the call), not from a native copy of them.
            if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(source, out var segment) && segment.Array is { } array)
            {
                var pin = System.Runtime.InteropServices.GCHandle.Alloc(array, System.Runtime.InteropServices.GCHandleType.Pinned);
                try
                {
                    using var data = SKData.Create(pin.AddrOfPinnedObject() + segment.Offset, segment.Count);
                    return EncodeFrom(data, bytes.Length);
                }
                finally
                {
                    pin.Free();
                }
            }
            using var copy = SKData.CreateCopy(bytes);
            return EncodeFrom(copy, bytes.Length);
        }
        catch
        {
            return null;
        }
    }

    private static SKData? EncodeFrom(SKData data, long sourceLength)
    {
        using var codec = SKCodec.Create(data);
        return codec == null ? null : EncodeCore(codec, sourceLength);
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
        var waitSpan = ScanSpans.Start();
        using var lease = EncodeBudget.Acquire(EncodeCost(native.Width, native.Height));
        ScanSpans.Add("encode budget wait", waitSpan);
        var workSpan = ScanSpans.Start();
        // Below the UI and audio threads: a scan or a cover rebuild runs several at once.
        var thread = Thread.CurrentThread;
        var priority = thread.Priority;
        try
        {
            thread.Priority = ThreadPriority.BelowNormal;
            return EncodeAtFullSize(codec, native, sourceLength);
        }
        finally
        {
            thread.Priority = priority;
            ScanSpans.Add("encode work", workSpan);
        }
    }

    private static SKData? EncodeAtFullSize(SKCodec codec, SKImageInfo native, long sourceLength)
    {
        // In the picture's own colour space: no conversion, and the encoder writes its profile.
        var info = new SKImageInfo(native.Width, native.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul, native.ColorSpace);
        using var bitmap = new SKBitmap();
        if (!bitmap.TryAllocPixels(info)) return null;
        var decodeSpan = ScanSpans.Start();
        var decoded = codec.GetPixels(info, bitmap.GetPixels());
        ScanSpans.Add("encode: decode source", decodeSpan);
        if (decoded != SKCodecResult.Success) return null;
        if (native.AlphaType != SKAlphaType.Opaque && HasTransparency(bitmap)) return null;

        using var pixmap = bitmap.PeekPixels();
        var jpegSpan = ScanSpans.Start();
        var jpeg = pixmap.Encode(new SKJpegEncoderOptions(Quality, SKJpegEncoderDownsample.Downsample444, SKJpegEncoderAlphaOption.Ignore));
        ScanSpans.Add("encode: jpeg", jpegSpan);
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
