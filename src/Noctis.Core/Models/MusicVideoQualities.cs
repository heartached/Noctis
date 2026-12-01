namespace Noctis.Models;

/// <summary>
/// Settings › Lyrics › Music videos › Video quality (Discord 12-01, Halil: "sometimes it loads
/// at 360p"): the persisted values of <see cref="AppSettings.MusicVideoQuality"/>. Each is the
/// tallest YouTube stream asked for and the long side a music video is decoded at (behind the
/// lyrics and full size; never wider than the screen). YouTube has H.264 up to 1080p only; above
/// that the stream is VP9 or AV1, which costs more to decode in software.
/// </summary>
public static class MusicVideoQualities
{
    public const string P720 = "720p";
    public const string P1080 = "1080p";
    public const string P1440 = "1440p";
    public const string P2160 = "2160p";
    /// <summary>What the app streamed before the setting existed (1080p), decoded at full size.</summary>
    public const string Default = P1080;

    public static IReadOnlyList<string> All { get; } = new[] { P720, P1080, P1440, P2160 };

    /// <summary>A known value, else the default (a hand-edited or missing setting).</summary>
    public static string Normalize(string? value)
    {
        var v = value?.Trim();
        foreach (var q in All)
            if (string.Equals(v, q, StringComparison.OrdinalIgnoreCase)) return q;
        return Default;
    }

    /// <summary>The tallest stream yt-dlp is asked for.</summary>
    public static int MaxHeight(string? value) => Normalize(value) switch
    {
        P720 => 720,
        P1440 => 1440,
        P2160 => 2160,
        _ => 1080,
    };

    /// <summary>The long side the video is decoded at (a 16:9 frame of that height).</summary>
    public static int DecodeSide(string? value) => MaxHeight(value) * 16 / 9;

    /// <summary>Decoder threads: with frame threading every thread holds pictures of its own,
    /// so the count is capped as for the artist page's video (ArtistVideoPerfProbeTests).</summary>
    public static int DecoderThreads(string? value) => MaxHeight(value) > 1080 ? 3 : 2;
}
