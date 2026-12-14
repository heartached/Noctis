using System.Buffers.Binary;

namespace Noctis.Services;

/// <summary>
/// The true length of a VBR MP3 that carries no Xing or VBRI header. Such a file has nothing
/// that states its length, so every reader guesses from a bitrate: TagLib from the first
/// frame, LibVLC/FFmpeg from the first few. On a 65-minute VBR file without a header (some
/// recorders, stream rips and joined DJ mixes write them) the library showed 10:15 or 14:37,
/// the player 60:37 or 62:27, and the last minutes were out of the seek bar's reach (Discord
/// "Trouble Playing Long MP3 File", 10-26). Counting the frames gives the exact length.
///
/// A file with a Xing/Info/VBRI header, or a constant-bitrate file (whose estimate is right),
/// is left to the existing readers: <see cref="TryMeasureHeaderlessVbr(string, out TimeSpan, out int)"/>
/// returns false for it after reading a few KB, so a library scan does not walk every MP3.
/// </summary>
internal static class Mp3FrameScan
{
    // Enough to step over a normal ID3v2 tag without its pictures and find the first frame;
    // the tag's own size skips large artwork by seeking.
    private const int SyncSearchBytes = 64 * 1024;
    // Points sampled through the file to tell VBR from CBR without reading it all.
    private const int BitrateProbes = 12;
    private const int ProbeBytes = 16 * 1024;
    private const int WalkBlockBytes = 1 << 20;

