using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using LibVLCSharp.Shared;
using Noctis.Services;

namespace Noctis.Controls;

/// <summary>
/// Settings › Lyrics › Lyrics background › Preload Video Into Memory (Discord 12-08, off by
/// default): a video that plays in step with the song is read into the app's memory on a
/// background thread, and once it is in, LibVLC reads it from there instead of from the disk. On
/// a slow or busy hard drive every seek of the clip waited for the disk (measured 12-08 on a busy
/// HDD: in step 0.3-5 s after a seek, against 0.1-0.2 s from memory). Windows' own file cache is
/// no help on a machine short of memory: it let go of most of a 200 MB clip within 30 s.
/// <para>
/// The clip still opens by path (VideoBackdrop): opened through this input on a busy disk it
/// took 2-3 s to get in step against 0.3-1.9 s by path. Reading starts once it is in step
/// (<see cref="BeginLoading"/>: started with the clip it raced the opening reads), and when it
/// is in, a player reading from here takes over with a crossover. At most <see cref="CapBytes"/>
/// are held: the part from where the clip starts to its end first, then its beginning; what is
/// not held (a long 4K video) is read from the file. The memory goes with the player
/// (<see cref="Dispose"/>): a song change, the lyrics page or panel closing.
/// </para>
/// </summary>
internal sealed class PreloadedVideoInput : MediaInput
{
    public const int ChunkBytes = 1 << 20;
    /// <summary>Most of one clip held in memory: a 1080p music video at 8 Mbit/s is about
    /// 60 MB a minute, so this holds a whole 4-minute one.</summary>
    public const long CapBytes = 256L * ChunkBytes;

    private readonly string _path;
    private readonly long _length;
    private readonly byte[]?[] _chunks;
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cancel = new();
    private FileStream? _file;          // LibVLC's reads of what is not in memory yet
    private byte[] _readBuffer = Array.Empty<byte>();
    private long _position;
    private long _loadedBytes;
    private bool _disposed;

    private static long s_liveBytes;
    private static int s_live;

    /// <summary>Bytes held by every live input, app-wide (tests, the Stop log line).</summary>
    internal static long LiveBytes => Interlocked.Read(ref s_liveBytes);

    /// <summary>Inputs not yet disposed, app-wide (tests).</summary>
    internal static int LiveCount => Volatile.Read(ref s_live);

    /// <summary>Bytes of this clip in memory now.</summary>
    public long LoadedBytes => Interlocked.Read(ref _loadedBytes);

    /// <summary>Done reading (all it holds is in), cancelled, or failed; pending until <see cref="BeginLoading"/>.</summary>
    public System.Threading.Tasks.Task Loading => _loading.Task;

