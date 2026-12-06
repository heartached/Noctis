using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Noctis.Models;
using Noctis.Services.MetadataSearch;

namespace Noctis.Services;

/// <summary>How a suggested song matched the album (GitHub #282).</summary>
[Flags]
public enum AlbumSongMatchKind
{
    None = 0,
    /// <summary>Its title shares the words of a song title on the album.</summary>
    Title = 1,
    /// <summary>The album it is on now shares the words of the album's name.</summary>
    Album = 2,
}

/// <summary>
/// GitHub #282 "Add songs to this album": which library songs to suggest for an album. A song
/// is suggested when its title shares at least half of its words with the title of a song on
/// the album, or the name of the album it is on now shares at least half of its words with the
/// album's name. The issue's examples: on "After Hours" (with "Blinding Lights"), the single
/// "Blinding Lights: Afro Remix" (its title) and any song of "After Hours Deluxe Version" (its
/// album) are suggested.
///
/// <para>The rule, exactly (<see cref="Words"/>, <see cref="Similarity(IReadOnlyCollection{string}, IReadOnlyCollection{string})"/>):</para>
/// <list type="bullet">
/// <item>Featured-artist credits go ("(feat. X)", "feat. X"), and so does a version or edition
/// suffix: a bracketed part, or the part after " - ", ": " or "~", that names a version
/// ("(Deluxe)", ": Afro Remix", "(Original Motion Picture Soundtrack)", "(アカペラver.)"). A bracket
/// that does not name one stays part of the name ("(Don't Fear) The Reaper").</item>
/// <item>Words are folded: width (NFKC), case, the accents of Latin, Greek and Cyrillic letters
/// ("Beyoncé" = "beyonce") and the vowel points of Arabic and Hebrew; apostrophes join
/// ("Don't" = "dont"); any other punctuation splits. The marks of Indic and other scripts are
/// part of their letters (a Malayalam vowel sign never splits or vanishes from a word).</item>
/// <item>Scripts written without spaces (Chinese, Japanese kana and kanji, Thai, Lao, Khmer,
/// Myanmar) have no words to split on: each run counts as its overlapping two-character pairs
/// ("夜に駆ける" = 夜に, に駆, 駆け, ける), a one-character run as that character.</item>
/// <item>Filler words (the, a, of, and, feat, the common articles of a few European languages)
/// and the edition words left outside a suffix (deluxe, edition, version, remix ...) do not
/// count, unless nothing else is left ("The The" still has a word).</item>
/// <item>The share is measured against the LONGER of the two names: shared words / the larger
/// word count, so a long title does not match a short one only because it contains it all,
/// and a short one does not match because it is contained.</item>
/// <item>At least two shared words, unless both names have the same words: a single shared word
/// ("Love" in "Crazy in Love", "Lights" in "Northern Lights") is not a match, so one-word names
/// and common words do not flood the list; "Love" still matches "Love (Live)".</item>
/// </list>
/// Pure and thread-safe: <see cref="Suggest"/> runs off the UI thread.
/// </summary>
public static partial class AlbumSongMatcher
{
    /// <summary>The issue's "minimum 50 percent".</summary>
    public const double Threshold = 0.5;

    /// <summary>At most this many suggestions, best first (the search box finds the rest).</summary>
    public const int MaxSuggestions = 200;

    // Words that mark a suffix segment as a version or edition of the name, not part of it.
    private static readonly HashSet<string> VersionWords = new(StringComparer.Ordinal)
    {
        "remix", "remixes", "remixed", "mix", "edit", "version", "ver", "remaster", "remastered",
        "live", "acoustic", "instrumental", "acapella", "cappella", "capella", "karaoke", "demo",
        "unplugged", "extended", "radio", "club", "dub", "reprise", "deluxe", "edition", "expanded",
        "anniversary", "bonus", "explicit", "clean", "mono", "stereo", "single", "ep", "original",
        "soundtrack", "ost", "score", "slowed", "sped", "reverb", "nightcore", "remake",
    };

    // Edition words that only decorate a name even outside a suffix ("After Hours Deluxe Version").
    // Not "live", "mix", "edit", "acoustic": those are ordinary title words too ("Live Forever").
    private static readonly HashSet<string> EditionWords = new(StringComparer.Ordinal)
    {
        "deluxe", "edition", "version", "ver", "remaster", "remastered", "expanded", "anniversary",
        "bonus", "explicit", "remix", "remixes", "remixed", "single", "ep",
    };

