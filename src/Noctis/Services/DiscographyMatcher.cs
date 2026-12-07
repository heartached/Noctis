using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Noctis.Helpers;
using Noctis.Services.MetadataSearch;

namespace Noctis.Services;

/// <summary>
/// GitHub #277: which of the artist's releases on Deezer are NOT in the library. A tile that
/// says "not in your library" for something the user owns is the worst outcome, so every doubt
/// is read as owned. Titles are compared on a folded base (<see cref="Key"/>):
/// <list type="bullet">
/// <item>Edition and version words go, in brackets, after a dash or colon, or at the end:
/// "(Deluxe Edition)", "(Remastered 2011)", "[Expanded]", " - Single", " - EP",
/// "(Bonus Track Version)", "25th Anniversary", "Super Deluxe Edition" (the app's own "Other
/// Versions" rules, <see cref="AlbumTitle.NormalizeForEdition"/>, plus the search's
/// <see cref="AlbumTitleNormalizer"/> and a tail of edition words). "(Live)" stays: a live
/// album is another release.</item>
/// <item>Then folded: width, case, diacritics, punctuation and spacing, "&amp;" as "and", "Vol." as
/// "Volume", "Pt." as "Part" (<see cref="MatchText.Fold"/>). Other scripts keep their letters; a
/// title made only of symbols ("÷", "+") is compared as written.</item>
/// </list>
/// A release is owned when its key is the key of any of the artist's releases in the library,
/// of any kind (a local "single" may be a partly downloaded album, Album.ReleaseType counts the
/// files), or a "Thriller 40" / "Bad 25" style anniversary reissue of one. A single or EP is
/// also owned when its title is a song of the artist the library has ("Billie Jean", "Get Lucky
/// (Radio Edit)"): the song is there. Deezer's own duplicates (editions, remasters, clean and
/// explicit) fold to one tile per key and group, the plain-titled one, else the earliest.
/// Pure and thread-safe.
/// </summary>
public static partial class DiscographyMatcher
{
    /// <summary>The releases the library lacks: Albums (albums and compilations) and Singles &amp;
    /// EPs, each newest first.</summary>
    public sealed record Gaps(IReadOnlyList<DiscographyRelease> Albums, IReadOnlyList<DiscographyRelease> Singles)
    {
        public static readonly Gaps None = new(Array.Empty<DiscographyRelease>(), Array.Empty<DiscographyRelease>());
        public int Count => Albums.Count + Singles.Count;
    }

    /// <summary>Compares Deezer's list with the titles of the artist's releases in the library and
    /// of the artist's songs.</summary>
    public static Gaps Missing(
        IReadOnlyList<DiscographyRelease> deezer,
        IEnumerable<string?> ownedReleaseTitles,
        IEnumerable<string?> ownedSongTitles)
    {
        if (deezer.Count == 0) return Gaps.None;
        var owned = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in ownedReleaseTitles)
        {
            var key = Key(t);
            if (key.Length > 0) owned.Add(key);
        }

        // Song bases only for the singles there are (titles fold once per song).
        HashSet<string>? songs = null;
        if (deezer.Any(r => r.IsSingleOrEp))
        {
            songs = new HashSet<string>(StringComparer.Ordinal);
            foreach (var t in ownedSongTitles)
            {
                var b = SongKey(t);
                if (b.Length > 0) songs.Add(b);
            }
        }

        // One tile per key and group: the plain-titled edition, else the earliest.
        var picked = new Dictionary<(string Key, bool Single), (DiscographyRelease Release, bool Plain, int Order)>();
        var order = 0;
        foreach (var r in deezer)
        {
            order++;
            var key = Key(r.Title);
            if (key.Length == 0) continue;
            if (IsOwned(r, key, owned, songs)) continue;
            var plain = IsPlainTitle(r.Title, key);
            var slot = (key, r.IsSingleOrEp);
            if (!picked.TryGetValue(slot, out var best) || Better(r, plain, best.Release, best.Plain))
                picked[slot] = (r, plain, best.Release == null ? order : Math.Min(order, best.Order));
        }

