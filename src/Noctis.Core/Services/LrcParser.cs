using System.Text.RegularExpressions;
using Noctis.Helpers;
using Noctis.Models;

namespace Noctis.Services;

/// <summary>
/// Line-synced and enhanced (word-tag, "A2") LRC → <see cref="LyricLine"/>. Moved verbatim
/// from the desktop LyricsViewModel so the phone parses sidecars and embedded LRC with the
/// same rules: global [offset:], metadata tags skipped, "[bg: …]" background lines,
/// multi-timestamp lines, duet voice markers, background fold and a line cap.
/// </summary>
public static partial class LrcParser
{
    /// <summary>
    /// Hard upper bound on lines parsed from one file, against an oversized or hostile sidecar
    /// (one line carrying thousands of stacked [mm:ss.xx] tags emits a LyricLine per tag). It
    /// bounds memory, not the view: a 12-hour audiobook transcript is ~20,000 lines and must
    /// load whole, or the page stops at its last line and an edit or a save built from the
    /// parsed lines writes the file back short (Discord, Luwi 11-12: an 8.5 h book cut off at
    /// line 3000, 4 hours in).
    /// </summary>
    public const int MaxLines = 100_000;

    /// <summary>
    /// The most lines a lyrics list puts on screen at once. The lists are not virtualized —
    /// every line is realized, and a word-timed line is ~7 controls per word plus a BlurEffect —
    /// so the desktop shows a window of this many lines around the playback position when a
    /// transcript is longer, and the phone, which shows every parsed line, parses at most this
    /// many (<see cref="LyricsLoader"/>).
    /// </summary>
    public const int ListMaxLines = 3000;

    private const string BgLinePrefix = "[bg:";

    /// <summary>True when <paramref name="text"/> carries at least one [mm:ss.xx] stamp.</summary>
    public static bool ContainsTimestamp(string? text) =>
        !string.IsNullOrEmpty(text) && LrcTimestampRegex().IsMatch(text);

    /// <summary>
    /// If the first synced lyric starts after 2 seconds, inserts a "…" placeholder
    /// at timestamp zero. This matches Apple Music's "waiting for lyrics" behavior
    /// during intros — the placeholder becomes the active line until the first
    /// real lyric is reached.
    /// </summary>
    public static void InsertIntroPlaceholderIfNeeded(List<LyricLine> lines)
    {
        var firstSynced = lines.FirstOrDefault(l => l.IsSynced);
        if (firstSynced?.Timestamp != null && firstSynced.Timestamp.Value.TotalSeconds > 2)
        {
            lines.Insert(0, new LyricLine
            {
                Timestamp = TimeSpan.Zero,
                Text = "...",
                IsIntroPlaceholder = true
            });
        }
    }

    /// <summary>
    /// Shortest instrumental gap (from the sung end of everything before it to the next
    /// line's start) that gets a dots row. Long enough that a breath between phrases never
    /// does (slow songs measured 4-5 s start-to-start with ~1 s of silence), short enough
    /// for a real instrumental break. The same for a gap an empty timed line opens.
    /// </summary>
    public static readonly TimeSpan InterludeMinGap = TimeSpan.FromSeconds(6);

    /// <summary>The dots appear this long after the last line's sung end, so that line's
    /// final word finishes its sweep before the dots take the focus (a line without words
    /// activates <c>80 ms + half the line glide</c> early, see LyricsTimeline).</summary>
    public static readonly TimeSpan InterludeDelay = TimeSpan.FromMilliseconds(350);

