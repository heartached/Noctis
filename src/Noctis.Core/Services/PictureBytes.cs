using System.Buffers;

namespace Noctis.Services;

/// <summary>
/// A cover picture's bytes, read into a buffer rented from a pool when the reader can (a plain
/// FLAC's picture block, <see cref="FlacPictureBlocks"/>); <see cref="Dispose"/> gives the buffer
/// back. A scan or a cover rebuild reads one 5-15 MB picture per album: as fresh arrays they all
/// landed on the large object heap, which is collected only by a full collection, so a pass over a
/// big library kept 200-450 MB of dead pictures around at any time (12-14). A pass owns its pool,
/// and lets it go when it ends (<see cref="PictureBufferPool"/>).
/// </summary>
public sealed class PictureBytes : IDisposable
{
    private byte[]? _buffer;
    private readonly ArrayPool<byte>? _pool;

    private PictureBytes(byte[] buffer, int length, ArrayPool<byte>? pool)
    {
        _buffer = buffer;
        Length = length;
        _pool = pool;
    }

    /// <summary>Wraps a picture read as a plain array (nothing to give back); null when there is none.</summary>
    public static PictureBytes? Of(byte[]? bytes) => bytes is { Length: > 0 } ? new PictureBytes(bytes, bytes.Length, null) : null;

    /// <summary>As <see cref="Of"/>, keeping an empty array as it is (for readers that returned one before).</summary>
    internal static PictureBytes? Wrap(byte[]? bytes) => bytes is null ? null : new PictureBytes(bytes, bytes.Length, null);

    /// <summary>A buffer of <paramref name="length"/> bytes from <paramref name="pool"/>, to be filled by
    /// the reader (a <see cref="PictureBufferPool"/> makes it wait while the pass holds too much).</summary>
    internal static PictureBytes Rent(ArrayPool<byte> pool, int length) => new(pool.Rent(length), length, pool);

    public int Length { get; }

    public ReadOnlyMemory<byte> Memory => Buffer.AsMemory(0, Length);

    /// <summary>The array itself when it was not rented (<see cref="Of"/>), else null.</summary>
    internal byte[]? UnpooledArray => _pool is null ? _buffer : null;

    /// <summary>For the reader filling a rented buffer.</summary>
    internal Span<byte> Writable => Buffer.AsSpan(0, Length);

    private byte[] Buffer => _buffer ?? throw new ObjectDisposedException(nameof(PictureBytes));

    public void Dispose()
    {
        var buffer = Interlocked.Exchange(ref _buffer, null);
        if (buffer is not null) _pool?.Return(buffer);
    }
}