        List<DiscographyRelease> Group(bool singles) => picked
            .Where(p => p.Key.Single == singles)
            .Select(p => p.Value)
            .OrderByDescending(p => SortDate(p.Release))
            .ThenBy(p => p.Order)
            .Select(p => p.Release)
            .ToList();

        return new Gaps(Group(false), Group(true));
    }

    private static bool IsOwned(DiscographyRelease r, string key, HashSet<string> owned, HashSet<string>? songs)
    {
        if (owned.Contains(key)) return true;
        if (AnniversaryBase(r.Title) is { Length: > 0 } baseKey && owned.Contains(baseKey)) return true;
        if (r.IsSingleOrEp && songs != null)
        {
            if (songs.Contains(key)) return true;
            var song = SongKey(r.Title);
            if (song.Length > 0 && songs.Contains(song)) return true;
        }
        return false;
    }

    /// <summary>Plain title first; between two of the same kind, the earliest date (an unknown
    /// date loses); otherwise the one met first stays.</summary>
    private static bool Better(DiscographyRelease candidate, bool candidatePlain, DiscographyRelease current, bool currentPlain)
    {
        if (candidatePlain != currentPlain) return candidatePlain;
        var a = SortDate(candidate);
        var b = SortDate(current);
        if (a == DateTime.MinValue) return false;
        return b == DateTime.MinValue || a < b;
    }

    /// <summary>The release date for ordering; MinValue when unknown.</summary>
    internal static DateTime SortDate(DiscographyRelease r)
    {
        var d = r.ReleaseDate;
        if (d.Length >= 10 && DateTime.TryParseExact(d[..10], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var full))
            return full;
        return r.Year is > 0 and < 10000 ? new DateTime(r.Year, 1, 1) : DateTime.MinValue;
    }

    /// <summary>True when nothing but featured credits or spacing came off the title.</summary>
    private static bool IsPlainTitle(string title, string key)
        => Fold(MatchText.StripFeaturing(title.Normalize(NormalizationForm.FormKC))) == key;

    // ── Keys ──

    /// <summary>The folded base of a release title; empty only for an empty title.</summary>
    public static string Key(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var original = InnerFeaturing().Replace(title.Normalize(NormalizationForm.FormKC), "${open}${keep}${close}").Trim();
        var folded = Fold(BaseTitle(original));
        if (folded.Length == 0) folded = Fold(original);
        // "÷", "+", "=": no letters at all; compared as written (never all as one empty key).
        return folded.Length > 0 ? folded : Regex.Replace(original.ToLowerInvariant(), @"\s+", string.Empty);
    }

    /// <summary>The title with every edition / version decoration taken off, not folded.</summary>
    internal static string BaseTitle(string title)
    {
        var s = title;
        for (var i = 0; i < 4; i++)
        {
            var prev = s;
            s = AlbumTitle.NormalizeForEdition(s);
            s = AlbumTitleNormalizer.Normalize(s);
            s = StripEditionTail(s);
            if (s == prev) break;
        }
        return s;
    }

    /// <summary>A song title's base (featured credits and version segments off, folded), the
    /// search's own rule (<see cref="MatchText.AnalyzeTitle(string?)"/>).</summary>
    internal static string SongKey(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        return MatchText.AnalyzeTitle(InnerFeaturing().Replace(title.Normalize(NormalizationForm.FormKC), "${open}${keep}${close}")).Base;
    }

    // A credit after the version inside one bracket: "(Radio Edit - feat. X and Y)" reads as
    // "(Radio Edit)" (the search's feat. rules only take a bracket that starts with it).
    [GeneratedRegex(@"(?<open>[\(\[])(?<keep>[^\)\]]*?\S)\s*[-–—,]?\s+(?:feat\.?|ft\.?|featuring)\s[^\)\]]*(?<close>[\)\]])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InnerFeaturing();

    /// <summary>"Thriller 40", "Bad 25": the base key of an anniversary reissue named by a round
    /// number of years; empty for any other title ("Blink 182", "Greatest Hits 2").</summary>
    internal static string AnniversaryBase(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var m = AnniversaryNumber().Match(BaseTitle(title.Normalize(NormalizationForm.FormKC).Trim()));
        if (!m.Success || !int.TryParse(m.Groups["n"].Value, out var n)) return string.Empty;
        if (n < 10 || n > 100 || n % 5 != 0) return string.Empty;
        return Fold(m.Groups["base"].Value);
    }

    [GeneratedRegex(@"^(?<base>.*\p{L}.*?)\s+(?<n>\d{2,3})$", RegexOptions.CultureInvariant)]
    private static partial Regex AnniversaryNumber();

    /// <summary>Lower-case letters and digits, diacritics off, "&amp;" as "and", "Vol." as
    /// "Volume", "Pt." as "Part".</summary>
    internal static string Fold(string s)
    {
        var words = WordSplit().Split(s.ToLowerInvariant());
        for (var i = 0; i < words.Length; i++)
            words[i] = words[i] switch { "vol" => "volume", "pt" => "part", _ => words[i] };
        return MatchText.Fold(string.Join(" ", words));
    }

    [GeneratedRegex(@"[\s.]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordSplit();

    // Words that end a title only to name its edition ("Bad 25th Anniversary", "1989 Deluxe",
    // "Thriller 25 Super Deluxe Edition", "Remastered 2011"). The tail must hold one of these;
    // words such as "Special" or "Limited" may sit before one but never end the title alone
    // ("Something Special" stays).
    private static readonly HashSet<string> TailEditionWords = new(StringComparer.Ordinal)
    {
        "deluxe", "edition", "expanded", "remaster", "remastered", "anniversary", "reissue", "reissued",
    };

    private static readonly HashSet<string> TailLeadWords = new(StringComparer.Ordinal)
    {
        "super", "special", "limited", "collector's", "collectors", "collector", "bonus", "legacy",
        "platinum", "definitive", "complete", "tour", "anniversary", "edition", "deluxe",
    };

    /// <summary>Takes a tail of edition words off the end of a title (never all of it).</summary>
    internal static string StripEditionTail(string s)
    {
        var words = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2) return s;
        var cut = words.Length;
        var sawEdition = false;
        // From the end: edition words, the words that lead into them ("Super Deluxe"), and the
        // year or ordinal of the edition ("Remastered 2011", "25th Anniversary"). A plain number
        // is part of the title and stops the tail: "Thriller 25 Super Deluxe Edition" keeps
        // "Thriller 25" (the anniversary rule reads that one), "Vol. 2 Deluxe" keeps "Vol. 2".
        for (var i = words.Length - 1; i >= 1; i--)
        {
            var w = words[i].Trim(',', '-', '–', '—', ':', '.').ToLowerInvariant();
            if (TailEditionWords.Contains(w)) { sawEdition = true; cut = i; continue; }
            if (IsEditionNumber(w) && (sawEdition || i == words.Length - 1)) { cut = i; continue; }
            if (sawEdition && TailLeadWords.Contains(w)) { cut = i; continue; }
            break;
        }
        if (!sawEdition || cut == 0) return s;
        return string.Join(' ', words, 0, cut).TrimEnd(',', '-', '–', '—', ':', ' ');
    }

    /// <summary>"2011", "25th", "1st": a year or an ordinal, as editions are numbered.</summary>
    private static bool IsEditionNumber(string w)
    {
        if (w.Length == 0 || !char.IsDigit(w[0])) return false;
        var digits = w.Length - w.TrimStart('0', '1', '2', '3', '4', '5', '6', '7', '8', '9').Length;
        var rest = w[digits..];
        return rest is "st" or "nd" or "rd" or "th" || (rest.Length == 0 && digits == 4);
    }
}