    private static readonly int[] Mpeg1Kbps = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
    private static readonly int[] Mpeg2Kbps = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160];

    private readonly record struct Frame(int Version, int SampleRate, int Kbps, int Length, int Samples, int SideInfo);

    /// <summary>The counted length of a local headerless VBR MP3; false for any other file or on error.</summary>
    public static bool TryMeasureHeaderlessVbr(string path, out TimeSpan duration, out int averageKbps)
    {
        duration = TimeSpan.Zero;
        averageKbps = 0;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1, FileOptions.SequentialScan);
            return TryMeasureHeaderlessVbr(stream, out duration, out averageKbps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// The length of a local MP3 where TagLib's can be wrong: the length the first frame's
    /// Xing/Info or VBRI header states, else the counted length of a headerless VBR file
    /// (<see cref="TryMeasureHeaderlessVbr(string, out TimeSpan, out int)"/>). False for any
    /// other file or on error, and the existing readers' values stand.
    /// </summary>
    public static bool TryMeasureLength(string path, out TimeSpan duration, out int averageKbps)
    {
        duration = TimeSpan.Zero;
        averageKbps = 0;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1, FileOptions.SequentialScan);
            return TryReadStatedLength(stream, out duration, out averageKbps)
                || TryMeasureHeaderlessVbr(stream, out duration, out averageKbps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>The length a local MP3's first-frame header states (see the stream overload);
    /// false for any other file or on error. Reads only the start of the file.</summary>
    public static bool TryReadStatedLength(string path, out TimeSpan duration, out int averageKbps)
    {
        duration = TimeSpan.Zero;
        averageKbps = 0;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1, FileOptions.SequentialScan);
            return TryReadStatedLength(stream, out duration, out averageKbps);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// The length the first frame's Xing/Info or VBRI header states (frame count x samples per
    /// frame), with the average bitrate of the audio bytes. TagLib reads only a "Xing" header:
    /// an "Info" header (CBR, which ffmpeg writes in a frame of its own smaller bitrate, 64 kbps
    /// for 128 kbps audio) was skipped and the length guessed from that frame's bitrate, so
    /// ffmpeg-made MP3s showed twice their length at half their bitrate. Internal for tests.
    /// </summary>
    internal static bool TryReadStatedLength(Stream stream, out TimeSpan duration, out int averageKbps)
    {
        duration = TimeSpan.Zero;
        averageKbps = 0;
        var length = stream.Length;
        long start = 0;
        var id3 = new byte[10];
        stream.Position = 0;
        if (stream.ReadAtLeast(id3, id3.Length, throwOnEndOfStream: false) == id3.Length &&
            id3[0] == (byte)'I' && id3[1] == (byte)'D' && id3[2] == (byte)'3')
            start = Id3v2TotalSize(id3);
        if (start >= length) return false;

        var head = ReadAt(stream, start, SyncSearchBytes + 2048);
        var first = FindFrame(head, 0, SyncSearchBytes, out var frame);
        if (first < 0) return false;

        static uint Be32(ReadOnlySpan<byte> d, int i) =>
            (uint)(d[i] << 24 | d[i + 1] << 16 | d[i + 2] << 8 | d[i + 3]);
        long frames = 0, bytes = 0;
        var xing = first + 4 + frame.SideInfo;
        var vbri = first + 4 + 32;
        if (xing + 16 <= head.Length && (head.AsSpan(xing, 4).SequenceEqual("Xing"u8) || head.AsSpan(xing, 4).SequenceEqual("Info"u8)))
        {
            var flags = Be32(head, xing + 4);
            var at = xing + 8;
            if ((flags & 1) != 0) { frames = Be32(head, at); at += 4; }
            if ((flags & 2) != 0 && at + 4 <= head.Length) bytes = Be32(head, at);
        }
        else if (vbri + 18 <= head.Length && head.AsSpan(vbri, 4).SequenceEqual("VBRI"u8))
        {
            bytes = Be32(head, vbri + 10);
            frames = Be32(head, vbri + 14);
        }
        if (frames <= 0) return false;

        var seconds = frames * (double)frame.Samples / frame.SampleRate;
        if (seconds <= 0) return false;
        var audioBytes = bytes > 0 && bytes <= length ? bytes : length - (start + first);
        duration = TimeSpan.FromSeconds(seconds);
        averageKbps = (int)Math.Round(audioBytes * 8d / seconds / 1000d);
        return averageKbps > 0;
    }

    /// <summary>Same, over a seekable stream. Internal for tests.</summary>
    internal static bool TryMeasureHeaderlessVbr(Stream stream, out TimeSpan duration, out int averageKbps)
    {
        duration = TimeSpan.Zero;
        averageKbps = 0;
        var length = stream.Length;

        long start = 0;
        var id3 = new byte[10];
        stream.Position = 0;
        if (stream.ReadAtLeast(id3, id3.Length, throwOnEndOfStream: false) == id3.Length &&
            id3[0] == (byte)'I' && id3[1] == (byte)'D' && id3[2] == (byte)'3')
            start = Id3v2TotalSize(id3);
        if (start >= length) return false;

        // The first frame: a header frame (Xing/Info/VBRI) states the length, so the existing
        // readers are right and nothing is counted.
        var head = ReadAt(stream, start, SyncSearchBytes + 2048);
        var first = FindFrame(head, 0, SyncSearchBytes, out var firstFrame);
        if (first < 0) return false;
        if (HasLengthHeader(head, first, firstFrame)) return false;
        var audioStart = start + first;

        // CBR: every frame has the first one's bitrate and the estimates are exact. Any
        // format counts: a part joined at another rate is found by its bitrate too.
        var vbr = false;
        for (var p = 1; p <= BitrateProbes && !vbr; p++)
        {
            var at = audioStart + (length - audioStart) * p / (BitrateProbes + 1);
            var probe = ReadAt(stream, at, ProbeBytes);
            if (FindFrame(probe, 0, probe.Length, out var f) >= 0 && f.Kbps != firstFrame.Kbps)
                vbr = true;
        }
        if (!vbr) return false;

        var seconds = Walk(stream, audioStart, firstFrame, null, out var audioBytes);
        if (seconds <= 0) return false;
        duration = TimeSpan.FromSeconds(seconds);
        averageKbps = (int)Math.Round(audioBytes * 8d / seconds / 1000d);
        return true;
    }

    /// <summary>A run of damaged bytes inside the audio, in media time: <see cref="CutMs"/> is
    /// where the last frame before it starts (it may hold the first damaged bytes), <see cref="ResumeMs"/>
    /// where the frames after it begin. The damaged bytes themselves carry no time.</summary>
    internal readonly record struct Damage(long CutMs, long ResumeMs);

    // Long recordings (DJ mixes, live sets) are where damaged data turns up and where the
    // player cannot afford to discover it late; a song-length file pays only the header check.
    internal const int DamageScanMinMinutes = 20;
    // Damaged runs closer together than this are reported as one.
    private const int DamageMergeMs = 2000;

    /// <summary>
    /// The damaged runs inside a local MP3 of at least <see cref="DamageScanMinMinutes"/>
    /// minutes (junk between frames, overwritten data: anything the frame chain has to resync
    /// over), so the player can switch decoders cleanly before LibVLC's mpg123 reaches them
    /// (Discord, Tangent, 11-05: the switch made at the wedge still left a gap). Empty for a
    /// clean file, a shorter one (after reading a few KB) or on error. Reads the whole file.
    /// </summary>
    public static IReadOnlyList<Damage> FindDamage(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1, FileOptions.SequentialScan);
            return FindDamage(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return [];
        }
    }

    /// <summary>Same, over a seekable stream. Internal for tests.</summary>
    internal static IReadOnlyList<Damage> FindDamage(Stream stream, int minMinutes = DamageScanMinMinutes)
    {
        var length = stream.Length;
        long start = 0;
        var id3 = new byte[10];
        stream.Position = 0;
        if (stream.ReadAtLeast(id3, id3.Length, throwOnEndOfStream: false) == id3.Length &&
            id3[0] == (byte)'I' && id3[1] == (byte)'D' && id3[2] == (byte)'3')
            start = Id3v2TotalSize(id3);
        if (start >= length) return [];
        var head = ReadAt(stream, start, SyncSearchBytes + 2048);
        var first = FindFrame(head, 0, SyncSearchBytes, out var firstFrame);
        if (first < 0) return [];
        // A song or a long recording: by the lowest bitrate among the first frame and a few
        // sampled through the file (a VBR file's first frame alone can read a third short).
        var kbps = firstFrame.Kbps;
        for (var p = 1; p <= BitrateProbes; p++)
        {
            var probe = ReadAt(stream, start + first + (length - start - first) * p / (BitrateProbes + 1), ProbeBytes);
            if (FindFrame(probe, 0, probe.Length, out var f) >= 0) kbps = Math.Min(kbps, f.Kbps);
        }
        var estimatedSeconds = (length - start - first) * 8d / (kbps * 1000d);
        if (estimatedSeconds < minMinutes * 60) return [];
        var damage = new List<Damage>();
        Walk(stream, start + first, firstFrame, damage, out _);
        return damage;
    }

    /// <summary>A run of bytes in a file, from <see cref="Start"/> up to (not including) <see cref="End"/>.</summary>
    internal readonly record struct ByteRun(long Start, long End)
    {
        public long Length => End - Start;
    }

    // Junk runs closer together than this are one: a pair of headers that turns up by chance
    // inside junk resyncs the walk for a frame or two (each at most 1441 bytes).
    private const int JunkMergeBytes = 4096;
    private const int JunkWalkBlockBytes = 64 * 1024;

    // A run of bytes the walk resynced over, the start of the frame before it, and the run in media time.
    private readonly record struct Skip(ByteRun Run, long FrameBefore, Damage Time);

    /// <summary>
    /// The runs of at least <paramref name="minBytes"/> bytes inside the audio of an MP3 that are
    /// not frames (junk, a stretch of zeros, anything the frame chain has to resync over), from
    /// the frame at <paramref name="audioStart"/> to the end of the file: a run that reaches the
    /// end counts too. A tag between joined files is not junk. Junk that opens with a frame header
    /// right where the next frame would start reads as one more frame; it goes with the junk when
    /// its side information cannot be a real frame's (<see cref="SideInfoFits"/>). With
    /// <paramref name="times"/>, each run in media time too (see <see cref="Damage"/>). Empty when
    /// there are none or no frame starts at <paramref name="audioStart"/>. Reads the whole file.
    /// Internal for the player and tests.
    /// </summary>
    internal static IReadOnlyList<ByteRun> FindJunkRuns(Stream stream, long audioStart, int minBytes, List<Damage>? times = null)
    {
        var head = ReadAt(stream, audioStart, 2 * 1441 + 4);
        if (FindFrame(head, 0, 0, out var firstFrame) != 0) return [];
        var skipped = new List<Skip>();
        // Blocks under the large-object size: the player walks every song it opens (GitHub #270).
        Walk(stream, audioStart, firstFrame, null, out _, skipped, JunkWalkBlockBytes);
        var merged = new List<Skip>();
        foreach (var skip in skipped)
        {
            if (merged.Count > 0 && skip.Run.Start - merged[^1].Run.End < JunkMergeBytes)
                merged[^1] = merged[^1] with
                {
                    Run = merged[^1].Run with { End = skip.Run.End },
                    Time = merged[^1].Time with { ResumeMs = skip.Time.ResumeMs },
                };
            else
                merged.Add(skip);
        }
        var runs = new List<ByteRun>();
        foreach (var skip in merged)
        {
            if (skip.Run.Length < minBytes) continue;
            // The "frame" right before the junk: its own first bytes when it cannot be a frame.
            var before = ReadAt(stream, skip.FrameBefore, 4 + 2 + 32);
            var start = TryReadHeader(before, out var f) && skip.FrameBefore + f.Length == skip.Run.Start && !SideInfoFits(before)
                ? skip.FrameBefore
                : skip.Run.Start;
            runs.Add(skip.Run with { Start = start });
            times?.Add(skip.Time);
        }
        return runs;
    }

    /// <summary>
    /// Whether the side information of the Layer III frame at the start of <paramref name="frame"/>
    /// can be a real frame's: no granule's big_values above 288 (576 lines in pairs), no window
    /// switching with the normal block type, no Huffman table 4 or 14 (they do not exist), and
    /// main data that fits the frame and the reservoir it may reach back into. Random bytes
    /// after a header pass about 1 in 100 (MPEG-1 stereo) to 1 in 10 (MPEG-2 mono); a frame an
    /// encoder wrote always does. True when too few bytes are given to tell. Internal for tests.
    /// </summary>
    internal static bool SideInfoFits(ReadOnlySpan<byte> frame)
    {
        if (!TryReadHeader(frame, out var f)) return false;
        var crc = (frame[1] & 1) == 0 ? 2 : 0;
        if (frame.Length < 4 + crc + f.SideInfo) return true;
        var side = frame.Slice(4 + crc, f.SideInfo);
        var bit = 0;
        int Read(int n, ReadOnlySpan<byte> d)
        {
            var v = 0;
            for (var i = 0; i < n; i++, bit++)
                v = (v << 1) | ((d[bit >> 3] >> (7 - (bit & 7))) & 1);
            return v;
        }
        var mpeg1 = f.Version == 3;
        var channels = ((frame[3] >> 6) & 0x3) == 3 ? 1 : 2;
        var mainDataBegin = Read(mpeg1 ? 9 : 8, side);
        bit += mpeg1 ? (channels == 1 ? 5 : 3) + 4 * channels : channels; // private bits, scfsi
        long mainDataBits = 0;
        for (var gr = 0; gr < (mpeg1 ? 2 : 1); gr++)
        for (var ch = 0; ch < channels; ch++)
        {
            mainDataBits += Read(12, side);
            if (Read(9, side) > 288) return false;
            bit += 8 + (mpeg1 ? 4 : 9); // global_gain, scalefac_compress
            var tables = 3;
            if (Read(1, side) == 1)
            {
                if (Read(2, side) == 0) return false; // window switching with the normal block type
                bit += 1;
                tables = 2;
            }
            for (var t = 0; t < tables; t++)
                if (Read(5, side) is 4 or 14) return false;
            bit += tables == 2 ? 9 : 7; // subblock gains, or region counts
            bit += mpeg1 ? 3 : 2;
        }
        return mainDataBits <= 8L * (mainDataBegin + f.Length - 4 - crc - f.SideInfo);
    }

    /// <summary>
    /// Walks every frame from <paramref name="audioStart"/>; returns the seconds counted and,
    /// into <paramref name="damage"/> when given, each run of bytes it had to resync over
    /// (in media time), and into <paramref name="skipped"/> the same runs as bytes of the file.
    /// </summary>
    private static double Walk(Stream stream, long audioStart, Frame firstFrame, List<Damage>? damage, out long audioBytes,
        List<Skip>? skipped = null, int blockBytes = WalkBlockBytes)
    {
        var length = stream.Length;
        // Walk every frame. A gap (junk, a damaged frame) resyncs on the next valid pair of
        // headers; an ID3v1/APE tag at the end ends the walk. The pair sets the format counted
        // from there on, so a file joined from recordings of different sample rates counts
        // every part: matching only the first frame's format stopped the count at the join
        // and the player clamped every seek there.
        double seconds = 0;
        audioBytes = 0;
        // Damage bookkeeping: where the gap began (-1 = in sync) and the last frame's length.
        double gapAt = -1, lastFrameSeconds = 0;
        long gapByte = 0, frameStart = audioStart, gapFrameBefore = audioStart;
        var gapIsTag = false;
        var current = firstFrame;
        var block = new byte[blockBytes + 4096];
        var blockStart = audioStart;
        var filled = 0;
        var pos = 0;
        stream.Position = audioStart;
        while (true)
        {
            if (filled - pos < 4096)
            {
                // Slide the unread tail to the front and top the block up.
                var keep = filled - pos;
                Buffer.BlockCopy(block, pos, block, 0, keep);
                blockStart += pos;
                pos = 0;
                filled = keep + stream.ReadAtLeast(block.AsSpan(keep), block.Length - keep, throwOnEndOfStream: false);
                if (filled < 4) break;
            }
            var whole = TryReadHeader(block.AsSpan(pos, filled - pos), out var frame) &&
                        blockStart + pos + frame.Length <= length;
            if (whole && frame.SampleRate == current.SampleRate && frame.Version == current.Version)
            {
                lastFrameSeconds = (double)frame.Samples / frame.SampleRate;
                seconds += lastFrameSeconds;
                frameStart = blockStart + pos;
                audioBytes += frame.Length;
                pos += frame.Length;
                gapAt = -1;
                continue;
            }
            if (gapAt < 0)
            {
                gapAt = seconds;
                gapByte = blockStart + pos;
                gapFrameBefore = frameStart;
                // A tag between two joined files is not damage (the demuxer steps over it).
                var at = block.AsSpan(pos, filled - pos);
                gapIsTag = at.StartsWith("ID3"u8) || at.StartsWith("TAG"u8) || at.StartsWith("APETAGEX"u8);
            }
            // A whole frame of another format starts a new part if the next header confirms it
            // (FindFrame then returns pos itself); anything else is searched past.
            var next = FindFrame(block.AsSpan(0, filled), whole ? pos : pos + 1, filled - pos - 1, out var found);
            if (next < 0)
            {
                if (filled < block.Length)
                {
                    // The end of the file; what follows the last frame is junk unless a tag.
                    if (skipped != null && seconds > 0 && !gapIsTag)
                        skipped.Add(new Skip(new ByteRun(gapByte, length), gapFrameBefore,
                            new Damage((long)((gapAt - lastFrameSeconds) * 1000), (long)Math.Ceiling(gapAt * 1000))));
                    break;
                }
                // No frame in this block: refill, keeping enough to confirm one straddling the cut.
                pos = Math.Max(pos + 1, filled - 2048);
                continue;
            }
            if (skipped != null && next != pos && seconds > 0 && !gapIsTag)
                skipped.Add(new Skip(new ByteRun(gapByte, blockStart + next), gapFrameBefore,
                    new Damage((long)((gapAt - lastFrameSeconds) * 1000), (long)Math.Ceiling(gapAt * 1000))));
            // Bytes were skipped to get back in sync: damage, unless before the first frame or a tag.
            if (damage != null && next != pos && seconds > 0 && !gapIsTag)
            {
                var run = new Damage((long)((gapAt - lastFrameSeconds) * 1000), (long)Math.Ceiling(gapAt * 1000));
                // Junk scattered between frames is one damaged stretch, skipped in one switch.
                if (damage.Count > 0 && run.CutMs - damage[^1].ResumeMs < DamageMergeMs)
                    damage[^1] = damage[^1] with { ResumeMs = run.ResumeMs };
                else
                    damage.Add(run);
            }
            current = found;
            pos = next;
        }
        return seconds;
    }

    /// <summary>
    /// The offset of the first MPEG Layer III frame at or after <paramref name="from"/> that starts
    /// a run of <paramref name="chain"/> frames of one version and rate, each where the previous
    /// one ends, with its sample rate and channel count; -1 when the rest of the stream (or the
    /// <paramref name="searchBytes"/> looked through) holds none.
    /// A chain, not a pair: the bytes searched may be a tag's pictures, where a lone header and
    /// its successor can turn up by chance. Internal for the player and tests.
    /// </summary>
    internal static long FindFrameChain(Stream stream, long from, int chain, out int sampleRate, out int channels,
        int blockBytes = WalkBlockBytes, long searchBytes = long.MaxValue)
    {
        sampleRate = channels = 0;
        const int Overlap = 16 * 1024; // more than 4 frames of the largest size (1441 bytes)
        var block = new byte[blockBytes + Overlap];
        var length = stream.Length;
        var end = Math.Min(length, Math.Max(0, from) + Math.Min(searchBytes, length));
        for (var blockStart = Math.Max(0, from); blockStart < end; blockStart += blockBytes)
        {
            stream.Position = blockStart;
            var filled = stream.ReadAtLeast(block, block.Length, throwOnEndOfStream: false);
            var span = block.AsSpan(0, filled);
            var last = Math.Min(filled - 4, blockBytes - 1);
            for (var i = 0; i <= last; i++)
            {
                if (span[i] != 0xFF || !TryReadHeader(span[i..], out var first)) continue;
                var at = i + first.Length;
                var n = 1;
                while (n < chain && at + 4 <= filled && TryReadHeader(span[at..], out var f) &&
                       f.Version == first.Version && f.SampleRate == first.SampleRate)
                {
                    at += f.Length;
                    n++;
                }
                // A chain that runs to the very end of the file counts as whole.
                if (n < chain && !(blockStart + at >= length && n >= 2)) continue;
                sampleRate = first.SampleRate;
                channels = ((span[i + 3] >> 6) & 0x3) == 3 ? 1 : 2;
                return blockStart + i;
            }
            if (filled < block.Length) break;
        }
        return -1;
    }

    private static byte[] ReadAt(Stream stream, long offset, int count)
    {
        if (offset >= stream.Length) return [];
        var buffer = new byte[(int)Math.Min(count, stream.Length - offset)];
        stream.Position = offset;
        var read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
        return read == buffer.Length ? buffer : buffer[..read];
    }

    /// <summary>Size of an ID3v2 tag from its 10-byte header, footer included. Pure.</summary>
    private static long Id3v2TotalSize(ReadOnlySpan<byte> header)
    {
        var size = ((header[6] & 0x7F) << 21) | ((header[7] & 0x7F) << 14) | ((header[8] & 0x7F) << 7) | (header[9] & 0x7F);
        var footer = (header[5] & 0x10) != 0 ? 10 : 0;
        return 10L + size + footer;
    }

    // Xing/Info sits after the side info; VBRI always 32 bytes after the header.
    private static bool HasLengthHeader(ReadOnlySpan<byte> data, int at, Frame frame)
    {
        static bool TagAt(ReadOnlySpan<byte> d, int i, ReadOnlySpan<byte> tag) =>
            i + 4 <= d.Length && d.Slice(i, 4).SequenceEqual(tag);
        var xing = at + 4 + frame.SideInfo;
        return TagAt(data, xing, "Xing"u8) || TagAt(data, xing, "Info"u8) || TagAt(data, at + 4 + 32, "VBRI"u8);
    }

    // A frame header that the next frame confirms (a lone 0xFFE sync inside audio data is common).
    private static int FindFrame(ReadOnlySpan<byte> data, int from, int span, out Frame frame)
    {
        frame = default;
        var end = Math.Min(data.Length - 4, from + span);
        for (var i = Math.Max(0, from); i <= end; i++)
        {
            if (!TryReadHeader(data[i..], out var f)) continue;
            var next = i + f.Length;
            if (next + 4 > data.Length) continue;
            if (!TryReadHeader(data[next..], out var n) || n.Version != f.Version || n.SampleRate != f.SampleRate) continue;
            frame = f;
            return i;
        }
        return -1;
    }

    // MPEG audio Layer III frame header (free-format frames are not counted).
    private static bool TryReadHeader(ReadOnlySpan<byte> h, out Frame frame)
    {
        frame = default;
        if (h.Length < 4 || h[0] != 0xFF || (h[1] & 0xE0) != 0xE0) return false;
        var version = (h[1] >> 3) & 0x3;   // 3 = MPEG-1, 2 = MPEG-2, 0 = MPEG-2.5, 1 = reserved
        var layer = (h[1] >> 1) & 0x3;     // 1 = Layer III
        var bitrateIndex = (h[2] >> 4) & 0xF;
        var rateIndex = (h[2] >> 2) & 0x3;
        if (version == 1 || layer != 1 || bitrateIndex is 0 or 0xF || rateIndex == 3) return false;
        var baseRate = rateIndex switch { 0 => 44100, 1 => 48000, _ => 32000 };
        var sampleRate = version switch { 3 => baseRate, 2 => baseRate / 2, _ => baseRate / 4 };
        var mpeg1 = version == 3;
        var kbps = (mpeg1 ? Mpeg1Kbps : Mpeg2Kbps)[bitrateIndex];
        var padding = (h[2] >> 1) & 0x1;
        var length = (mpeg1 ? 144000 : 72000) * kbps / sampleRate + padding;
        var mono = ((h[3] >> 6) & 0x3) == 3;
        var sideInfo = mpeg1 ? (mono ? 17 : 32) : (mono ? 9 : 17);
        frame = new Frame(version, sampleRate, kbps, length, mpeg1 ? 1152 : 576, sideInfo);
        return length > 4;
    }
}
