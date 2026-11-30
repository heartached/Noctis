using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Exact seek landing on fixed-block FLAC (lead task 11-29): the head block after a seek starts
/// at the block boundary before the target, and the engine cuts the frames ahead of the target.
/// The end-to-end measurement is EndOfTrackHarnessTests.Seek_Landing.
/// </summary>
public class FlacSeekTrimTests
{
    [Theory]
    [InlineData(10000, 48000, 4608, 768)]    // 480000 mod 4608
    [InlineData(20000, 48000, 4608, 1536)]   // 960000 mod 4608
    [InlineData(33371, 44100, 4608, 1709)]   // 1471661 mod 4608 (33371 * 44100 / 1000 = 1471661)
    [InlineData(12345, 96000, 4608, 864)]    // 1185120 mod 4608
    [InlineData(10000, 192000, 4608, 3072)]  // 1920000 mod 4608
    public void CutIsTheTargetsOffsetInsideItsBlock(long targetMs, int rate, int block, int expected)
    {
        Assert.Equal(expected, VlcAudioPlayer.EngineSeekTrimFrames(targetMs, rate, block, block, rateConverted: false));
    }

    [Fact]
    public void NoCut_AtTheStart_ForAShortOrForeignBlock_OrWhenTheRateIsConverted()
    {
        Assert.Equal(0, VlcAudioPlayer.EngineSeekTrimFrames(0, 48000, 4608, 4608, false));
        Assert.Equal(0, VlcAudioPlayer.EngineSeekTrimFrames(10000, 48000, 1000, 4608, false)); // the file's last, short block
        Assert.Equal(0, VlcAudioPlayer.EngineSeekTrimFrames(10000, 48000, 4608, 0, false));    // not a fixed-block FLAC
        Assert.Equal(0, VlcAudioPlayer.EngineSeekTrimFrames(10000, 48000, 4608, 4608, true));  // VLC converts the rate
    }

    private static byte[] FlacHeader(int minBlock, int maxBlock, byte[]? id3 = null)
    {
        var b = new List<byte>();
        if (id3 != null) b.AddRange(id3);
        b.AddRange("fLaC"u8.ToArray());
        b.AddRange(new byte[] { 0x80, 0, 0, 34 }); // last block, STREAMINFO, length 34
        b.AddRange(new[] { (byte)(minBlock >> 8), (byte)minBlock, (byte)(maxBlock >> 8), (byte)maxBlock });
        b.AddRange(new byte[30]);
        return b.ToArray();
    }

    [Fact]
    public void BlockSize_FromStreamInfo_FixedOnly_AlsoBehindAnId3Tag()
    {
        Assert.Equal(4096, VlcAudioPlayer.FlacFixedBlockFrames(new MemoryStream(FlacHeader(4096, 4096))));
        Assert.Equal(0, VlcAudioPlayer.FlacFixedBlockFrames(new MemoryStream(FlacHeader(1152, 4608)))); // variable
        var id3 = new byte[10 + 300];
        id3[0] = (byte)'I'; id3[1] = (byte)'D'; id3[2] = (byte)'3'; id3[3] = 3;
        id3[8] = 300 >> 7; id3[9] = 300 & 0x7F; // synchsafe 300
        Assert.Equal(4608, VlcAudioPlayer.FlacFixedBlockFrames(new MemoryStream(FlacHeader(4608, 4608, id3))));
        Assert.Equal(0, VlcAudioPlayer.FlacFixedBlockFrames(new MemoryStream(new byte[] { 1, 2, 3 })));
    }

    [Fact]
    public void AlacFrameLength_FromTheMp4Cookie()
    {
        static byte[] Box(string type, byte[] body)
        {
            var b = new byte[8 + body.Length];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(b, (uint)b.Length);
            System.Text.Encoding.ASCII.GetBytes(type).CopyTo(b, 4);
            body.CopyTo(b, 8);
            return b;
        }
        var cookie = new byte[28];
        System.Buffers.Binary.BinaryPrimitives.WriteUInt32BigEndian(cookie.AsSpan(4), 4096); // after version/flags
        var entry = Box("alac", new byte[28].Concat(Box("alac", cookie)).ToArray()); // sample entry, then its cookie
        var file = Box("ftyp", new byte[8]).Concat(Box("moov", Box("trak", entry))).ToArray();
        Assert.Equal(4096, VlcAudioPlayer.Mp4AlacFrameLength(new MemoryStream(file)));
        Assert.Equal(0, VlcAudioPlayer.Mp4AlacFrameLength(new MemoryStream(Box("ftyp", new byte[8]).Concat(Box("moov", Box("trak", new byte[40]))).ToArray())));
    }
}
