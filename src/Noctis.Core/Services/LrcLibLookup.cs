using System.Text.RegularExpressions;
using Noctis.Models;
using Noctis.Services.MetadataSearch;

namespace Noctis.Services;

/// <summary>
/// LRCLIB's lookup for one track, shared by the desktop lyrics page and the phone: the exact
/// /get and, asked at the same time, the fuzzy /search with every candidate validated against
/// the local track; a richer validated /search answer beats a /get hit that is not word-synced. An instrumental /get answer is returned as is (Instrumental, no
/// lyrics) and never falls through to /search, which would surface a different song's lyrics.
/// A miss is asked once more without a film credit or featured artists (<see cref="SimplifiedQuery"/>).
/// An answer that is not word-synced is asked again under the artist's other spellings
/// (<see cref="AlternateArtists"/>), and a richer answer found there wins.
/// </summary>
public static partial class LrcLibLookup
{
    public static async Task<LrcLibResult?> FetchAsync(
        ILrcLibService lrcLib, string artist, string title, double duration, CancellationToken ct)
    {
        // "Unknown Artist" is the library's placeholder default, not a name —
        // sending it verbatim guarantees a /get miss and poisons /search relevance.
        var hasKnownArtist = !LyricsSearchSelector.IsUnknownArtist(artist);

        // /search is asked alongside /get, not after it: /get's exact hit is often only
        // line-synced while a word-synced entry for the same song sits under another album or
        // length, and only /search lists it (that hit used to end the lookup). Asked together
        // the second request adds no wait; it is dropped when /get is word-synced or instrumental.
        var searchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var search = StartSearch(lrcLib, hasKnownArtist ? artist : "", title, searchCts.Token);

        // /get needs an exact artist match — pointless with the placeholder. An error there
        // (LRCLIB answers 503 "busy" to /get while /search still works) falls through to
        // /search; the error surfaces only when /search fails too.
        LrcLibResult? result = null;
        string? simplifiedArtist = null;
        LyricsProviderException? getError = null;
        if (hasKnownArtist)
        {
            try { result = await lrcLib.GetLyricsAsync(artist, title, duration, ct); }
            catch (LyricsProviderException ex) { getError = ex; }
            catch (OperationCanceledException) { Abandon(search, searchCts); throw; }
        }
        if (result is { Instrumental: true } || LyricsSearchSelector.FormatRank(result) >= LyricsSearchSelector.WordSyncedRank)
        {
            Abandon(search, searchCts);
            if (result is { Instrumental: true }) return result;
        }
        else
        {
            // /search is fuzzy and relevance-ordered; validate candidates
            // against the local track before preferring richer formats.
            List<LrcLibResult> results;
            try { results = await search; }
            catch (LyricsProviderException) when (getError is not null) { throw getError; }
            // /get's own answer stands when only the search for a richer one failed.
            catch (LyricsProviderException) when (result is { HasLyrics: true }) { results = new(); }
            finally { searchCts.Dispose(); }
            var picked = LyricsSearchSelector.PickFromSearchResults(results, artist, title, duration);

            if (result is { HasLyrics: true })
            {
                if (LyricsSearchSelector.FormatRank(picked) > LyricsSearchSelector.FormatRank(result)) result = picked;
            }
            else
            {
                result = picked;
                // Nothing from /search after a /get error is not "no lyrics": /get might have had them.
                if (result is null && getError is not null) throw getError;
                if (result is null)
                {
                    result = await SearchSimplifiedAsync(lrcLib, artist, title, duration, hasKnownArtist, ct);
                    // That search already asked under this artist when the title needed no trimming.
                    var (a, t) = SimplifiedQuery(artist, title);
                    if (t == title) simplifiedArtist = a;
                }
            }
        }
        return hasKnownArtist ? await UpgradeFromAlternatesAsync(lrcLib, result, artist, title, duration, simplifiedArtist, ct) : result;
    }

    /// <summary>The /search as a task even when the service throws before its first await, so
    /// the error lands where the search is awaited, as it did when /search ran after /get.</summary>
    private static Task<List<LrcLibResult>> StartSearch(ILrcLibService lrcLib, string artist, string title, CancellationToken ct)
    {
        try { return lrcLib.SearchLyricsAsync(artist, title, ct); }
        catch (Exception ex) { return Task.FromException<List<LrcLibResult>>(ex); }
    }

