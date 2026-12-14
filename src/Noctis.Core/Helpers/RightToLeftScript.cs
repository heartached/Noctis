namespace Noctis.Helpers;

/// <summary>
/// The right-to-left scripts' letters (Hebrew, Arabic, Syriac, Thaana, N'Ko and their
/// presentation forms), for models that decide a text's direction without Avalonia. The UI's
/// TextDirection asks the same question.
/// </summary>
public static class RightToLeftScript
{
    /// <summary>In a right-to-left script's blocks; callers ask it of letters only.</summary>
    public static bool IsLetter(char c) =>
        c is >= '\u0590' and <= '\u08FF'
        or >= '\uFB1D' and <= '\uFDFF'
        or >= '\uFE70' and <= '\uFEFF';

    /// <summary>Whether a text's first letter (UAX #9 P2) is right to left; false when it has
    /// no letter at all.</summary>
    public static bool StartsRightToLeft(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        foreach (var c in text)
            if (char.IsLetter(c)) return IsLetter(c);
        return false;
    }

    /// <summary>ZERO WIDTH NON-JOINER (Persian "می‌خواهم") or ZERO WIDTH JOINER.</summary>
    public static bool IsJoiner(char c) => c is '\u200C' or '\u200D';

    private const char Isolate = '\u2067';      // RIGHT-TO-LEFT ISOLATE
    private const char IsolateEnd = '\u2069';   // POP DIRECTIONAL ISOLATE

    /// <summary>
    /// <paramref name="text"/> cut into stretches that read one way, in the text's order: each
    /// right-to-left stretch runs from a right-to-left letter to the last one before a
    /// left-to-right letter (spaces, digits, punctuation and joiners between them included, as
    /// the bidi rules would place them), with the marks on its last letter; it never spans a line
    /// break or a direction mark. Everything between them is a left-to-right stretch. A joiner
    /// between two right-to-left letters is always inside one stretch, so the word it joins reads
    /// as one: the rule <see cref="IsolateJoined"/> applies to Avalonia text (desktop and phone)
    /// and the share card's text drawing reads directly.
    /// </summary>
    public static List<(int Start, int Length, bool RightToLeft)> Stretches(string text)
    {
        var stretches = new List<(int Start, int Length, bool RightToLeft)>();
        var plain = 0;
        var i = 0;
        while (i < text.Length)
        {
            if (!(char.IsLetter(text[i]) && IsLetter(text[i])))
            {
                i++;
                continue;
            }
            var end = StretchEnd(text, i, out var stop);
            if (i > plain) stretches.Add((plain, i - plain, false));
            stretches.Add((i, end - i, true));
            plain = end;
            i = Math.Max(end, stop);
        }
        if (plain < text.Length) stretches.Add((plain, text.Length - plain, false));
        return stretches;
    }

    /// <summary>The end (exclusive) of the right-to-left stretch starting at <paramref name="start"/>
    /// (a right-to-left letter), and where the scan stopped.</summary>
    private static int StretchEnd(string text, int start, out int stop)
    {
        int end = start + 1, j = start + 1;
        for (; j < text.Length; j++)
        {
            var c = text[j];
            if (char.IsLetter(c))
            {
                if (!IsLetter(c)) break;
                end = j + 1;
            }
            else if (c is '\n' or '\r' or '\u2028' or '\u2029' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
                break;
        }
        while (end < text.Length && IsMark(text[end])) end++;
        stop = j;
        return end;
    }

    /// <summary>
    /// <paramref name="text"/> for a left-to-right paragraph with each right-to-left stretch
    /// (<see cref="Stretches"/>) that holds a joiner (ZWNJ, ZWJ: "می‌خواهم", "خانه‌ها") set inside a
    /// right-to-left isolate; the same string when there is none. Avalonia's bidi gives a joiner
    /// between two right-to-left letters the left-to-right paragraph's level instead of its
    /// neighbours' (measured, real Skia, 12-13), so the word was cut into two runs placed left to
    /// right: its halves swapped ("خواهم‌می"). Inside the isolate the joiner takes the isolate's
    /// level and the stretch reads as one; the isolate's marks are invisible and take no width.
    /// Already isolated stretches are left as they are, so applying it twice changes nothing.
    /// </summary>
    public static string? IsolateJoined(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.AsSpan().IndexOfAny('\u200C', '\u200D') < 0) return text;
        System.Text.StringBuilder? sb = null;
        var copied = 0;
        foreach (var (start, length, rightToLeft) in Stretches(text))
        {
            if (!rightToLeft) continue;
            var end = start + length;
            var joined = text.AsSpan(start, length).IndexOfAny('\u200C', '\u200D') >= 0;
            var wrapped = start > 0 && text[start - 1] == Isolate && end < text.Length && text[end] == IsolateEnd;
            if (!joined || wrapped) continue;
            sb ??= new System.Text.StringBuilder(text.Length + 8);
            sb.Append(text, copied, start - copied).Append(Isolate).Append(text, start, length).Append(IsolateEnd);
            copied = end;
        }
        if (sb == null) return text;
        return sb.Append(text, copied, text.Length - copied).ToString();
    }

    private static bool IsMark(char c) => char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark
        or System.Globalization.UnicodeCategory.SpacingCombiningMark or System.Globalization.UnicodeCategory.EnclosingMark;
}