    private readonly System.Threading.Tasks.TaskCompletionSource _loading = new(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly IReadOnlyList<int> _order;
    private readonly bool[] _planned; // the chunks held (within the cap)
    private int _begun;

    public long Length => _length;

    /// <summary>The clip's path.</summary>
    public string FilePath => _path;

    private PreloadedVideoInput(string path, long length, long startByte, long capBytes)
    {
        _path = path;
        _length = length;
        _chunks = new byte[ChunkCount(length)][];
        CanSeek = true;
        Interlocked.Increment(ref s_live);
        _order = LoadOrder(length, startByte, capBytes);
        _planned = new bool[_chunks.Length];
        foreach (var i in _order) _planned[i] = true;
    }

    /// <summary>Starts reading into memory on a thread of its own (once; any thread).</summary>
    public void BeginLoading()
    {
        if (Interlocked.Exchange(ref _begun, 1) != 0) return;
        var thread = new Thread(() =>
        {
            try { Load(_order); }
            finally { _loading.TrySetResult(); }
        }) { IsBackground = true, Name = "Video preload", Priority = ThreadPriority.BelowNormal };
        thread.Start();
    }

    /// <summary>
    /// An input for <paramref name="path"/> that will read it into memory from about where the
    /// clip opens (<paramref name="startMs"/> of <paramref name="lengthMs"/>) once
    /// <see cref="BeginLoading"/> is called. Null when the file cannot be opened (the caller opens
    /// it by path as before).
    /// </summary>
    public static PreloadedVideoInput? Start(string path, long startMs, long lengthMs, long capBytes = CapBytes)
    {
        try
        {
            var length = new FileInfo(path).Length;
            if (length <= 0) return null;
            return new PreloadedVideoInput(path, length, StartByte(length, startMs, lengthMs), capBytes);
        }
        catch
        {
            return null;
        }
    }

    internal static int ChunkCount(long length) => length <= 0 ? 0 : (int)((length + ChunkBytes - 1) / ChunkBytes);

    /// <summary>The byte about <paramref name="startMs"/> into a clip of <paramref name="lengthMs"/>
    /// (video bitrates are close enough to even for this); 0 when the length is unknown.</summary>
    internal static long StartByte(long length, long startMs, long lengthMs) =>
        lengthMs > 0 && startMs > 0 ? (long)(length * Math.Clamp(startMs / (double)lengthMs, 0, 1)) : 0;

    /// <summary>
    /// The chunks read, in order: from the one holding <paramref name="startByte"/> to the end
    /// (what plays next), then from the beginning (seeks back); never more than
    /// <paramref name="capBytes"/> worth. Pure; internal for tests.
    /// </summary>
    internal static IReadOnlyList<int> LoadOrder(long length, long startByte, long capBytes)
    {
        var count = ChunkCount(length);
        var cap = (int)Math.Min(count, Math.Max(0, capBytes / ChunkBytes));
        var first = count == 0 ? 0 : (int)Math.Clamp(startByte / ChunkBytes, 0, count - 1);
        var order = new List<int>(cap);
        for (var i = 0; i < count && order.Count < cap; i++)
            order.Add((first + i) % count);
        return order;
    }

    private void Load(IReadOnlyList<int> order)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            using var file = new FileStream(_path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
            // Behind the song's own reads and LibVLC's on the same disk (Vista and later).
            var low = LowerIoPriority(file);
            if (MusicVideoTrace.IsOn) MusicVideoTrace.Write($"preload begins: {order.Count} chunks, low I/O priority={low}");
            foreach (var index in order)
            {
                if (_cancel.IsCancellationRequested) return;
                if (Volatile.Read(ref _chunks[index]) != null) continue; // LibVLC asked for it first
                var offset = (long)index * ChunkBytes;
                var size = (int)Math.Min(ChunkBytes, _length - offset);
                var chunk = GC.AllocateUninitializedArray<byte>(size);
                var readAt = clock.ElapsedMilliseconds;
                file.Position = offset;
                file.ReadExactly(chunk, 0, size);
                // Half the disk's time at most: as long a rest as the read took (nothing on a fast
                // disk; on a busy hard drive the song's reads and LibVLC's get the other half).
                var took = clock.ElapsedMilliseconds - readAt;
                if (took > 0) _cancel.Token.WaitHandle.WaitOne((int)Math.Min(took, 250));
                lock (_gate)
                {
                    if (_disposed) return;
                    if (_chunks[index] == null) Keep(index, chunk);
                }
            }
            if (MusicVideoTrace.IsOn) MusicVideoTrace.Write($"preload done: {LoadedBytes / ChunkBytes} MB in {clock.ElapsedMilliseconds} ms");
            DebugLogger.Info(DebugLogger.Category.Playback, "Backdrop.Preload",
                $"{Path.GetFileName(_path)}: {LoadedBytes / (double)ChunkBytes:0} MB of {_length / (double)ChunkBytes:0} MB in memory after {clock.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            // The clip went away, cannot be read, or memory ran short (a thread of its own: nothing
            // may escape): LibVLC keeps reading the file for what is not held.
            DebugLogger.Warn(DebugLogger.Category.Playback, "Backdrop.PreloadFailed", ex.Message);
        }
    }

    public override bool Open(out ulong size)
    {
        lock (_gate)
        {
            size = (ulong)_length;
            _position = 0;
            return !_disposed;
        }
    }

    public override int Read(IntPtr buf, uint len)
    {
        lock (_gate)
        {
            if (_disposed) return -1;
            if (_position >= _length) return 0;
            var index = (int)(_position / ChunkBytes);
            var within = (int)(_position - (long)index * ChunkBytes);
            if (_chunks[index] is { } chunk)
            {
                var n = (int)Math.Min(len, (uint)(chunk.Length - within));
                Marshal.Copy(chunk, within, buf, n);
                _position += n;
                return n;
            }
            try
            {
                // No RandomAccess hint: Windows reads ahead of LibVLC's small sequential reads, as it does for a clip opened by path.
                _file ??= new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.None);
                if (_planned[index] && Volatile.Read(ref _begun) != 0)
                {
                    // One the loader will hold (it has not got there yet): read all of it now and
                    // keep it, so it is not read from the disk twice. Not while the clip opens:
                    // LibVLC's small header reads would each cost a whole chunk then.
                    var size = (int)Math.Min(ChunkBytes, _length - (long)index * ChunkBytes);
                    var whole = GC.AllocateUninitializedArray<byte>(size);
                    _file.Position = (long)index * ChunkBytes;
                    _file.ReadExactly(whole, 0, size);
                    Keep(index, whole);
                    var m = (int)Math.Min(len, (uint)(size - within));
                    Marshal.Copy(whole, within, buf, m);
                    _position += m;
                    return m;
                }
                // Past the cap: from the file, up to the next chunk.
                var want = (int)Math.Min(len, (uint)(Math.Min(_length, (long)(index + 1) * ChunkBytes) - _position));
                if (_readBuffer.Length < want) _readBuffer = new byte[want];
                _file.Position = _position;
                var n = _file.Read(_readBuffer, 0, want);
                if (n <= 0) return 0;
                Marshal.Copy(_readBuffer, 0, buf, n);
                _position += n;
                return n;
            }
            catch (IOException)
            {
                return -1;
            }
        }
    }

