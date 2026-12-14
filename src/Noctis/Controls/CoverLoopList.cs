using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Noctis.Controls;

/// <summary>
/// 12-14: a heavy animated cover stood still for ~0.17 s at every loop. LibVLC's input-repeat
/// ends the input at the loop's end: it waits until the last picture is shown, seeks back,
/// flushes the decoder and decodes from the first picture again, and a 2160 px Apple cover
/// (an 800 KB first picture, four pictures of reorder delay) took ~150 ms to give its first
/// picture (probe log, "Stream buffering done" to "Received first picture"); a couple of the
/// pass's opening pictures were lost as well. Read as a libavformat concat list naming the
/// same file over and over, one pass follows the other in one stream: the timestamps run on,
/// the decoder is never flushed and the next pass is decoded ahead like any other picture
/// (CoverLoopGapProbe 12-14: largest step 44 ms at 24 fps against 164-184 ms, every picture
/// of every pass, the same private bytes).
///
/// libavformat's concat reader takes only plain relative names in its safe mode, and LibVLC
/// cannot turn safe mode off, so the list is written beside the loop. That is done only for
/// loops Noctis keeps in its own data folder (never in a music folder); any other loop, and a
/// LibVLC that cannot read the list, plays with input-repeat as before. The list is read once
/// as the player opens it and deleted after that.
///
/// Apple's covers are fragmented MP4 whose pictures start 10 s into the file's timeline (the
/// HLS stream they were cut from), and libavformat gives such a file a length that runs from 0
/// to its end: the concat reader started each pass that 10 s too late, a hole in the stream
/// that made LibVLC drop pictures from the second pass on. Each pass is given its real length,
/// the sum of its video pictures' durations read from the fragments.
/// </summary>
internal static class CoverLoopList
{
    /// <summary>Passes of the loop in one list; after the last one input-repeat starts the list
    /// again (one restart in that many loops, every 100 minutes for a 6 s loop).</summary>
    internal const int Passes = 1000;

    internal const string Prefix = ".noctis-loop-";
    internal const string Extension = ".ffconcat";

    // A list a crash left behind goes the next time a list is written beside it.
    private static readonly TimeSpan StaleAge = TimeSpan.FromHours(1);

    /// <summary>Test hook: the loops whose list names no file, which libavformat refuses.</summary>
    internal static Func<string, bool>? UnreadableForTests { get; set; }

