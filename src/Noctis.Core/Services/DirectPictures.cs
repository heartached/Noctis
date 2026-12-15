namespace Noctis.Services;

/// <summary>
/// The embedded pictures of a file, found where they lie in it without TagLib# reading them, so a
/// tag read can hand TagLib# a view of the file without them (<see cref="Hide"/>) and read only
/// the picture it wants, once (<see cref="ReadBest(Stream)"/>), or just hash it as it streams past
/// (<see cref="FingerprintBest"/>). TagLib# loads every picture of a FLAC, an MP3's ID3v2 tag or
/// an M4A's covr atom whatever the ReadStyle and copies it several times on the way (12-14, a
/// 7.7 MB PNG: 62 MB allocated to read one FLAC song, 54 MB for an MP3, 31 MB for an M4A).
/// Each format's reader returns null for anything it does not know for certain how TagLib# would
/// read, and the file is then read the usual way.
/// </summary>
internal abstract class DirectPictures
{
    protected const uint FrontCover = 3;   // TagLib.PictureType.FrontCover

    /// <summary>One picture: its picture type (TagLib.PictureType) and where its bytes lie in the file.</summary>
    internal readonly record struct Block(uint Type, long DataOffset, int DataLength);

    public IReadOnlyList<Block> Blocks { get; }

    protected DirectPictures(IReadOnlyList<Block> blocks) => Blocks = blocks;

    /// <summary>The pictures of <paramref name="stream"/>, a file named <paramref name="path"/>; null
    /// when this format has no direct reader or the file is anything but plain.</summary>
    public static DirectPictures? Find(string path, Stream stream)
    {
        var ext = Path.GetExtension(path);
        if (ext.Equals(".flac", StringComparison.OrdinalIgnoreCase)) return FlacPictureBlocks.Find(stream);
        if (ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)) return Id3v2Pictures.Find(stream);
        if (ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase) || ext.Equals(".m4b", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase))
            return Mp4CoverAtoms.Find(stream);
        return null;
    }

    /// <summary>Whether <see cref="Find"/> has a reader for <paramref name="path"/>'s format.</summary>
    public static bool HasReader(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".flac", StringComparison.OrdinalIgnoreCase) || ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".m4a", StringComparison.OrdinalIgnoreCase) || ext.Equals(".m4b", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A read-only view of <paramref name="inner"/> without the pictures, as TagLib# reads it.</summary>
    public abstract Stream Hide(Stream inner);

    /// <summary>
    /// The picture <c>MetadataService.SelectBestEmbeddedPicture</c> would pick (a front cover before
    /// any other, the largest within each, the first of equals; empty ones skipped), read from
    /// <paramref name="stream"/> into one array; null when there is none or it cannot be read.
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
    /// <see cref="TrackArtwork.Fingerprint"/> of what <see cref="ReadBest(Stream)"/> would return,
    /// hashed as it streams past in a small pooled buffer: the scan needs every song's fingerprint
    /// but only one picture per album.
    /// </summary>
    public string? FingerprintBest(Stream stream)
    {
        if (Best() is not { } chosen) return null;
        var span = ScanSpans.Start();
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
            var hash = Convert.ToHexString(sha1.GetHashAndReset());
            ScanSpans.Add("picture hash (streamed)", span);
            return hash;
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

    protected static bool ReadExactly(Stream s, Span<byte> buffer)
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

    /// <summary>Reads <paramref name="count"/> bytes at <paramref name="offset"/>; null past the end.</summary>
    protected static byte[]? ReadAt(Stream s, long offset, int count)
    {
        if (offset < 0 || count < 0 || offset + count > s.Length) return null;
        var bytes = new byte[count];
        s.Position = offset;
        return ReadExactly(s, bytes) ? bytes : null;
    }
}

/// <summary>
/// A read-only view of a file with some byte ranges taken out and some bytes replaced (the sizes
/// of the boxes or the tag that held them): what TagLib# would read if the pictures had never
/// been written. Positions and the length are the view's own.
/// </summary>
internal sealed class SplicedStream : Stream
{
    private readonly Stream _inner;
    // Kept ranges of the file, in order: (file start, length, view start).
    private readonly List<(long Start, long Length, long ViewStart)> _kept = new();
    private readonly List<(long Offset, byte[] Bytes)> _patches;
    private long _position;

    /// <param name="removed">File ranges to leave out, in order, not overlapping.</param>
    /// <param name="patches">File offsets (outside the removed ranges) whose bytes read as given.</param>
    public SplicedStream(Stream inner, IReadOnlyList<(long Start, long Length)> removed, List<(long Offset, byte[] Bytes)> patches)
    {
        _inner = inner;
        _patches = patches;
        long file = 0, view = 0;
        foreach (var (start, length) in removed)
        {
            if (start > file) { _kept.Add((file, start - file, view)); view += start - file; }
            file = start + length;
        }
        var total = inner.Length;
        if (total > file) { _kept.Add((file, total - file, view)); view += total - file; }
        Length = view;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length { get; }
    public override long Position { get => _position; set => _position = value; }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin)
    {
        _position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            _ => Length + offset,
        };
        return _position;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var total = 0;
        while (buffer.Length > 0 && _position < Length)
        {
            var i = _kept.FindLastIndex(k => k.ViewStart <= _position);
            if (i < 0) break;
            var (start, length, viewStart) = _kept[i];
            var within = _position - viewStart;
            if (within >= length) break;
            var file = start + within;
            var want = (int)Math.Min(buffer.Length, length - within);
            _inner.Position = file;
            var n = _inner.Read(buffer[..want]);
            if (n <= 0) break;
            foreach (var (at, bytes) in _patches)
                for (var j = 0; j < bytes.Length; j++)
                    if (at + j >= file && at + j < file + n)
                        buffer[(int)(at + j - file)] = bytes[j];
            buffer = buffer[n..];
            _position += n;
            total += n;
        }
        return total;
    }

    // The file itself belongs to whoever opened it.
    protected override void Dispose(bool disposing) { }
}
