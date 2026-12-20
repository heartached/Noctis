using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Noctis.Services;

/// <summary>
/// Album descriptions from Apple Music: the editorial text an album's (or single's) page shows
/// under its cover. The record is found with the iTunes search API by artist and album name,
/// then its music.apple.com page is read; the text sits in the page's embedded JSON as the
/// "modalPresentationDescriptor" of the header (its "paragraphText"). The search leaves editions
/// out (12-20: of Juice WRLD's eight "Goodbye &amp; Good Riddance" records it listed the two clean
/// ones only), so every edition got the text of the one record it did list; the artist's own
/// album list (the lookup API) names them all and is read when the search has no record of
/// exactly this name. Apple writes the text in
/// the storefront's language, so the storefront of the app's language is asked first and the
/// US one after it. Nothing is cached here: <see cref="LastFmAlbumDescriptions"/> owns the cache
/// and asks this source before Last.fm.
/// </summary>
public sealed class AppleMusicDescriptions
{
    private const string SearchUrl = "https://itunes.apple.com/search";
    private const string LookupUrl = "https://itunes.apple.com/lookup";
    /// <summary>How many records' pages are read for one album in one storefront: the best
    /// named one first, the next when it carries no text.</summary>
    private const int MaxPagesPerStorefront = 3;
    /// <summary>How long an artist's album list is kept in memory: an artist's albums are
    /// often opened one after the other, and the search API allows about 20 calls a minute.</summary>
    private static readonly TimeSpan ArtistAlbumsLifetime = TimeSpan.FromMinutes(10);
    private const int ArtistAlbumsKept = 16;
    private const string PageHost = "music.apple.com";
    // The pages answer a browser's request; a bare client gets a redirect stub.
    private const string PageUserAgent =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/124.0 Safari/537.36";

    private static readonly Regex ServerDataRegex = new(
        "<script[^>]*id=\"serialized-server-data\"[^>]*>(.*?)</script>",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Singleline);
    private static readonly Regex ReleaseKindSuffixRegex = new(
        "\\s+-\\s+(Single|EP)\\s*$", RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex EditionGroupRegex = new(
        "\\s*[\\(\\[][^\\(\\)\\[\\]]*\\b(deluxe|edition|remaster(ed)?|expanded|bonus|anniversary|explicit|clean|extended|special|reissue|mono|stereo|from|feat|ft|featuring)\\b[^\\(\\)\\[\\]]*[\\)\\]]\\s*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private readonly HttpClient _http;
    private readonly Func<string?>? _language;
    private readonly Dictionary<string, (DateTime ReadUtc, IReadOnlyList<Record> Records)> _artistAlbums = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTime ReadUtc, IReadOnlyList<long> Ids)> _artistIds = new(StringComparer.Ordinal);

    /// <param name="http">Client for the search and page GETs; the caller owns its timeout policy.</param>
    /// <param name="language">The app's language ("de", "zh-Hans"…), read at each lookup; null
    /// or an unknown one asks the US storefront only.</param>
    public AppleMusicDescriptions(HttpClient http, Func<string?>? language = null)
    {
        _http = http;
        _language = language;
    }

    /// <summary>
    /// The album's editorial text, raw (it can carry &lt;i&gt; tags). <c>Answered</c> is false when
    /// Apple could not be asked (no network, a server error, a rate limit), true when it
    /// answered, with or without a text. Cancelling throws <see cref="OperationCanceledException"/>.
    /// </summary>
    public async Task<(string? Text, bool Answered)> FindAsync(string artistName, string albumName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(artistName) || string.IsNullOrWhiteSpace(albumName))
            return (null, true);

        var answered = true;
        foreach (var storefront in Storefronts(_language?.Invoke()))
        {
            try
            {
                var (records, searched) = await SearchAsync(artistName, albumName, storefront, ct);
                answered &= searched;
                var pages = RankAlbumPages(records, artistName, albumName);
                var tried = new HashSet<string>(StringComparer.Ordinal);

                // The search has a record of exactly this name: its page is read first, and the
                // artist's whole list only when that page (and the next ones) carry no text.
                var listRead = false;
                if (!HasOwnRecord(records, artistName, albumName))
                {
                    (pages, var listed) = await WithArtistAlbumsAsync(records, artistName, albumName, storefront, ct);
                    answered &= listed;
                    listRead = true;
                }

                var (text, pagesAnswered) = await ReadFirstTextAsync(pages, tried, ct);
                answered &= pagesAnswered;
                if (text == null && !listRead)
                {
                    (pages, var listed) = await WithArtistAlbumsAsync(records, artistName, albumName, storefront, ct);
                    answered &= listed;
                    (text, pagesAnswered) = await ReadFirstTextAsync(pages, tried, ct);
                    answered &= pagesAnswered;
                }

                if (text != null)
                    return (text, true);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                DebugLog.Write("Album", $"Apple Music description lookup failed ({storefront}): {ex.Message}");
                answered = false;
            }
        }

        return (null, answered);
    }