    /// <summary>
    /// Writes a list that plays <paramref name="source"/> over and over beside it and returns
    /// its path, or null when the loop plays with input-repeat: outside
    /// <paramref name="ownFolder"/> (Noctis's data folder), a name the concat reader refuses,
    /// a path too long for LibVLC, or a folder that can't be written.
    /// </summary>
    public static string? Write(string source, string ownFolder)
    {
        try
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(ownFolder)) return null;
            var full = Path.GetFullPath(source);
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ownFolder)) + Path.DirectorySeparatorChar;
            var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            if (!full.StartsWith(root, comparison)) return null;
            var folder = Path.GetDirectoryName(full);
            var name = Path.GetFileName(full);
            if (string.IsNullOrEmpty(folder) || !IsPlainName(name) || !File.Exists(full)) return null;

            RemoveStale(folder);
            var list = Path.Combine(folder, Prefix + Guid.NewGuid().ToString("N") + Extension);
            if (Noctis.Services.NativeFilePath.IsTooLong(list)) return null;
            double? span;
            using (var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                span = FragmentedSpan(stream);
            var duration = span is { } seconds ? "duration " + seconds.ToString("0.######", CultureInfo.InvariantCulture) + "\n" : "";
            var text = new StringBuilder(32 + Passes * (name.Length + 6 + duration.Length));
            text.Append("ffconcat version 1.0\n");
            var passes = UnreadableForTests?.Invoke(full) == true ? 0 : Passes;
            for (var i = 0; i < passes; i++)
                text.Append("file ").Append(name).Append('\n').Append(duration);
            File.WriteAllText(list, text.ToString(), new UTF8Encoding(false));
            return list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Deletes a list; one still held open is left for <see cref="RemoveStale"/>.</summary>
    public static bool Delete(string? list)
    {
        if (string.IsNullOrEmpty(list)) return true;
        try
        {
            File.Delete(list);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A name the concat reader's safe mode accepts unquoted: ASCII letters, digits,
    /// '_' and '-', and '.' anywhere but first. Noctis's own loops are named by ids.</summary>
    internal static bool IsPlainName(string name)
    {
        if (string.IsNullOrEmpty(name) || name[0] == '.') return false;
        foreach (var c in name)
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.')) return false;
        return true;
    }

    // A cover's moov or one fragment's moof larger than this is not a cover loop.
    private const int MaxBoxBytes = 16 * 1024 * 1024;

    /// <summary>
    /// A fragmented MP4's length in seconds: the durations of its first video track's pictures
    /// in every fragment, added up. Null for a file with no fragments (libavformat's own length
    /// is right there), no video track, or one that can't be read as MP4.
    /// </summary>
    internal static double? FragmentedSpan(Stream stream)
    {
        uint track = 0, timescale = 0, trexDuration = 0;
        long total = 0;
        var fragments = false;
        var header = new byte[16];
        long position = 0, length = stream.Length;
        while (position + 8 <= length)
        {
            stream.Position = position;
            stream.ReadExactly(header, 0, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = Encoding.ASCII.GetString(header, 4, 4);
            var headerSize = 8;
            if (size == 1)
            {
                stream.ReadExactly(header, 8, 8);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(header.AsSpan(8));
                headerSize = 16;
            }
            else if (size == 0) size = length - position;
            if (size < headerSize || size > length - position) break; // cut short: what was read stands
            if (type is "moov" or "moof")
            {
                if (size - headerSize > MaxBoxBytes) return null;
                var body = new byte[size - headerSize];
                stream.ReadExactly(body);
                if (type == "moov")
                {
                    (track, timescale, trexDuration) = VideoTrack(body);
                    if (track == 0 || timescale == 0) return null;
                }
                else
                {
                    if (track == 0) return null; // a fragment before the moov
                    fragments = true;
                    total += FragmentDuration(body, track, trexDuration);
                }
            }
            position += size;
        }
        return fragments && total > 0 ? (double)total / timescale : null;
    }

    // The first video track's id and timescale, and its default picture duration for fragments.
    private static (uint Track, uint Timescale, uint TrexDuration) VideoTrack(byte[] moov)
    {
        uint track = 0, timescale = 0, trexDuration = 0;
        foreach (var (type, start, end) in Children(moov, 0, moov.Length))
        {
            if (type != "trak" || track != 0) continue;
            uint id = 0, scale = 0;
            var video = false;
            foreach (var (t, s, e) in Children(moov, start, end))
            {
                if (t == "tkhd" && e - s >= 24) id = U32(moov, s + (moov[s] == 1 ? 20 : 12));
                if (t != "mdia") continue;
                foreach (var (mt, ms, me) in Children(moov, s, e))
                {
                    if (mt == "hdlr" && me - ms >= 12) video = Encoding.ASCII.GetString(moov, ms + 8, 4) == "vide";
                    if (mt == "mdhd" && me - ms >= 24) scale = U32(moov, ms + (moov[ms] == 1 ? 20 : 12));
                }
            }
            if (video && id != 0) (track, timescale) = (id, scale);
        }
        foreach (var (type, start, end) in Children(moov, 0, moov.Length))
        {
            if (type != "mvex") continue;
            foreach (var (t, s, e) in Children(moov, start, end))
                if (t == "trex" && e - s >= 16 && U32(moov, s + 4) == track)
                    trexDuration = U32(moov, s + 12);
        }
        return (track, timescale, trexDuration);
    }

    // One fragment's pictures of the track, their durations added up.
    private static long FragmentDuration(byte[] moof, uint track, uint trexDuration)
    {
        long total = 0;
        foreach (var (type, start, end) in Children(moof, 0, moof.Length))
        {
            if (type != "traf") continue;
            var defaultDuration = trexDuration;
            var ours = false;
            foreach (var (t, s, e) in Children(moof, start, end))
            {
                if (t == "tfhd" && e - s >= 8)
                {
                    var flags = U32(moof, s) & 0xFFFFFF;
                    ours = U32(moof, s + 4) == track;
                    var at = s + 8 + ((flags & 0x1) != 0 ? 8 : 0) + ((flags & 0x2) != 0 ? 4 : 0);
                    if ((flags & 0x8) != 0 && at + 4 <= e) defaultDuration = U32(moof, at);
                }
                else if (t == "trun" && ours && e - s >= 8)
                {
                    var flags = U32(moof, s) & 0xFFFFFF;
                    var count = U32(moof, s + 4);
                    var at = s + 8 + ((flags & 0x1) != 0 ? 4 : 0) + ((flags & 0x4) != 0 ? 4 : 0);
                    if ((flags & 0x100) == 0)
                    {
                        total += (long)count * defaultDuration;
                        continue;
                    }
                    var stride = 4 * (((flags & 0x100) != 0 ? 1 : 0) + ((flags & 0x200) != 0 ? 1 : 0)
                        + ((flags & 0x400) != 0 ? 1 : 0) + ((flags & 0x800) != 0 ? 1 : 0));
                    for (long i = 0; i < count && at + 4 <= e; i++, at += stride)
                        total += U32(moof, at);
                }
            }
        }
        return total;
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

    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset, 4));

    private static void RemoveStale(string folder)
    {
        try
        {
            foreach (var stale in new DirectoryInfo(folder).EnumerateFiles(Prefix + "*" + Extension))
                if (stale.LastWriteTimeUtc < DateTime.UtcNow - StaleAge)
                    Delete(stale.FullName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next list.
        }
    }
}
