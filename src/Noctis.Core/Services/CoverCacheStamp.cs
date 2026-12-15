using System.Security.Cryptography;
using System.Text;

namespace Noctis.Services;

/// <summary>
/// A cached cover that was re-encoded as JPEG (12-14: the cache kept the songs' embedded pictures
/// byte for byte, 3000 px PNGs of ~9 MB each) still has to answer "is this the picture that file
/// carries?" for the scan (GitHub #224), the per-song covers (<see cref="TrackArtwork"/>) and the
/// shared cover files. The re-encoded file carries the <see cref="TrackArtwork.Fingerprint"/> of
/// the bytes it was made from in a JPEG comment segment near its start; a cover kept as it came
/// has none, and its own bytes are its identity as before.
/// </summary>
public static class CoverCacheStamp
{
    private static ReadOnlySpan<byte> Tag => "NoctisCoverSrc:"u8;
    private const int HashChars = 40;   // SHA-1, hex
    /// <summary>Bytes of a file's start that hold the stamp when there is one.</summary>
    internal const int HeadBytes = 512;

    /// <summary>True for a JPEG's first bytes.</summary>
    public static bool IsJpeg(ReadOnlySpan<byte> data) =>
        data.Length >= 3 && data[0] == 0xFF && data[1] == 0xD8 && data[2] == 0xFF;

    /// <summary>
    /// <paramref name="jpeg"/> with <paramref name="sourceFingerprint"/> in a comment segment, placed
    /// after the JFIF header when the file starts with one (decoders skip comments). Returned as it
    /// came when it is not a JPEG or the fingerprint is not a SHA-1 in hex.
    /// </summary>
    public static byte[] Stamp(byte[] jpeg, string sourceFingerprint) => StampCopy(jpeg, sourceFingerprint) ?? jpeg;

    /// <summary>As <see cref="Stamp"/>, into a new array; null when <paramref name="jpeg"/> is not a
    /// JPEG or the fingerprint is not a SHA-1 in hex.</summary>
    public static byte[]? StampCopy(ReadOnlySpan<byte> jpeg, string sourceFingerprint)
    {
        if (!IsJpeg(jpeg) || sourceFingerprint.Length != HashChars) return null;
        var at = StampOffset(jpeg);
        var segment = Segment(sourceFingerprint);
        var result = new byte[jpeg.Length + segment.Length];
        jpeg[..at].CopyTo(result);
        segment.CopyTo(result.AsSpan(at));
        jpeg[at..].CopyTo(result.AsSpan(at + segment.Length));
        return result;
    }

    /// <summary>As <see cref="Stamp"/>, written to <paramref name="output"/> without building the
    /// stamped file in memory. False (nothing written) when <paramref name="jpeg"/> is not a JPEG or
    /// the fingerprint is not a SHA-1 in hex.</summary>
    public static bool WriteStamped(Stream output, ReadOnlySpan<byte> jpeg, string sourceFingerprint)
    {
        if (!IsJpeg(jpeg) || sourceFingerprint.Length != HashChars) return false;
        var at = StampOffset(jpeg);
        output.Write(jpeg[..at]);
        output.Write(Segment(sourceFingerprint));
        output.Write(jpeg[at..]);
        return true;
    }

    /// <summary>Where the comment goes: after APP0 when the file starts with one (JFIF asks for
    /// APP0 straight after the start marker), else right after the start marker.</summary>
    private static int StampOffset(ReadOnlySpan<byte> jpeg)
    {
        if (jpeg.Length >= 6 && jpeg[2] == 0xFF && jpeg[3] == 0xE0)
        {
            var len = (jpeg[4] << 8) | jpeg[5];
            if (len >= 2 && 4 + len <= jpeg.Length) return 4 + len;
        }
        return 2;
    }

