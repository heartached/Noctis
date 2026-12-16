namespace Noctis.Models;

/// <summary>
/// Settings › Artwork › Artist Logos (Discord 12-15, Halil and Duckyvictus): where the artist
/// page's lettering of the name, and the wide header image Apple Music has none of, come from.
/// The persisted values of <see cref="AppSettings.ArtistLogoSource"/> (the main source) and
/// <see cref="AppSettings.ArtistLogoFallback"/> (asked only when the main one has nothing).
/// Apple Music stays the main source and there is no fallback unless the user picks one, so
/// nothing changes by itself.
/// </summary>
public static class ArtistArtSources
{
    /// <summary>Apple Music's own lettering (artistLogo on the artist's page).</summary>
    public const string Apple = "apple";
    /// <summary>fanart.tv (hdmusiclogo / musiclogo, artistbackground), by MusicBrainz id; needs a key.</summary>
    public const string Fanart = "fanart";
    /// <summary>TheAudioDB (strArtistLogo, strArtistFanart), by MusicBrainz id; needs a key.</summary>
    public const string TheAudioDb = "theaudiodb";
    /// <summary>No source: the main one shows the name; as the fallback, nothing more is asked.</summary>
    public const string None = "none";

    public const string DefaultMain = Apple;
    public const string DefaultFallback = None;

    public static IReadOnlyList<string> All { get; } = new[] { Apple, Fanart, TheAudioDb, None };

    private static string? Known(string? value)
    {
        var v = value?.Trim();
        return All.FirstOrDefault(s => string.Equals(s, v, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>A known main source, else Apple Music (a hand-edited or missing setting).</summary>
    public static string NormalizeMain(string? value) => Known(value) ?? DefaultMain;

    /// <summary>A known fallback, else none.</summary>
    public static string NormalizeFallback(string? value) => Known(value) ?? DefaultFallback;

    /// <summary>The sources asked, in order: the main one, then the fallback when it is another
    /// one; "none" left out.</summary>
    public static IReadOnlyList<string> Order(string? main, string? fallback)
    {
        var list = new List<string>(2);
        var m = NormalizeMain(main);
        var f = NormalizeFallback(fallback);
        if (m != None) list.Add(m);
        if (f != None && f != m) list.Add(f);
        return list;
    }
}

/// <summary>Settings › Artwork › Artist Picture: the persisted values of
/// <see cref="AppSettings.ArtistPictureStyle"/>.</summary>
public static class ArtistPictureStyles
{
    /// <summary>The round picture in the header (Apple Music's page of an artist without a wide image).</summary>
    public const string Circle = "circle";
    /// <summary>The picture across the whole header, when it has no wide image and the picture is
    /// big enough not to blur.</summary>
    public const string FullWidth = "full";
    public const string Default = Circle;

    public static IReadOnlyList<string> All { get; } = new[] { Circle, FullWidth };

    public static string Normalize(string? value) =>
        string.Equals(value?.Trim(), FullWidth, StringComparison.OrdinalIgnoreCase) ? FullWidth : Circle;
}
