using System.Buffers.Binary;
using System.Text;

namespace Noctis.Services;

/// <summary>
/// An MP4's top-level 'moov' box, header included, read without its cover art: the payload of
/// every moov/[udta/]meta/ilst/covr item is cut out (never read from disk), the covr box and its
/// ancestors keep consistent sizes, and <see cref="FileOffsetOf"/> maps any position in
/// <see cref="Box"/> back to its file offset, so offsets computed from it (ContainerGaplessInfo's
/// patches) are the file's.
///
/// Why: the moov of an iTunes-tagged file carries the cover, and the owner's covers average
/// 7.7 MB (3000 px PNGs). Three readers ran on every track start and each materialised it: the
/// gapless trim parser and the chapter reader (a whole-moov byte[] each, 91 MB of large objects
/// apiece in a 5-minute skip session) and the ReplayGain read through TagLib (182 MB). Large
/// objects that short-lived triggered a background gen2 every ~25 s while playing (11-29 trace).
/// Without the covers a moov is a few to a few hundred KB.
/// </summary>
public sealed class Mp4Moov
{
    private readonly byte[] _buffer;
    // Cut-outs in buffer order: (position in the buffer where the cut bytes were, bytes cut).
    private readonly List<(int At, int Length)> _cuts;

    /// <summary>The box without its covers, header included.</summary>
    public ReadOnlySpan<byte> Box => _buffer;

    internal byte[] Buffer => _buffer;

    /// <summary>Length of <see cref="Box"/>.</summary>
    public int Length => _buffer.Length;

    /// <summary>The box's length in the file.</summary>
    public long FileLength { get; }

    /// <summary>File offset of the box's first header byte.</summary>
    public long FileOffset { get; }

    /// <summary>8, or 16 for a 64-bit size.</summary>
    public int HeaderLength { get; }

    /// <summary>Cover bytes cut out (not read). For tests and diagnostics.</summary>
    public long SkippedBytes => FileLength - _buffer.Length;

    private Mp4Moov(byte[] buffer, List<(int, int)> cuts, long fileOffset, long fileLength, int headerLength)
    {
        _buffer = buffer;
        _cuts = cuts;
        FileOffset = fileOffset;
        FileLength = fileLength;
        HeaderLength = headerLength;
    }

    /// <summary>The file offset of position <paramref name="index"/> of <see cref="Box"/>.</summary>
    public long FileOffsetOf(long index)
    {
        var offset = FileOffset + index;
        foreach (var (at, length) in _cuts)
        {
            if (index < at) break;
            offset += length;
        }
        return offset;
    }