    /// <summary>
    /// A plain LRC line whose end nothing gives counts as sung this long after its start.
    /// Measured on 77 LRCLIB records whose empty timed lines mark where singing stopped
    /// (549 line-then-empty-line pairs, 12-06): the empty line came a median 5.0 s after the
    /// line's start, 10.2 s at the 90th percentile; those marks are often placed late, so the
    /// real singing is shorter still. Generous on purpose: dots over a line still being sung
    /// are worse than no dots.
    /// </summary>
    public static readonly TimeSpan EstimatedSungLength = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A plain LRC line with no known end and no empty line after it gets break dots only when
    /// the next line starts at least this long after it: at least
    /// <c>EstimatedSungLength</c> of singing, then at least 10 s of dots.
    /// </summary>
    public static readonly TimeSpan EstimatedInterludeMinGap = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Inserts a "..." placeholder (<see cref="LyricLine.IsInterlude"/>) into every
    /// instrumental break between two synced lines, as Apple Music and Joy Tunes show dots
    /// through one (GitHub #284). Where the break starts, by what the lyrics know:
    /// <list type="number">
    /// <item>the sung end of the lines so far (word-timed, ELRC end tags, TTML): a gap of at
    /// least <see cref="InterludeMinGap"/> to the next line, dots <see cref="InterludeDelay"/>
    /// after that end;</item>
    /// <item>else an empty timed line before the next line (<see cref="LyricLine.BlankLineBefore"/>):
    /// at least <see cref="InterludeMinGap"/> from it to the next line, dots from it;</item>
    /// <item>else (plain LRC, only starts known) a start-to-start distance of at least
    /// <see cref="EstimatedInterludeMinGap"/>: dots <see cref="EstimatedSungLength"/> after
    /// the line's start (and no sooner than its last timed word can still sweep).</item>
    /// </list>
    /// Never before the first lyric (the intro dots, <see cref="InsertIntroPlaceholderIfNeeded"/>)
    /// nor after the last. Runs once per load; idempotent.
    /// </summary>
    public static void InsertInterludePlaceholders(List<LyricLine> lines)
    {
        TimeSpan? sungEnd = null;
        LyricLine? previous = null;
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.IsIntroPlaceholder || line.Timestamp is not { } start) continue;
            if (previous != null && !(i > 0 && lines[i - 1].IsInterlude)
                && InterludeStart(previous, sungEnd, line, start) is { } at)
            {
                lines.Insert(i, new LyricLine
                {
                    Timestamp = at,
                    Text = "...",
                    IsIntroPlaceholder = true,
                    IsInterlude = true,
                });
                i++;
            }
            // Lines are sorted by start, not end: an earlier, longer line can still be
            // singing over this one, so the gap counts from the latest end so far. A line
            // with no known end leaves the gap unknown until a line with one comes along.
            var lineEnd = LyricsTimeline.SungEnd(line);
            sungEnd = lineEnd is { } e ? (sungEnd is { } prev && prev > e ? prev : e) : null;
            previous = line;
        }
    }

    /// <summary>Where the dots of a break before <paramref name="next"/> start, or null for
    /// no break (see <see cref="InsertInterludePlaceholders"/>).</summary>
    private static TimeSpan? InterludeStart(LyricLine previous, TimeSpan? sungEnd, LyricLine next, TimeSpan nextStart)
    {
        if (sungEnd is { } end)
            return nextStart - end >= InterludeMinGap ? end + InterludeDelay : null;

        if (next.BlankLineBefore is { } blank && previous.Timestamp is { } prevStart && blank > prevStart)
            return nextStart - blank >= InterludeMinGap ? blank : null;

        if (previous.Timestamp is not { } lineStart || nextStart - lineStart < EstimatedInterludeMinGap) return null;
        var at = lineStart + EstimatedSungLength;
        // Start-tag-only word timing: the last word still sweeps up to 2 s past its start.
        var lastWord = LastWordStart(previous);
        if (lastWord is { } w && w + TimeSpan.FromSeconds(2) + InterludeDelay > at)
            at = w + TimeSpan.FromSeconds(2) + InterludeDelay;
        return nextStart - at >= InterludeMinGap ? at : null;

        static TimeSpan? LastWordStart(LyricLine l)
        {
            TimeSpan? latest = null;
            Check(l.Words);
            Check(l.BackgroundWords);
            Check(l.TransliterationWords);
            return latest;

            void Check(IReadOnlyList<WordTiming>? words)
            {
                if (words is { Count: > 0 } && (latest is null || words[^1].Start > latest)) latest = words[^1].Start;
            }
        }
    }

    /// <summary>
    /// Splits a long lyric line into balanced halves at the word boundary closest to the midpoint.
    /// Recursively applies to each half if still too long. Produces clean, cinematic two-line wraps.
    /// </summary>
    public static string SoftWrap(string text, int maxWidth = 25)
    {
        // Strip exotic Unicode (NBSP, separators, zero-width, replacement) that render
        // as empty boxes; this is the common funnel for every displayed lyric line.
        text = LyricsTextHelper.CleanDisplayText(text);
        if (text.Length <= maxWidth) return text;

        // Find the space closest to the midpoint for two balanced halves
        var mid = text.Length / 2;
        int bestSpace = -1;
        var bestDist = int.MaxValue;

        for (int i = 1; i < text.Length; i++)
        {
            if (text[i] != ' ') continue;
            var dist = Math.Abs(i - mid);
            if (dist < bestDist)
            {
                bestDist = dist;
                bestSpace = i;
            }
        }

        if (bestSpace <= 0) return text;

        // Single split only — never more than 2 lines per lyric
        var line1 = text[..bestSpace];
        var line2 = text[(bestSpace + 1)..];

        // If either half is still too long for the active font size, split it too
        if (line1.Length > maxWidth)
            line1 = SoftWrap(line1, maxWidth);
        if (line2.Length > maxWidth)
            line2 = SoftWrap(line2, maxWidth);

        return line1 + "\n" + line2;
    }

    /// <summary>Splits plain lyrics into display lines, bounded by <paramref name="maxLines"/>.</summary>
    public static string[] SplitPlain(string text, int maxLines = MaxLines)
    {
        var split = text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
        return split.Length <= maxLines ? split : split[..maxLines];
    }

    /// <param name="maxLines">Lines (and "[bg: …]" lines) read before the rest of the file is
    /// ignored: <see cref="MaxLines"/>, or <see cref="ListMaxLines"/> for a list that shows every line.</param>
    public static List<LyricLine> Parse(string content, int maxLines = MaxLines)
    {
        var lines = new List<LyricLine>();
        var rawLines = content.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None);
        var offsetMs = OffsetShiftMilliseconds(rawLines);

        // "[bg: …]" lines attach to a main line instead of adding one, but still
        // spend the line budget so a file of them cannot run unbounded.
        var bgLines = 0;

        // Times of empty timed lines ("[03:32.10]" alone): no lines, but the same budget.
        var blankStamps = new List<TimeSpan>();

        // Unwrapped display text per line: a same-timestamp companion becomes a
        // translation/romanization layer, which wraps itself (SoftWrap's "\n" would stay).
        var rawText = new Dictionary<LyricLine, string>();

        foreach (var rawLine in rawLines)
        {
            if (lines.Count + bgLines + blankStamps.Count >= maxLines) break;

            // A byte-order mark is not whitespace to Trim: left on the first line it hid a
            // header tag from the anchored check below and the tag showed as a lyric.
            var trimmed = rawLine.Trim().TrimStart('\uFEFF').TrimStart();
            if (string.IsNullOrEmpty(trimmed)) continue;

            // Offset is handled once globally before parsing timestamps.
            if (OffsetTagRegex().IsMatch(trimmed))
                continue;

            // Skip metadata tags like [ar:Artist], [ti:Title], [al:Album], [au:Author], [offset:], [length:].
            // GitHub #236: [au:] was missing, so LRCGET's "[au: instrumental]" file (an LRCLIB
            // instrumental) showed that one line as the lyric for the whole song.
            if (MetadataTagRegex().IsMatch(trimmed))
                continue;

            // iTunes/Gramophone background vocal: "[bg: <t>word <t>word<t>]" — a line with
            // no [mm:ss.xx] stamp that belongs to the main line directly above it in the
            // file. Attach it here, in file order: the timestamp sort below would otherwise
            // push it (as an "unsynced" line) to the very end of the song, and its raw
            // "[bg: <00:36.938>(Ah, …]" text would render there as a lyric.
            if (trimmed.StartsWith(BgLinePrefix, StringComparison.Ordinal))
            {
                var lastMain = lines.LastOrDefault(l => l.Timestamp.HasValue);
                if (lastMain != null)
                    AttachBackgroundLine(lastMain, trimmed, offsetMs);
                bgLines++;
                continue;
            }

            // Extract all timestamps from the line
            var matches = LrcTimestampRegex().Matches(trimmed);
            if (matches.Count > 0)
            {
                // Get the text after all timestamps. For enhanced ("A2") LRC this
                // body carries inline <mm:ss.xx> word tags, which we split into
                // per-word karaoke timings and strip from the displayed text.
                var lastMatch = matches[^1];
                var body = trimmed[(lastMatch.Index + lastMatch.Length)..];

                // Duet voice marker ("v1:"/"v2:"/"v3:", Gramophone syntax) sits between
                // the timestamp block and any word tags; strip it before word parsing
                // so it never reaches display text.
                var (unvoiced, voice) = EnhancedLrcParser.StripVoiceMarker(body);
                // "[t]word <t>word" ELRC: the untagged first word is timed by the line stamp.
                if (matches.Count == 1 && ParseLrcTimestamp(matches[0].Value) is { } lineStamp)
                    unvoiced = EnhancedLrcParser.TagLeadingText(unvoiced, lineStamp);
                var (text, words) = EnhancedLrcParser.ParseLine(unvoiced);

                // Empty timestamp lines are no lines: LRC files often end with
                // [03:24.00] (no text) as an end marker, and as a line it became the
                // "active" line and deactivated the previous real lyric, making lyrics
                // appear to stop early. Kept as the time singing stopped, on the line
                // after it (AttachBlankLines): an instrumental break's dots start there
                // (GitHub #284), and a save writes it back.
                if (string.IsNullOrWhiteSpace(text))
                {
                    foreach (Match match in matches)
                    {
                        if (lines.Count + bgLines + blankStamps.Count >= maxLines) break;
                        if (ParseLrcTimestamp(match.Value) is { } blankAt)
                        {
                            var adjustedBlank = blankAt + TimeSpan.FromMilliseconds(offsetMs);
                            blankStamps.Add(adjustedBlank < TimeSpan.Zero ? TimeSpan.Zero : adjustedBlank);
                        }
                    }
                    continue;
                }

                // Word timings are absolute; attaching them to a multi-timestamp
                // (compressed) line would misalign the later occurrences, so only
                // carry word-level data when the line has a single timestamp.
                var lineWords = matches.Count == 1 ? words : null;

                // Create a LyricLine for each timestamp (handles multi-timestamp lines)
                foreach (Match match in matches)
                {
                    if (lines.Count + bgLines + blankStamps.Count >= maxLines) break;

                    var timestamp = ParseLrcTimestamp(match.Value);
                    if (timestamp.HasValue)
                    {
                        var adjusted = timestamp.Value + TimeSpan.FromMilliseconds(offsetMs);
                        if (adjusted < TimeSpan.Zero)
                            adjusted = TimeSpan.Zero;

                        var line = new LyricLine
                        {
                            Timestamp = adjusted,
                            Text = SoftWrap(text),
                            Voice = voice
                        };

                        if (lineWords != null)
                        {
                            var shifted = offsetMs == 0 ? lineWords : ShiftWords(lineWords, offsetMs);
                            // End before Words: the Words setter computes held-note
                            // emphasis, and the last word's span needs the line end.
                            line.EndTimestamp = shifted[^1].End;
                            line.Words = shifted;
                        }

                        lines.Add(line);
                        rawText[line] = text;
                    }
                }
            }
            else
            {
                // No timestamp — add as unsynced line
                lines.Add(new LyricLine { Text = SoftWrap(trimmed) });
            }
        }

        // Sort by timestamp for synced lyrics. Stable (OrderBy) so lines sharing a
        // timestamp — e.g. an adlib synced to the same instant as its main line —
        // keep their file order, which the background fold below relies on.
        var sorted = lines
            .OrderBy(l => l.Timestamp == null ? 1 : 0)
            .ThenBy(l => l.Timestamp ?? TimeSpan.Zero)
            .ToList();
        lines.Clear();
        lines.AddRange(sorted);

        // Lines sharing one timestamp (original + romaji + translation, GitHub #116) are
        // one entry; before the fold so an adlib at the same instant still folds.
        MergeSameTimestampLines(lines, rawText);

        // Fold parenthesized adlib lines into the preceding line's background layer
        // (Apple Music-style background vocals).
        EnhancedLrcParser.FoldBackgroundLines(lines);

        AttachBlankLines(lines, blankStamps);
        return lines;
    }

    /// <summary>
    /// Puts each empty timed line on the first line after it (<see cref="LyricLine.BlankLineBefore"/>).
    /// One at the same time as a line means nothing and is dropped; a trailing end marker (no
    /// line after it) goes on the last timed line (<see cref="LyricLine.BlankLineAfter"/>), only
    /// to be written back; of several in one gap the earliest is kept: singing stopped there.
    /// </summary>
    private static void AttachBlankLines(List<LyricLine> lines, List<TimeSpan> blankStamps)
    {
        if (blankStamps.Count == 0) return;
        blankStamps.Sort();
        var li = 0;
        foreach (var blank in blankStamps)
        {
            // Lines are sorted with the synced ones first: the first one after the blank.
            while (li < lines.Count && lines[li].Timestamp is { } ts && ts < blank) li++;
            if (li >= lines.Count || lines[li].Timestamp is not { } next)
            {
                // Trailing: after the last timed line, which starts before it.
                if (li > 0 && lines[li - 1].Timestamp.HasValue) lines[li - 1].BlankLineAfter ??= blank;
                return;
            }
            if (next == blank || lines[li].BlankLineBefore.HasValue) continue;
            lines[li].BlankLineBefore = blank;
        }
    }

    /// <summary>
    /// Folds the plain lines that share a timestamp with a line into that line (file order —
    /// the sort above is stable — so the first is the main line): they become its layers
    /// through <see cref="MapCompanionLines"/>. A companion is line-level text in the main
    /// line's voice; a word-timed line or one in another duet voice at the same instant is
    /// sung, not a layer, and stays its own line (overlapping vocals, a duet, Studio lines
    /// clamped to 0:00); a word-timed fully parenthesized line is still an adlib for
    /// <see cref="EnhancedLrcParser.FoldBackgroundLines"/>. A companion's "[bg: …]" vocal
    /// moves onto the main line; one repeating text already in the entry is dropped.
    /// </summary>
    private static void MergeSameTimestampLines(List<LyricLine> lines, Dictionary<LyricLine, string> rawText)
    {
        var merged = new List<LyricLine>(lines.Count);
        var i = 0;
        while (i < lines.Count)
        {
            var end = i + 1;
            while (end < lines.Count && lines[i].Timestamp.HasValue && lines[end].Timestamp == lines[i].Timestamp)
                end++;
            if (end - i == 1)
            {
                merged.Add(lines[i++]);
                continue;
            }
            var pending = lines.GetRange(i, end - i);
            i = end;

            // Each pass takes the first remaining line as an entry and pulls its companions
            // out; sung lines left behind (another voice, word timing) start their own entry.
            while (pending.Count > 0)
            {
                var main = pending[0];
                pending.RemoveAt(0);
                merged.Add(main);
                // An adlib folds into the line before it and takes no layers itself.
                if (EnhancedLrcParser.IsBackgroundCandidate(main)) continue;

                var seen = new HashSet<string>(StringComparer.Ordinal) { Raw(main) };
                List<string>? companions = null;
                for (var k = 0; k < pending.Count; k++)
                {
                    var other = pending[k];
                    if (other.HasWords || other.Voice != main.Voice) continue;
                    pending.RemoveAt(k--);
                    if (other.HasBackgroundWords)
                        EnhancedLrcParser.AppendBackground(main, other.BackgroundWords!, other.BackgroundEndTimestamp);
                    var text = Raw(other);
                    if (seen.Add(text))
                        (companions ??= new List<string>()).Add(text);
                }

                if (companions != null)
                    (main.Transliteration, main.Translation) = MapCompanionLines(companions);
            }
        }

        lines.Clear();
        lines.AddRange(merged);

        string Raw(LyricLine l) =>
            LyricsTextHelper.CleanDisplayText(rawText.TryGetValue(l, out var raw) ? raw : l.Text).Trim();
    }

    /// <summary>
    /// How the extra lines of a same-timestamp LRC group map onto the display layers
    /// (GitHub #116), in file order: one extra line is the translation; two are the
    /// romanization then the translation (original, romaji, translation — the common
    /// layout); more than two keep the second as the romanization and stack the rest,
    /// one per row, as the translation so no text is dropped.
    /// </summary>
    public static (string? Transliteration, string? Translation) MapCompanionLines(IReadOnlyList<string> companions) =>
        companions.Count switch
        {
            0 => (null, null),
            1 => (null, companions[0]),
            _ => (companions[0], string.Join("\n", companions.Skip(1))),
        };

    /// <summary>
    /// The inverse of <see cref="MapCompanionLines"/>: the extra lines to write under a
    /// line's own at the same timestamp when it is serialized back to LRC, so its
    /// romanization and translation survive the round trip.
    /// </summary>
    public static List<string> CompanionLines(LyricLine line)
    {
        var result = new List<string>();
        if (!string.IsNullOrWhiteSpace(line.Transliteration))
            result.Add(line.Transliteration.Trim());
        if (!string.IsNullOrWhiteSpace(line.Translation))
            result.AddRange(line.Translation.Split('\n').Select(t => t.Trim()).Where(t => t.Length > 0));
        return result;
    }

    /// <summary>
    /// Parses a "[bg: …]" line body (prefix and closing bracket stripped) into the
    /// preceding main line's background layer. A body without word tags becomes one
    /// word starting at the main line's own timestamp so it still renders.
    /// </summary>
    private static void AttachBackgroundLine(LyricLine target, string trimmed, int offsetMs)
    {
        var body = trimmed[BgLinePrefix.Length..];
        if (body.EndsWith(']')) body = body[..^1];

        var (text, words) = EnhancedLrcParser.ParseLine(body);
        if (string.IsNullOrWhiteSpace(text)) return;

        List<WordTiming> bg = words != null
            ? (offsetMs == 0 ? words : ShiftWords(words, offsetMs))
            : [new WordTiming { Text = text, Start = target.Timestamp!.Value }];

        EnhancedLrcParser.AppendBackground(target, bg, bg[^1].End);
    }

    /// <summary>Applies the global LRC offset to absolute word timings, syllables included.</summary>
    private static List<WordTiming> ShiftWords(List<WordTiming> words, int offsetMs)
    {
        var delta = TimeSpan.FromMilliseconds(offsetMs);
        var shifted = new List<WordTiming>(words.Count);
        foreach (var w in words)
        {
            shifted.Add(new WordTiming
            {
                Text = w.Text,
                Start = Shift(w.Start),
                End = w.End.HasValue ? Shift(w.End.Value) : null,
                // Merged words keep their syllables' own clocks; dropping them made the
                // sweep cross a multi-syllable word at one even pace under an offset.
                Syllables = w.Syllables?.Select(s => s with
                {
                    Start = Shift(s.Start),
                    End = s.End.HasValue ? Shift(s.End.Value) : null,
                }).ToList(),
            });
        }
        return shifted;

        TimeSpan Shift(TimeSpan t) => t + delta < TimeSpan.Zero ? TimeSpan.Zero : t + delta;
    }

    /// <summary>
    /// The shift the file's global [offset:±ms] (the first one) puts on every line and word time,
    /// 0 when none. The common rule (foobar2000, MiniLyrics, most players): a positive offset
    /// shows the lyrics earlier, so the shift is the offset taken away; a negative one, later.
    /// </summary>
    internal static int OffsetShiftMilliseconds(string[] rawLines)
    {
        foreach (var rawLine in rawLines)
        {
            // The BOM as in Parse: left on the first line it hid the tag, which Parse still skipped.
            var trimmed = rawLine.Trim().TrimStart('\uFEFF').TrimStart();
            if (string.IsNullOrEmpty(trimmed))
                continue;

            var match = OffsetTagRegex().Match(trimmed);
            if (match.Success &&
                int.TryParse(match.Groups["offset"].Value, out var parsed))
            {
                return parsed == int.MinValue ? int.MaxValue : -parsed;
            }
        }

        return 0;
    }

    /// <summary>
    /// Parses a single LRC timestamp like [01:23.45] or [01:23] into a TimeSpan.
    /// </summary>
    private static TimeSpan? ParseLrcTimestamp(string timestamp)
    {
        // Remove brackets
        var inner = timestamp.Trim('[', ']').Replace(',', '.');
        var parts = inner.Split(':');
        if (parts.Length < 2 || parts.Length > 3) return null;

        if (!int.TryParse(parts[0], out var minutes)) return null;

        if (parts.Length == 2)
        {
            // Seconds can be "23.45", "23,45", or "23"
            if (!double.TryParse(parts[1], System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var seconds))
                return null;

            return TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds);
        }

        // Supports mm:ss:ff and mm:ss:fff variants.
        if (!int.TryParse(parts[1], out var wholeSeconds)) return null;
        if (!int.TryParse(parts[2], out var fractionalUnit)) return null;

        var divisor = Math.Pow(10, parts[2].Length);
        var fractionalSeconds = fractionalUnit / divisor;
        return TimeSpan.FromMinutes(minutes) +
               TimeSpan.FromSeconds(wholeSeconds + fractionalSeconds);
    }

    // Seconds may run past 59 ("[00:168.80]" = 2:48.80): some taggers never roll them into minutes,
    // and with exactly two digits every line from 1:40 on was dropped (121 library files, 4,349 lines).
    [GeneratedRegex(@"\[\d{1,3}:\d{2,3}(?:[.:]\d{1,3})?\]")]
    private static partial Regex LrcTimestampRegex();

    [GeneratedRegex(@"^\[(ar|ti|al|au|lr|by|offset|re|ve|length|id|la|tool|#):", RegexOptions.IgnoreCase)]
    private static partial Regex MetadataTagRegex();

    [GeneratedRegex(@"^\[offset:(?<offset>[+-]?\d+)\]$", RegexOptions.IgnoreCase)]
    private static partial Regex OffsetTagRegex();
}
