using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using LibVLCSharp.Shared;

namespace Noctis.Controls;

/// <summary>
/// 12-14: a heavy animated cover stood still for ~0.17 s at every loop. LibVLC's input-repeat
/// ends the input at the loop's end: it waits until the last picture is shown, seeks back,
/// flushes the decoder and decodes from the first picture again, and a 2160 px Apple cover
/// (an 800 KB first picture, four pictures of reorder delay) took ~150 ms to give its first
/// picture (LibVLC's log, "Stream buffering done" to "Received first picture"); two or three
/// of each pass's pictures were lost as well.
///
/// This input serves LibVLC the cover as one endless fragmented MP4: the file's header once,
/// then its fragments over and over, each pass's decode times (tfdt) moved on by the pass's
/// length, so one pass runs into the next in one stream: the decoder is never flushed and the
/// next pass is decoded ahead like any other picture. A cover that is not fragmented gets its
/// fragments made here from its sample tables (one per run of pictures from a keyframe). The
/// file is read through .NET from wherever it is, under any name, shared for reading, writing
/// and deleting, so it can be moved or deleted while it plays, as with LibVLC's own reader (a
/// libavformat concat list, tried first, held the file against both, and only took plain names
/// in Noctis's own folder). A file written over in place no longer matches what was read: at
/// the next pass the stream gives up (<see cref="Broken"/>) and the caller opens the file as
/// before. Nothing is written anywhere and nothing but the boxes (a few KB) is held.
///
/// The MP4 reader may note every fragment it reads in its index, which no stream of a file ever
/// made grow for hours; measured, private bytes did not grow over 50 passes of a 2160 px cover
/// (CoverLoopMemoryProbe, 12-14), but as a bound the stream ends after <see cref="MaxSamples"/>
/// pictures and input-repeat starts it again: one restart in that many pictures, not one a pass.
/// </summary>
internal sealed class CoverLoopInput : MediaInput
{
    /// <summary>Pictures served before the stream ends and input-repeat restarts it
    /// (about 1 h 50 min at 30 fps).</summary>
    internal const long MaxSamples = 200_000;

    // A cover's moov or one fragment's moof larger than this is not a cover loop.
    private const int MaxBoxBytes = 16 * 1024 * 1024;

    private readonly string _path;
    private readonly byte[] _header;
    private readonly Fragment[] _fragments;
    private readonly long[] _fragmentStarts;   // each fragment's offset within a pass
    private readonly long _passBytes;
    private readonly long _passes;              // passes served before the stream ends
    private readonly object _gate = new();
    // The file as it was read: a file written over in place (its length or time changed) no
    // longer matches the boxes held here, so the stream gives up (Broken) at the next pass.
    private readonly long _fileLength;
    private readonly DateTime _fileWritten;
    private long _checkedPass = -1;
    private int _broken;
    private FileStream? _stream;
    private long _position;
    private byte[] _buffer = Array.Empty<byte>();
    private int _patchedFragment = -1;
    private long _patchedPass = -1;
    private byte[] _patched = Array.Empty<byte>();

    /// <summary>Test hook: the loops whose input refuses to open, as a reader that can't read it would.</summary>
    internal static Func<string, bool>? FailForTests { get; set; }

    /// <summary>Test hook: how many inputs hold their file open right now.</summary>
    internal static int OpenFiles => Volatile.Read(ref s_openFiles);
    private static int s_openFiles;

    /// <summary>The length of one pass in seconds of its video (tests, diagnostics).</summary>
    public double PassSeconds { get; }

    /// <summary>Pictures of the video track in one pass.</summary>
    public long PassSamples { get; }

    /// <summary>Whether the file was fragmented already (else fragments are made here).</summary>
    public bool WasFragmented { get; }

    /// <summary>Bytes served before the first pass, and in each pass (tests).</summary>
    internal long HeaderBytes => _header.Length;
    internal long PassBytes => _passBytes;

    /// <summary>Raised once, on LibVLC's input thread, when the file was written over in place or
    /// can no longer be read: the stream ends and the caller opens the file itself.</summary>
    public event Action? Broken;

