using System.Text;

namespace Noctis.Services;

/// <summary>
/// Appends text lines to a stream on a thread of its own, so the thread that logs never
/// waits for the disk. A flushed append to a file on a busy hard disk blocked its caller
/// for 0.3-2.7 s in a measured write burst (11-29), and the session log and the frame log
/// were written that way on the UI thread: every log line became a possible freeze, the
/// stall detector's own "UI.Stall" line included (842 ms in one trace). Lines keep the
/// order they were queued in and are flushed after each batch, so the file trails the
/// caller by milliseconds on a healthy disk. <see cref="Drain"/> waits for what is queued
/// (crash and exit paths); a write error makes the writer drop further lines, as the
/// synchronous writers it replaces did.
/// </summary>
internal sealed class BackgroundLineWriter
{
    /// <summary>Lines held while the disk does not keep up; past this, new lines are dropped.</summary>
    internal const int MaxPending = 20_000;

    private static readonly object TruncateToken = new();

    private readonly TextWriter _writer;
    private readonly Stream _stream;
    private readonly object _gate = new();
    private readonly Queue<object> _pending = new();
    private readonly Thread _thread;
    private long _queued;   // items accepted, under _gate
    private long _done;     // items written (or dropped by a failure), under _gate
    private bool _closing;
    private bool _failed;

    public BackgroundLineWriter(Stream stream, Encoding encoding, string threadName)
    {
        _stream = stream;
        _writer = new StreamWriter(stream, encoding) { AutoFlush = false };
        _thread = new Thread(Run) { IsBackground = true, Name = threadName };
        _thread.Start();
    }

    /// <summary>True once a write failed; later lines are dropped.</summary>
    public bool Failed
    {
        get { lock (_gate) return _failed; }
    }

    /// <summary>Queues a line. Never blocks on IO.</summary>
    public void Enqueue(string line) => Add(line);

    /// <summary>Queues a truncation of the file to zero length, in order with the lines.</summary>
    public void EnqueueTruncate() => Add(TruncateToken);

    private void Add(object item)
    {
        lock (_gate)
        {
            if (_closing || _failed || _pending.Count >= MaxPending) return;
            _pending.Enqueue(item);
            _queued++;
            Monitor.PulseAll(_gate);
        }
    }

    /// <summary>
    /// Waits until everything queued before this call is written and flushed, or
    /// <paramref name="timeout"/> passes. False on a timeout.
    /// </summary>
    public bool Drain(TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        lock (_gate)
        {
            var target = _queued;
            while (_done < target && !_failed)
            {
                var left = deadline - DateTime.UtcNow;
                if (left <= TimeSpan.Zero) return false;
                Monitor.Wait(_gate, left);
            }
            return true;
        }
    }

    /// <summary>
    /// Writes what is queued, stops the thread and closes the stream, waiting at most
    /// <paramref name="timeout"/>. False when the disk did not finish in time: the thread
    /// then keeps the stream and exits with the process.
    /// </summary>
    public bool Close(TimeSpan timeout)
    {
        var drained = Drain(timeout);
        lock (_gate)
        {
            _closing = true;
            Monitor.PulseAll(_gate);
        }
        if (!drained || !_thread.Join(TimeSpan.FromSeconds(1))) return false;
        try { _writer.Dispose(); } catch { /* already gone */ }
        return true;
    }

    private void Run()
    {
        var batch = new List<object>();
        while (true)
        {
            lock (_gate)
            {
                while (_pending.Count == 0 && !_closing)
                    Monitor.Wait(_gate);
                if (_pending.Count == 0) return; // closing, all written
                while (_pending.Count > 0) batch.Add(_pending.Dequeue());
            }

            var ok = true;
            try
            {
                foreach (var item in batch)
                {
                    if (ReferenceEquals(item, TruncateToken))
                    {
                        _writer.Flush();
                        _stream.SetLength(0);
                    }
                    else
                    {
                        _writer.WriteLine((string)item);
                    }
                }
                _writer.Flush();
            }
            catch
            {
                ok = false; // the disk went away: stay memory-only from here on
            }

            lock (_gate)
            {
                _done += batch.Count;
                if (!ok)
                {
                    _failed = true;
                    _done += _pending.Count;
                    _pending.Clear();
                }
                Monitor.PulseAll(_gate);
            }
            batch.Clear();
            if (!ok) return;
        }
    }
}
