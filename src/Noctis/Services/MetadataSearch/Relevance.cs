using System.Text.RegularExpressions;

namespace Noctis.Services.MetadataSearch;

/// <summary>
/// Which search results are listed at all (owner 11-30: "only the correct track title and
/// artist … the track title and artist title is getting me results from other artists and
/// track titles that aren't even accurate"). The providers' free-text searches return the
/// artist's other songs and other artists' songs with a similar name (live: "Difficult" by
/// Gracie Abrams listed "Lost in It", "Hit the Wall", Aerosmith's "Dream On"); the score
/// ranked them low but still showed them. A result is listed only when:
///   track scope: its title is the searched title (case, punctuation, apostrophes,
///     diacritics, bracketed versions, "- Remastered" suffixes and feat. credits aside; a
///     classical movement title "Suite bergamasque, L. 75: III. Clair de lune" names
///     "Clair de lune"), and, when an artist is searched, that artist is the result's artist
///     or one of its credited artists (featured in the title included) — on a compilation
///     that is the track artist;
///   album scope: its album is the searched album (edition suffixes aside) and the searched
///     album artist is its artist;
///   or it carries the file's own ISRC or barcode (an exact identifier match).
/// Thresholds from the 25-song bench (MetadataSearchBenchTests, 575 rows before filtering):
/// every right row in the searched script scored 1.0 on title and on artist; the closest
/// wrong ones scored 0.64 on title with the right artist ("Bohemian Rhapsody / Radio Ga Ga
/// (Live at Wembley…)") and 0.80 on artist with the right title ("Intro" by "The Ex" for
/// "The xx"). 0.85 leaves room for a one-letter slip in a longer name.
/// </summary>
public static partial class Relevance
{
    public const double TitleThreshold = 0.85;
    public const double ArtistThreshold = 0.85;

    public static bool IsMatch(MetadataQuery q, MetadataCandidate c)
    {
        if (q.AlbumScope)
        {
            if (q.Album.Trim().Length > 0 && !MatchText.SameBarcode(q.Barcode, c.Barcode)
                && MatchText.AlbumSimilarity(q.Album, c.Album) < TitleThreshold)
                return false;
            var albumArtist = q.AlbumArtist.Length > 0 ? q.AlbumArtist : q.Artist;
            var cArtist = c.AlbumArtist.Length > 0 ? c.AlbumArtist : c.Artist;
            return ArtistMatches(albumArtist, cArtist, string.Empty)
                   || (c.AlbumArtist.Length > 0 && ArtistMatches(albumArtist, c.Artist, string.Empty));
        }

        if (q.Isrc.Length > 0 && MatchText.SameIsrc(q.Isrc, c.Isrc)) return true;
        var titleOk = TitleMatches(q.Title, c.Title);
        // The barcode names the release; on it, the track is the one with this title or number.
        if (MatchText.SameBarcode(q.Barcode, c.Barcode)
            && (titleOk || (q.TrackNumber is > 0 && c.TrackNumber == q.TrackNumber && (q.DiscNumber ?? 1) == (c.DiscNumber ?? 1))))
            return true;
        if (!titleOk) return false;
        var artist = q.Artist.Length > 0 ? q.Artist : q.AlbumArtist;
        return ArtistMatches(artist, c.Artist, c.Title);
    }

    // ── Title ──

    [GeneratedRegex(@"[\(\[（［【][^\)\]）］】]*[\)\]）］】]", RegexOptions.CultureInvariant)]
    private static partial Regex Brackets();

    // " - Remastered 2011", " – Live" … (a spaced dash; "Anti-Hero" keeps its hyphen).
    [GeneratedRegex(@"\s[-–—]\s.*$", RegexOptions.CultureInvariant)]
    private static partial Regex DashTail();

    // Japanese releases wrap the version: "Gurenge -TV version-", "Song ～Piano Ver.～".
    [GeneratedRegex(@"(?:\s+[-–—][^-–—]+[-–—]|\s*[~～〜][^~～〜]+[~～〜])\s*$", RegexOptions.CultureInvariant)]
    private static partial Regex WrappedTail();

