namespace Noctis.Helpers;

/// <summary>
/// A semaphore counted in bytes: work that holds a lot of memory for a moment (a 3000 px cover
/// decoded to 36 MB of pixels to be re-encoded) waits until what is already running leaves room
/// for it. A count of workers alone does not bound memory when one item can be 100 times
/// another. One item larger than the whole budget still runs, alone.
/// </summary>
public sealed class ByteBudget
{
    private readonly object _gate = new();
    private long _inUse;

    public ByteBudget(long capacity) => Capacity = Math.Max(1, capacity);

    public long Capacity { get; }

    /// <summary>Bytes held right now. For tests.</summary>
    public long InUse { get { lock (_gate) return _inUse; } }

    /// <summary>Highest <see cref="InUse"/> seen. For tests.</summary>
    public long PeakInUse { get { lock (_gate) return _peak; } }
    private long _peak;

    /// <summary>Waits until <paramref name="bytes"/> fit (or nothing else is running), then holds them until the lease is disposed.</summary>
    public Lease Acquire(long bytes)
    {
        bytes = Math.Max(0, bytes);
        lock (_gate)
        {
            while (_inUse > 0 && _inUse + bytes > Capacity)
                Monitor.Wait(_gate);
            _inUse += bytes;
            if (_inUse > _peak) _peak = _inUse;
        }
        return new Lease(this, bytes);
    }

    private void Release(long bytes)
    {
        lock (_gate)
        {
            _inUse -= bytes;
            Monitor.PulseAll(_gate);
        }
    }

    public readonly struct Lease : IDisposable
    {
        private readonly ByteBudget? _owner;
        private readonly long _bytes;

        internal Lease(ByteBudget owner, long bytes)
        {
            _owner = owner;
            _bytes = bytes;
        }

        public void Dispose() => _owner?.Release(_bytes);
    }
}