    /// <summary>Holds chunk <paramref name="index"/> (under the lock).</summary>
    private void Keep(int index, byte[] chunk)
    {
        Volatile.Write(ref _chunks[index], chunk);
        _loadedBytes += chunk.Length;
        Interlocked.Add(ref s_liveBytes, chunk.Length);
    }

    public override bool Seek(ulong offset)
    {
        lock (_gate)
        {
            if (_disposed || offset > (ulong)_length) return false;
            _position = (long)offset;
            return true;
        }
    }

    public override void Close()
    {
        // Kept for a reopen (the sync restarts an ended clip with Stop + Play); let go in Dispose.
        lock (_gate)
        {
            _file?.Dispose();
            _file = null;
        }
    }

    /// <summary>Lets the clip's memory go. Call once LibVLC is done with it (after the player's Dispose).</summary>
    protected override void Dispose(bool disposing)
    {
        long released;
        lock (_gate)
        {
            if (_disposed) { base.Dispose(disposing); return; }
            _disposed = true;
            _cancel.Cancel();
            if (Volatile.Read(ref _begun) == 0) _loading.TrySetResult(); // never started: nothing to wait for
            released = _loadedBytes;
            _loadedBytes = 0;
            Array.Clear(_chunks);
            _file?.Dispose();
            _file = null;
        }
        Interlocked.Add(ref s_liveBytes, -released);
        Interlocked.Decrement(ref s_live);
        base.Dispose(disposing);
    }

    // FILE_IO_PRIORITY_HINT_INFO: IoPriorityHintLow (1). Best effort; nothing changes when it fails.
    private static bool LowerIoPriority(FileStream file)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var hint = 1;
            return SetFileInformationByHandle(file.SafeFileHandle, FileIoPriorityHintInfo, ref hint, sizeof(int));
        }
        catch
        {
            return false;
        }
    }

    private const int FileIoPriorityHintInfo = 12;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle handle, int infoClass, ref int info, int size);
}