    /// <summary>A /search no longer needed: cancelled, its outcome observed (never an unobserved
    /// task exception), its token source disposed once it has finished.</summary>
    private static void Abandon(Task search, CancellationTokenSource cts)
    {
        cts.Cancel();
        _ = search.ContinueWith(t => { _ = t.Exception; cts.Dispose(); },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    /// <summary>
    /// Discord 12-13 (Anonymoussaurus): a song tagged with two artists, or "$uicideboy$", got line-synced
    /// lyrics while LRCLIB had word-synced ones. Its /search returns only entries stored under the
    /// spelling asked for (live 12-13: "luther" by "Kendrick Lamar" 20 results, none word-synced; by
    /// "Kendrick Lamar, SZA" 12 word-synced; "Lamar Avenue" by "$uicideboy$" never lists the entry
    /// stored as "Suicideboys"). So an answer that is not word-synced is asked again under the other
    /// spellings, each hit validated against the song as tagged, and only a richer one replaces it.
    /// No extra request for a plain one-artist name.
    /// </summary>
    private static async Task<LrcLibResult?> UpgradeFromAlternatesAsync(
        ILrcLibService lrcLib, LrcLibResult? result, string artist, string title, double duration,
        string? alreadyAsked, CancellationToken ct)
    {
        if (result is { Instrumental: true }) return result;
        foreach (var alternate in AlternateArtists(artist))
        {
            if (string.Equals(alternate, alreadyAsked, StringComparison.OrdinalIgnoreCase)) continue;
            if (LyricsSearchSelector.FormatRank(result) >= LyricsSearchSelector.WordSyncedRank) break;
            List<LrcLibResult> more;
            try { more = await lrcLib.SearchLyricsAsync(alternate, title, ct); }
            // What was found stays found; with nothing found the error says "not final".
            catch (LyricsProviderException) when (result is not null) { break; }
            var better = LyricsSearchSelector.PickFromSearchResults(more, artist, title, duration);
            if (LyricsSearchSelector.FormatRank(better) > LyricsSearchSelector.FormatRank(result)) result = better;
        }
        return result;
    }

    /// <summary>
    /// The first validated /search answer under the artist's other spellings
    /// (<see cref="AlternateArtists"/>), for a caller that ran its own /get and /search and found
    /// nothing: Edit Info's lyrics search asked only under the tagged name, so a "$uicideboy$" song
    /// found nothing there while the lyrics page showed LRCLIB's lyrics. Null for a plain
    /// one-artist name (no request) or when nothing validates.
    /// </summary>
    public static async Task<LrcLibResult?> SearchAlternatesAsync(
        ILrcLibService lrcLib, string artist, string title, double duration, bool requireSynced, CancellationToken ct = default)
    {
        if (LyricsSearchSelector.IsUnknownArtist(artist)) return null;
        foreach (var alternate in AlternateArtists(artist))
        {
            var more = await lrcLib.SearchLyricsAsync(alternate, title, ct);
            var picked = LyricsSearchSelector.PickFromSearchResults(more, artist, title, duration, requireSynced);
            if (picked is not null) return picked;
        }
        return null;
    }

    /// <summary>Other spellings of a credit worth one more search each, at most two: its first artist
    /// ("Kendrick Lamar, SZA" → "Kendrick Lamar") and its letters-for-symbols form ("$uicideboy$" →
    /// "suicideboys", "P!nk" → "Pink"). Empty for a plain one-artist name.</summary>
    public static IReadOnlyList<string> AlternateArtists(string artist)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { (artist ?? string.Empty).Trim() };
        var alternates = new List<string>(2);
        var first = LyricsSearchSelector.FirstCreditedArtist(artist);
        foreach (var candidate in new[] { first, LetterSpelling(artist ?? string.Empty), LetterSpelling(first) })
        {
            var c = candidate.Trim();
            if (c.Length > 1 && alternates.Count < 2 && seen.Add(c)) alternates.Add(c);
        }
        return alternates;
    }

    /// <summary>"$" next to a letter reads "s", "!" between two letters reads "i" ("Panic! At The
    /// Disco" keeps its mark).</summary>
    internal static string LetterSpelling(string name)
    {
        var chars = name.ToCharArray();
        for (var i = 0; i < chars.Length; i++)
        {
            var before = i > 0 && char.IsLetter(name[i - 1]);
            var after = i + 1 < name.Length && (char.IsLetter(name[i + 1]) || name[i + 1] == '$');
            if (chars[i] == '$' && (before || after || (i > 0 && name[i - 1] == '$'))) chars[i] = 's';
            else if (chars[i] == '!' && before && after) chars[i] = 'i';
        }
        return new string(chars);
    }

    /// <summary>
    /// GitHub #219: Indian film songs are often tagged "Title (From "Movie")" or credited "Singer
    /// feat. Other", and LRCLIB's /search finds nothing under those (live 11-09: "Pramadavanam (From
    /// "His Highness Abdullah")" 0 results, "Pramadavanam" its synced lyrics; artist "Sid Sriram feat.
    /// Yuvan Shankar Raja" 0, "Sid Sriram" 20). One more /search without them, only when that changes
    /// the query, and the answer validated against the shorter names and the song's length.
    /// </summary>
    private static async Task<LrcLibResult?> SearchSimplifiedAsync(
        ILrcLibService lrcLib, string artist, string title, double duration, bool hasKnownArtist, CancellationToken ct)
    {
        var (a, t) = SimplifiedQuery(artist, title);
        if (t.Length == 0 || (t == title && (!hasKnownArtist || a == artist))) return null;
        var results = await lrcLib.SearchLyricsAsync(hasKnownArtist ? a : "", t, ct);
        return LyricsSearchSelector.PickFromSearchResults(results, hasKnownArtist ? a : artist, t, duration);
    }

    /// <summary>The artist and title with a film credit ("(From "Movie")", "[From …]", " - From …") and
    /// featured-artist credits left out; unchanged when they have none.</summary>
    public static (string Artist, string Title) SimplifiedQuery(string artist, string title)
    {
        var t = MatchText.StripFeaturing(FromCredit().Replace(title ?? string.Empty, string.Empty)).Trim();
        var a = MatchText.StripFeaturing(artist ?? string.Empty).Trim();
        return (a.Length > 0 ? a : artist ?? string.Empty, t.Length > 0 ? t : (title ?? string.Empty).Trim());
    }

    // "(From "Movie")", "[From 'Movie']", " - From "Movie"" and everything after it: a credit, never the song's name.
    [GeneratedRegex(@"\s*(?:[\(\[]|\s[-–—]\s)\s*from\s.*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FromCredit();
}