    // Movement numbering: "III. ", "No. 3, ", "3. ", "I - ".
    [GeneratedRegex(@"^\s*(?:[IVXLC]+\.?|No\.?\s*\d+[a-z]?|\d+[a-z]?\.?)\s*[,.:\-–]?\s+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex MovementNumber();

    /// <summary>The song's name alone, folded: every bracketed segment, " - " suffix and
    /// feat. credit removed ("Lose Yourself (From "8 Mile" Soundtrack)" → "loseyourself").
    /// A title that is nothing but brackets keeps its text.</summary>
    public static string CoreTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var s = MatchText.StripFeaturing(title);
        s = Brackets().Replace(s, " ");
        s = WrappedTail().Replace(s, string.Empty);
        s = DashTail().Replace(s, string.Empty);
        var core = MatchText.Fold(s);
        return core.Length > 0 ? core : MatchText.Fold(title);
    }

    public static bool TitleMatches(string? query, string? candidate) => TitleScore(query, candidate) >= TitleThreshold;

    /// <summary>0..1: how closely the result's title is the searched one (best of the core
    /// title, the version-aware base title and, for classical, the movement name).</summary>
    public static double TitleScore(string? query, string? candidate)
    {
        var q = CoreTitle(query);
        if (q.Length == 0) return 1.0;
        var c = CoreTitle(candidate);
        if (c.Length == 0) return 0.0;
        var best = Math.Max(MatchText.Ratio(q, c), MatchText.TitleSimilarity(query, candidate));
        // Classical: the movement after the work ("…: III. Clair de lune"), either side; a
        // movement name the source extends ("Clair de lune, CD 82 No. 3") still names it.
        foreach (var part in Movements(candidate))
            best = Math.Max(best, q.Length >= 5 && part.StartsWith(q, StringComparison.Ordinal) ? 1.0 : MatchText.Ratio(q, part));
        foreach (var part in Movements(query))
            best = Math.Max(best, part.Length >= 5 && c.StartsWith(part, StringComparison.Ordinal) ? 1.0 : MatchText.Ratio(part, c));
        return best;
    }

    private static IEnumerable<string> Movements(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) yield break;
        var parts = title.Split(':', '：');
        for (var i = 1; i < parts.Length; i++)
        {
            var core = CoreTitle(MovementNumber().Replace(parts[i], string.Empty));
            if (core.Length > 0) yield return core;
        }
    }

    // ── Artist ──

    [GeneratedRegex(@"[\(\[]\s*(?:feat\.?|ft\.?|featuring|with)\s+([^\)\]]+)[\)\]]|\s(?:feat\.?|ft\.?|featuring)\s+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Featured();

    /// <summary>True when the searched artist (any of its names: "A, B", "A &amp; B", "A feat.
    /// B") is one of the result's credited artists, or the whole credits agree.</summary>
    public static bool ArtistMatches(string? query, string? candidateArtist, string? candidateTitle)
        => ArtistScore(query, candidateArtist, candidateTitle) >= ArtistThreshold;

    /// <summary>0..1: the best agreement between the searched artist's names and the result's
    /// credited ones (1 when no artist is searched).</summary>
    public static double ArtistScore(string? query, string? candidateArtist, string? candidateTitle)
    {
        var want = MatchText.SplitArtists(query);
        if (want.Count == 0) return 1.0;
        var best = MatchText.Ratio(MatchText.Fold(query), MatchText.Fold(candidateArtist));
        var have = MatchText.SplitArtists(candidateArtist).ToList();
        if (!string.IsNullOrEmpty(candidateTitle))
            foreach (Match m in Featured().Matches(candidateTitle))
                have.AddRange(MatchText.SplitArtists(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value));
        foreach (var w in want)
            foreach (var h in have)
                best = Math.Max(best, MatchText.Ratio(w, h));
        return best;
    }

    // ── Look-alike rows ──

    /// <summary>
    /// Drops a result that would show exactly like one ranked above it (same title, artist,
    /// album, year, edition label and clean mark): two releases the row can't tell apart are one choice
    /// to the user (owner 11-30: two identical "Difficult · Gracie Abrams · Good Riddance"
    /// rows). The better-ranked one stays.
    /// </summary>
    public static IEnumerable<MetadataCandidate> WithoutLookAlikes(IEnumerable<MetadataCandidate> ranked, bool albumScope)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var c in ranked)
        {
            var key = albumScope
                ? string.Join("\u0001", MatchText.Fold(c.Album), MatchText.Fold(c.AlbumArtist.Length > 0 ? c.AlbumArtist : c.Artist),
                    c.Year, c.Tracks.Count > 0 ? c.Tracks.Count : c.TrackCount, MatchText.Fold(EditionMatch.Label(c)), c.IsCleanEdition)
                : string.Join("\u0001", MatchText.Fold(c.Title), MatchText.Fold(c.Artist), MatchText.Fold(c.Album),
                    c.Year, MatchText.Fold(EditionMatch.Label(c)), c.IsCleanEdition);
            if (seen.Add(key)) yield return c;
        }
    }
}