    private CoverLoopInput(string path, Layout layout, long fileLength, DateTime fileWritten)
    {
        _path = path;
        _fileLength = fileLength;
        _fileWritten = fileWritten;
        _header = layout.Header;
        _fragments = layout.Fragments.ToArray();
        _fragmentStarts = new long[_fragments.Length];
        long at = 0;
        for (var i = 0; i < _fragments.Length; i++)
        {
            _fragmentStarts[i] = at;
            at += _fragments[i].Length;
        }
        _passBytes = at;
        PassSeconds = layout.PassSeconds;
        PassSamples = layout.PassSamples;
        WasFragmented = layout.WasFragmented;
        long passes = Math.Max(1, MaxSamples / Math.Max(1, layout.PassSamples));
        // A 32-bit decode time must not wrap.
        foreach (var fragment in _fragments)
            foreach (var time in fragment.Times)
                if (!time.Wide && time.Step > 0)
                    passes = Math.Min(passes, (long)Math.Max(1UL, (uint.MaxValue - Math.Min(time.First, uint.MaxValue)) / time.Step));
        _passes = passes;
        CanSeek = true;
    }

    /// <summary>The input for <paramref name="path"/>, or null when its loop can't be served this
    /// way (not MP4, no video track, a layout this does not know): the file then plays with
    /// input-repeat as before.</summary>
    public static CoverLoopInput? TryCreate(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Read(file) is { } layout
                ? new CoverLoopInput(path, layout, file.Length, File.GetLastWriteTimeUtc(file.SafeFileHandle))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The whole stream LibVLC is served, up to <paramref name="count"/> bytes from
    /// <paramref name="offset"/> (tests).</summary>
    internal byte[] ReadServed(long offset, int count)
    {
        var result = new byte[count];
        lock (_gate)
        {
            OpenFile();
            var done = 0;
            while (done < count)
            {
                var n = Fill(offset + done, result.AsSpan(done));
                if (n <= 0) break;
                done += n;
            }
            Array.Resize(ref result, done);
            CloseFile();
        }
        return result;
    }

    public override bool Open(out ulong size)
    {
        lock (_gate)
        {
            size = ulong.MaxValue;
            try
            {
                if (FailForTests?.Invoke(_path) == true) return false;
                OpenFile();
                _position = 0;
                size = (ulong)(_header.Length + _passBytes * _passes);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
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
                var n = Fill(_position, _buffer.AsSpan(0, want));
                if (n <= 0) return 0;
                Marshal.Copy(_buffer, 0, buf, n);
                _position += n;
                return n;
            }
            catch (IOException)
            {
                if (Interlocked.Exchange(ref _broken, 1) == 0) Broken?.Invoke();
                return -1;
            }
        }
    }

    public override bool Seek(ulong offset)
    {
        lock (_gate)
        {
            _position = (long)Math.Min(offset, long.MaxValue);
            return true;
        }
    }

    public override void Close()
    {
        lock (_gate) CloseFile();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) lock (_gate) CloseFile();
        base.Dispose(disposing);
    }

