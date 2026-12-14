using System.Runtime.InteropServices;
using LibVLCSharp.Shared;

namespace Noctis.Services;

/// <summary>
/// A local file whose path LibVLC cannot open (see <see cref="NativeFilePath"/>: 260 characters or
/// longer, on a volume with 8.3 short names turned off, so no shorter path exists), served to
/// LibVLC through callbacks from a .NET stream, which opens long paths. Seekable; the file is
/// open only while LibVLC has the media open, and shared for reading, writing and deleting, as
/// <see cref="ContainerTrimInput"/> opens its files. Like every media read through callbacks it
/// is never pre-parsed, so it carries the source format read here (<see cref="TryGetFormat"/>)
/// for what a pre-parse would have told. Also serves an MP3 from its first audio frame when its
/// ID3 tag claims more bytes than the file has or junk comes before it, and without the runs of
/// junk inside its audio (<see cref="CreateMediaFrom"/>).
/// </summary>
internal sealed class LongPathInput : MediaInput
{
    private readonly string _path;
    // Bytes of the file before what LibVLC is served (0: the whole file).
    private readonly long _start;
    // Runs of the file after _start that LibVLC is not served (sorted, apart), and the file's
    // length when they were found: a file rewritten since is served whole from _start.
    private readonly IReadOnlyList<Mp3FrameScan.ByteRun> _cuts;
    private readonly long _cutsFileLength;
    // What LibVLC is served, in order: (served offset, file offset, length).
    private (long At, long File, long Length)[] _parts = [];
    private readonly object _gate = new();
    private FileStream? _stream;
    private byte[] _buffer = Array.Empty<byte>();
    private long _position;
    private int _opens;
    private bool _released;

    private LongPathInput(string path, long start, int rate, int channels,
        IReadOnlyList<Mp3FrameScan.ByteRun>? cuts = null, long cutsFileLength = 0)
    {
        _path = path;
        _start = start;
        _cuts = cuts ?? [];
        _cutsFileLength = cutsFileLength;
        Rate = rate;
        Channels = channels;
        CanSeek = true;
    }

    /// <summary>The source's sample rate and channel count (0 = unknown).</summary>
    public int Rate { get; }
    public int Channels { get; }

    /// <summary>The media for <paramref name="path"/>, read through a .NET stream, with the
    /// source format TagLib reads from the file (it opens long paths too).</summary>
    public static Media CreateMedia(LibVLC libVlc, string path)
    {
        var (rate, channels) = ReadFormat(path);
        DebugLogger.Info(DebugLogger.Category.Playback, "LongPath.StreamOpen",
            $"file={Path.GetFileName(path)}, length={path.Length}, rate={rate}, channels={channels}");
        return new LongPathMedia(libVlc, new LongPathInput(path, 0, rate, channels));
    }

    /// <summary>The media for <paramref name="path"/> served from byte <paramref name="start"/> on,
    /// without the runs <paramref name="cuts"/> (of the file as it is now), with the source format
    /// the caller read there.</summary>
    public static Media CreateMediaFrom(LibVLC libVlc, string path, long start, int rate, int channels,
        IReadOnlyList<Mp3FrameScan.ByteRun>? cuts = null) =>
        new LongPathMedia(libVlc, new LongPathInput(path, start, rate, channels, cuts, cuts == null ? 0 : FileLength(path)));

    private static long FileLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return -1; }
    }

    /// <summary>The parts of a file of <paramref name="fileLength"/> bytes served from
    /// <paramref name="start"/> without <paramref name="cuts"/>: (served offset, file offset,
    /// length) each. Pure; internal for tests.</summary>
    internal static (long At, long File, long Length)[] PartsOf(long fileLength, long start, IReadOnlyList<Mp3FrameScan.ByteRun> cuts)
    {
        var parts = new List<(long, long, long)>();
        long at = 0, from = Math.Max(0, start);
        foreach (var cut in cuts)
        {
            var end = Math.Min(cut.Start, fileLength);
            if (end > from) { parts.Add((at, from, end - from)); at += end - from; }
            from = Math.Max(from, cut.End);
        }
        if (fileLength > from) parts.Add((at, from, fileLength - from));
        return parts.ToArray();
    }

    /// <summary>True for media served without runs of its file (see <see cref="CreateMediaFrom"/>).</summary>
    public static bool HasCuts(Media? media) => media is LongPathMedia { Input._cuts.Count: > 0 };

    /// <summary>True for media made by <see cref="CreateMedia"/> or <see cref="CreateMediaFrom"/>.</summary>
    public static bool IsLongPathMedia(Media? media) => media is LongPathMedia;

    /// <summary>The source format such a media carries (false when it is not one, or the rate is unknown).</summary>
    public static bool TryGetFormat(Media? media, out int rate, out int channels)
    {
        rate = channels = 0;
        if (media is not LongPathMedia m) return false;
        rate = m.Input.Rate;
        channels = m.Input.Channels;
        return rate > 0;
    }

    /// <summary>A file's sample rate and channel count as TagLib reads them; (0, 0) when it cannot.</summary>
    internal static (int Rate, int Channels) ReadFormat(string path)
    {
        try
        {
            using var file = TagLib.File.Create(path, TagLib.ReadStyle.Average);
            var p = file.Properties;
            return p == null ? (0, 0) : (Math.Max(0, p.AudioSampleRate), Math.Max(0, p.AudioChannels));
        }
        catch (Exception ex)
        {
            DebugLogger.Warn(DebugLogger.Category.Playback, "LongPath.FormatUnread", $"{ex.GetType().Name}: {ex.Message}");
            return (0, 0);
        }
    }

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
                var length = _stream.Length;
                _parts = PartsOf(length, _start, length == _cutsFileLength ? _cuts : []);
                size = _parts.Length == 0 ? 0 : (ulong)(_parts[^1].At + _parts[^1].Length);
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
                var n = 0;
                while (n < want)
                {
                    // The part holding the position: read up to its end, then on from the next.
                    var i = _parts.Length - 1;
                    while (i >= 0 && _parts[i].At > _position) i--;
                    if (i < 0 || _position >= _parts[i].At + _parts[i].Length) break;
                    var into = _position - _parts[i].At;
                    _stream.Position = _parts[i].File + into;
                    var read = _stream.Read(_buffer, n, (int)Math.Min(want - n, _parts[i].Length - into));
                    if (read <= 0) break;
                    n += read;
                    _position += read;
                }
                if (n <= 0) return 0;
                Marshal.Copy(_buffer, 0, buf, n);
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
