namespace Noctis.Models;

/// <summary>
/// Settings › Artwork › Artist Video Quality: the persisted values of
/// <see cref="AppSettings.ArtistVideoQuality"/>. Every artist video Apple served on 11-30
/// (9 of 9 probed) has the same ladder: H.264 up to 1920x1080 and H.265 up to 3840x2160.
/// <list type="bullet">
/// <item><see cref="Standard"/>: the lightest stream that fills the hero's 960 px decode
/// (1024x576 H.264 on that ladder), what the app saved before the setting existed.</item>
/// <item><see cref="P1080"/>: the 1920x1080 H.264 stream, decoded at full size.</item>
/// <item><see cref="P2160"/>: the 3840x2160 H.265 stream; an artist without one gets 1080p.</item>
/// </list>
/// </summary>
public static class ArtistVideoQualities
{
    public const string Standard = "standard";
    public const string P1080 = "1080p";
    public const string P2160 = "2160p";
    public const string Default = Standard;

    public static IReadOnlyList<string> All { get; } = new[] { Standard, P1080, P2160 };

    /// <summary>A known value, else the default (a hand-edited or missing setting).</summary>
    public static string Normalize(string? value)
    {
        var v = value?.Trim();
        if (string.Equals(v, P1080, StringComparison.OrdinalIgnoreCase)) return P1080;
        if (string.Equals(v, P2160, StringComparison.OrdinalIgnoreCase)) return P2160;
        return Standard;
    }

    /// <summary>The long side of the frame the quality asks for (0 for <see cref="Standard"/>,
    /// which asks for the hero's decode size instead).</summary>
    public static int WantedLongSide(string? value) => Normalize(value) switch
    {
        P2160 => 3840,
        P1080 => 1920,
        _ => 0,
    };
}
