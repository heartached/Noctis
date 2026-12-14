namespace Noctis.Services;

/// <summary>
/// The PICTURE blocks of a plain FLAC, found by walking the block headers, so a tag read does not
/// have TagLib# load them. TagLib# reads every PICTURE block whatever the ReadStyle and copies its
/// bytes about six times on the way (12-14, a 7.7 MB PNG: 46 MB allocated by File.Create alone,
/// 62 MB for a scan's read of one song), all on the large object heap; a first scan or a cover
/// rebuild of a big lossless library went to about 1 GB that way. <see cref="Open"/> gives TagLib
/// the file with those blocks marked as PADDING (which it skips without reading), and
/// <see cref="ReadBest"/> reads the chosen picture once, into one array of its exact size.
/// </summary>
internal sealed class FlacPictureBlocks
{
    private const int PictureBlock = 6;
    private const int PaddingBlock = 1;
    private const int FrontCover = 3;   // TagLib.PictureType.FrontCover

    /// <summary>One PICTURE block: where its header byte is, its picture type, and where its picture data lies.</summary>
    internal readonly record struct Block(long HeaderOffset, uint Type, long DataOffset, int DataLength);

    public IReadOnlyList<Block> Blocks { get; }

    private FlacPictureBlocks(IReadOnlyList<Block> blocks) => Blocks = blocks;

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
                }
                position += 4 + blockLength;
                if (isLast || position >= length) break;
            }
            return new FlacPictureBlocks(blocks);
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
        return new Block(headerOffset, type, dataOffset, (int)dataLength);
    }

    /// <summary>
    /// The picture <c>MetadataService.SelectBestEmbeddedPicture</c> would pick from these blocks (a
    /// front cover before any other, the largest within each, the first of equals; empty ones
    /// skipped), read from <paramref name="stream"/> into one array; null when there is none or
    /// it cannot be read.
    /// </summary>
    public byte[]? ReadBest(Stream stream)
    {
        if (Best() is not { } chosen) return null;
        try
        {
            var data = new byte[chosen.DataLength];
            stream.Position = chosen.DataOffset;
            return ReadExactly(stream, data) ? data : null;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException)
        {
            return null;
        }
    }

    /// <summary>As <see cref="ReadBest(Stream)"/>, into a buffer rented from <paramref name="pool"/>.</summary>
    public PictureBytes? ReadBest(Stream stream, System.Buffers.ArrayPool<byte> pool)
    {
        if (Best() is not { } chosen) return null;
        var picture = PictureBytes.Rent(pool, chosen.DataLength);
        try
        {
            stream.Position = chosen.DataOffset;
            if (ReadExactly(stream, picture.Writable)) return picture;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException)
        {
        }
        picture.Dispose();
        return null;
    }

    /// <summary>
    /// <see cref="TrackArtwork.Fingerprint"/> of what <see cref="ReadBest"/> would return, hashed
    /// as it streams past in a small pooled buffer: the scan needs every song's fingerprint but
    /// only one picture per album.
    /// </summary>
    public string? FingerprintBest(Stream stream)
    {
        if (Best() is not { } chosen) return null;
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(1 << 16);
        try
        {
            using var sha1 = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA1);
            stream.Position = chosen.DataOffset;
            var left = chosen.DataLength;
            while (left > 0)
            {
                var n = stream.Read(buffer, 0, Math.Min(left, buffer.Length));
                if (n <= 0) return null;
                sha1.AppendData(buffer, 0, n);
                left -= n;
            }
            return Convert.ToHexString(sha1.GetHashAndReset());
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or ObjectDisposedException)
        {
            return null;
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private Block? Best()
    {
        Block? bestFront = null, bestAny = null;
        foreach (var block in Blocks)
        {
            if (block.DataLength == 0) continue;
            if (bestAny is not { } any || block.DataLength > any.DataLength) bestAny = block;
            if (block.Type == FrontCover && (bestFront is not { } front || block.DataLength > front.DataLength)) bestFront = block;
        }
        return bestFront ?? bestAny;
    }

    /// <summary>
    /// A read-only view of <paramref name="inner"/> in which each PICTURE block reads as a PADDING
    /// block of the same length (its last-block flag kept), so TagLib# skips it unread. Nothing
    /// else changes: every offset, the length and all other bytes are the file's own.
    /// </summary>
    public Stream Hide(Stream inner) => Blocks.Count == 0 ? inner : new HidingStream(inner, Blocks.Select(b => b.HeaderOffset).ToArray());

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

    private static bool ReadExactly(Stream s, Span<byte> buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = s.Read(buffer[read..]);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }
}
