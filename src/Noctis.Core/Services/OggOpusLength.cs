using System.Buffers.Binary;

namespace Noctis.Services;

/// <summary>
/// The length of an Ogg Opus file as RFC 7845 defines it: the last page's granule position less
/// the pre-skip, at 48 kHz. TagLib takes the pre-skip off twice, so a 15.0 s file read 14.9935 s
/// and showed as 0:14. Reads the first page (OpusHead) and the tail of the file only.
/// </summary>
internal static class OggOpusLength
{
    private const int HeadBytes = 4096;
    private const int TailBytes = 64 * 1024;
    private const int OggHeaderBytes = 27;

    /// <summary>The length of a local Ogg Opus file; false for any other file or on error.</summary>
    public static bool TryMeasure(string path, out TimeSpan duration)
    {
        duration = TimeSpan.Zero;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var head = new byte[(int)Math.Min(HeadBytes, stream.Length)];
            stream.ReadExactly(head);
            // The first page carries OpusHead: "OggS" ... then "OpusHead", version, channels, pre-skip.
            if (head.Length < OggHeaderBytes + 19 || !IsPage(head, 0)) return false;
            var serial = BinaryPrimitives.ReadUInt32LittleEndian(head.AsSpan(14));
            var opusHead = head.AsSpan().IndexOf("OpusHead"u8);
            if (opusHead < 0 || opusHead + 12 > head.Length) return false;
            var preSkip = BinaryPrimitives.ReadUInt16LittleEndian(head.AsSpan(opusHead + 10));

            var tailLength = (int)Math.Min(TailBytes, stream.Length);
            var tail = new byte[tailLength];
            stream.Seek(-tailLength, SeekOrigin.End);
            stream.ReadExactly(tail);
            for (var i = tail.Length - OggHeaderBytes; i >= 0; i--)
            {
                if (!IsPage(tail, i) || BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 14)) != serial) continue;
                var granule = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(i + 6));
                if (granule < 0) continue; // -1: no packet ends on this page
                var samples = granule - preSkip;
                if (samples <= 0) return false;
                duration = TimeSpan.FromTicks(samples * TimeSpan.TicksPerSecond / 48000);
                return true;
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            return false;
        }
    }

    private static bool IsPage(byte[] data, int at) =>
        at + OggHeaderBytes <= data.Length && data.AsSpan(at, 4).SequenceEqual("OggS"u8) && data[at + 4] == 0;
}
