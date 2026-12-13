using Avalonia.Media;

namespace Noctis.Controls;

/// <summary>
/// Which way a single line of text reads, by its first strong character (Unicode's rule for a
/// paragraph, UAX #9 P2/P3): "¿Cuál Es Tu Plan?" and "(Remix) …" read left to right from their
/// first letter, an Arabic title right to left. Laid out in a right-to-left screen without this,
/// a Latin title's leading neutrals ("¿", "(", "#", "...") resolved right to left and moved to
/// its other end. Null when the text has no strong character ("3:42", "♪", "").
/// </summary>
public static class TextDirection
{
    public static FlowDirection? FirstStrong(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        foreach (var c in text)
        {
            if (!char.IsLetter(c)) continue;   // digits, punctuation, symbols, marks: weak or neutral
            return IsRightToLeftLetter(c) ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        }
        return null;
    }

    /// <summary>
    /// Which lyric lines read right to left, when no lyrics effect decides it (the rule Lyric
    /// Motion's Script.Directions uses): a song is right to left when most of its letters are, and
    /// then every line with a right-to-left letter is (a Persian line keeps an English word or
    /// two); in any other song only a line that is mostly right to left. Digits and punctuation
    /// count for neither side.
    /// </summary>
    public static void LineDirections(IReadOnlyList<string> lines, Span<bool> rightToLeft)
    {
        var n = Math.Min(lines.Count, rightToLeft.Length);
        var rtl = new int[n];
        var ltr = new int[n];
        int songRtl = 0, songLtr = 0;
        for (var i = 0; i < n; i++)
        {
            foreach (var c in lines[i] ?? "")
            {
                if (!char.IsLetter(c)) continue;
                if (IsRightToLeftLetter(c)) rtl[i]++;
                else ltr[i]++;
            }
            songRtl += rtl[i];
            songLtr += ltr[i];
        }
        var song = songRtl > songLtr;
        for (var i = 0; i < n; i++) rightToLeft[i] = rtl[i] > 0 && (song || rtl[i] > ltr[i]);
    }

    /// <summary>In a right-to-left script's blocks (Hebrew, Arabic, Syriac, Thaana, N'Ko and their
    /// presentation forms); callers ask it of letters only.</summary>
    public static bool IsRightToLeftLetter(char c) => Noctis.Helpers.RightToLeftScript.IsLetter(c);

    private const char Isolate = '\u2067';      // RIGHT-TO-LEFT ISOLATE
    private const char IsolateEnd = '\u2069';   // POP DIRECTIONAL ISOLATE

    /// <summary>
    /// <paramref name="text"/> for a left-to-right paragraph with each right-to-left stretch that
    /// holds a joiner (ZWNJ, ZWJ: "می‌خواهم", "خانه‌ها") set inside a right-to-left isolate; the
    /// same string when there is none. Avalonia's bidi gives a joiner between two right-to-left
    /// letters the left-to-right paragraph's level instead of its neighbours' (measured, real Skia,
    /// 12-13), so the word was cut into two runs placed left to right: its halves swapped
    /// ("خواهم‌می"). Inside the isolate the joiner takes the isolate's level and the stretch reads
    /// as one; the isolate's marks are invisible and take no width. A stretch runs from a
    /// right-to-left letter to the last one before a left-to-right letter (spaces, digits and
    /// punctuation between them included, as the bidi rules would place them), with the marks on
    /// its last letter; it never spans a line break or another direction mark. Already isolated
    /// stretches are left as they are, so applying it twice changes nothing.
    /// </summary>
    public static string? IsolateJoinedRightToLeft(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.AsSpan().IndexOfAny('\u200C', '\u200D') < 0) return text;
        System.Text.StringBuilder? sb = null;
        var copied = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (!(char.IsLetter(text[i]) && IsRightToLeftLetter(text[i])))
            {
                i++;
                continue;
            }
            int start = i, end = i + 1, j = i + 1;
            for (; j < text.Length; j++)
            {
                var c = text[j];
                if (char.IsLetter(c))
                {
                    if (!IsRightToLeftLetter(c)) break;
                    end = j + 1;
                }
                else if (c is '\n' or '\r' or '\u2028' or '\u2029' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
                    break;
            }
            while (end < text.Length && IsMark(text[end])) end++;
            var joined = text.AsSpan(start, end - start).IndexOfAny('\u200C', '\u200D') >= 0;
            var wrapped = start > 0 && text[start - 1] == Isolate && end < text.Length && text[end] == IsolateEnd;
            if (joined && !wrapped)
            {
                sb ??= new System.Text.StringBuilder(text.Length + 8);
                sb.Append(text, copied, start - copied).Append(Isolate).Append(text, start, end - start).Append(IsolateEnd);
                copied = end;
            }
            i = Math.Max(end, j);
        }
        if (sb == null) return text;
        return sb.Append(text, copied, text.Length - copied).ToString();
    }

    private static bool IsMark(char c) => char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark
        or System.Globalization.UnicodeCategory.SpacingCombiningMark or System.Globalization.UnicodeCategory.EnclosingMark;
}
