using System.Buffers.Binary;

namespace Noctis.Services;

/// <summary>
/// The APIC frames (PIC in ID3v2.2) of the ID3v2 tag at the start of an MP3 (<see cref="DirectPictures"/>).
/// TagLib# reads the whole tag, pictures included, and copies it several times (12-14: 54 MB
/// allocated to read one MP3 carrying a 7.7 MB picture). <see cref="Hide"/> gives TagLib# the file
/// with those frames left out of the tag and its size made smaller to match. Anything this does not
/// read exactly as TagLib# would (an unsynchronised tag or frame, a compressed, encrypted or grouped
/// picture frame, a footer, a CRC, a tag right after the tag, a frame that runs past the tag) gives
/// null, and the file is read the usual way.
/// </summary>
internal sealed class Id3v2Pictures : DirectPictures
{
    // The longest picture frame header (encoding, MIME type, picture type, description) read to find
    // where the picture starts; a longer description is read the usual way.
    private const int MaxFrameHeader = 64 * 1024;

    private readonly List<(long Start, long Length)> _removed;
    private readonly List<(long Offset, byte[] Bytes)> _patches;

    private Id3v2Pictures(IReadOnlyList<Block> blocks, List<(long, long)> removed, List<(long, byte[])> patches)
        : base(blocks)
    {
        _removed = removed;
        _patches = patches;
    }

    public override Stream Hide(Stream inner) => _removed.Count == 0 ? inner : new SplicedStream(inner, _removed, _patches);

    public static Id3v2Pictures? Find(Stream stream)
    {
        try
        {
            var length = stream.Length;
            if (ReadAt(stream, 0, 10) is not { } header || header[0] != 'I' || header[1] != 'D' || header[2] != '3')
                return null;
            int major = header[3], flags = header[5];
            if (major is < 2 or > 4 || header[4] == 0xFF) return null;
            if ((flags & 0x80) != 0) return null;                    // unsynchronised tag
            if (major == 2 && (flags & 0x40) != 0) return null;      // ID3v2.2 compression
            if (major == 4 && (flags & 0x10) != 0) return null;      // footer
            if (!Syncsafe(header.AsSpan(6, 4), out var tagSize)) return null;
            long tagEnd = 10 + tagSize;
            if (tagEnd > length) return null;
            // TagLib# reads every tag that follows the first one too.
            if (ReadAt(stream, tagEnd, 3) is { } next && next[0] == 'I' && next[1] == 'D' && next[2] == '3') return null;

            long pos = 10;
            if (major >= 3 && (flags & 0x40) != 0)
            {
                if (ReadAt(stream, pos, 6) is not { } ext) return null;
                if (major == 3)
                {
                    if ((ext[4] & 0x80) != 0) return null;           // CRC
                    pos += 4 + BinaryPrimitives.ReadUInt32BigEndian(ext);
                }
                else
                {
                    if (!Syncsafe(ext.AsSpan(0, 4), out var extSize) || extSize < 6) return null;
                    if (ReadAt(stream, pos + 5, 1) is not { } extFlags || (extFlags[0] & 0x20) != 0) return null; // CRC
                    pos += extSize;
                }
                if (pos > tagEnd) return null;
            }

            var headerSize = major == 2 ? 6 : 10;
            var blocks = new List<Block>();
            var removed = new List<(long, long)>();
            while (pos + headerSize <= tagEnd)
            {
                if (ReadAt(stream, pos, headerSize) is not { } frame) return null;
                if (frame[0] == 0) break;                               // padding
                var idLength = major == 2 ? 3 : 4;
                for (var i = 0; i < idLength; i++)
                    if (!(frame[i] is >= (byte)'A' and <= (byte)'Z' || frame[i] is >= (byte)'0' and <= (byte)'9')) return null;
                long size;
                if (major == 2) size = (frame[3] << 16) | (frame[4] << 8) | frame[5];
                else if (major == 3) size = BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(4, 4));
                else if (!Syncsafe(frame.AsSpan(4, 4), out size)) return null;
                var frameEnd = pos + headerSize + size;
                if (frameEnd > tagEnd) return null;

                var isPicture = major == 2
                    ? frame[0] == 'P' && frame[1] == 'I' && frame[2] == 'C'
                    : frame[0] == 'A' && frame[1] == 'P' && frame[2] == 'I' && frame[3] == 'C';
                if (isPicture)
                {
                    var dataStart = pos + headerSize;
                    if (major == 3 && (frame[9] & 0xE0) != 0) return null;   // compressed, encrypted, grouped
                    if (major == 4)
                    {
                        if ((frame[9] & 0x4E) != 0) return null;             // grouped, compressed, encrypted, unsynchronised
                        if ((frame[9] & 0x01) != 0) dataStart += 4;          // data length indicator
                    }
                    if (ReadPicture(stream, major, dataStart, frameEnd) is not { } block) return null;
                    blocks.Add(block);
                    removed.Add((pos, frameEnd - pos));
                }
                pos = frameEnd;
            }

            var patches = new List<(long, byte[])>();
            if (removed.Count > 0)
            {
                var newSize = tagSize - removed.Sum(r => r.Item2);
                patches.Add((6L, new[]
                {
                    (byte)((newSize >> 21) & 0x7F), (byte)((newSize >> 14) & 0x7F),
                    (byte)((newSize >> 7) & 0x7F), (byte)(newSize & 0x7F),
                }));
            }
            return new Id3v2Pictures(blocks, removed, patches);
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Where the picture lies in a picture frame's data (<paramref name="start"/> to
    /// <paramref name="end"/>), found as TagLib#'s AttachmentFrame finds it: text encoding, the MIME
    /// type up to a 0 (ID3v2.2: a 3-letter format), the picture type, the description up to its
    /// encoding's terminator (two 0 bytes on an even step for UTF-16), then the picture.
    /// </summary>
    private static Block? ReadPicture(Stream stream, int major, long start, long end)
    {
        var length = end - start;
        if (length < 5) return null;
        if (ReadAt(stream, start, (int)Math.Min(length, MaxFrameHeader)) is not { } head) return null;
        var encoding = head[0];
        if (encoding > 3) return null;
        int type, offset;
        if (major == 2)
        {
            type = head[4];
            offset = 5;
        }
        else
        {
            var mimeEnd = Array.IndexOf(head, (byte)0, 1);
            if (mimeEnd < 0 || mimeEnd + 1 >= head.Length) return null;
            type = head[mimeEnd + 1];
            offset = mimeEnd + 2;
        }
        var step = encoding is 1 or 2 ? 2 : 1;
        for (var i = offset; i + step <= head.Length; i += step)
        {
            if (head[i] != 0 || (step == 2 && head[i + 1] != 0)) continue;
            var dataOffset = start + i + step;
            var dataLength = end - dataOffset;
            if (dataLength > int.MaxValue) return null;
            return new Block((uint)type, dataOffset, (int)dataLength);
        }
        return null;   // no terminator within what was read
    }

    private static bool Syncsafe(ReadOnlySpan<byte> bytes, out long value)
    {
        value = 0;
        foreach (var b in bytes)
        {
            if ((b & 0x80) != 0) return false;
            value = (value << 7) | b;
        }
        return true;
    }
}