    private void OpenFile()
    {
        if (_stream != null) return;
        _stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
            64 * 1024, FileOptions.SequentialScan);
        Interlocked.Increment(ref s_openFiles);
        CheckUnchanged();
    }

    private void CheckUnchanged()
    {
        if (_stream!.Length != _fileLength || File.GetLastWriteTimeUtc(_stream.SafeFileHandle) != _fileWritten)
            throw new IOException("the loop file was written over");
    }

    private void CloseFile()
    {
        if (_stream == null) return;
        _stream.Dispose();
        _stream = null;
        _buffer = Array.Empty<byte>();
        Interlocked.Decrement(ref s_openFiles);
    }

    // Copies the served bytes at virtual offset `at` into `into` (stops at a piece's end).
    private int Fill(long at, Span<byte> into)
    {
        if (into.IsEmpty) return 0;
        if (at < _header.Length)
        {
            var n = (int)Math.Min(into.Length, _header.Length - at);
            _header.AsSpan((int)at, n).CopyTo(into);
            return n;
        }
        var inPasses = at - _header.Length;
        var pass = inPasses / _passBytes;
        if (pass >= _passes) return 0;
        var offset = inPasses % _passBytes;
        var index = Array.BinarySearch(_fragmentStarts, offset);
        if (index < 0) index = ~index - 1;
        var fragment = _fragments[index];
        var within = offset - _fragmentStarts[index];
        if (index == 0 && pass != _checkedPass)
        {
            CheckUnchanged(); // once a pass
            _checkedPass = pass;
        }
        if (within < fragment.Moof.Length)
        {
            var moof = Patched(index, pass);
            var n = (int)Math.Min(into.Length, moof.Length - within);
            moof.AsSpan((int)within, n).CopyTo(into);
            return n;
        }
        within -= fragment.Moof.Length;
        foreach (var piece in fragment.Rest)
        {
            if (within >= piece.Length)
            {
                within -= piece.Length;
                continue;
            }
            var n = (int)Math.Min(into.Length, piece.Length - within);
            if (piece.Bytes != null)
            {
                piece.Bytes.AsSpan((int)within, n).CopyTo(into);
                return n;
            }
            _stream!.Position = piece.FileOffset + within;
            var read = _stream.Read(into[..n]);
            if (read <= 0) throw new IOException("the loop file ended early");
            return read;
        }
        return 0;
    }

    // The fragment's moof for one pass: decode times and sequence number moved on.
    private byte[] Patched(int index, long pass)
    {
        if (index == _patchedFragment && pass == _patchedPass) return _patched;
        var fragment = _fragments[index];
        if (_patched.Length != fragment.Moof.Length) _patched = new byte[fragment.Moof.Length];
        fragment.Moof.CopyTo(_patched, 0);
        foreach (var time in fragment.Times)
        {
            var value = time.First + (ulong)pass * time.Step;
            if (time.Wide) BinaryPrimitives.WriteUInt64BigEndian(_patched.AsSpan(time.Offset), value);
            else BinaryPrimitives.WriteUInt32BigEndian(_patched.AsSpan(time.Offset), (uint)value);
        }
        if (fragment.SequenceOffset >= 0)
            BinaryPrimitives.WriteUInt32BigEndian(_patched.AsSpan(fragment.SequenceOffset),
                unchecked(fragment.FirstSequence + (uint)(pass * _fragments.Length)));
        _patchedFragment = index;
        _patchedPass = pass;
        return _patched;
    }

    // ── Layout ──────────────────────────────────────────────────────────────────────────

    private readonly record struct Piece(byte[]? Bytes, long FileOffset, long Length);

    // A decode time field in a moof: where, how wide, its value in the file, its step a pass.
    private readonly record struct TimeField(int Offset, bool Wide, ulong First, ulong Step);

    private sealed class Fragment
    {
        public required byte[] Moof;
        public required List<TimeField> Times;
        public int SequenceOffset = -1;
        public uint FirstSequence;
        public required List<Piece> Rest;
        public long Length => Moof.Length + Rest.Sum(p => p.Length);
    }

    private sealed class Layout
    {
        public required byte[] Header;
        public required List<Fragment> Fragments;
        public double PassSeconds;
        public long PassSamples;
        public bool WasFragmented;
    }

    private readonly record struct TopBox(string Type, long Start, long Size, int HeaderSize);

    private sealed class Track
    {
        public uint Id;
        public uint Timescale;
        public uint TrexDuration;
        public bool Video;
    }

    private static Layout? Read(FileStream file)
    {
        var boxes = new List<TopBox>();
        var header = new byte[16];
        long position = 0, length = file.Length;
        while (position + 8 <= length)
        {
            file.Position = position;
            file.ReadExactly(header, 0, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var headerSize = 8;
            if (size == 1)
            {
                file.ReadExactly(header, 8, 8);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                headerSize = 16;
            }
            else if (size == 0) size = length - position;
            if (size < headerSize || size > length - position) break; // cut short: what was read stands
            boxes.Add(new TopBox(Encoding.ASCII.GetString(header, 4, 4), position, size, headerSize));
            position += size;
        }
        var moovBox = boxes.FindIndex(b => b.Type == "moov");
        if (moovBox < 0) return null;
        var moov = Body(file, boxes[moovBox]);
        if (moov == null) return null;
        var firstMoof = boxes.FindIndex(b => b.Type == "moof");
        return firstMoof >= 0
            ? ReadFragmented(file, boxes, moov, firstMoof)
            : MakeFragments(file, boxes, moov);
    }

    private static byte[]? Body(FileStream file, TopBox box)
    {
        if (box.Size - box.HeaderSize > MaxBoxBytes) return null;
        var body = new byte[box.Size - box.HeaderSize];
        file.Position = box.Start + box.HeaderSize;
        file.ReadExactly(body);
        return body;
    }

    private static byte[] Whole(FileStream file, TopBox box)
    {
        var bytes = new byte[box.Size];
        file.Position = box.Start;
        file.ReadExactly(bytes);
        return bytes;
    }

    private static List<Track> Tracks(byte[] moov)
    {
        var tracks = new List<Track>();
        foreach (var (type, start, end) in Children(moov, 0, moov.Length))
        {
            if (type != "trak") continue;
            var track = new Track();
            foreach (var (t, s, e) in Children(moov, start, end))
            {
                if (t == "tkhd" && e - s >= 24) track.Id = U32(moov, s + (moov[s] == 1 ? 20 : 12));
                if (t != "mdia") continue;
                foreach (var (mt, ms, me) in Children(moov, s, e))
                {
                    if (mt == "hdlr" && me - ms >= 12) track.Video = Encoding.ASCII.GetString(moov, ms + 8, 4) == "vide";
                    if (mt == "mdhd" && me - ms >= 24) track.Timescale = U32(moov, ms + (moov[ms] == 1 ? 20 : 12));
                }
            }
            if (track.Id != 0 && track.Timescale != 0) tracks.Add(track);
        }
        foreach (var (type, start, end) in Children(moov, 0, moov.Length))
        {
            if (type != "mvex") continue;
            foreach (var (t, s, e) in Children(moov, start, end))
                if (t == "trex" && e - s >= 16 && tracks.Find(x => x.Id == U32(moov, s + 4)) is { } track)
                    track.TrexDuration = U32(moov, s + 12);
        }
        return tracks;
    }

    // ── A fragmented file: its fragments as they are, decode times moved on each pass ──

    private static Layout? ReadFragmented(FileStream file, List<TopBox> boxes, byte[] moov, int firstMoof)
    {
        var tracks = Tracks(moov);
        var video = tracks.Find(t => t.Video);
        if (video == null) return null;

        var head = new MemoryStream();
        for (var i = 0; i < firstMoof; i++)
        {
            var box = boxes[i];
            if (box.Type is "sidx" or "mfra") continue; // indexes of the file as it is
            if (box.Type == "mdat") return null;         // samples outside fragments: not handled
            head.Write(Whole(file, box));
        }

        var fragments = new List<Fragment>();
        var spans = new Dictionary<uint, ulong>();
        long videoSamples = 0;
        for (var i = firstMoof; i < boxes.Count; i++)
        {
            if (boxes[i].Type != "moof") continue;
            if (boxes[i].Size > MaxBoxBytes) return null;
            var moof = Whole(file, boxes[i]);
            var fragment = new Fragment { Moof = moof, Times = new(), Rest = new() };
            if (!ReadMoof(moof, tracks, fragment, spans, video.Id, ref videoSamples)) return null;
            for (var j = i + 1; j < boxes.Count && boxes[j].Type != "moof"; j++)
                if (boxes[j].Type is not ("sidx" or "mfra"))
                    fragment.Rest.Add(new Piece(null, boxes[j].Start, boxes[j].Size));
            fragments.Add(fragment);
        }
        if (fragments.Count == 0 || videoSamples == 0 || !spans.TryGetValue(video.Id, out var videoSpan) || videoSpan == 0) return null;
        foreach (var fragment in fragments)
            for (var k = 0; k < fragment.Times.Count; k++)
            {
                var time = fragment.Times[k];
                var track = (uint)time.Step; // the track id was kept here until the spans were known
                fragment.Times[k] = time with { Step = spans.GetValueOrDefault(track) };
            }
        return new Layout
        {
            Header = head.ToArray(),
            Fragments = fragments,
            PassSeconds = (double)videoSpan / video.Timescale,
            PassSamples = videoSamples,
            WasFragmented = true,
        };
    }

    private static bool ReadMoof(byte[] moof, List<Track> tracks, Fragment fragment, Dictionary<uint, ulong> spans,
        uint videoId, ref long videoSamples)
    {
        foreach (var (type, start, end) in Children(moof, 8, moof.Length))
        {
            if (type == "mfhd" && end - start >= 8)
            {
                fragment.SequenceOffset = start + 4;
                fragment.FirstSequence = U32(moof, start + 4);
            }
            if (type != "traf") continue;
            uint id = 0, defaultDuration = 0;
            ulong duration = 0;
            foreach (var (t, s, e) in Children(moof, start, end))
            {
                if (t == "tfhd" && e - s >= 8)
                {
                    var flags = U32(moof, s) & 0xFFFFFF;
                    if ((flags & 0x1) != 0) return false; // data offsets from the file's start: not movable
                    id = U32(moof, s + 4);
                    defaultDuration = tracks.Find(x => x.Id == id)?.TrexDuration ?? 0;
                    var at = s + 8 + ((flags & 0x2) != 0 ? 4 : 0);
                    if ((flags & 0x8) != 0 && at + 4 <= e) defaultDuration = U32(moof, at);
                }
                else if (t == "tfdt" && e - s >= 8)
                {
                    var wide = moof[s] == 1;
                    if (wide && e - s < 12) return false;
                    var first = wide ? BinaryPrimitives.ReadUInt64BigEndian(moof.AsSpan(s + 4)) : U32(moof, s + 4);
                    // Step holds the track id until every fragment's durations are added up.
                    fragment.Times.Add(new TimeField(s + 4, wide, first, id));
                }
                else if (t == "trun" && e - s >= 8)
                {
                    var flags = U32(moof, s) & 0xFFFFFF;
                    var count = U32(moof, s + 4);
                    if (id == videoId) videoSamples += count;
                    var at = s + 8 + ((flags & 0x1) != 0 ? 4 : 0) + ((flags & 0x4) != 0 ? 4 : 0);
                    if ((flags & 0x100) == 0)
                    {
                        duration += (ulong)count * defaultDuration;
                        continue;
                    }
                    var stride = 4 * (1 + ((flags & 0x200) != 0 ? 1 : 0) + ((flags & 0x400) != 0 ? 1 : 0) + ((flags & 0x800) != 0 ? 1 : 0));
                    for (long k = 0; k < count && at + 4 <= e; k++, at += stride)
                        duration += U32(moof, at);
                }
            }
            if (id != 0) spans[id] = spans.GetValueOrDefault(id) + duration;
        }
        return true;
    }

    // ── A file that is not fragmented: fragments made from its sample tables ──────────

    private readonly record struct Sample(long Offset, uint Size, uint Duration, int Cto, bool Sync);

    private static Layout? MakeFragments(FileStream file, List<TopBox> boxes, byte[] moov)
    {
        var tracks = Tracks(moov);
        var video = tracks.Find(t => t.Video);
        if (video == null) return null;
        var samples = Samples(moov, video.Id);
        if (samples == null || samples.Count == 0) return null;
        foreach (var sample in samples)
            if (sample.Offset < 0 || sample.Offset + sample.Size > file.Length) return null;

        var head = new MemoryStream();
        var ftyp = boxes.FindIndex(b => b.Type == "ftyp");
        if (ftyp >= 0) head.Write(Whole(file, boxes[ftyp]));
        head.Write(FragmentedMoov(moov, video.Id));

        // A fragment from each keyframe on, at least a second long.
        var fragments = new List<Fragment>();
        ulong decodeTime = 0, span = 0;
        foreach (var sample in samples) span += sample.Duration;
        var signed = samples.Exists(s => s.Cto < 0);
        var startOf = 0;
        ulong runDuration = 0;
        for (var i = 0; i <= samples.Count; i++)
        {
            var cut = i == samples.Count || (samples[i].Sync && i > startOf && runDuration >= video.Timescale);
            if (cut)
            {
                fragments.Add(BuildFragment(samples, startOf, i, video.Id, (uint)(fragments.Count + 1), decodeTime, span, signed));
                for (var k = startOf; k < i; k++) decodeTime += samples[k].Duration;
                startOf = i;
                runDuration = 0;
            }
            if (i < samples.Count) runDuration += samples[i].Duration;
        }
        return new Layout
        {
            Header = head.ToArray(),
            Fragments = fragments,
            PassSeconds = (double)span / video.Timescale,
            PassSamples = samples.Count,
            WasFragmented = false,
        };
    }

    private static Fragment BuildFragment(List<Sample> samples, int from, int to, uint trackId, uint sequence,
        ulong decodeTime, ulong span, bool signed)
    {
        const uint flags = 0x1 | 0x100 | 0x200 | 0x400 | 0x800;
        var count = to - from;
        var trun = new byte[12 + 4 + count * 16];
        trun[0] = signed ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt32BigEndian(trun.AsSpan(0), (signed ? 1u << 24 : 0) | flags);
        BinaryPrimitives.WriteUInt32BigEndian(trun.AsSpan(4), (uint)count);
        // trun.AsSpan(8): data offset, written below once the moof's size is known.
        for (var i = 0; i < count; i++)
        {
            var s = samples[from + i];
            var at = 12 + i * 16;
            BinaryPrimitives.WriteUInt32BigEndian(trun.AsSpan(at), s.Duration);
            BinaryPrimitives.WriteUInt32BigEndian(trun.AsSpan(at + 4), s.Size);
            BinaryPrimitives.WriteUInt32BigEndian(trun.AsSpan(at + 8), s.Sync ? 0x02000000u : 0x01010000u);
            BinaryPrimitives.WriteInt32BigEndian(trun.AsSpan(at + 12), s.Cto);
        }
        Array.Resize(ref trun, 12 + count * 16);

        var mfhd = Full(0, 0, BE(sequence));
        var tfhd = Full(0, 0x020000, BE(trackId));
        var tfdt = Full(1, 0, BE64(decodeTime));
        var traf = Box("traf", Box("tfhd", tfhd), Box("tfdt", tfdt), Box("trun", trun));
        var moof = Box("moof", Box("mfhd", mfhd), traf);

        long payload = 0;
        for (var i = from; i < to; i++) payload += samples[i].Size;
        var wideMdat = payload + 8 > uint.MaxValue;
        var mdatHeader = wideMdat ? new byte[16] : new byte[8];
        if (wideMdat)
        {
            BinaryPrimitives.WriteUInt32BigEndian(mdatHeader, 1);
            BinaryPrimitives.WriteUInt64BigEndian(mdatHeader.AsSpan(8), (ulong)payload + 16);
        }
        else BinaryPrimitives.WriteUInt32BigEndian(mdatHeader, (uint)(payload + 8));
        Encoding.ASCII.GetBytes("mdat").CopyTo(mdatHeader, 4);

        // Offsets inside the moof: moof header 8, mfhd 16, traf header 8, tfhd 16, tfdt header 8 +
        // version/flags 4; trun header 8 + version/flags 4 + count 4.
        var tfdtValue = 8 + 16 + 8 + 16 + 8 + 4;
        var dataOffset = 8 + 16 + 8 + 16 + 20 + 8 + 4 + 4;
        BinaryPrimitives.WriteInt32BigEndian(moof.AsSpan(dataOffset), moof.Length + mdatHeader.Length);

        var rest = new List<Piece> { new(mdatHeader, 0, mdatHeader.Length) };
        for (var i = from; i < to; i++)
        {
            var s = samples[i];
            if (rest[^1] is { Bytes: null } last && last.FileOffset + last.Length == s.Offset)
                rest[^1] = last with { Length = last.Length + s.Size };
            else rest.Add(new Piece(null, s.Offset, s.Size));
        }
        return new Fragment
        {
            Moof = moof,
            Times = new() { new TimeField(tfdtValue, true, decodeTime, span) },
            SequenceOffset = 8 + 8 + 4,
            FirstSequence = sequence,
            Rest = rest,
        };
    }

    private static List<Sample>? Samples(byte[] moov, uint trackId)
    {
        foreach (var (type, start, end) in Children(moov, 0, moov.Length))
        {
            if (type != "trak") continue;
            var tkhd = Child(moov, start, end, "tkhd");
            if (tkhd is not { } t || U32(moov, t.Start + (moov[t.Start] == 1 ? 20 : 12)) != trackId) continue;
            if (Child(moov, start, end, "mdia") is not { } mdia || Child(moov, mdia.Start, mdia.End, "minf") is not { } minf
                || Child(moov, minf.Start, minf.End, "stbl") is not { } stbl) return null;
            return Samples(moov, stbl.Start, stbl.End);
        }
        return null;
    }

    private static List<Sample>? Samples(byte[] d, int start, int end)
    {
        var stsz = Child(d, start, end, "stsz");
        var stsc = Child(d, start, end, "stsc");
        var stco = Child(d, start, end, "stco");
        var co64 = Child(d, start, end, "co64");
        var stts = Child(d, start, end, "stts");
        var ctts = Child(d, start, end, "ctts");
        var stss = Child(d, start, end, "stss");
        if (stsz == null || stsc == null || stts == null || (stco == null && co64 == null)) return null;

        var fixedSize = U32(d, stsz.Value.Start + 4);
        var count = (int)Math.Min(U32(d, stsz.Value.Start + 8), 1_000_000);
        var sizes = new uint[count];
        for (var i = 0; i < count; i++)
            sizes[i] = fixedSize != 0 ? fixedSize : U32(d, stsz.Value.Start + 12 + i * 4);

        var chunkBox = co64 ?? stco!.Value;
        var wide = co64 != null;
        var chunks = (int)U32(d, chunkBox.Start + 4);
        long ChunkOffset(int c) => wide ? (long)BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(chunkBox.Start + 8 + c * 8)) : U32(d, chunkBox.Start + 8 + c * 4);

        var offsets = new long[count];
        var runs = (int)U32(d, stsc.Value.Start + 4);
        var sample = 0;
        for (var r = 0; r < runs && sample < count; r++)
        {
            var at = stsc.Value.Start + 8 + r * 12;
            var firstChunk = (int)U32(d, at) - 1;
            var perChunk = (int)U32(d, at + 4);
            var lastChunk = r + 1 < runs ? (int)U32(d, at + 12) - 1 : chunks;
            for (var c = firstChunk; c < lastChunk && c < chunks && sample < count; c++)
            {
                var offset = ChunkOffset(c);
                for (var k = 0; k < perChunk && sample < count; k++, sample++)
                {
                    offsets[sample] = offset;
                    offset += sizes[sample];
                }
            }
        }
        if (sample < count) return null;

        var durations = new uint[count];
        sample = 0;
        for (int e = 0, entries = (int)U32(d, stts.Value.Start + 4); e < entries && sample < count; e++)
        {
            var n = U32(d, stts.Value.Start + 8 + e * 8);
            var delta = U32(d, stts.Value.Start + 12 + e * 8);
            for (var k = 0u; k < n && sample < count; k++) durations[sample++] = delta;
        }

        var ctos = new int[count];
        if (ctts is { } ct)
        {
            sample = 0;
            for (int e = 0, entries = (int)U32(d, ct.Start + 4); e < entries && sample < count; e++)
            {
                var n = U32(d, ct.Start + 8 + e * 8);
                var value = (int)U32(d, ct.Start + 12 + e * 8);
                for (var k = 0u; k < n && sample < count; k++) ctos[sample++] = value;
            }
        }

        var sync = new bool[count];
        if (stss is { } ss)
        {
            for (int e = 0, entries = (int)U32(d, ss.Start + 4); e < entries; e++)
            {
                var n = (int)U32(d, ss.Start + 8 + e * 4) - 1;
                if (n >= 0 && n < count) sync[n] = true;
            }
        }
        else Array.Fill(sync, true);

        var result = new List<Sample>(count);
        for (var i = 0; i < count; i++) result.Add(new Sample(offsets[i], sizes[i], durations[i], ctos[i], sync[i]));
        return result;
    }

    // The moov as a fragmented file has it: the video track alone, its sample tables empty, and
    // an mvex saying fragments follow.
    private static byte[] FragmentedMoov(byte[] moov, uint videoId)
    {
        var children = new List<byte[]>();
        foreach (var (type, start, end) in Children(moov, 0, moov.Length))
        {
            if (type == "mvex") continue;
            if (type == "trak")
            {
                var tkhd = Child(moov, start, end, "tkhd");
                if (tkhd is not { } t || U32(moov, t.Start + (moov[t.Start] == 1 ? 20 : 12)) != videoId) continue;
                children.Add(Rebuild(moov, "trak", start, end));
                continue;
            }
            children.Add(Copy(moov, type, start, end));
        }
        var trex = Full(0, 0, [.. BE(videoId), .. BE(1u), .. BE(0u), .. BE(0u), .. BE(0u)]);
        children.Add(Box("mvex", Box("trex", trex)));
        return Box("moov", children.ToArray());
    }

    private static byte[] Rebuild(byte[] d, string type, int start, int end)
    {
        var children = new List<byte[]>();
        foreach (var (t, s, e) in Children(d, start, end))
        {
            if (type == "stbl")
            {
                switch (t)
                {
                    case "stsd" or "sgpd":
                        children.Add(Copy(d, t, s, e));
                        break;
                    case "stts" or "stsc" or "stco":
                        children.Add(Box(t, Full(0, 0, BE(0u))));
                        break;
                    case "stsz":
                        children.Add(Box(t, Full(0, 0, [.. BE(0u), .. BE(0u)])));
                        break;
                    case "co64":
                        children.Add(Box("stco", Full(0, 0, BE(0u))));
                        break;
                }
                continue;
            }
            children.Add(t is "mdia" or "minf" or "stbl" ? Rebuild(d, t, s, e) : Copy(d, t, s, e));
        }
        return Box(type, children.ToArray());
    }

    // ── Box bytes ───────────────────────────────────────────────────────────────────────

    private static byte[] Box(string type, params byte[][] parts)
    {
        var length = 8;
        foreach (var p in parts) length += p.Length;
        var box = new byte[length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)length);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        var at = 8;
        foreach (var p in parts)
        {
            p.CopyTo(box, at);
            at += p.Length;
        }
        return box;
    }

    private static byte[] Full(byte version, uint flags, byte[] body)
    {
        var bytes = new byte[4 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, ((uint)version << 24) | flags);
        body.CopyTo(bytes, 4);
        return bytes;
    }

    private static byte[] Copy(byte[] d, string type, int start, int end) => Box(type, d[start..end]);

    private static byte[] BE(uint value)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(b, value);
        return b;
    }

    private static byte[] BE64(ulong value)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(b, value);
        return b;
    }

    private readonly record struct BoxSpan(int Start, int End);

    private static BoxSpan? Child(byte[] d, int start, int end, string type)
    {
        foreach (var (t, s, e) in Children(d, start, end))
            if (t == type) return new BoxSpan(s, e);
        return null;
    }

    // The boxes directly inside [start, end): their type and body.
    private static IEnumerable<(string Type, int Start, int End)> Children(byte[] data, int start, int end)
    {
        var at = start;
        while (at + 8 <= end)
        {
            long size = U32(data, at);
            var headerSize = 8;
            if (size == 1)
            {
                if (at + 16 > end) yield break;
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(at + 8, 8));
                headerSize = 16;
            }
            else if (size == 0) size = end - at;
            if (size < headerSize || size > end - at) yield break;
            yield return (Encoding.ASCII.GetString(data, at + 4, 4), at + headerSize, at + (int)size);
            at += (int)size;
        }
    }

    private static uint U32(byte[] data, int offset) =>
        offset + 4 <= data.Length ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4)) : 0;
}
