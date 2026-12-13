using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Noctis.Services.MetadataSearch;

/// <summary>
/// Text normalization and similarity for scoring search candidates (owner 10-08: Search metadata
/// revamp). Store titles carry decoration the user's tags often don't — "(feat. X)", "- Remastered
/// 2011", "(Radio Edit)" — so titles are compared on their base form, and the version markers
/// are compared separately: a remaster is the same song, a live take or a remix is not.
/// </summary>
public static partial class MatchText
{
    // Markers that make a different recording (or an imitation of it). A query without the
    // marker should not settle on a candidate that has one, and vice versa.
    private static readonly string[] DistinctMarkers =
    {
        "live", "remix", "mix", "edit", "acoustic", "instrumental", "acapella",
        "karaoke", "demo", "unplugged", "extended", "radio", "club", "dub", "slowed", "sped up",
        "reverb", "cover", "made famous", "tribute", "originally performed", "lullaby", "rehearsal",
        "session", "drumless", "nightcore", "remixed",
    };

    // Words that only decorate a segment (same audio or a negligible difference). Segments made
    // of these are stripped from the base title without counting as a different version.
    private static readonly HashSet<string> BenignWords = new(StringComparer.Ordinal)
    {
        "remaster", "remastered", "remasterizado", "deluxe", "super", "special", "expanded", "edition",
        "anniversary", "version", "explicit", "clean", "album", "single", "mono", "stereo", "bonus",
        "track", "original", "digital", "lp", "ep", "collector", "collectors", "limited", "complete",
        "definitive", "reissue", "release", "year", "years", "studio", "mix", "mixed",
        // "(Music Box Ver.)", "[TV Size Ver.]" — Japanese releases' short form (GitHub #263).
        "ver",
    };

    // Japanese and Chinese releases name versions in their own words, often glued to the next one
    // ("アカペラver.", "オリジナルカラオケ", "(和聲伴奏版)"); these read as the English word (GitHub #288).
    // Not katakana, so found anywhere in a suffix segment.
    private static readonly (string Form, string Word)[] ScriptMarkers =
    {
        ("ア・カペラ", "acapella"),
        // "晩餐歌 (弾き語りver) - Bansanka (Acoustic ver)" (tuki.): the artist's own translation.
        ("弾き語り", "acoustic"),
    };

    // Katakana writes words without spaces, so a marker can sit inside an unrelated word: ライブ in
    // ドライブ (drive), アライブ (alive), ライブラリー (library); インスト in インストール (install).
    // A run of katakana counts only when ALL of it is made of these forms, so "アカペラバージョン",
    // "オリジナルカラオケ", "スタジオライブ" read as versions and "ドライブ" or "シングルベッド" don't.
    private static readonly (string Form, string Word)[] KatakanaMarkers =
    {
        ("アカペラ", "acapella"), ("インストゥルメンタル", "instrumental"), ("インスト", "instrumental"),
        ("カラオケ", "karaoke"), ("リミックス", "remix"), ("ライブ", "live"), ("ライヴ", "live"),
        ("アコースティック", "acoustic"), ("オリジナル", "original"), ("シングル", "single"),
        // Words seen glued to a marker on real releases; they stay as they are: "(アルバムリミックス)"
        // (ORANGE RANGE), "(スタジオライブ)" (空気公団), "~ピアノインストver.~" / "~カリンバインストver.~"
        // / "~フォークインストver.~" (佐藤洋介), "(ギター&ウクレレアコースティックライブVer)",
        // "オリジナルカバーインストVer." (NIYARI計画), "(2013.04.05 ライブハウスツアー...)" (andymori)
        // and "インストアライブ" (an in-store live).
        ("アルバム", "アルバム"), ("スタジオ", "スタジオ"), ("ピアノ", "ピアノ"), ("カリンバ", "カリンバ"),
        ("フォーク", "フォーク"), ("ギター", "ギター"), ("ウクレレ", "ウクレレ"), ("カバー", "カバー"),
        ("ハウス", "ハウス"), ("ツアー", "ツアー"), ("インストア", "インストア"),
    };

    // "Version" ends a katakana word whatever comes before it: "(ドラマバージョン)" is a drama version,
    // "(メガドライブ ver.)" a Mega Drive one. Inside a word ("バージョンアップ", upgrade) it is not.
    private static readonly string[] KatakanaVersionWords = { "バージョン", "ヴァージョン" };

