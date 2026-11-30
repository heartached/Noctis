using System.Buffers.Binary;
using System.Text;

namespace Noctis.Services;

/// <summary>
/// An MP4's top-level 'moov' box read into a pooled buffer, header included, with the cover
/// art left out: the payload of every moov/[udta/]meta/ilst/covr item is zeros and never read
/// from disk. Every other byte is the file's, at the same offset as in a plain read, so offsets
/// computed from it (ContainerGaplessInfo's patches) are the file's offsets.
///
/// Why: the moov of an iTunes-tagged file carries the cover, and the owner's covers average
/// 7.7 MB (3000 px PNGs). Three readers ran on every track start and each materialised it: the
/// gapless trim parser and the chapter reader (a whole-moov byte[] each, 91 MB of large objects
/// apiece in a 5-minute skip session) and the ReplayGain read through TagLib (182 MB). Large
/// objects that short-lived triggered a background gen2 every ~25 s while playing (11-29 trace).
/// Dispose hands the buffer back to two spare slots (see <see cref="RentBuffer"/>).
/// </summary>
public sealed class Mp4Moov : IDisposable
{
    private byte[]? _buffer;

    /// <summary>The whole box, header included. Valid until <see cref="Dispose"/>.</summary>
    public ReadOnlySpan<byte> Box => _buffer.AsSpan(0, Length);