    // Words that say nothing about which song or album it is.
    private static readonly HashSet<string> FillerWords = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "of", "and", "or", "in", "on", "at", "to", "for", "from", "by", "with",
        "feat", "ft", "featuring", "vs", "is", "my", "me", "you", "your", "it",
        "le", "la", "les", "l", "el", "los", "las", "de", "del", "des", "du", "der", "das", "und", "et",
    };

    // Bracketed parts, the bracket kinds MatchText knows (GitHub #263, #288).
    [GeneratedRegex(@"[\(\[（［【](?<s>[^\)\]）］】]*)[\)\]）］】]|<(?<s>[^<>]*)>|＜(?<s>[^＜＞]*)＞|〔(?<s>[^〔〕]*)〕", RegexOptions.CultureInvariant)]
    private static partial Regex BracketSegment();

    // The last " - ", ": " or "~" part: "Blinding Lights: Afro Remix", "Song - Live".
    [GeneratedRegex(@"(?:\s+[-–—－―]\s+|\s*[:：]\s+|\s*[~～〜]\s*)(?<s>[^-–—－―:：~～〜]+?)[\s~～〜\-–—]*$", RegexOptions.CultureInvariant)]
    private static partial Regex TrailingSegment();

    /// <summary>The words <paramref name="text"/> is compared by (see the class notes), distinct,
    /// in order. Empty for a blank name.</summary>
    public static IReadOnlyList<string> Words(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        var s = StripSuffixes(MatchText.StripFeaturing(text));
        var raw = Tokenize(s);
        if (raw.Count == 0) raw = Tokenize(text); // all of it was a suffix ("(Live)")
        if (raw.Count == 0) return Array.Empty<string>();

        var kept = raw.Where(w => !FillerWords.Contains(w.Text) && !EditionWords.Contains(w.Text)).ToList();
        if (kept.Count == 0) kept = raw.Where(w => !FillerWords.Contains(w.Text)).ToList();
        if (kept.Count == 0) kept = raw;
        return kept.Select(w => w.Text).Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Shared words over the larger word count; 0 when fewer than two words are shared and
    /// the two sets differ. In [0, 1].</summary>
    public static double Similarity(IReadOnlyCollection<string> a, IReadOnlyCollection<string> b)
    {
        if (a.Count == 0 || b.Count == 0) return 0;
        var small = a.Count <= b.Count ? a : b;
        var large = ReferenceEquals(small, a) ? b : a;
        var set = large as ISet<string> ?? new HashSet<string>(large, StringComparer.Ordinal);
        var shared = small.Count(set.Contains);
        return Score(shared, a.Count, b.Count);
    }

    /// <summary><see cref="Similarity(IReadOnlyCollection{string}, IReadOnlyCollection{string})"/> of two names.</summary>
    public static double Similarity(string? a, string? b) => Similarity(Words(a), Words(b));

    /// <summary>True when the two names match by the issue's 50 % rule.</summary>
    public static bool IsMatch(string? a, string? b) => Similarity(a, b) >= Threshold;

    private static double Score(int shared, int countA, int countB)
    {
        if (shared == 0) return 0;
        // Two equal sets (every word shared) always match; otherwise two shared words at least.
        if (shared < 2 && !(shared == countA && shared == countB)) return 0;
        return (double)shared / Math.Max(countA, countB);
    }

    /// <summary>One suggested song: how well and how it matched, and whether it shares an artist
    /// with the album (ranked first among equals).</summary>
    public sealed record Suggestion(Track Track, double Score, AlbumSongMatchKind Kind, bool SharesArtist);

    /// <summary>
    /// The songs of <paramref name="library"/> to suggest for <paramref name="album"/>, best first:
    /// score, then a shared artist, then a title match before an album-name match, then album and
    /// track order. Songs on the album (its own and those it lists from another album) are never
    /// suggested. At most <paramref name="max"/>. Cancellable; one pass over the library with an
    /// index of the album's title words, so a 50,000-song library takes well under a second.
    /// </summary>
    public static List<Suggestion> Suggest(Album album, IReadOnlyList<Track> library, int max = MaxSuggestions,
        CancellationToken ct = default)
    {
        var result = new List<Suggestion>();
        if (album == null || library == null || library.Count == 0 || max <= 0) return result;

        var onAlbum = new HashSet<Guid>(album.Tracks.Select(t => t.Id));
        foreach (var t in album.EditionTracks) onAlbum.Add(t.Id);

        // The album's song titles, indexed by word: a candidate's words find the titles they
        // share without comparing it with every title.
        var refs = new List<int>();
        var index = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var seenTitles = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in album.EditionTracks.Count > 0 ? album.EditionTracks : album.Tracks)
        {
            var words = Words(t.Title);
            if (words.Count == 0 || !seenTitles.Add(string.Join('\u0001', words))) continue;
            var id = refs.Count;
            refs.Add(words.Count);
            foreach (var w in words)
            {
                if (!index.TryGetValue(w, out var list)) index[w] = list = new List<int>(1);
                list.Add(id);
            }
        }
        var albumWords = Words(album.Name);
        var albumArtists = ArtistKeys(album.Artist, album.Tracks);

        var albumScores = new Dictionary<string, double>(StringComparer.Ordinal);
        var shared = new int[refs.Count];
        var touched = new List<int>();
        for (var i = 0; i < library.Count; i++)
        {
            if ((i & 1023) == 0) ct.ThrowIfCancellationRequested();
            var track = library[i];
            if (track == null || onAlbum.Contains(track.Id) || track.AlbumId == album.Id) continue;

            var titleScore = 0.0;
            if (refs.Count > 0)
            {
                var words = Words(track.Title);
                foreach (var w in words)
                {
                    if (!index.TryGetValue(w, out var hits)) continue;
                    foreach (var r in hits)
                    {
                        if (shared[r]++ == 0) touched.Add(r);
                    }
                }
                foreach (var r in touched)
                {
                    titleScore = Math.Max(titleScore, Score(shared[r], words.Count, refs[r]));
                    shared[r] = 0;
                }
                touched.Clear();
            }

            var name = track.Album ?? string.Empty;
            if (!albumScores.TryGetValue(name, out var albumScore))
                albumScores[name] = albumScore = albumWords.Count == 0 ? 0 : Similarity(Words(name), albumWords);

            var kind = (titleScore >= Threshold ? AlbumSongMatchKind.Title : 0)
                       | (albumScore >= Threshold ? AlbumSongMatchKind.Album : 0);
            if (kind == AlbumSongMatchKind.None) continue;
            var sharesArtist = albumArtists.Count > 0 && ArtistKeys(track.AlbumArtist, null).Concat(ArtistKeys(track.Artist, null)).Any(albumArtists.Contains);
            result.Add(new Suggestion(track, Math.Max(titleScore, albumScore), kind, sharesArtist));
        }

        ct.ThrowIfCancellationRequested();
        result.Sort(Rank);
        if (result.Count > max) result.RemoveRange(max, result.Count - max);
        return result;
    }

    private static int Rank(Suggestion x, Suggestion y)
    {
        var c = y.Score.CompareTo(x.Score);
        if (c != 0) return c;
        c = y.SharesArtist.CompareTo(x.SharesArtist);
        if (c != 0) return c;
        c = y.Kind.HasFlag(AlbumSongMatchKind.Title).CompareTo(x.Kind.HasFlag(AlbumSongMatchKind.Title));
        if (c != 0) return c;
        c = string.Compare(x.Track.Album, y.Track.Album, StringComparison.CurrentCultureIgnoreCase);
        if (c != 0) return c;
        c = Math.Max(1, x.Track.DiscNumber).CompareTo(Math.Max(1, y.Track.DiscNumber));
        if (c != 0) return c;
        c = x.Track.TrackNumber.CompareTo(y.Track.TrackNumber);
        return c != 0 ? c : string.Compare(x.Track.Title, y.Track.Title, StringComparison.CurrentCultureIgnoreCase);
    }

    // The folded credited names of an album or song ("A feat. B & C" = a, b, c).
    private static HashSet<string> ArtistKeys(string? credit, IEnumerable<Track>? tracks)
    {
        var keys = new HashSet<string>(MatchText.SplitArtists(credit), StringComparer.Ordinal);
        if (tracks != null)
            foreach (var t in tracks) keys.UnionWith(MatchText.SplitArtists(t.Artist));
        keys.Remove(MatchText.Fold("Unknown Artist"));
        keys.Remove(MatchText.Fold("Various Artists"));
        return keys;
    }

    // ── Suffixes ──

    private static string StripSuffixes(string s)
    {
        s = BracketSegment().Replace(s, m => NamesVersion(m.Groups["s"].Value) ? " " : m.Value);
        for (var i = 0; i < 3; i++)
        {
            var m = TrailingSegment().Match(s);
            if (!m.Success || m.Index == 0 || string.IsNullOrWhiteSpace(s[..m.Index]) || !NamesVersion(m.Groups["s"].Value)) break;
            s = s[..m.Index];
        }
        return s;
    }

    // True when a suffix segment names a version or edition: one of its words is a version word,
    // after the Japanese / Chinese version words are read as theirs ("アカペラver." = "acapella ver").
    private static bool NamesVersion(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return false;
        var read = MatchText.ReadVersionWords(segment.Normalize(NormalizationForm.FormKC).ToLowerInvariant());
        if (read.Contains("伴奏", StringComparison.Ordinal)) return true;
        foreach (var w in Tokenize(read))
            if (VersionWords.Contains(w.Text)) return true;
        // "a cappella" in two words, "ver." glued to a non-Latin word ("アカペラver.").
        return Regex.IsMatch(read, @"(?<![a-z])(?:a\s+cc?app?ella|ver\.?)(?![a-z])", RegexOptions.CultureInvariant);
    }

    // ── Words ──

    private readonly record struct Word(string Text, bool Spaced);

    // Splits folded text into words; runs of a script without spaces become character pairs.
    private static List<Word> Tokenize(string text)
    {
        var words = new List<Word>();
        string norm;
        try { norm = text.Normalize(NormalizationForm.FormKC); }
        catch (ArgumentException) { norm = text; }

        var sb = new StringBuilder();
        var unspaced = false; // the run in sb is of a script without spaces
        void Flush()
        {
            if (sb.Length == 0) return;
            if (!unspaced) words.Add(new Word(sb.ToString(), true));
            else AddPairs(sb.ToString(), words);
            sb.Clear();
        }

        foreach (var ch in norm)
        {
            if (ch is '\'' or '’' or '‘' or 'ʼ' or '`' or '´') continue; // "Don't" = "dont"
            if (ch == 'ـ') continue; // Arabic tatweel (stretching)
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            var isMark = cat is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
            if (!char.IsLetterOrDigit(ch) && !isMark)
            {
                Flush();
                continue;
            }
            if (isMark)
            {
                // Arabic / Hebrew points fold away; marks of other scripts stay with their letter.
                if (IsPointedScript(ch)) continue;
                if (sb.Length > 0) sb.Append(ch);
                continue;
            }

            if (ch < '԰')
            {
                // Latin, Greek, Cyrillic: lower case without accents ("é" = "e").
                var lower = char.ToLowerInvariant(ch);
                var plain = lower.ToString().Normalize(NormalizationForm.FormD);
                if (unspaced) Flush();
                unspaced = false;
                foreach (var p in plain)
                    if (CharUnicodeInfo.GetUnicodeCategory(p) != UnicodeCategory.NonSpacingMark) sb.Append(p);
                continue;
            }

            var noSpaces = IsUnspacedScript(ch);
            if (noSpaces != unspaced) Flush();
            unspaced = noSpaces;
            sb.Append(char.ToLowerInvariant(ch));
        }
        Flush();
        return words;
    }

    private static void AddPairs(string run, List<Word> words)
    {
        // Pairs of text elements, so a Thai vowel mark stays with its consonant.
        var elements = new List<string>();
        var e = StringInfo.GetTextElementEnumerator(run);
        while (e.MoveNext()) elements.Add((string)e.Current);
        if (elements.Count == 1)
        {
            words.Add(new Word(elements[0], false));
            return;
        }
        for (var i = 0; i + 1 < elements.Count; i++)
            words.Add(new Word(elements[i] + elements[i + 1], false));
    }

    private static bool IsPointedScript(char ch) =>
        ch is >= '֐' and <= 'ۿ' or >= 'ݐ' and <= 'ݿ' or >= 'ࢠ' and <= 'ࣿ';

    private static bool IsUnspacedScript(char ch) =>
        ch is >= '぀' and <= 'ヿ'      // Hiragana, Katakana
            or >= 'ㇰ' and <= 'ㇿ'     // Katakana extensions
            or >= '㐀' and <= '䶿'     // CJK extension A
            or >= '一' and <= '鿿'     // CJK unified ideographs
            or >= '豈' and <= '﫿'     // CJK compatibility ideographs
            or >= '฀' and <= '໿'     // Thai, Lao
            or >= 'က' and <= '႟'     // Myanmar
            or >= 'ក' and <= '៿'     // Khmer
            || char.IsSurrogate(ch);           // CJK extensions B+ (and other astral letters)
}
