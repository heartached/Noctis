namespace Noctis.Services;

/// <summary>
/// The PICTURE blocks of a plain FLAC, found by walking the block headers (<see cref="DirectPictures"/>).
/// TagLib# reads every PICTURE block whatever the ReadStyle (12-14, a 7.7 MB PNG: 46 MB allocated
/// by File.Create alone). <see cref="Hide"/> gives TagLib# the file with those blocks marked as
/// PADDING, which it skips without reading.
/// </summary>
internal sealed class FlacPictureBlocks : DirectPictures
{
    private const int PictureBlock = 6;
    private const int PaddingBlock = 1;

    private readonly long[] _headerOffsets;

    private FlacPictureBlocks(IReadOnlyList<Block> blocks, long[] headerOffsets) : base(blocks) => _headerOffsets = headerOffsets;

    /// <summary>
    /// The PICTURE blocks of the FLAC in <paramref name="stream"/>; null when it is not a plain FLAC
    /// ('fLaC' at offset 0) or a block header or picture header does not add up, so the caller
    /// reads it the usual way (and TagLib# decides what it makes of it). The position is left anywhere.
    /// </summary>
    public static FlacPictureBlocks? Find(Stream stream)
    {
        try
        {
            var length = stream.Length;
            Span<byte> header = stackalloc byte[4];
            stream.Position = 0;
            if (length < 8 || !ReadExactly(stream, header) || !header.SequenceEqual("fLaC"u8)) return null;

            var blocks = new List<Block>();
            var headers = new List<long>();
            long position = 4;
            while (true)
            {
                stream.Position = position;
                if (!ReadExactly(stream, header)) return null;
                var isLast = (header[0] & 0x80) != 0;
                var type = header[0] & 0x7F;
                var blockLength = (header[1] << 16) | (header[2] << 8) | header[3];
                if (type == 127 || position + 4 + blockLength > length) return null;
                if (type == PictureBlock)
                {
                    if (ReadPictureHeader(stream, position, blockLength) is not { } block) return null;
                    blocks.Add(block);
                    headers.Add(position);
                }
                position += 4 + blockLength;
                if (isLast || position >= length) break;
            }
            return new FlacPictureBlocks(blocks, headers.ToArray());
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException)
        {
            return null;
        }
    }

    // type, mime length, mime, description length, description, width, height, depth, colours,
    // data length, data: every number 32-bit big-endian (FLAC format, METADATA_BLOCK_PICTURE).
    private static Block? ReadPictureHeader(Stream stream, long headerOffset, int blockLength)
    {
        var end = headerOffset + 4 + blockLength;
        Span<byte> words = stackalloc byte[20];
        // Reads count big-endian words that must lie inside the block; false when they do not.
        bool Words(Span<byte> into) => stream.Position + into.Length <= end && ReadExactly(stream, into);
        static uint At(Span<byte> w, int i) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(w.Slice(i * 4, 4));

        if (!Words(words[..8])) return null;
        var type = At(words, 0);
        var mimeLength = At(words, 1);
        if (stream.Position + mimeLength > end) return null;
        stream.Position += mimeLength;
        if (!Words(words[..4])) return null;
        var descriptionLength = At(words, 0);
        if (stream.Position + descriptionLength > end) return null;
        stream.Position += descriptionLength;
        // Width, height, colour depth, colours used, then the data length.
        if (!Words(words)) return null;
        var dataLength = At(words, 4);
        var dataOffset = stream.Position;
        if (dataLength > int.MaxValue || dataOffset + dataLength > end) return null;
        return new Block(type, dataOffset, (int)dataLength);
    }

    /// <summary>
    /// A read-only view of <paramref name="inner"/> in which each PICTURE block reads as a PADDING
    /// block of the same length (its last-block flag kept), so TagLib# skips it unread. Nothing
    /// else changes: every offset, the length and all other bytes are the file's own.
    /// </summary>
    public override Stream Hide(Stream inner) => Blocks.Count == 0 ? inner : new HidingStream(inner, _headerOffsets);

    private sealed class HidingStream(Stream inner, long[] hidden) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => false;
        public override long Length => inner.Length;
        public override long Position { get => inner.Position; set => inner.Position = value; }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var at = inner.Position;
            var n = inner.Read(buffer);
            foreach (var h in hidden)
                if (h >= at && h < at + n)
                    buffer[(int)(h - at)] = (byte)((buffer[(int)(h - at)] & 0x80) | PaddingBlock);
            return n;
        }

        // The file itself belongs to whoever opened it.
        protected override void Dispose(bool disposing) { }
    }
}
