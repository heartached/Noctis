using System.Buffers;

namespace Noctis.Services;

/// <summary>
/// The buffers one scan or cover pass reads its pictures into (<see cref="PictureBytes"/>), with
/// everything it holds counted: the buffers out and the free ones kept for reuse together stay
/// within <see cref="Capacity"/>. A worker that would go past it waits for a buffer to come back
/// (a free one is let go first). Measured 12-14: a shared ArrayPool kept up to two free arrays
/// per power-of-two size on top of the ones out, 96 MB for 10 MB pictures, and buffers sized to
/// the picture were let go and made again for each larger one; this one hands out 16 MB buffers
/// and reuses any free buffer large enough. One picture larger than the whole capacity is
/// still read, alone. The pass drops the pool when it ends.
/// </summary>
public sealed class PictureBufferPool : ArrayPool<byte>
{
    // FLAC picture blocks are under 16 MB (a 24-bit length): one size fits nearly every picture, so
    // a buffer that comes back always serves the next one and none is made twice.
    private const int Granule = 16 * 1024 * 1024;

    private readonly object _gate = new();
    private readonly List<byte[]> _free = new();
    private long _out;      // bytes of the buffers handed out
    private long _kept;     // bytes of the free buffers kept
    private long _peak;

    public PictureBufferPool(long capacity) => Capacity = Math.Max(Granule, capacity);

    public long Capacity { get; }

    /// <summary>Highest bytes held (out and kept) at once. For tests.</summary>
    public long PeakHeld { get { lock (_gate) return _peak; } }

    /// <summary>Bytes held right now (out and kept). For tests.</summary>
    public long Held { get { lock (_gate) return _out + _kept; } }

    public override byte[] Rent(int minimumLength)
    {
        var span = ScanSpans.Start();
        try
        {
            lock (_gate)
            {
                while (true)
                {
                    // The smallest free buffer that fits.
                    var best = -1;
                    for (var i = 0; i < _free.Count; i++)
                        if (_free[i].Length >= minimumLength && (best < 0 || _free[i].Length < _free[best].Length)) best = i;
                    if (best >= 0)
                    {
                        var reused = _free[best];
                        _free.RemoveAt(best);
                        _kept -= reused.Length;
                        _out += reused.Length;
                        return reused;
                    }

                    var size = (long)Math.Min(Array.MaxLength, ((long)minimumLength + Granule - 1) / Granule * Granule);
                    // Room is made by letting free buffers go (none of them fits) before waiting.
                    while (_free.Count > 0 && _out + _kept + size > Capacity)
                    {
                        _kept -= _free[^1].Length;
                        _free.RemoveAt(_free.Count - 1);
                    }
                    if (_out == 0 || _out + _kept + size <= Capacity)
                    {
                        _out += size;
                        _peak = Math.Max(_peak, _out + _kept);
                        return new byte[size];
                    }
                    Monitor.Wait(_gate);
                }
            }
        }
        finally
        {
            ScanSpans.Add("picture buffer wait", span);
        }
    }

    public override void Return(byte[] array, bool clearArray = false)
    {
        lock (_gate)
        {
            _out -= array.Length;
            _free.Add(array);
            _kept += array.Length;
            Monitor.PulseAll(_gate);
        }
    }
}
