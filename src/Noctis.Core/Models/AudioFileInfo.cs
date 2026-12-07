namespace Noctis.Models;

/// <summary>
/// Read-only technical information about an audio file on disk.
/// </summary>
public class AudioFileInfo
{
    public string FileName { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public string FileFormat { get; set; } = string.Empty;
    public string Codec { get; set; } = string.Empty;
    public bool IsLossless { get; set; }
    public int Bitrate { get; set; }
    public int SampleRate { get; set; }
    public int BitsPerSample { get; set; }
    public int Channels { get; set; }
    public string ChannelDescription { get; set; } = string.Empty;
    public long FileSize { get; set; }
    public TimeSpan Duration { get; set; }
    public DateTime DateAdded { get; set; }
    public DateTime DateModified { get; set; }
    /// <summary>The file's genres as <see cref="Track.Genre"/> holds them; null when not read.</summary>
    public string? Genre { get; set; }
    /// <summary>The kinds of tag the file holds, as tag editors name them ("ID3v2.4, ID3v1",
    /// "Vorbis Comments"); empty when it holds none.</summary>
    public string TagFormat { get; set; } = string.Empty;

    public string FileSizeFormatted
    {
        get
        {
            if (FileSize >= 1_073_741_824)
                return $"{FileSize / 1_073_741_824.0:F1} GB";
            if (FileSize >= 1_048_576)
                return $"{FileSize / 1_048_576.0:F1} MB";
            if (FileSize >= 1024)
                return $"{FileSize / 1024.0:F1} KB";
            return $"{FileSize} bytes";
        }
    }

    public string BitrateFormatted => Bitrate > 0 ? $"{Bitrate} kbps" : "N/A";
    public string SampleRateFormatted =>
        (Track.IsDsdFile(FilePath, Codec) ? Track.FormatDsdRate(SampleRate) : null)
        ?? (SampleRate > 0 ? $"{SampleRate / 1000.0:#.###} kHz" : "N/A");
    /// <summary>"24-bit", as the quality tooltip writes it ("24-bit/44.1 kHz FLAC"); empty when
    /// the file has none (lossy codecs) or DSD, whose rate label already says it.</summary>
    public string BitsPerSampleFormatted =>
        BitsPerSample > 0 && !Track.IsDsdFile(FilePath, Codec) ? $"{BitsPerSample}-bit" : string.Empty;

    /// <summary>The codec by the name the Format line and the quality badge use ("FLAC", "AAC").</summary>
    public string CodecName => NameCodec(Codec, FilePath);

    /// <summary>
    /// The codec's common name from the tag library's description (owner 12-05: the File tab
    /// said "Flac Audio" beside "FLAC"). TagLib's words for ffmpeg-made files: "Flac Audio",
    /// "MPEG-4 Audio (alac)" / "(mp4a)", "MPEG Version 1 Audio, Layer 3", "Opus Version 1
    /// Audio", "Vorbis Version 0 Audio", "Unknown Audio (65534)" (24-bit WAV), "PCM Audio in
    /// IEEE floating-point format", "AIFF Audio", "Microsoft WMA2 Audio", "WavPack Version 1040
    /// Audio". Text it can't place is kept as it is.
    /// </summary>
    public static string NameCodec(string? codec, string? filePath)
    {
        var text = (codec ?? string.Empty).Trim();
        var c = text.ToLowerInvariant();
        var ext = Path.GetExtension(filePath ?? string.Empty).ToLowerInvariant();
        if (c.Contains("flac")) return "FLAC";
        if (c.Contains("alac") || c.Contains("apple lossless")) return "ALAC";
        if (c.Contains("wavpack")) return "WavPack";
        if (c.Contains("monkey")) return "Monkey's Audio";
        if (c.Contains("opus")) return "Opus";
        if (c.Contains("vorbis")) return "Vorbis";
        if (c.Contains("layer 3") || c == "mp3") return "MP3";
        if (c.Contains("layer 2")) return "MP2";
        if (c.Contains("mp4a") || c.Contains("aac")) return "AAC";
        if (c.Contains("wma") || c.Contains("windows media")) return c.Contains("lossless") ? "WMA Lossless" : "WMA";
        if (Track.IsDsdFile(filePath, codec)) return "DSD";
        if (c.Contains("pcm") || c.Contains("aiff")) return "PCM";
        // The library names no codec (or an unknown format code): the container says it.
        if (text.Length > 0 && !c.StartsWith("unknown", StringComparison.Ordinal)) return text;
        return ext switch
        {
            ".flac" => "FLAC",
            ".mp3" => "MP3",
            ".m4a" or ".m4b" or ".mp4" or ".aac" => "AAC",
            ".alac" => "ALAC",
            ".opus" => "Opus",
            ".ogg" or ".oga" => "Vorbis",
            ".wav" or ".aiff" or ".aif" or ".aifc" => "PCM",
            ".wv" => "WavPack",
            ".ape" => "Monkey's Audio",
            ".wma" or ".asf" => "WMA",
            _ => text,
        };
    }

    public string DurationFormatted =>
        Duration.TotalHours >= 1
            ? Duration.ToString(@"h\:mm\:ss")
            : Duration.ToString(@"m\:ss");
}