    /// <summary>The buffer behind <see cref="Box"/> (longer than <see cref="Length"/>).</summary>
    internal byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(Mp4Moov));

    public int Length { get; }

    /// <summary>File offset of the box's first header byte.</summary>
    public long FileOffset { get; }

    /// <summary>8, or 16 for a 64-bit size.</summary>
    public int HeaderLength { get; }

    /// <summary>Cover bytes left out (zeros in the buffer). For tests and diagnostics.</summary>
    public long SkippedBytes { get; private set; }

    private Mp4Moov(byte[] buffer, int length, long fileOffset, int headerLength)
    {
        _buffer = buffer;
        Length = length;
        FileOffset = fileOffset;
        HeaderLength = headerLength;
    }

    public void Dispose()
    {
        var b = Interlocked.Exchange(ref _buffer, null);
        if (b != null) ReturnBuffer(b);
    }

    /// <summary>Largest buffer a spare slot keeps (a moov past it is read and dropped).</summary>
    internal const int MaxSpareBytes = 32 << 20;

    // Two: the chapter reader runs alongside the play worker's trim and ReplayGain reads.
    private static readonly byte[]?[] s_spares = new byte[]?[2];

    /// <summary>
    /// Two spare buffers, shared by the readers of every track start. Not ArrayPool.Shared: its
    /// arrays this large live in the returning thread's slot, and the readers run on whichever
    /// pool thread is free, so nearly every rental missed (measured: 196 MB allocated in a
    /// 5-minute session through it, 11-29) while the misses stayed parked in thread slots.
    /// Sizes round up to 4 MB steps so neighbouring covers share a buffer.
    /// </summary>
    internal static byte[] RentBuffer(int size)
    {
        for (var i = 0; i < s_spares.Length; i++)
        {
            var spare = Interlocked.Exchange(ref s_spares[i], null);
            if (spare == null) continue;
            if (spare.Length >= size) return spare;
            ReturnBuffer(spare); // too small for this one: keep it for the next
            break;
        }
        const int Step = 4 << 20;
        var rounded = size <= int.MaxValue - Step ? (size + Step - 1) / Step * Step : size;
        return new byte[rounded];
    }

    internal static void ReturnBuffer(byte[] buffer)
    {
        if (buffer.Length > MaxSpareBytes) return;
        for (var i = 0; i < s_spares.Length; i++)
            if (Interlocked.CompareExchange(ref s_spares[i], buffer, null) == null) return;
        // Both taken: replace the smaller when this one is larger.
        for (var i = 0; i < s_spares.Length; i++)
        {
            var parked = Volatile.Read(ref s_spares[i]);
            if (parked != null && parked.Length < buffer.Length &&
                Interlocked.CompareExchange(ref s_spares[i], buffer, parked) == parked) return;
        }
    }

    /// <summary>Drops the spare buffers (MemoryTrim, once nothing plays).</summary>
    public static void ReleaseSpare()
    {
        for (var i = 0; i < s_spares.Length; i++) Volatile.Write(ref s_spares[i], null);
    }

    /// <summary>Bytes held by the spare slots. For tests and diagnostics.</summary>
    public static int SpareBytes => s_spares.Sum(b => b?.Length ?? 0);

    /// <summary>
    /// The first top-level 'moov' of <paramref name="stream"/> (seekable), or null when the top
    /// level is malformed, there is none, or it is larger than <paramref name="maxBytes"/>. The
    /// walk is ContainerGaplessInfo's: 32-bit sizes, 1 = a 64-bit size follows, 0 = to the end.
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
                if (size > maxBytes || size > Array.MaxLength) return null;
                var buffer = RentBuffer((int)size);
                var moov = new Mp4Moov(buffer, (int)size, pos, headerLen);
                try
                {
                    stream.Position = pos;
                    if (!moov.ReadExact(stream, 0, headerLen)) { moov.Dispose(); return null; }
                    if (!moov.FillContainer(stream, headerLen, (int)size, Level.Moov)) { moov.Dispose(); return null; }
                    return moov;
                }
                catch
                {
                    moov.Dispose();
                    throw;
                }
            }
            pos += size;
        }
        return null;
    }

    private enum Level { Moov, Udta, Meta, Ilst }

    // Reads [start, end) of the buffer from the stream (positioned at file offset FileOffset +
    // start). Children of the containers on the way to the cover are walked; anything else, and
    // anything that does not parse as a child box, is read verbatim. False on a short read.
    private bool FillContainer(Stream stream, int start, int end, Level level)
    {
        var buf = Buffer;
        var pos = start;
        if (level == Level.Meta)
        {
            // 'meta' is a full box (4 bytes version/flags before its children) in iTunes files,
            // a plain container in QuickTime ones: whichever puts 'hdlr' first decides.
            var probe = Math.Min(12, end - pos);
            if (!ReadExact(stream, pos, probe)) return false;
            if (probe == 12 && buf.AsSpan(pos + 8, 4).SequenceEqual("hdlr"u8))
            {
                pos += 4; // children start after version/flags
                stream.Position = FileOffset + pos;
            }
            else if (probe >= 8 && buf.AsSpan(pos + 4, 4).SequenceEqual("hdlr"u8))
            {
                stream.Position = FileOffset + pos;
            }
            else
            {
                return ReadExact(stream, pos + probe, end - pos - probe); // unknown layout: verbatim
            }
        }
        while (pos < end)
        {
            if (end - pos < 8) return ReadExact(stream, pos, end - pos);
            if (!ReadExact(stream, pos, 8)) return false;
            long size = BinaryPrimitives.ReadUInt32BigEndian(buf.AsSpan(pos, 4));
            var headerLen = 8;
            if (size == 1)
            {
                if (end - pos < 16) return ReadExact(stream, pos + 8, end - pos - 8);
                if (!ReadExact(stream, pos + 8, 8)) return false;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(buf.AsSpan(pos + 8, 8));
                headerLen = 16;
            }
            else if (size == 0)
            {
                size = end - pos;
            }
            if (size < headerLen || size > end - pos)
                return ReadExact(stream, pos + headerLen, end - pos - headerLen); // not a child: verbatim
            var type = buf.AsSpan(pos + 4, 4);
            var childStart = pos + headerLen;
            var childEnd = pos + (int)size;
            Level? next = (level, Type(type)) switch
            {
                (Level.Moov, "udta") => Level.Udta,
                (Level.Moov, "meta") => Level.Meta,
                (Level.Udta, "meta") => Level.Meta,
                (Level.Meta, "ilst") => Level.Ilst,
                _ => null,
            };
            if (next is { } inner)
            {
                if (!FillContainer(stream, childStart, childEnd, inner)) return false;
            }
            else if (level == Level.Ilst && Type(type) == "covr")
            {
                Array.Clear(buf, childStart, childEnd - childStart);
                SkippedBytes += childEnd - childStart;
                stream.Position = FileOffset + childEnd;
            }
            else if (!ReadExact(stream, childStart, childEnd - childStart))
            {
                return false;
            }
            pos = childEnd;
        }
        return true;
    }

    private static string Type(ReadOnlySpan<byte> fourCc) => fourCc switch
    {
        _ when fourCc.SequenceEqual("udta"u8) => "udta",
        _ when fourCc.SequenceEqual("meta"u8) => "meta",
        _ when fourCc.SequenceEqual("ilst"u8) => "ilst",
        _ when fourCc.SequenceEqual("covr"u8) => "covr",
        _ => "",
    };

    private bool ReadExact(Stream stream, int offset, int count)
    {
        if (count <= 0) return true;
        return stream.ReadAtLeast(Buffer.AsSpan(offset, count), count, throwOnEndOfStream: false) == count;
    }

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
        var buf = Buffer;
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

    private (int Start, int End)? FindIlst()
    {
        var buf = Buffer;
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