    private static byte[] Segment(string sourceFingerprint)
    {
        var payload = Tag.Length + HashChars;
        var segment = new byte[4 + payload];
        segment[0] = 0xFF;
        segment[1] = 0xFE;
        segment[2] = (byte)((payload + 2) >> 8);
        segment[3] = (byte)((payload + 2) & 0xFF);
        Tag.CopyTo(segment.AsSpan(4));
        Encoding.ASCII.GetBytes(sourceFingerprint, segment.AsSpan(4 + Tag.Length));
        return segment;
    }

    /// <summary>The fingerprint a re-encoded cover carries, from its first bytes
    /// (<see cref="HeadBytes"/> are enough); null when it carries none.</summary>
    public static string? Read(ReadOnlySpan<byte> head)
    {
        if (!IsJpeg(head)) return null;
        var at = 2;
        // Header segments only (APPn, comments), each "FF xx len-hi len-lo ...".
        while (at + 4 <= head.Length && head[at] == 0xFF)
        {
            var marker = head[at + 1];
            var isApp = marker is >= 0xE0 and <= 0xEF;
            if (!isApp && marker != 0xFE) return null;
            var len = (head[at + 2] << 8) | head[at + 3];
            if (len < 2) return null;
            if (marker == 0xFE && len == 2 + Tag.Length + HashChars
                && at + 2 + len <= head.Length
                && head.Slice(at + 4, Tag.Length).SequenceEqual(Tag))
            {
                var hex = head.Slice(at + 4 + Tag.Length, HashChars);
                foreach (var b in hex)
                    if (!((b >= '0' && b <= '9') || (b >= 'A' && b <= 'F'))) return null;
                return Encoding.ASCII.GetString(hex);
            }
            at += 2 + len;
        }
        return null;
    }

    /// <summary>As <see cref="Read"/>, for a file; null when it carries none or cannot be read.</summary>
    public static string? ReadFile(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, HeadBytes);
            Span<byte> head = stackalloc byte[HeadBytes];
            var n = s.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            return Read(head[..n]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Which picture a cached cover file holds, comparable with <see cref="Models.Track.ArtworkHash"/>:
    /// the fingerprint it carries, else the fingerprint of its own bytes. Null when unreadable.
    /// </summary>
    public static string? SourceFingerprintOfFile(string path)
    {
        try
        {
            using var s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16);
            var head = new byte[HeadBytes];
            var n = s.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            if (n == 0) return null;
            if (Read(head.AsSpan(0, n)) is { } stamped) return stamped;
            s.Position = 0;
            return Convert.ToHexString(SHA1.HashData(s));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>As <see cref="SourceFingerprintOfFile"/>, for a cached cover's bytes.</summary>
    public static string? SourceFingerprint(byte[]? cached) =>
        cached is not { Length: > 0 } ? null
        : Read(cached.AsSpan(0, Math.Min(cached.Length, HeadBytes))) ?? TrackArtwork.Fingerprint(cached);

    /// <summary>
    /// The picture the re-encoded cover at <paramref name="cachedPath"/> was made from, when
    /// <paramref name="readSource"/> (the song file's own picture) still gives exactly that one;
    /// null when the cover was stored as it came, the file carries another picture now, or it
    /// cannot be read. Edit Info's Download saves this instead of the cache's copy.
    /// </summary>
    public static byte[]? SourceOf(string cachedPath, Func<byte[]?> readSource)
    {
        if (ReadFile(cachedPath) is not { } stamped) return null;
        try
        {
            var source = readSource();
            return string.Equals(TrackArtwork.Fingerprint(source), stamped, StringComparison.Ordinal) ? source : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Whether the cached cover at <paramref name="path"/> was made from <paramref name="freshBytes"/>:
    /// a re-encoded cover by the fingerprint it carries, any other by its bytes. False when the file
    /// is missing or unreadable.
    /// </summary>
    public static bool HoldsSource(string path, ReadOnlySpan<byte> freshBytes)
    {
        try
        {
            if (ReadFile(path) is { } stamped)
                return string.Equals(stamped, TrackArtwork.FingerprintOf(freshBytes), StringComparison.Ordinal);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length != freshBytes.Length) return false;
            return File.ReadAllBytes(path).AsSpan().SequenceEqual(freshBytes);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}
