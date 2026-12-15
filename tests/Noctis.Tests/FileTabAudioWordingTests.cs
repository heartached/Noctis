using Noctis.Models;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-05 (12.png, 13.png): Edit Info's File tab said "codec: Flac Audio" (TagLib's own
/// description) and "44.1 kHz · 24 bit · Stereo", while the Format line and the header's
/// Lossless tooltip said "FLAC" and "24-bit/44.1kHz". The codec descriptions below are what
/// TagLib returned for files encoded with ffmpeg 12-05 (scripts-1205-findmeta/probe_codecs.txt).
/// </summary>
public class FileTabAudioWordingTests
{
    [Theory]
    [InlineData("Flac Audio", "song.flac", "FLAC")]
    [InlineData("MPEG-4 Audio (alac)", "song.m4a", "ALAC")]
    [InlineData("MPEG-4 Audio (mp4a)", "song.m4a", "AAC")]
    [InlineData("MPEG Version 1 Audio, Layer 3", "song.mp3", "MP3")]
    [InlineData("Opus Version 1 Audio", "song.opus", "Opus")]
    [InlineData("Vorbis Version 0 Audio", "song.ogg", "Vorbis")]
    [InlineData("Unknown Audio (65534)", "song.wav", "PCM")]          // 24-bit WAVE_FORMAT_EXTENSIBLE
    [InlineData("PCM Audio in IEEE floating-point format", "song.wav", "PCM")]
    [InlineData("AIFF Audio", "song.aiff", "PCM")]
    [InlineData("Microsoft WMA2 Audio", "song.wma", "WMA")]
    [InlineData("WavPack Version 1040 Audio", "song.wv", "WavPack")]
    [InlineData("Monkey's Audio APE Version 3.990", "song.ape", "Monkey's Audio")]
    [InlineData("DSD", "song.dsf", "DSD")]
    // MetadataService's own fallbacks when TagLib names no codec.
    [InlineData("MPEG Audio Layer 3", "song.mp3", "MP3")]
    [InlineData("Apple Lossless (ALAC)", "song.alac", "ALAC")]
    [InlineData("PCM (WAV)", "song.wav", "PCM")]
    [InlineData("Windows Media Audio", "song.wma", "WMA")]
    [InlineData("Unknown", "song.opus", "Opus")]
    // Nothing known: the library's text stays rather than a guess from the container.
    [InlineData("Mystery Codec 9", "song.xyz", "Mystery Codec 9")]
    [InlineData("MPEG-4 Audio (ac-3)", "song.m4a", "MPEG-4 Audio (ac-3)")]
    public void Codec_IsNamedAsTheFormatLineAndBadgeNameIt(string description, string file, string expected)
    {
        Assert.Equal(expected, AudioFileInfo.NameCodec(description, file));
        Assert.Equal(expected, new AudioFileInfo { Codec = description, FilePath = file }.CodecName);
    }

    [Theory]
    [InlineData("Flac Audio", "song.flac", 44100, 24, true, "24-bit", "24-bit/44.1 kHz FLAC")]
    [InlineData("MPEG-4 Audio (alac)", "song.m4a", 96000, 24, true, "24-bit", "24-bit/96 kHz ALAC")]
    [InlineData("MPEG Version 1 Audio, Layer 3", "song.mp3", 44100, 0, false, "", "320 kbps 44.1 kHz MP3")]
    [InlineData("MPEG-4 Audio (mp4a)", "song.m4a", 44100, 0, false, "", "320 kbps 44.1 kHz AAC")]
    public void BitDepth_AndRate_ReadTheSameInTheFileTabAndTheTooltip(string codec, string file, int rate, int bits, bool lossless,
        string bitText, string tooltip)
    {
        var info = new AudioFileInfo { Codec = codec, FilePath = file, SampleRate = rate, BitsPerSample = bits, IsLossless = lossless, Bitrate = 320 };
        // Lossy files have no bit depth: no "N/A" in the line.
        Assert.Equal(bitText, info.BitsPerSampleFormatted);
        var track = new Track { Codec = codec, FilePath = file, SampleRate = rate, BitsPerSample = bits, Bitrate = 320 };
        Assert.Equal(tooltip, track.AudioQualityDetailedInfo);
        Assert.Equal(track.QualityDetailLine, track.AudioQualityDetailedInfo);
        // The tab's rate and the tooltip's rate are the same text.
        Assert.Contains(info.SampleRateFormatted, tooltip);
        if (bitText.Length > 0) Assert.StartsWith(bitText + "/" + info.SampleRateFormatted, tooltip);
    }

    /// <summary>The File tab of a real FLAC and a real MP3 (made by the tag-write tests'
    /// helpers), read by MetadataService as the editor reads them.</summary>
    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task FileTab_OfARealFlacAndMp3()
    {
        var dir = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            async Task<Noctis.ViewModels.MetadataViewModel> Open(string path)
            {
                var tags = new Noctis.Services.MetadataService();
                var track = tags.ReadTrackMetadata(path)!;
                var lib = new FakeLibraryService();
                lib.TrackList.Add(track);
                var vm = new Noctis.ViewModels.MetadataViewModel(track, tags, lib, new TestPersistenceService(), new FakeAnimatedCoverService());
                await vm.InitializeAsync();
                return vm;
            }

            var flac = await Open(ReplayGainWriteTests.CreateFlac(dir));
            Assert.Equal("FLAC", flac.FileFormat);
            Assert.Equal("FLAC", flac.Codec);
            Assert.EndsWith("-bit", flac.BitsPerSample);
            Assert.StartsWith(flac.BitsPerSample + "/" + flac.SampleRate + " FLAC", flac.HeaderAudioQualityDetail);

            var mp3 = await Open(ReplayGainWriteTests.CreateMp3WithId3v2Only(dir));
            Assert.Equal("MP3", mp3.Codec);
            Assert.Equal(string.Empty, mp3.BitsPerSample);
            Assert.Contains(mp3.SampleRate + " MP3", mp3.HeaderAudioQualityDetail);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public void Dsd_NamesItsRateOnce_NoOneBitDepth()
    {
        var info = new AudioFileInfo { Codec = "DSD", FilePath = "song.dsf", SampleRate = 2822400, BitsPerSample = 1, IsLossless = true };
        Assert.Equal(string.Empty, info.BitsPerSampleFormatted);
        Assert.Equal("DSD64 2.8 MHz", info.SampleRateFormatted);
    }
}
