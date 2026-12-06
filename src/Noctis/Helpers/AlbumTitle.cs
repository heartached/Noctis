using System.Text.RegularExpressions;

namespace Noctis.Helpers;

/// <summary>
/// Shared album-title normalization used for grouping different editions/issues of the
/// same release (e.g. "(Deluxe Edition)", "(Reissue)", "[Remastered]", " - Single").
/// This is the single source of truth used by both <see cref="ViewModels.AlbumDetailViewModel"/>'s
/// "Other Versions" section and the optional album-grid edition collapsing.
/// </summary>
public static class AlbumTitle
{
    private static readonly Regex s_featRegex =
        new(@"\s*[\(\[]\s*(feat\.?|ft\.?|featuring)\s+[^\)\]]+[\)\]]\s*",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Only strips a trailing bracketed segment that actually reads as an EDITION marker.
    //
    // It used to strip ANY trailing parenthetical, so "Greatest Hits (Volume 1)" and
    // "Greatest Hits (Volume 2)" normalized to the same base and — with Collapse Album
    // Editions on — merged into one tile, making one of them vanish from the Albums grid
    // entirely (reachable only via the other album's "Other Versions" section, which the
    // user has no reason to open). Same for "(Disc 1)", "(Part 2)", "(Live at Wembley)".
    private const string EditionMarkers =
        @"deluxe|remaster(ed)?|reissue|anniversar(y|ies)|expanded|explicit|clean|" +
        @"edition|version|ver|single|ep|bonus|special|collector'?s|limited|" +
        @"mono|stereo|remix(ed)?|instrumental|acoustic|demo|" +
        // GitHub #288: a cappella in any spelling, "Inst." / "Off Vocal", and the Japanese words
        // for the markers above ("(アカペラver.)", "(日本語バージョン)", "(インストゥルメンタル)").
        @"a[\s\-]?cc?app?ella|inst|off[\s\-]?vocal|" +
        @"アカペラ|ア・カペラ|インスト|リミックス|アコースティック|弾き語り|バージョン|ヴァージョン";

    // A marker is a whole word, except that Japanese glues words together ("アカペラver."), so
    // only an ASCII letter or digit next to it makes it part of a longer word.
    private const string Marker = $@"(?<![A-Za-z0-9])(?:{EditionMarkers})(?![A-Za-z0-9])";

    // Full-width brackets count too: "Album（Deluxe Edition）" (GitHub #263).
    private static readonly Regex s_trailingParensRegex =
        new($@"\s*[\(\[（［【][^\)\]）］】]*{Marker}[^\)\]）］】]*[\)\]）］】]\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // An edition wrapped in dashes or wave dashes, as Japanese releases write it:
    // "Album -Japanese Ver.-", "Album ～Deluxe Edition～" (GitHub #263). A dash needs a
    // space before it so a hyphenated word is never read as one.
    private static readonly Regex s_trailingWrappedRegex =
        new($@"(?:\s+(?<d>[-–—])|\s*(?<d>[~～〜]))[^-–—~～〜]*{Marker}[^-–—~～〜]*\k<d>\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex s_trailingDashSuffixRegex =
        new(@"\s*-\s*(single|ep)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Trailing decimal version marker, e.g. "Album 2.0" / "Album 3.5". Narrowly scoped to
    // digit.digit so non-version numbers ("Blink 182", "1989", "Channel 1") are untouched.
    private static readonly Regex s_trailingVersionRegex =
        new(@"\s+\d+\.\d+\s*$", RegexOptions.Compiled);

    /// <summary>
    /// Normalizes an album title for edition grouping by stripping any trailing
    /// parenthetical/bracketed segment (e.g. "(Deluxe Edition)", "(3am Edition)",
    /// "[Remastered]") plus " - Single" / " - EP" suffixes and any embedded
    /// "(feat. ...)" group. Mirrors Apple Music's "Other Versions" grouping behavior.
    /// </summary>
    public static string NormalizeForEdition(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var s = title.Trim();
        s = s_featRegex.Replace(s, " ").Trim();
        // Iteratively strip trailing markers so stacked suffixes like
        // "Album (Deluxe Edition) [Remastered]" collapse to "Album".
        for (int i = 0; i < 6; i++)
        {
            var prev = s;
            s = s_trailingParensRegex.Replace(s, string.Empty).Trim();
            s = s_trailingWrappedRegex.Replace(s, string.Empty).Trim();
            s = s_trailingDashSuffixRegex.Replace(s, string.Empty).Trim();
            s = s_trailingVersionRegex.Replace(s, string.Empty).Trim();
            s = s.TrimEnd('-', '–', '—').Trim();
            if (s == prev) break;
        }
        return s;
    }

    /// <summary>
    /// True when the title is already a plain/base edition — i.e. it equals its own
    /// normalized base (case-insensitive), carrying no edition suffix.
    /// </summary>
    public static bool IsBaseEdition(string? title)
    {
        var trimmed = (title ?? string.Empty).Trim();
        return string.Equals(trimmed, NormalizeForEdition(title), StringComparison.OrdinalIgnoreCase);
    }
}