    // Filler that never identifies a version on its own.
    private static readonly HashSet<string> FillerWords = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "of", "and", "from", "for", "by", "in", "on", "at", "to", "with", "s",
    };

    // Balanced (the d group counts open brackets inside), so "(feat. X (Remix))" is one credit:
    // up to the first ")" it left "Song )" behind and lost the "(Remix)" inside it.
    [GeneratedRegex(@"\s*[\(\[]\s*(?:feat\.?|ft\.?|featuring|with)\s+(?<in>(?>[^\(\)\[\]]+|[\(\[](?<d>)|[\)\]](?<-d>))*(?(d)(?!)))[\)\]]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BracketFeaturing();

    [GeneratedRegex(@"\s+(?:feat\.?|ft\.?|featuring)\s+.*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrailingFeaturing();

    // Full-width brackets too: "Song（Instrumental）", "Song【Live】" (GitHub #263), and the angle
    // and tortoise-shell ones of Japanese releases: "リョウメンシダ <弾き語り ver.>",
    // "イレヴン〔ライヴ・ヴァージョン〕" (GitHub #288). Those only close with their own bracket, so a
    // heart in "DENIAL </3 (demo)" is not read as one. Brackets nest: "Song (Remix (Live))" is one
    // segment, "Remix (Live)" (up to the first closer it was "Remix (Live", cut off in the label).
    [GeneratedRegex(@"[\(\[（［【](?<s>(?>[^\(\[（［【\)\]）］】]+|[\(\[（［【](?<d>)|[\)\]）］】](?<-d>))*(?(d)(?!)))[\)\]）］】]|<(?<s>[^<>]*)>|＜(?<s>[^＜＞]*)＞|〔(?<s>[^〔〕]*)〕", RegexOptions.CultureInvariant)]
    private static partial Regex BracketSegment();

    // "Song - Live", and the unclosed wave dash of Japanese releases: "愛がすべて~ア・カペラ Ver.".
    [GeneratedRegex(@"(?:\s+[-–—－―]\s+|\s*[~～〜]\s*)([^-–—－―~～〜]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex DashSegment();

    // A trailing suffix wrapped in a pair of dashes or wave dashes, as Japanese releases write
    // versions: "Song -Japanese Ver.-", "Song ～Piano Ver.～", "Song〜Off Vocal〜" (GitHub #263),
    // often with no space before the dash: "Lonely Feather-a capella version-", "BANDAGE-弾き語りver.-"
    // (GitHub #288). The segment still has to name a version, so "Anti-Hero-" is not read as one.
    [GeneratedRegex(@"\s*(?<d>[-–—－―~～〜])\s*([^-–—－―~～〜]+?)\s*\k<d>\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex WrappedSegment();

    // A title ending in "ver." with no brackets: "Precious one アカペラver." (GitHub #288).
    [GeneratedRegex(@"(?<![A-Za-z])(?:ver\.?|バージョン|ヴァージョン)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BareVersionEnd();

    // A cappella in any spelling: "A Cappella", "A Capella", "Acapella", "Acappella", "Accapella",
    // "A-Cappella" (GitHub #288).
    [GeneratedRegex(@"(?<![a-z])a[\s\-]?cc?app?ella(?![a-z])", RegexOptions.CultureInvariant)]
    private static partial Regex ACappellaSpellings();

    // "(Inst.)" (K-pop), "(inst ver.)" and "Off Vocal" (Japanese releases) are the instrumental.
    [GeneratedRegex(@"(?<![a-z])(?:inst(?![a-z])\.?|off[\s\-]?vocal(?![a-z]))", RegexOptions.CultureInvariant)]
    private static partial Regex InstrumentalSpellings();

    // Chinese "(伴奏)", "(伴奏版)": the backing track. "無伴奏" ("unaccompanied") is not one.
    [GeneratedRegex(@"(?<![無无])伴奏", RegexOptions.CultureInvariant)]
    private static partial Regex Accompaniment();

    // Where Latin letters meet kana, kanji or hangul, as in "アカペラver.": a word break.
    [GeneratedRegex(@"(?<=[a-z0-9])(?=[\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}\p{IsHangulSyllables}])|(?<=[\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}\p{IsHangulSyllables}])(?=[a-z0-9])", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptBreak();

    [GeneratedRegex(@"\s*(?:,|&|;|/|\+|\bx\b|\band\b|\bfeat\.?|\bft\.?|\bfeaturing\b|\bwith\b|\bvs\.?)\s*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArtistSeparators();

    /// <summary>Lower-case letters and digits only, diacritics folded ("Beyoncé" == "beyonce"),
    /// "&amp;" read as "and". Non-Latin scripts keep their letters, kana their voicing marks: パ and
    /// バ are other sounds than ハ, not an accented ハ ("パート", part, is not "ハート", heart, 12-13).</summary>
    public static string Fold(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        var decomposed = s.Replace("&", " and ").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (IsKanaVoicingMark(ch))
            {
                sb.Append(ch);
                continue;
            }
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
        }
        return sb.ToString();
    }

    /// <summary>The combining dakuten (U+3099) and handakuten (U+309A) a voiced kana decomposes into.</summary>
    public static bool IsKanaVoicingMark(char ch) => ch is '゙' or '゚';

    /// <summary>Removes featured-artist credits from a title.</summary>
    public static string StripFeaturing(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        // A bracket inside the credit stays: "(feat. X (Remix))" is "(Remix)" by X.
        var s = BracketFeaturing().Replace(title, m =>
        {
            var inner = BracketSegment().Matches(m.Groups["in"].Value);
            return inner.Count == 0 ? string.Empty : " " + string.Join(" ", inner.Select(x => x.Value));
        });
        return TrailingFeaturing().Replace(s, string.Empty).Trim();
    }

    /// <summary>
    /// Splits a title into its folded base and the "different recording" markers found in its
    /// bracketed or " - " suffix segments: "One More Time (Short Radio Edit)" → ("onemoretime",
    /// {radio, edit}); "Song - Remastered 2011" → ("song", {}).
    /// </summary>
    public static (string Base, IReadOnlySet<string> Markers) AnalyzeTitle(string? title)
        => AnalyzeTitle(title, segments: null);

    /// <summary>
    /// The version/edition suffix segments <see cref="AnalyzeTitle(string?)"/> strips, as written and in
    /// title order: "Song (Live) [2011 Remaster]" → ["Live", "2011 Remaster"]; "Song - Radio Edit" →
    /// ["Radio Edit"]. Featured-artist credits are not included. Empty for a plain title.
    /// </summary>
    public static IReadOnlyList<string> VersionSegments(string? title)
    {
        var segments = new List<string>();
        AnalyzeTitle(title, segments);
        return segments;
    }

    private static (string Base, IReadOnlySet<string> Markers) AnalyzeTitle(string? title, List<string>? segments)
    {
        var markers = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(title)) return (string.Empty, markers);

        var s = StripFeaturing(title);
        s = BracketSegment().Replace(s, m =>
        {
            if (!IsVersionSegment(m.Groups["s"].Value, markers)) return m.Value;
            segments?.Add(m.Groups["s"].Value.Trim());
            return " ";
        });
        // Repeat for stacked suffixes ("Song - Live - 2004 Remaster"); stripped from the end,
        // so each one goes in before the ones already found after it.
        var dashAt = segments?.Count ?? 0;
        for (var i = 0; i < 3; i++)
        {
            var cut = TrailingVersion(s, markers, out var segment);
            if (cut < 0) break;
            segments?.Insert(dashAt, segment.Trim());
            s = s[..cut];
        }

        var folded = Fold(s);
        return (folded.Length > 0 ? folded : Fold(title), markers);
    }

    // Where the trailing version suffix starts (wrapped, " - " or bare "ver."), or -1 for none.
    // A title that is all suffix ("-INST.-", a song by ギルガメッシュ) is not a version of anything.
    private static int TrailingVersion(string s, HashSet<string> markers, out string segment)
    {
        foreach (var m in new[] { WrappedSegment().Match(s), DashSegment().Match(s) })
        {
            if (!m.Success || string.IsNullOrWhiteSpace(s[..m.Index])) continue;
            if (!IsVersionSegment(m.Groups[1].Value, markers)) continue;
            segment = m.Groups[1].Value;
            return m.Index;
        }
        return BareVersionTail(s, markers, out segment);
    }

    // "Precious one アカペラver.", "サイレントマジョリティー off vocal ver.": Japanese releases also
    // add a version with no brackets at all. Only a tail of at most three words that ends in "ver."
    // and names a different recording counts, so "ロング・バージョン" (a song) keeps its title.
    private static int BareVersionTail(string s, HashSet<string> markers, out string segment)
    {
        segment = string.Empty;
        if (!BareVersionEnd().IsMatch(s)) return -1;
        var end = s.TrimEnd().Length;
        var start = end;
        for (var words = 0; words < 3; words++)
        {
            var i = start;
            while (i > 0 && char.IsWhiteSpace(s[i - 1])) i--;
            while (i > 0 && !char.IsWhiteSpace(s[i - 1])) i--;
            if (i == 0) break; // the tail would be the whole title
            start = i;
            var found = new HashSet<string>(StringComparer.Ordinal);
            if (!IsVersionSegment(s[start..end], found) || !found.Overlaps(DistinctMarkers)) continue;
            markers.UnionWith(found);
            segment = s[start..end];
            return start;
        }
        return -1;
    }

    // The segment as the marker lists read it: width-folded (NFKC: "ｱｶﾍﾟﾗ", "（Ｉｎｓｔ．）"),
    // lower case, the other spellings and scripts as their English word, and a break where Latin
    // letters meet another script.
    private static string PrepareSegment(string segment)
    {
        var s = segment.Normalize(NormalizationForm.FormKC).ToLowerInvariant();
        s = ACappellaSpellings().Replace(s, " acapella ");
        s = InstrumentalSpellings().Replace(s, " instrumental ");
        s = Accompaniment().Replace(s, " instrumental ");
        s = ReadVersionWords(s);
        return ScriptBreak().Replace(s, " ");
    }

    /// <summary>The Japanese / Chinese version words in <paramref name="text"/> as their English word
    /// ("アカペラver." → " acapella ver."), katakana only where a whole katakana word is made of known
    /// forms (see <see cref="KatakanaMarkers"/>). Shared with the album edition rules.</summary>
    internal static string ReadVersionWords(string text)
    {
        foreach (var (form, word) in ScriptMarkers)
            text = text.Replace(form, " " + word + " ", StringComparison.Ordinal);
        return KatakanaRun().Replace(text, m => ReadKatakanaRun(m.Value));
    }

    // Katakana letters and the long-vowel mark; "・" separates words.
    [GeneratedRegex(@"[ァ-ヺー-ヿ]+", RegexOptions.CultureInvariant)]
    private static partial Regex KatakanaRun();

    private static string ReadKatakanaRun(string run)
    {
        var tail = string.Empty;
        foreach (var head in KatakanaVersionWords)
        {
            if (!run.EndsWith(head, StringComparison.Ordinal)) continue;
            run = run[..^head.Length];
            tail = " ver ";
            break;
        }
        if (run.Length == 0) return tail;
        var words = new List<string>();
        if (SplitKnownKatakana(run, 0, words)) return " " + string.Join(" ", words) + " " + tail;
        // An unknown word glued to a version word: "ウルトラリミックス" (12-13).
        foreach (var (form, word) in GluedEndMarkers)
            if (run.Length > form.Length && run.EndsWith(form, StringComparison.Ordinal))
                return " " + run[..^form.Length] + " " + word + " " + tail;
        return run + tail;
    }

    // Version words that end a katakana word after any other word and still mean that version. Only
    // long ones no ordinary word ends in: ライブ ends ドライブ (drive) and アライブ (alive), インスト
    // ends nothing yet but starts インストール (install), so those two keep the whole-word rule.
    private static readonly (string Form, string Word)[] GluedEndMarkers =
    {
        ("リミックス", "remix"), ("アカペラ", "acapella"), ("カラオケ", "karaoke"),
        ("アコースティック", "acoustic"), ("インストゥルメンタル", "instrumental"),
    };

    // True when run[start..] is entirely known forms (trying every split: "インストアライブ" is
    // インストア + ライブ, not インスト + アライブ); their words are added to <paramref name="words"/>.
    private static bool SplitKnownKatakana(string run, int start, List<string> words)
    {
        if (start == run.Length) return true;
        foreach (var (form, word) in KatakanaMarkers)
        {
            if (!run.AsSpan(start).StartsWith(form, StringComparison.Ordinal)) continue;
            words.Add(word);
            if (SplitKnownKatakana(run, start + form.Length, words)) return true;
            words.RemoveAt(words.Count - 1);
        }
        return false;
    }

    // True when a suffix segment describes a version/edition rather than being part of the title.
    // Distinct markers it contains are collected. A segment carrying only decoration keywords
    // ("Edition", "Version") still names a different take when it has other words in it:
    // "(Drumless Edition)", "(Taylor's Version)", "(Salsa Version)" — those words become the marker,
    // while "(2011 Remaster)" and "(10th Anniversary Edition)" add nothing.
    private static bool IsVersionSegment(string segment, HashSet<string> markers)
    {
        var lower = " " + PrepareSegment(segment) + " ";
        var distinct = new List<string>();
        foreach (var m in DistinctMarkers)
        {
            if (!ContainsWord(lower, m)) continue;
            // "Original Mix" / "Album Mix" are the plain recording.
            if (m == "mix" && IsPlainVersion(lower)) continue;
            distinct.Add(m);
        }

        var words = WordSplit().Split(lower).Where(w => w.Length > 0).ToList();
        var benign = words.Any(BenignWords.Contains);
        var yearOnly = Regex.IsMatch(segment.Trim(), @"^(?:\d{4})$");
        if (distinct.Count == 0 && !benign && !yearOnly) return false;

        if (distinct.Count > 0)
        {
            markers.UnionWith(distinct);
            return true;
        }
        var extra = words.Where(w => !BenignWords.Contains(w) && !FillerWords.Contains(w) && !IsNumberish(w)).ToList();
        if (extra.Count > 0) markers.Add(string.Join(" ", extra));
        return true;
    }

    [GeneratedRegex(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordSplit();

    // "2011", "10th", "25", "1st" — dates and ordinals of editions.
    private static bool IsNumberish(string w)
        => w.Length > 0 && char.IsDigit(w[0]) && w.TrimStart('0', '1', '2', '3', '4', '5', '6', '7', '8', '9') is "" or "st" or "nd" or "rd" or "th";

    private static bool IsPlainVersion(string lower)
        => ContainsWord(lower, "original mix") || ContainsWord(lower, "album mix") ||
           ContainsWord(lower, "stereo mix") || ContainsWord(lower, "mono mix");

    private static bool ContainsWord(string haystack, string word)
    {
        var idx = 0;
        while ((idx = haystack.IndexOf(word, idx, StringComparison.Ordinal)) >= 0)
        {
            var before = idx == 0 || !char.IsLetter(haystack[idx - 1]);
            var end = idx + word.Length;
            var after = end >= haystack.Length || !char.IsLetter(haystack[end]);
            if (before && after) return true;
            idx = end;
        }
        return false;
    }

    /// <summary>Edit distance between two strings.</summary>
    public static int Levenshtein(string a, string b)
    {
        var n = a.Length;
        var m = b.Length;
        if (n == 0) return m;
        if (m == 0) return n;

        var prev = new int[m + 1];
        var curr = new int[m + 1];
        for (var j = 0; j <= m; j++) prev[j] = j;

        for (var i = 1; i <= n; i++)
        {
            curr[0] = i;
            for (var j = 1; j <= m; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(prev[j] + 1, curr[j - 1] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[m];
    }

    /// <summary>Similarity in [0,1] from Levenshtein distance over already-folded strings.</summary>
    public static double Ratio(string a, string b)
    {
        if (a.Length == 0 && b.Length == 0) return 1.0;
        if (a.Length == 0 || b.Length == 0) return 0.0;
        if (a == b) return 1.0;
        var maxLen = Math.Max(a.Length, b.Length);
        return 1.0 - (double)Levenshtein(a, b) / maxLen;
    }

    /// <summary>Base-title similarity (feat./remaster/edition decoration ignored).</summary>
    public static double TitleSimilarity(string? a, string? b)
        => Ratio(AnalyzeTitle(a).Base, AnalyzeTitle(b).Base);

    /// <summary>Album similarity with edition suffixes stripped (AlbumTitleNormalizer) and the
    /// raw titles compared too, so "Discovery (Deluxe)" matches "Discovery" and a genuinely
    /// suffixed title still matches itself exactly.</summary>
    public static double AlbumSimilarity(string? a, string? b)
    {
        var raw = Ratio(Fold(a), Fold(b));
        // AlbumTitleNormalizer also drops iTunes' " - Single" / " - EP" naming. A match only
        // after stripping editions ranks just under an exact one, so "Album" prefers "Album"
        // over "Album (Drumless Edition)".
        var norm = Ratio(Fold(AlbumTitleNormalizer.Normalize(a)), Fold(AlbumTitleNormalizer.Normalize(b)));
        return Math.Max(raw, norm * 0.97);
    }

    /// <summary>Individual credited names: "A feat. B &amp; C" → [A, B, C] (folded). The
    /// Settings "keep together" names stay whole, so "Earth, Wind &amp; Fire" is not read as
    /// a band called "Earth" (CandidateMerger compares primary names).</summary>
    public static IReadOnlyList<string> SplitArtists(string? artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return Array.Empty<string>();
        return Noctis.Models.ArtistCredit.SplitAroundProtected(artist, gap => ArtistSeparators().Split(gap))
            .Select(Fold)
            .Where(s => s.Length > 0)
            .Distinct()
            .ToList();
    }

    /// <summary>
    /// Artist similarity: the whole credit compared, or the best primary-name pairing — so
    /// "Daft Punk" matches "Daft Punk feat. Pharrell Williams" and "Beyonce" matches "Beyoncé".
    /// </summary>
    public static double ArtistSimilarity(string? a, string? b)
    {
        var whole = Ratio(Fold(a), Fold(b));
        var na = SplitArtists(a);
        var nb = SplitArtists(b);
        if (na.Count == 0 || nb.Count == 0) return whole;
        // Primary names carry most of the identity; any other overlap is a weaker signal.
        var primary = Ratio(na[0], nb[0]);
        var best = 0.0;
        foreach (var x in na)
            foreach (var y in nb)
                best = Math.Max(best, Ratio(x, y));
        return Math.Max(whole, Math.Max(primary, best * 0.9));
    }

    /// <summary>Uppercase/hyphen-insensitive ISRC compare ("GB-DUW-00-00053" == "GBDUW0000053").</summary>
    public static bool SameIsrc(string? a, string? b)
    {
        var x = NormalizeCode(a);
        var y = NormalizeCode(b);
        return x.Length >= 12 && x == y;
    }

    /// <summary>Barcode compare ignoring leading zeros (UPC-A vs EAN-13 of the same code).</summary>
    public static bool SameBarcode(string? a, string? b)
    {
        var x = NormalizeCode(a).TrimStart('0');
        var y = NormalizeCode(b).TrimStart('0');
        return x.Length >= 8 && x == y;
    }

    public static string NormalizeCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code)) return string.Empty;
        var sb = new StringBuilder(code.Length);
        foreach (var ch in code)
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToUpperInvariant(ch));
        return sb.ToString();
    }

    /// <summary>Duration closeness in [0,1]: within 2 s is the same edit, beyond 30 s is not.</summary>
    public static double DurationScore(TimeSpan a, TimeSpan b)
    {
        var d = Math.Abs((a - b).TotalSeconds);
        if (d <= 2) return 1.0;
        if (d <= 5) return 0.85;
        if (d <= 10) return 0.6;
        if (d <= 30) return 0.25;
        return 0.0;
    }

    /// <summary>Parses "yyyy", "yyyy-MM", "yyyy-MM-dd" or an ISO timestamp into the contract's date
    /// text and year. Returns ("", null) for anything else.</summary>
    public static (string Date, int? Year) ParseDate(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length < 4) return (string.Empty, null);
        if (!int.TryParse(value.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var year) || year < 1000)
            return (string.Empty, null);
        var date = value.Length >= 10 && value[4] == '-' && value[7] == '-' ? value[..10]
                 : value.Length >= 7 && value[4] == '-' ? value[..7]
                 : value[..4];
        // Deezer reports unknown dates as "0000-00-00"; MusicBrainz never does, but guard anyway.
        if (date.EndsWith("-00-00", StringComparison.Ordinal)) date = date[..4];
        else if (date.EndsWith("-00", StringComparison.Ordinal)) date = date[..7];
        return (date, year);
    }
}