    /// <summary>
    /// The first top-level 'moov' of <paramref name="stream"/> (seekable), or null when the top
    /// level is malformed, there is none, or it is larger than <paramref name="maxBytes"/> in the
    /// file. The walk is ContainerGaplessInfo's: 32-bit sizes, 1 = a 64-bit size follows, 0 = to
    /// the end.
    /// </summary>
    public static Mp4Moov? Read(Stream stream, long maxBytes)
    {
        long pos = 0;
        var len = stream.Length;
        Span<byte> hdr = stackalloc byte[16];
        while (pos + 8 <= len)
        {
            stream.Position = pos;
            if (stream.ReadAtLeast(hdr, 16, throwOnEndOfStream: false) < 8) return null;
            long size = BinaryPrimitives.ReadUInt32BigEndian(hdr);
            var headerLen = 8;
            if (size == 1) { size = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr[8..]); headerLen = 16; }
            else if (size == 0) size = len - pos;
            if (size < headerLen || pos + size > len) return null;
            if (hdr.Slice(4, 4).SequenceEqual("moov"u8))
            {
                if (size > maxBytes) return null;
                return Load(stream, pos, size, headerLen);
            }
            pos += size;
        }
        return null;
    }

    private enum Level { Moov, Udta, Meta, Ilst }

    // A box on the way to a cover, or the cover itself: where its size field is (relative to the
    // moov start), how wide it is, and its size in the file.
    private sealed record Sized(long Rel, bool Wide, long Size);

    private static Mp4Moov? Load(Stream stream, long moovStart, long moovSize, int headerLen)
    {
        // Pass 1: headers only. Find the covr payloads and every box whose size has to shrink.
        var covers = new List<(long Start, long End)>(); // relative to the moov start
        var resized = new List<(Sized Box, long Start, long End)>();
        if (!Scan(stream, moovStart, 0, moovSize, Level.Moov, headerLen, covers, resized)) return null;
        var cut = covers.Sum(c => c.End - c.Start);
        var compactLength = moovSize - cut;
        if (compactLength > Array.MaxLength) return null;

        // Pass 2: everything but the cover payloads, in file order.
        var buffer = new byte[compactLength];
        var cuts = new List<(int, int)>();
        long rel = 0;
        var at = 0;
        foreach (var (start, end) in covers)
        {
            if (!ReadAt(stream, moovStart + rel, buffer, at, (int)(start - rel))) return null;
            at += (int)(start - rel);
            cuts.Add((at, (int)(end - start)));
            rel = end;
        }
        if (!ReadAt(stream, moovStart + rel, buffer, at, (int)(moovSize - rel))) return null;

        // Sizes: each resized box loses the cover bytes inside it (a covr box keeps its header).
        foreach (var (box, start, end) in resized)
        {
            var inside = covers.Where(c => c.Start >= start && c.End <= end).Sum(c => c.End - c.Start);
            var newSize = box.Size - inside;
            var p = (int)(box.Rel - covers.Where(c => c.End <= box.Rel).Sum(c => c.End - c.Start));
            if (box.Wide) BinaryPrimitives.WriteUInt64BigEndian(buffer.AsSpan(p + 8, 8), (ulong)newSize);
            else if (BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(p, 4)) != 0) // 0 = "to the end" stays
                BinaryPrimitives.WriteUInt32BigEndian(buffer.AsSpan(p, 4), checked((uint)newSize));
        }
        return new Mp4Moov(buffer, cuts, moovStart, moovSize, headerLen);
    }

    // Walks [start, end) of the moov (relative offsets) reading child headers only. Containers on
    // the way to the cover are descended; a covr payload is recorded; anything that does not
    // parse as a child is left alone (read verbatim in pass 2). False on a short read.
    private static bool Scan(Stream stream, long moovStart, long boxRel, long boxEnd, Level level, int headerLen,
        List<(long, long)> covers, List<(Sized, long, long)> resized)
    {
        var coversBefore = covers.Count;
        var pos = boxRel + headerLen;
        Span<byte> hdr = stackalloc byte[16];
        if (level == Level.Meta)
        {
            // 'meta' is a full box (4 bytes version/flags before its children) in iTunes files,
            // a plain container in QuickTime ones: whichever puts 'hdlr' first decides.
            var probe = (int)Math.Min(12, boxEnd - pos);
            if (probe < 8 || !ReadAt(stream, moovStart + pos, hdr, probe)) return probe < 8 || false;
            if (probe == 12 && hdr.Slice(8, 4).SequenceEqual("hdlr"u8)) pos += 4;
            else if (!hdr.Slice(4, 4).SequenceEqual("hdlr"u8)) return true; // unknown layout: verbatim
        }
        while (boxEnd - pos >= 8)
        {
            if (!ReadAt(stream, moovStart + pos, hdr, (int)Math.Min(16, boxEnd - pos))) return false;
            long size = BinaryPrimitives.ReadUInt32BigEndian(hdr);
            var childHeader = 8;
            var wide = false;
            if (size == 1)
            {
                if (boxEnd - pos < 16) break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(hdr.Slice(8, 8));
                childHeader = 16;
                wide = true;
            }
            else if (size == 0)
            {
                size = boxEnd - pos;
            }
            if (size < childHeader || size > boxEnd - pos) break; // not a child: verbatim from here
            var type = hdr.Slice(4, 4);
            Level? next = level switch
            {
                Level.Moov when type.SequenceEqual("udta"u8) => Level.Udta,
                Level.Moov when type.SequenceEqual("meta"u8) => Level.Meta,
                Level.Udta when type.SequenceEqual("meta"u8) => Level.Meta,
                Level.Meta when type.SequenceEqual("ilst"u8) => Level.Ilst,
                _ => null,
            };
            if (next is { } inner)
            {
                if (!Scan(stream, moovStart, pos, pos + size, inner, childHeader, covers, resized)) return false;
            }
            else if (level == Level.Ilst && type.SequenceEqual("covr"u8) && size > childHeader)
            {
                covers.Add((pos + childHeader, pos + size));
                resized.Add((new Sized(pos, wide, size), pos, pos + size));
            }
            pos += size;
        }
        if (covers.Count > coversBefore)
        {
            // This box holds a cut-out cover: its own size shrinks too. The moov's header was
            // read by Read: re-read it here for the width.
            Span<byte> own = stackalloc byte[16];
            if (!ReadAt(stream, moovStart + boxRel, own, headerLen)) return false;
            long ownSize = BinaryPrimitives.ReadUInt32BigEndian(own);
            var ownWide = ownSize == 1;
            if (ownWide) ownSize = (long)BinaryPrimitives.ReadUInt64BigEndian(own.Slice(8, 8));
            else if (ownSize == 0) ownSize = boxEnd - boxRel;
            resized.Add((new Sized(boxRel, ownWide, ownSize), boxRel, boxEnd));
        }
        return true;
    }

    private static bool ReadAt(Stream stream, long fileOffset, Span<byte> into, int count)
    {
        if (count <= 0) return true;
        stream.Position = fileOffset;
        return stream.ReadAtLeast(into[..count], count, throwOnEndOfStream: false) == count;
    }

    private static bool ReadAt(Stream stream, long fileOffset, byte[] into, int at, int count) =>
        ReadAt(stream, fileOffset, into.AsSpan(at), count);

    /// <summary>
    /// The text of the first iTunes freeform item ('----') whose mean is
    /// <paramref name="mean"/> (ordinal) and whose name is <paramref name="name"/> (ignoring
    /// case), as TagLib's AppleTag.GetDashBox reads it: its first data box decoded as UTF-8 when
    /// the data type marks text, else null. Searches moov/udta/meta/ilst, then moov/meta/ilst.
    /// </summary>
    public string? GetDashBox(string mean, string name)
    {
        var ilst = FindIlst();
        if (ilst is not { } range) return null;
        var buf = _buffer;
        foreach (var (start, end, type) in Children(buf, range.Start, range.End))
        {
            if (type != "----") continue;
            string? itemMean = null, itemName = null;
            (int Start, int End)? firstData = null;
            foreach (var (cs, ce, ct) in Children(buf, start, end))
            {
                switch (ct)
                {
                    case "mean" when itemMean == null && ce - cs >= 4:
                        itemMean = Encoding.Latin1.GetString(buf, cs + 4, ce - cs - 4);
                        break;
                    case "name" when itemName == null && ce - cs >= 4:
                        itemName = Encoding.Latin1.GetString(buf, cs + 4, ce - cs - 4);
                        break;
                    case "data" when firstData == null:
                        firstData = (cs, ce);
                        break;
                }
            }
            if (itemMean != mean || itemName == null || !itemName.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (firstData is not { } d || d.End - d.Start < 8) return null;
            // Full box: version (1) + flags (3) = the data type, then 4 bytes of locale.
            var flags = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(d.Start, 4)) & 0xFFFFFF;
            return (flags & 1) != 0 ? Encoding.UTF8.GetString(buf, d.Start + 8, d.End - d.Start - 8) : null;
        }
        return null;
    }

    /// <summary>
    /// The text of the first ilst item of type <paramref name="type"/> (its raw four bytes, e.g.
    /// "©lyr" as A9 6C 79 72): its first data box decoded as UTF-8 when the data type marks
    /// text, else null. Same search order as <see cref="GetDashBox"/>.
    /// </summary>
    public string? GetItemText(ReadOnlySpan<byte> type)
    {
        var ilst = FindIlst();
        if (ilst is not { } range || type.Length != 4) return null;
        var buf = _buffer;
        foreach (var (start, end, _) in Children(buf, range.Start, range.End))
        {
            // The type sits 4 bytes before the payload of a plain box, 12 before a 64-bit-size one.
            var plain = start >= 8 && BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(start - 8, 4)) == end - start + 8;
            var typeAt = plain ? start - 4 : start - 12;
            if (typeAt < 0 || !buf.AsSpan(typeAt, 4).SequenceEqual(type)) continue;
            foreach (var (cs, ce, ct) in Children(buf, start, end))
            {
                if (ct != "data") continue;
                if (ce - cs < 8) return null;
                var flags = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(cs, 4)) & 0xFFFFFF;
                return (flags & 1) != 0 ? Encoding.UTF8.GetString(buf, cs + 8, ce - cs - 8) : null;
            }
            return null;
        }
        return null;
    }

    private (int Start, int End)? FindIlst()
    {
        var buf = _buffer;
        foreach (var (s, e, t) in Children(buf, HeaderLength, Length))
        {
            if (t == "udta")
            {
                foreach (var (ms, me, mt) in Children(buf, s, e))
                    if (mt == "meta" && IlstIn(buf, ms, me) is { } i) return i;
            }
        }
        foreach (var (s, e, t) in Children(buf, HeaderLength, Length))
            if (t == "meta" && IlstIn(buf, s, e) is { } i) return i;
        return null;
    }

    private static (int Start, int End)? IlstIn(byte[] buf, int metaStart, int metaEnd)
    {
        var start = metaEnd - metaStart >= 12 && buf.AsSpan(metaStart + 8, 4).SequenceEqual("hdlr"u8) ? metaStart + 4 : metaStart;
        foreach (var (s, e, t) in Children(buf, start, metaEnd))
            if (t == "ilst") return (s, e);
        return null;
    }

    private static IEnumerable<(int Start, int End, string Type)> Children(byte[] data, int start, int end)
    {
        var pos = start;
        while (pos + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
            var headerLen = 8;
            if (size == 1)
            {
                if (pos + 16 > end) yield break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(pos + 8, 8));
                headerLen = 16;
            }
            else if (size == 0)
            {
                size = end - pos;
            }
            if (size < headerLen || size > end - pos) yield break;
            yield return (pos + headerLen, pos + (int)size, Encoding.ASCII.GetString(data, pos + 4, 4));
            pos += (int)size;
        }
    }
}
