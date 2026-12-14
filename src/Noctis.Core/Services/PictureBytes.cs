using System.Buffers;
using Noctis.Helpers;

namespace Noctis.Services;

/// <summary>
/// A cover picture's bytes, read into a buffer rented from a pool when the reader can (a plain
/// FLAC's picture block, <see cref="FlacPictureBlocks"/>); <see cref="Dispose"/> gives the buffer
/// back. A scan or a cover rebuild reads one 5-15 MB picture per album: as fresh arrays they all
/// landed on the large object heap, which is collected only by a full collection, so a pass over a
/// big library kept 200-450 MB of dead pictures around at any time (12-14). A pass owns its pool,
/// and lets it go when it ends; how much all passes hold at once is bounded by <see cref="HeldBudget"/>.
/// </summary>
public sealed class PictureBytes : IDisposable
{
    /// <summary>
    /// Rented picture buffers held at once, across every worker of every pass: a worker that would
    /// go past it waits before reading its picture. Without it each of the eight workers held one
    /// (up to 16 MB) while waiting its turn to re-encode. Internal for tests.
    /// </summary>
    internal static readonly ByteBudget HeldBudget = new(48L * 1024 * 1024);

    private byte[]? _buffer;
    private readonly ArrayPool<byte>? _pool;
    private readonly ByteBudget.Lease _lease;

    private PictureBytes(byte[] buffer, int length, ArrayPool<byte>? pool, ByteBudget.Lease lease = default)
    {
        _buffer = buffer;
        Length = length;
        _pool = pool;
        _lease = lease;
    }

    /// <summary>Wraps a picture read as a plain array (nothing to give back); null when there is none.</summary>
    public static PictureBytes? Of(byte[]? bytes) => bytes is { Length: > 0 } ? new PictureBytes(bytes, bytes.Length, null) : null;

    /// <summary>As <see cref="Of"/>, keeping an empty array as it is (for readers that returned one before).</summary>
    internal static PictureBytes? Wrap(byte[]? bytes) => bytes is null ? null : new PictureBytes(bytes, bytes.Length, null);

    /// <summary>A buffer of <paramref name="length"/> bytes from <paramref name="pool"/>, to be filled by
    /// the reader; waits while the pictures already held leave no room (<see cref="HeldBudget"/>).</summary>
    internal static PictureBytes Rent(ArrayPool<byte> pool, int length)
    {
        // What the pool hands out: its buckets are powers of two.
        var lease = HeldBudget.Acquire((long)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, length)));
        try
        {
            return new PictureBytes(pool.Rent(length), length, pool, lease);
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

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
        if (buffer is null || _pool is null) return;
        _pool.Return(buffer);
        _lease.Dispose();
    }
}
