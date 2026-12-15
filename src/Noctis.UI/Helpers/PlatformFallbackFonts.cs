using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Avalonia.Media;
using Avalonia.Media.Fonts;

namespace Noctis.Helpers;

/// <summary>
/// The phone's fonts for the scripts Inter lacks (CJK, Hangul, Thai, Hebrew, the Indic scripts,
/// emoji, ...), found by character and kept for every weight.
///
/// Why: Avalonia's own fallback asks the platform which face draws a character, then loads that
/// face again BY NAME at the weight the text asked for. Android's fallback families (Noto CJK,
/// emoji, ...) have no name Skia can look up, so the second step works only from Avalonia's cache,
/// and the cache holds the face under the weight Skia reported for it. When that weight differs
/// from the face's own (its OS/2 weight), a request at the face's own weight finds neither a cache
/// entry nor a name, gets "not found" cached for good, and the text draws in Inter's .notdef:
/// the four striped boxes in place of 間宮貴子 on the player's regular-weight artist line, while
/// the Bold title (an alias Avalonia does cache) drew fine. Here each script's face is found by a
/// sample character and returned for any weight asked, so the name is never needed.
/// </summary>
public sealed class PlatformFallbackFonts : FontCollectionBase
{
    public static readonly Uri CollectionKey = new("fonts:NoctisFallback", UriKind.Absolute);

    /// <summary>Each script: its family name here, the characters it draws and a character that
    /// picks its face. Arabic is not here: ScriptFonts draws it in the bundled Vazirmatn.</summary>
    internal static readonly (string Name, string Range, int Sample)[] Scripts =
    {
        ("CJK", "U+2E80-2FDF, U+3000-30FF, U+3100-312F, U+31A0-31FF, U+3200-4DBF, U+4E00-9FFF, U+F900-FAFF, U+FE30-FE4F, U+FF00-FFEF, U+20000-2FA1F", 0x4E00),
        ("Hangul", "U+1100-11FF, U+3130-318F, U+A960-A97F, U+AC00-D7FF", 0xAC00),
        ("Thai", "U+0E00-0E7F", 0x0E01),
        ("Lao", "U+0E80-0EFF", 0x0E81),
        ("Khmer", "U+1780-17FF", 0x1780),
        ("Myanmar", "U+1000-109F", 0x1000),
        ("Hebrew", "U+0590-05FF", 0x05D0),
        ("Devanagari", "U+0900-097F", 0x0915),
        ("Bengali", "U+0980-09FF", 0x0995),
        ("Gurmukhi", "U+0A00-0A7F", 0x0A15),
        ("Gujarati", "U+0A80-0AFF", 0x0A95),
        ("Tamil", "U+0B80-0BFF", 0x0B95),
        ("Telugu", "U+0C00-0C7F", 0x0C15),
        ("Kannada", "U+0C80-0CFF", 0x0C95),
        ("Malayalam", "U+0D00-0D7F", 0x0D15),
        ("Sinhala", "U+0D80-0DFF", 0x0D9A),
        ("Armenian", "U+0530-058F", 0x0531),
        ("Georgian", "U+10A0-10FF", 0x10D0),
        ("Ethiopic", "U+1200-137F", 0x1200),
        ("Emoji", "U+2600-27BF, U+1F000-1FAFF", 0x1F600),
    };

    private readonly Func<FontManager> _fontManager;
    private readonly ConcurrentDictionary<(string, FontStyle, FontWeight, FontStretch), GlyphTypeface?> _faces = new();

    public PlatformFallbackFonts() : this(() => FontManager.Current) { }

    /// <param name="fontManager">The font manager whose system fonts are asked (a test's own).</param>
    public PlatformFallbackFonts(Func<FontManager> fontManager) => _fontManager = fontManager;

    public override Uri Key => CollectionKey;

    /// <summary>One <see cref="FontFallback"/> per script, for <see cref="FontManagerOptions.FontFallbacks"/>.</summary>
    public static IEnumerable<FontFallback> Fallbacks()
    {
        foreach (var (name, range, _) in Scripts)
            yield return new FontFallback
            {
                FontFamily = new FontFamily(CollectionKey.AbsoluteUri + "#" + name),
                UnicodeRange = UnicodeRange.Parse(range),
            };
    }

    public override bool TryGetGlyphTypeface(string familyName, FontStyle style, FontWeight weight, FontStretch stretch,
        [NotNullWhen(true)] out GlyphTypeface? glyphTypeface)
    {
        glyphTypeface = _faces.GetOrAdd((familyName, style, weight, stretch), k => Resolve(k.Item1, k.Item2, k.Item3, k.Item4));
        return glyphTypeface != null;
    }

    private GlyphTypeface? Resolve(string familyName, FontStyle style, FontWeight weight, FontStretch stretch)
    {
        var sample = -1;
        foreach (var script in Scripts)
            if (string.Equals(script.Name, familyName, StringComparison.OrdinalIgnoreCase)) sample = script.Sample;
        if (sample < 0) return null;

        var system = _fontManager().SystemFonts;
        // The weight asked first, then the regular and bold faces: a script with one face (most
        // of Android's fallbacks) draws at any weight rather than not at all.
        foreach (var w in new[] { weight, FontWeight.Normal, FontWeight.Bold })
        {
            if (!system.TryMatchCharacter(sample, style, w, stretch, null, CultureInfo.CurrentUICulture, out var match))
                continue;
            var name = match.FontFamily.Name;
            // By name where the platform can; else the face the match itself left in the cache.
            if ((system.TryGetGlyphTypeface(name, style, w, stretch, out var face)
                 || system.TryGetNearestMatch(name, style, w, stretch, out face))
                && face.CharacterToGlyphMap.TryGetGlyph(sample, out _))
                return face;
        }
        return null;
    }
}
