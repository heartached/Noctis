using System.Runtime.InteropServices;
using LibVLCSharp.Shared;

namespace Noctis.Services;

/// <summary>
/// A local file whose path LibVLC cannot open (see <see cref="NativeFilePath"/>: 260 characters or
/// longer, on a volume with 8.3 short names turned off, so no shorter path exists), served to
/// LibVLC through callbacks from a .NET stream, which opens long paths. Seekable; the file is
/// open only while LibVLC has the media open, and shared for reading, writing and deleting, as
/// <see cref="ContainerTrimInput"/> opens its files. Like every media read through callbacks it
/// is never pre-parsed.
/// </summary>
internal sealed class LongPathInput : MediaInput
{
    private readonly string _path;
    private readonly object _gate = new();
    private FileStream? _stream;
    private byte[] _buffer = Array.Empty<byte>();
    private long _position;
    private int _opens;
    private bool _released;

    private LongPathInput(string path)
    {
        _path = path;
        CanSeek = true;
    }

    /// <summary>The media for <paramref name="path"/>, read through a .NET stream.</summary>
    public static Media CreateMedia(LibVLC libVlc, string path)
    {
        DebugLogger.Info(DebugLogger.Category.Playback, "LongPath.StreamOpen", $"file={Path.GetFileName(path)}, length={path.Length}");
        return new LongPathMedia(libVlc, new LongPathInput(path));
    }

    /// <summary>True for media made by <see cref="CreateMedia"/>.</summary>
    public static bool IsLongPathMedia(Media? media) => media is LongPathMedia;

    /// <summary>Test hook: how many inputs hold their file open right now.</summary>
    internal static int OpenFiles => Volatile.Read(ref s_openFiles);
    private static int s_openFiles;

    public override bool Open(out ulong size)
    {
        lock (_gate)
        {
            size = 0;
            try
            {
                if (_stream == null)
                {
                    _stream = new FileStream(_path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.RandomAccess);
                    Interlocked.Increment(ref s_openFiles);
                }
                size = (ulong)_stream.Length;
                _opens++;
                _position = 0;
                return true;
            }
            catch (Exception ex)
            {
                DebugLogger.Warn(DebugLogger.Category.Playback, "LongPath.OpenFailed", ex.Message);
                return false;
            }
        }
    }

    public override int Read(IntPtr buf, uint len)
    {
        lock (_gate)
        {
            if (_stream == null) return -1;
            var want = (int)Math.Min(len, 1u << 20);
            if (_buffer.Length < want) _buffer = new byte[want];
            try
            {
                _stream.Position = _position;
                var n = _stream.Read(_buffer, 0, want);
                if (n <= 0) return 0;
                Marshal.Copy(_buffer, 0, buf, n);
                _position += n;
                return n;
            }
            catch (IOException ex)
            {
                DebugLogger.Warn(DebugLogger.Category.Playback, "LongPath.ReadFailed", ex.Message);
                return -1;
            }
        }
    }

    public override bool Seek(ulong offset)
    {
        lock (_gate)
        {
            _position = (long)offset;
            return true;
        }
    }

    public override void Close()
    {
        lock (_gate)
        {
            if (_opens > 0) _opens--;
            if (_opens == 0) CloseFile();
            if (_released && _opens == 0) Dispose();
        }
    }

    /// <summary>The media was disposed: the input goes once LibVLC has closed it too.</summary>
    internal void Release()
    {
        lock (_gate)
        {
            _released = true;
            if (_opens == 0)
            {
                CloseFile();
                Dispose();
            }
        }
    }

    private void CloseFile()
    {
        if (_stream == null) return;
        _stream.Dispose();
        _stream = null;
        _buffer = Array.Empty<byte>();
        Interlocked.Decrement(ref s_openFiles);
    }

    private sealed class LongPathMedia : Media
    {
        public LongPathMedia(LibVLC libVlc, LongPathInput input) : base(libVlc, input) => Input = input;

        public LongPathInput Input { get; }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) Input.Release();
        }
    }
}