    /// <summary>The text of the first of <paramref name="pages"/> that carries one, reading at
    /// most <see cref="MaxPagesPerStorefront"/> pages not in <paramref name="tried"/>: the first
    /// record of a name can be an empty one (Juice WRLD's 17-track "Goodbye &amp; Good Riddance"
    /// has no text, the 16-track one of the same name has).</summary>
    private async Task<(string? Text, bool Answered)> ReadFirstTextAsync(
        IReadOnlyList<string> pages, HashSet<string> tried, CancellationToken ct)
    {
        var answered = true;
        var read = 0;
        foreach (var pageUrl in pages)
        {
            if (read >= MaxPagesPerStorefront) break;
            if (!tried.Add(pageUrl)) continue;
            read++;

            using var req = new HttpRequestMessage(HttpMethod.Get, pageUrl);
            req.Headers.UserAgent.ParseAdd(PageUserAgent);
            using var resp = await _http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                answered &= IsAnswer(resp);
                continue;
            }

            var html = await HttpSafety.ReadStringBoundedAsync(resp.Content, ct: ct);
            var text = ExtractDescription(html);
            if (!string.IsNullOrWhiteSpace(text))
                return (text, true);
        }

        return (null, answered);
    }

    private async Task<(IReadOnlyList<Record> Records, bool Answered)> SearchAsync(
        string artistName, string albumName, string storefront, CancellationToken ct)
    {
        // The base name finds the editions the search lists; the best-named one is picked later.
        var term = $"{PrimaryCredit(artistName)} {BaseName(albumName)}".Trim();
        var url = $"{SearchUrl}?term={Uri.EscapeDataString(term)}&entity=album&limit=25&country={storefront}";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            return (Array.Empty<Record>(), IsAnswer(resp));

        var json = await HttpSafety.ReadStringBoundedAsync(resp.Content, ct: ct);
        return (ParseRecords(json), true);
    }

    /// <summary>The ranked pages of the search's records together with the artist's own album
    /// list, which names the editions the search left out. The artist is the one a search
    /// record of this album (or, failing that, of this exact credit) belongs to. When the search
    /// lists no record of the artist at all (12-20: "Bad Bunny Chambea" lists other people's
    /// records only, and Apple has a text for his "Chambea - Single"), the artist is looked up
    /// by name: Apple has several artists of one name, so the first two are read until one of
    /// them has this album.</summary>
    private async Task<(IReadOnlyList<string> Pages, bool Answered)> WithArtistAlbumsAsync(
        IReadOnlyList<Record> searched, string artistName, string albumName, string storefront, CancellationToken ct)
    {
        var answered = true;
        IReadOnlyList<long> artistIds;
        var fromRecords = ArtistIdFor(searched, artistName, albumName);
        if (fromRecords != 0)
        {
            artistIds = new[] { fromRecords };
        }
        else
        {
            (artistIds, var found) = await FindArtistIdsAsync(artistName, storefront, ct);
            answered &= found;
        }

        var all = searched.ToList();
        foreach (var artistId in artistIds)
        {
            var (listed, read) = await ArtistAlbumsAsync(artistId, storefront, ct);
            answered &= read;
            all.AddRange(listed);
            if (RankAlbumPages(listed, artistName, albumName).Count > 0) break;
        }

        return (RankAlbumPages(all, artistName, albumName), answered);
    }

    /// <summary>The artist's album records (the lookup API, 200 at most), kept for
    /// <see cref="ArtistAlbumsLifetime"/>.</summary>
    private async Task<(IReadOnlyList<Record> Records, bool Answered)> ArtistAlbumsAsync(
        long artistId, string storefront, CancellationToken ct)
    {
        var cacheKey = $"{storefront}:{artistId}";
        lock (_artistAlbums)
        {
            if (_artistAlbums.TryGetValue(cacheKey, out var kept) && DateTime.UtcNow - kept.ReadUtc < ArtistAlbumsLifetime)
                return (kept.Records, true);
        }

        var url = $"{LookupUrl}?id={artistId}&entity=album&limit=200&country={storefront}";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            return (Array.Empty<Record>(), IsAnswer(resp));

        var listed = ParseRecords(await HttpSafety.ReadStringBoundedAsync(resp.Content, ct: ct));
        lock (_artistAlbums)
        {
            if (_artistAlbums.Count >= ArtistAlbumsKept)
                _artistAlbums.Remove(_artistAlbums.MinBy(kv => kv.Value.ReadUtc).Key);
            _artistAlbums[cacheKey] = (DateTime.UtcNow, listed);
        }
        return (listed, true);
    }

    /// <summary>Apple's artists of exactly this name (the credit's first name), the first two
    /// of the artist search, kept like the album lists.</summary>
    private async Task<(IReadOnlyList<long> ArtistIds, bool Answered)> FindArtistIdsAsync(
        string artistName, string storefront, CancellationToken ct)
    {
        var primary = PrimaryCredit(artistName);
        var want = Key(primary);
        if (want.Length == 0) return (Array.Empty<long>(), true);

        var cacheKey = $"{storefront}:{want}";
        lock (_artistAlbums)
        {
            if (_artistIds.TryGetValue(cacheKey, out var kept) && DateTime.UtcNow - kept.ReadUtc < ArtistAlbumsLifetime)
                return (kept.Ids, true);
        }

        var url = $"{SearchUrl}?term={Uri.EscapeDataString(primary)}&entity=musicArtist&attribute=artistTerm&limit=5&country={storefront}";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            return (Array.Empty<long>(), IsAnswer(resp));

        var ids = ParseArtistIds(await HttpSafety.ReadStringBoundedAsync(resp.Content, ct: ct), primary);
        lock (_artistAlbums)
        {
            if (_artistIds.Count >= ArtistAlbumsKept)
                _artistIds.Remove(_artistIds.MinBy(kv => kv.Value.ReadUtc).Key);
            _artistIds[cacheKey] = (DateTime.UtcNow, ids);
        }
        return (ids, true);
    }

    /// <summary>The ids of an artist search's rows named exactly <paramref name="artistName"/>,
    /// in the search's order, two at most.</summary>
    internal static IReadOnlyList<long> ParseArtistIds(string json, string artistName)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return Array.Empty<long>();

        var want = Key(artistName);
        var ids = new List<long>();
        foreach (var r in results.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object) continue;
            // An album row carries an artist's name and id as well: only artist rows count.
            if (r.TryGetProperty("collectionName", out _)) continue;
            var name = r.TryGetProperty("artistName", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            var id = r.TryGetProperty("artistId", out var i) && i.ValueKind == JsonValueKind.Number && i.TryGetInt64(out var v) ? v : 0;
            if (id == 0 || Key(name) != want || ids.Contains(id)) continue;
            ids.Add(id);
            if (ids.Count == 2) break;
        }
        return ids;
    }

    /// <summary>A server error, a rate limit or a refusal is no answer; "not found" is one.</summary>
    private static bool IsAnswer(HttpResponseMessage resp)
    {
        var code = (int)resp.StatusCode;
        return code == 404 || code == 410;
    }

    /// <summary>One album record of a search or lookup answer. <c>Cleaned</c> is Apple's
    /// edited (censored) copy of an explicit album.</summary>
    internal sealed record Record(string Name, string? Artist, string Page, bool Cleaned, long ArtistId);

    internal static IReadOnlyList<Record> ParseRecords(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return Array.Empty<Record>();

        var records = new List<Record>();
        foreach (var r in results.EnumerateArray())
        {
            if (r.ValueKind != JsonValueKind.Object) continue;
            // A lookup answer starts with the artist's own row: it has no album name.
            var name = r.TryGetProperty("collectionName", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : null;
            var artist = r.TryGetProperty("artistName", out var a) && a.ValueKind == JsonValueKind.String ? a.GetString() : null;
            var page = r.TryGetProperty("collectionViewUrl", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(page)) continue;
            var cleaned = r.TryGetProperty("collectionExplicitness", out var e) && e.ValueKind == JsonValueKind.String &&
                          string.Equals(e.GetString(), "cleaned", StringComparison.OrdinalIgnoreCase);
            var artistId = r.TryGetProperty("artistId", out var id) && id.ValueKind == JsonValueKind.Number && id.TryGetInt64(out var v) ? v : 0;
            records.Add(new Record(name!, artist, page!, cleaned, artistId));
        }
        return records;
    }

    /// <summary>
    /// The page of the search result that is this album by this artist, or null: the first of
    /// <see cref="RankAlbumPages"/>.
    /// </summary>
    internal static string? PickAlbumPage(string searchJson, string artistName, string albumName) =>
        RankAlbumPages(ParseRecords(searchJson), artistName, albumName).FirstOrDefault();

    /// <summary>How well a record's name agrees with the wanted album's: 3 the same full name,
    /// 2 one name is the other with more edition tags after it ("Red" and "Red (Deluxe
    /// Edition)"), 1 the same only once the edition tags are off both, 0 another title.</summary>
    private static (int Score, int Distance) NameScore(string recordName, string wantFull, string wantBase)
    {
        var full = Key(StripReleaseKind(recordName));
        if (full == wantFull) return (3, 0);
        if (Key(BaseName(recordName)) != wantBase) return (0, 0);
        var extends = full.StartsWith(wantFull + " ", StringComparison.Ordinal) ||
                      wantFull.StartsWith(full + " ", StringComparison.Ordinal);
        return (extends ? 2 : 1, Math.Abs(full.Length - wantFull.Length));
    }

    /// <summary>
    /// The pages of the records that are this album by this artist, best first, each once. The
    /// same full name beats a name that only agrees once an edition tag ("(Deluxe)", "- Single")
    /// is taken off either side, and of those the nearest name comes first; a different title or
    /// another artist never matches. An edited ("cleaned") copy comes after every other record:
    /// the editorial text belongs to the album as released, and Apple's clean copies can hold a
    /// stranger's (12-20: the clean "Goodbye &amp; Good Riddance (5 Year Anniversary Edition)" page
    /// reads "God making the impossible possible suffuses this communal praise set.").
    /// </summary>
    internal static IReadOnlyList<string> RankAlbumPages(IReadOnlyList<Record> records, string artistName, string albumName)
    {
        var wantFull = Key(StripReleaseKind(albumName));
        var wantBase = Key(BaseName(albumName));
        if (wantBase.Length == 0) return Array.Empty<string>();

        var ranked = new List<(string Page, bool Cleaned, int Score, int Distance, int Order)>();
        for (var i = 0; i < records.Count; i++)
        {
            var r = records[i];
            if (!SameArtist(r.Artist, artistName)) continue;
            var (score, distance) = NameScore(r.Name, wantFull, wantBase);
            if (score == 0) continue;
            var clean = CleanPageUrl(r.Page);
            if (clean == null) continue;
            ranked.Add((clean, r.Cleaned, score, distance, i));
        }

        return ranked
            .OrderBy(c => c.Cleaned)
            .ThenByDescending(c => c.Score)
            .ThenBy(c => c.Distance)
            .ThenBy(c => c.Order)
            .Select(c => c.Page)
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Whether the records hold one of exactly this album's name that is not an edited
    /// copy: then its page is the album's own and the artist's list is not needed to find it.</summary>
    internal static bool HasOwnRecord(IReadOnlyList<Record> records, string artistName, string albumName)
    {
        var wantFull = Key(StripReleaseKind(albumName));
        var wantBase = Key(BaseName(albumName));
        if (wantBase.Length == 0) return false;
        return records.Any(r => !r.Cleaned && SameArtist(r.Artist, artistName) &&
                                NameScore(r.Name, wantFull, wantBase).Score == 3 && CleanPageUrl(r.Page) != null);
    }

    /// <summary>The Apple artist the album's records belong to: of a record of this album
    /// first, else of a record whose credit is exactly the wanted one. 0 when the search named
    /// no such record.</summary>
    internal static long ArtistIdFor(IReadOnlyList<Record> records, string artistName, string albumName)
    {
        var wantFull = Key(StripReleaseKind(albumName));
        var wantBase = Key(BaseName(albumName));
        var wantArtist = Key(artistName);
        long sameCredit = 0;
        foreach (var r in records)
        {
            if (r.ArtistId == 0 || !SameArtist(r.Artist, artistName)) continue;
            if (wantBase.Length > 0 && NameScore(r.Name, wantFull, wantBase).Score > 0) return r.ArtistId;
            if (sameCredit == 0 && Key(r.Artist) == wantArtist) sameCredit = r.ArtistId;
        }
        return sameCredit;
    }

    /// <summary>The page address without its tracking query, or null when it is not an Apple
    /// Music page (the address comes from a server response).</summary>
    private static string? CleanPageUrl(string page)
    {
        if (!Uri.TryCreate(page, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.Host.Equals(PageHost, StringComparison.OrdinalIgnoreCase))
            return null;
        return $"https://{PageHost}{uri.AbsolutePath}";
    }

    /// <summary>The header's editorial text from an album page's embedded JSON, or null.</summary>
    internal static string? ExtractDescription(string html)
    {
        if (string.IsNullOrEmpty(html)) return null;
        var match = ServerDataRegex.Match(html);
        if (!match.Success) return null;

        try
        {
            using var doc = JsonDocument.Parse(match.Groups[1].Value);
            return FindParagraph(doc.RootElement, 0);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? FindParagraph(JsonElement node, int depth)
    {
        if (depth > 12) return null;
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                if (node.TryGetProperty("modalPresentationDescriptor", out var modal) &&
                    modal.ValueKind == JsonValueKind.Object &&
                    modal.TryGetProperty("paragraphText", out var text) &&
                    text.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(text.GetString()))
                    return text.GetString();
                foreach (var p in node.EnumerateObject())
                {
                    var found = FindParagraph(p.Value, depth + 1);
                    if (found != null) return found;
                }
                return null;
            case JsonValueKind.Array:
                foreach (var item in node.EnumerateArray())
                {
                    var found = FindParagraph(item, depth + 1);
                    if (found != null) return found;
                }
                return null;
            default:
                return null;
        }
    }

    /// <summary>The storefronts to ask, in order: the app language's, then the US one.</summary>
    internal static IReadOnlyList<string> Storefronts(string? language)
    {
        var code = (language ?? string.Empty).Trim().ToLowerInvariant();
        var own = code switch
        {
            "zh-hans" or "zh-cn" or "zh-sg" or "zh" => "cn",
            "zh-hant" or "zh-tw" or "zh-hk" or "zh-mo" => "tw",
            _ => (code.Length >= 2 ? code[..2] : code) switch
            {
                "de" => "de",
                "es" => "es",
                "fr" => "fr",
                "ja" => "jp",
                "ko" => "kr",
                "tr" => "tr",
                "ru" => "ru",
                _ => "us",
            },
        };
        return own == "us" ? new[] { "us" } : new[] { own, "us" };
    }

    private static string StripReleaseKind(string name) =>
        ReleaseKindSuffixRegex.Replace(name.Trim(), string.Empty);

    /// <summary>The name without "- Single" / "- EP" and without trailing edition groups, a
    /// soundtrack's "(From …)" and a "(feat. …)" among them.</summary>
    internal static string BaseName(string name)
    {
        var current = StripReleaseKind(name);
        for (var i = 0; i < 4; i++)
        {
            var stripped = StripReleaseKind(EditionGroupRegex.Replace(current, string.Empty));
            if (stripped.Length == 0 || stripped == current) break;
            current = stripped;
        }
        return current;
    }

    /// <summary>The first name of a joined credit ("A, B &amp; C" → "A"), for the search term.</summary>
    private static string PrimaryCredit(string artist)
    {
        var a = artist.Trim();
        foreach (var sep in new[] { ", ", " & ", " feat. ", " ft. ", " x ", " X ", ";", " / " })
        {
            var i = a.IndexOf(sep, StringComparison.OrdinalIgnoreCase);
            if (i > 0) a = a[..i];
        }
        return a.Trim();
    }

    /// <summary>The same credit, or one credit naming the other as a whole word run ("Silk
    /// Sonic" in "Bruno Mars, Anderson .Paak &amp; Silk Sonic").</summary>
    internal static bool SameArtist(string? candidate, string? wanted)
    {
        var c = Key(candidate);
        var w = Key(wanted);
        if (c.Length == 0 || w.Length == 0) return false;
        if (c == w) return true;
        if ($" {c} ".Contains($" {w} ", StringComparison.Ordinal) ||
            $" {w} ".Contains($" {c} ", StringComparison.Ordinal))
            return true;
        // A joined credit lists its names in any order ("Silk Sonic, Bruno Mars & Anderson
        // .Paak" on Apple Music, "Bruno Mars, Anderson .Paak & Silk Sonic" in the tags): one
        // shared name is the same credit, since the album's title has to agree as well.
        var wantedNames = CreditNames(wanted!);
        return CreditNames(candidate!).Any(wantedNames.Contains);
    }

    private static readonly Regex CreditSeparatorRegex = new(
        "\\s*[,;&/]\\s*|\\s+(?:feat\\.?|ft\\.?|featuring|with|and|x)\\s+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static HashSet<string> CreditNames(string credit) =>
        CreditSeparatorRegex.Split(credit).Select(Key).Where(k => k.Length > 0).ToHashSet(StringComparer.Ordinal);

    /// <summary>Lower-case letters and digits, Latin accents removed, "&amp;" read as "and", every
    /// other run of characters one space.</summary>
    internal static string Key(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var decomposed = text.Replace("&", " and ").Normalize(NormalizationForm.FormKD);
        var sb = new StringBuilder(decomposed.Length);
        var gap = false;
        foreach (var ch in decomposed)
        {
            // Accents only: a kana's voicing mark is part of the letter (ハ / バ / パ).
            if (ch is >= '\u0300' and <= '\u036F') continue;
            if (ch is '\'' or '’' or '‘') continue;
            if (char.IsLetterOrDigit(ch))
            {
                if (gap && sb.Length > 0) sb.Append(' ');
                gap = false;
                sb.Append(char.ToLowerInvariant(ch));
            }
            else
            {
                gap = true;
            }
        }
        return sb.ToString();
    }
}
