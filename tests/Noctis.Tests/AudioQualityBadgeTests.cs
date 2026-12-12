using Noctis.Models;
using Xunit;

namespace Noctis.Tests;

public class AudioQualityBadgeTests
{
    private static Track MakeTrack(
        string codec = "", string filePath = "song.bin",
        int bitrate = 0, int sampleRate = 0, int bitsPerSample = 0) => new()
    {
        Codec = codec,
        FilePath = filePath,
        Bitrate = bitrate,
        SampleRate = sampleRate,
        BitsPerSample = bitsPerSample,
    };

    // ── Lossless badges (unchanged behavior) ──

    [Fact]
    public void FlacTrack_ShowsLosslessBadge()
    {
        var t = MakeTrack(codec: "FLAC", filePath: "song.flac", sampleRate: 44100, bitsPerSample: 16);
        Assert.Equal("Lossless", t.AudioQualityBadge);
    }

    [Fact]
    public void HiResFlacTrack_ShowsHiResLosslessBadge()
    {
        var t = MakeTrack(codec: "FLAC", filePath: "song.flac", sampleRate: 96000, bitsPerSample: 24);
        Assert.Equal("Hi-Res Lossless", t.AudioQualityBadge);
    }

    [Fact]
    public void AlacM4aTrack_ShowsLosslessBadge()
    {
        var t = MakeTrack(codec: "MPEG-4 Audio (alac)", filePath: "song.m4a", sampleRate: 44100, bitsPerSample: 16);
        Assert.Equal("Lossless", t.AudioQualityBadge);
    }

    // ── Lossy codec badges ──

    [Theory]
    [InlineData("MPEG Version 1 Audio, Layer 3", "song.mp3", "MP3")]
    [InlineData("MPEG-4 Audio (mp4a)", "song.m4a", "AAC")]
    [InlineData("Opus Version 1 Audio", "song.opus", "OPUS")]
    [InlineData("Vorbis Version 0 Audio", "song.ogg", "OGG")]
    [InlineData("Microsoft WMA2 Audio", "song.wma", "WMA")]
    [InlineData("Microsoft WMA2 Audio", "song.asf", "WMA")]
    public void LossyTrack_ShowsCodecBadge(string codec, string path, string expected)
    {
        var t = MakeTrack(codec: codec, filePath: path, bitrate: 256, sampleRate: 44100);
        Assert.Equal(expected, t.AudioQualityBadge);
    }

    [Theory]
    [InlineData("song.mp3", "MP3")]
    [InlineData("song.aac", "AAC")]
    [InlineData("song.m4a", "AAC")] // no codec info: m4a defaults to AAC, not ALAC
    [InlineData("song.opus", "OPUS")]
    [InlineData("song.ogg", "OGG")]
    [InlineData("song.oga", "OGG")]
    [InlineData("song.wma", "WMA")]
    [InlineData("song.asf", "WMA")]
    public void LossyTrack_NoCodecString_FallsBackToExtension(string path, string expected)
    {
        var t = MakeTrack(filePath: path, bitrate: 192, sampleRate: 44100);
        Assert.Equal(expected, t.AudioQualityBadge);
    }

    [Fact]
    public void WmaLosslessCodecString_ShowsLosslessBadge()
    {
        // WMA Lossless is identified by its codec string, not the extension.
        var t = MakeTrack(codec: "Windows Media Audio 9.2 Lossless",
            filePath: "song.wma", sampleRate: 44100, bitsPerSample: 16);
        Assert.Equal("Lossless", t.AudioQualityBadge);
    }

    [Fact]
    public void UnknownFormat_ShowsNoBadge()
    {
        var t = MakeTrack(filePath: "song.xyz", bitrate: 5645, sampleRate: 2822400);
        Assert.Equal(string.Empty, t.AudioQualityBadge);
    }

    /// <summary>DSD plays now (decoded to PCM): a 1-bit stream at 2.8 MHz and up is Hi-Res
    /// Lossless, named by its rate the way DSD is ("DSD64 2.8 MHz"), from either container
    /// or the scan's codec string.</summary>
    [Theory]
    [InlineData("song.dsf", "", 2822400, "DSD64 2.8 MHz")]
    [InlineData("song.dff", "DSD", 5644800, "DSD128 5.6 MHz")]
    [InlineData("song.bin", "DSD (DSF)", 11289600, "DSD256 11.3 MHz")]
    [InlineData("song.dsf", "", 3072000, "DSD64 3.1 MHz")]
    public void Dsd_IsHiResLossless_AndNamedByItsRate(string file, string codec, int rate, string label)
    {
        var t = MakeTrack(codec: codec, filePath: file, bitrate: 5645, sampleRate: rate, bitsPerSample: 1);
        Assert.Equal("Hi-Res Lossless", t.AudioQualityBadge);
        Assert.Equal("DSD", t.CodecShortName);
        Assert.Equal(label, t.SampleRateFormatted);
        Assert.Equal(label, t.QualityDetailLine);
        Assert.Equal(label, t.AudioQualityDetailedInfo);
        Assert.Equal(label, new AudioFileInfo { FilePath = file, Codec = codec, SampleRate = rate }.SampleRateFormatted);
    }

    // ── Tooltip detail / description ──

    [Fact]
    public void LossyTrack_DetailedInfo_IncludesBitrate()
    {
        var t = MakeTrack(codec: "MPEG-4 Audio (mp4a)", filePath: "song.m4a", bitrate: 256, sampleRate: 44100);
        Assert.Contains("256 kbps", t.AudioQualityDetailedInfo);
        Assert.Contains("AAC", t.AudioQualityDetailedInfo);
    }

