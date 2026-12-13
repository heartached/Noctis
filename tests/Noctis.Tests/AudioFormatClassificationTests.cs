using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #281 B ("identify lower-quality audio files"): every format the library can hold
/// (MetadataService.SupportedExtensions) lands on the right side of lossless / lossy, and under
/// the Statistics Formats row its codec names. The codec strings are the ones the scan stores:
/// TagLib's descriptions, read from real files made with ffmpeg (the probe below, run by hand
/// with NOCTIS_FORMAT_PROBE_DIR), or TagLib's own wording for the formats ffmpeg cannot write
/// (Monkey's Audio, WMA Lossless, DSD).
/// </summary>
public class AudioFormatClassificationTests
{
    /// <summary>Reads every file in NOCTIS_FORMAT_PROBE_DIR the way a scan does and writes what
    /// the library stores and derives (probe.txt in that folder). Does nothing without it.</summary>
    [Fact]
    public void Probe_RealFiles_CodecStringsTheScanStores()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_FORMAT_PROBE_DIR");
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        var lines = new List<string>();
        foreach (var file in Directory.GetFiles(dir).Where(f => MetadataService.SupportedExtensions.Contains(Path.GetExtension(f))).Order())
        {
            var track = new MetadataService().ReadTrackMetadata(file);
            lines.Add(track == null
                ? $"{Path.GetFileName(file)}\t(unreadable)"
                : $"{Path.GetFileName(file)}\tcodec=\"{track.Codec}\"\tlossless={track.IsLossless}\tshort={track.CodecShortName}\tlabel={StatisticsViewModel.FormatLabel(track)}\tbitrate={track.Bitrate}\tbits={track.BitsPerSample}");
        }
        File.WriteAllLines(Path.Combine(dir, "probe.txt"), lines);
    }

    /// <summary>File name, the codec string the scan stores for it, lossless?, the Formats row.</summary>
    private static readonly (string File, string Codec, bool Lossless, string Row)[] Table =
    {
        // Read from ffmpeg-made files (Probe_RealFiles_CodecStringsTheScanStores, 12-06).
        ("a.mp3", "MPEG Version 1 Audio, Layer 3", false, "MP3"),
        ("a.mp3", "MPEG Version 1 Audio, Layer 2", false, "MP3"),
        ("a.m4a", "MPEG-4 Audio (mp4a)", false, "AAC"),
        ("a.m4b", "MPEG-4 Audio (mp4a)", false, "AAC"),
        ("a.mp4", "MPEG-4 Audio (mp4a)", false, "AAC"),
        ("a.m4a", "MPEG-4 Audio (alac)", true, "ALAC"),
        ("a.aac", "ADTS AAC", false, "AAC"),
        ("a.flac", "Flac Audio", true, "FLAC"),
        ("a.wav", "PCM Audio", true, "WAV"),
        ("a.wav", "PCM Audio in IEEE floating-point format", true, "WAV"),
        ("a.wav", "Unknown Audio (65534)", true, "WAV"), // 24-bit PCM (WAVE_FORMAT_EXTENSIBLE)
        ("a.wav", "Intel ADPCM Audio", false, "WAV"), // IMA ADPCM: 4 bits a sample
        ("a.wav", "Microsoft Adaptive PCM Audio", false, "WAV"), // MS ADPCM
        ("a.wav", "Microsoft ALAW Audio", false, "WAV"), // G.711 A-law: 8-bit companded
        ("a.wav", "Microsoft MULAW Audio", false, "WAV"), // G.711 mu-law
        ("a.wav", "ISO/MPEG Layer 3 Audio", false, "MP3"), // an MP3 stream in a WAV file
        ("a.aiff", "AIFF Audio", true, "AIFF"),
        ("a.aif", "AIFF Audio", true, "AIFF"),
        ("a.aifc", "AIFF Audio", true, "AIFF"),
        ("a.opus", "Opus Version 1 Audio", false, "OPUS"),
        ("a.ogg", "Vorbis Version 0 Audio", false, "OGG"),
        ("a.oga", "Vorbis Version 0 Audio", false, "OGG"),
        ("a.wma", "Microsoft WMA2 Audio", false, "WMA"),
        ("a.asf", "Microsoft WMA2 Audio", false, "WMA"),
        ("a.wv", "WavPack Version 1040 Audio", true, "WV"),
        ("a.wv", "WavPack Version 1040 Audio (hybrid, lossy)", false, "WV"), // marked by the scan
        // TagLib's wording for formats ffmpeg cannot write (TagLibSharp 2.3.0 strings).
        ("a.wma", "Microsoft Lossless WMA Audio", true, "WMA"),
        ("a.wma", "Microsoft Multichannel WMA Audio", false, "WMA"), // WMA Pro
        ("a.ape", "Monkey's Audio APE Version 3.990", true, "APE"),
        ("a.dsf", "DSF Audio", true, "DSD"),
        ("a.dff", "DSD", true, "DSD"), // DsdiffReader
        // The scan's own fallbacks when TagLib names no codec (MetadataService.DetermineCodec).
        ("a.mp3", "MPEG Audio Layer 3", false, "MP3"),
        ("a.flac", "FLAC", true, "FLAC"),
        ("a.ogg", "Vorbis", false, "OGG"),
        ("a.m4a", "AAC", false, "AAC"),
        ("a.alac", "Apple Lossless (ALAC)", true, "ALAC"),
        ("a.wav", "PCM (WAV)", true, "WAV"),
        ("a.aiff", "PCM (AIFF)", true, "AIFF"),
        ("a.opus", "Opus", false, "OPUS"),
        ("a.wma", "Windows Media Audio", false, "WMA"),
        ("a.ape", "Monkey's Audio", true, "APE"),
        ("a.wv", "WavPack", true, "WV"),
        // No codec stored at all: the extension decides.
        ("a.flac", "", true, "FLAC"),
        ("a.wav", "", true, "WAV"),
        ("a.mp3", "", false, "MP3"),
        ("a.m4a", "", false, "AAC"), // an .m4a is AAC unless its codec says ALAC
        ("a.wma", "", false, "WMA"),
        // Not a library format (MetadataService.SupportedExtensions has no .mpc): an unknown
        // codec on an unknown extension counts as lossy and gets its own row.
        ("a.mpc", "MusePack Version 8 Audio", false, "MPC"),
        ("a.xyz", "", false, "XYZ"),
    };

    public static TheoryData<string, string, bool, string> Formats
    {
        get
        {
            var data = new TheoryData<string, string, bool, string>();
            foreach (var (file, codec, lossless, row) in Table) data.Add(file, codec, lossless, row);
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Formats))]
    public void EveryFormat_IsOnTheRightSide_AndUnderItsRow(string file, string codec, bool lossless, string row)
    {
        var track = new Track { FilePath = "C:/m/" + file, Codec = codec };
        Assert.Equal(lossless, track.IsLossless);
        Assert.Equal(row, StatisticsViewModel.FormatLabel(track));
        // The Lossy songs list and the Quality split use the same test.
        Assert.Equal(!lossless, FormatSongsScope.Lossy.Contains(track));
    }

    /// <summary>Every extension the library takes in is covered by the table above.</summary>
    [Fact]
    public void TheTable_CoversEverySupportedExtension()
    {
        var covered = Table.Select(row => Path.GetExtension(row.File)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = MetadataService.SupportedExtensions.Where(e => !covered.Contains(e)).ToList();
        Assert.Empty(missing);
    }
    /// <summary>20 ms of a 440 Hz tone as WavPack (ffmpeg -c:a wavpack, 387 bytes): a lossless
    /// stream. Its first block header's flags sit at byte 24.</summary>
    internal const string TinyWavPack =
        "d3Zwax4BAAAQBAAAoAAAAAAAAACgAAAABRi8ANrRggsCAVdWAwEiJwQCHPcI9gUD8w76DkoMinYAAMGqCoWQvBZ96pyU/Z4Q/TFvN2hNrbPl3a5rL8RE4CniOYd6W0RJ4WXEqIKwTLanZMxK9PdNbIpyYIWgHPndJcTQHRl3Iy+oLotV3hNTjq/v410siZuRMLVzItiIdZyci5DhrPQ1dAex/yX/0zuxHumkWMFeJ4AQHlPjIY5wqEF7bv5PZ/ZaeoRt0hyUJLZ7IIPzMBmBmCKYFIrZ5i8leDHW4ep4BxwRTfqBw31E9zKgKtRKVVv/AcU/2iqVrW3ISewuAA7r0bqmweVKMQ997vcR/nYvVrQagSbUFR8h6uM4dGHLjw7WbeyF1PwAQVBFVEFHRVjQBwAAPQAAAAEAAAAAAACgAAAAAAAAAAANAAAAAAAAAGVuY29kZXIATGF2ZjYyLjEyLjEwMEFQRVRBR0VY0AcAAD0AAAABAAAAAAAAgAAAAAAAAAAA";

    /// <summary>
    /// WavPack's hybrid mode keeps a lossy .wv (and a .wvc correction file that VLC and ffmpeg
    /// do not read, so it plays lossy here too). TagLib names both kinds "WavPack Version N
    /// Audio", so a hybrid file counted as lossless and stayed out of the Lossy songs list. The
    /// scan reads the block header's hybrid flag (0x8) now.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WavPack_HybridFile_IsLossy_ALosslessOneIsNot(bool hybrid)
    {
        var bytes = Convert.FromBase64String(TinyWavPack);
        if (hybrid) bytes[24] |= 0x8;
        var dir = Path.Combine(Path.GetTempPath(), "noctis-wv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, hybrid ? "hybrid.wv" : "lossless.wv");
            File.WriteAllBytes(path, bytes);
            var track = new MetadataService().ReadTrackMetadata(path);
            Assert.NotNull(track);
            Assert.StartsWith("WavPack", track!.Codec);
            Assert.Equal(!hybrid, track.IsLossless);
            Assert.Equal("WV", StatisticsViewModel.FormatLabel(track));
            Assert.Equal(hybrid, FormatSongsScope.Lossy.Contains(track));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }
}