    [Fact]
    public void LosslessTrack_DetailedInfo_OmitsBitrate()
    {
        var t = MakeTrack(codec: "FLAC", filePath: "song.flac", bitrate: 1024, sampleRate: 44100, bitsPerSample: 16);
        Assert.DoesNotContain("kbps", t.AudioQualityDetailedInfo);
    }

    [Fact]
    public void AudioQualityDescription_MatchesBadgeKind()
    {
        var lossless = MakeTrack(codec: "FLAC", filePath: "song.flac");
        var lossy = MakeTrack(filePath: "song.mp3", bitrate: 320);
        var unknown = MakeTrack(filePath: "song.xyz");
        Assert.Contains("Lossless", lossless.AudioQualityDescription);
        Assert.Contains("Compressed", lossy.AudioQualityDescription);
        Assert.Equal(string.Empty, unknown.AudioQualityDescription);
    }

    // ── Album aggregation ──

    private static Album MakeAlbum(params Track[] tracks) => new() { Tracks = new(tracks) };

    [Fact]
    public void Album_HiResBeatsLossless()
    {
        var album = MakeAlbum(
            MakeTrack(codec: "FLAC", filePath: "b.flac", sampleRate: 96000, bitsPerSample: 24),
            MakeTrack(codec: "FLAC", filePath: "c.flac", sampleRate: 44100, bitsPerSample: 16));
        Assert.Equal("Hi-Res Lossless", album.AudioQualityBadge);
    }

    [Fact]
    public void Album_LosslessAndLossy_ShowsMixed()
    {
        var album = MakeAlbum(
            MakeTrack(codec: "MPEG Version 1 Audio, Layer 3", filePath: "a.mp3", bitrate: 320),
            MakeTrack(codec: "FLAC", filePath: "b.flac", sampleRate: 44100, bitsPerSample: 16),
            MakeTrack(codec: "FLAC", filePath: "c.flac", sampleRate: 96000, bitsPerSample: 24));
        Assert.True(album.IsMixedQuality);
        Assert.Equal("Mixed", album.AudioQualityBadge);
        Assert.Contains("mixes lossless and compressed", album.AudioQualityDescription);
        Assert.Equal("2 lossless · 1 lossy (MP3)", album.AudioQualityDetailedInfo);
    }

    [Fact]
    public void Album_UnknownFormatTrack_DoesNotMakeLosslessAlbumMixed()
    {
        var album = MakeAlbum(
            MakeTrack(codec: "FLAC", filePath: "a.flac", sampleRate: 44100, bitsPerSample: 16),
            MakeTrack(filePath: "b.xyz", bitrate: 5645, sampleRate: 2822400));
        Assert.False(album.IsMixedQuality);
        Assert.Equal("Lossless", album.AudioQualityBadge);
    }

    [Fact]
    public void Album_LossyOnly_HighestBitrateCodecWins()
    {
        var album = MakeAlbum(
            MakeTrack(codec: "MPEG Version 1 Audio, Layer 3", filePath: "a.mp3", bitrate: 128),
            MakeTrack(codec: "MPEG-4 Audio (mp4a)", filePath: "b.m4a", bitrate: 256));
        Assert.Equal("AAC", album.AudioQualityBadge);
    }

    [Fact]
    public void Album_LossyOnly_DetailedInfoIncludesBitrate()
    {
        var album = MakeAlbum(
            MakeTrack(codec: "MPEG-4 Audio (mp4a)", filePath: "a.m4a", bitrate: 256, sampleRate: 44100));
        Assert.Contains("256 kbps", album.AudioQualityDetailedInfo);
        Assert.Contains("AAC", album.AudioQualityDetailedInfo);
    }

    [Fact]
    public void Album_Empty_ShowsNoBadge()
    {
        Assert.Equal(string.Empty, MakeAlbum().AudioQualityBadge);
        Assert.Equal(string.Empty, MakeAlbum().AudioQualityDescription);
    }

    [Fact]
    public void Album_Description_MatchesRepresentativeKind()
    {
        var lossy = MakeAlbum(MakeTrack(filePath: "a.mp3", bitrate: 320));
        var lossless = MakeAlbum(MakeTrack(codec: "FLAC", filePath: "b.flac"));
        Assert.Contains("Compressed", lossy.AudioQualityDescription);
        Assert.Contains("Lossless", lossless.AudioQualityDescription);
    }

    [Fact]
    public void HoverTitle_NoneForLossless_KeptForLossyAndMixed()
    {
        var hiRes = MakeTrack(codec: "FLAC", filePath: "a.flac", sampleRate: 176400, bitsPerSample: 24);
        var cd = MakeTrack(codec: "FLAC", filePath: "b.flac", sampleRate: 44100, bitsPerSample: 16);
        var mp3 = MakeTrack(filePath: "c.mp3", bitrate: 320);
        Assert.Equal(string.Empty, hiRes.AudioQualityHoverTitle);
        Assert.Equal(string.Empty, cd.AudioQualityHoverTitle);
        Assert.Equal("MP3", mp3.AudioQualityHoverTitle);
        Assert.Equal(string.Empty, MakeAlbum(hiRes, cd).AudioQualityHoverTitle);
        Assert.Equal("MP3", MakeAlbum(mp3).AudioQualityHoverTitle);
        Assert.Equal("Mixed", MakeAlbum(cd, mp3).AudioQualityHoverTitle);
        // The sentence under it stays.
        Assert.Contains("Lossless", hiRes.AudioQualityDescription);
    }
}
