using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Noctis.Services;

/// <summary>
/// Album descriptions from Apple Music: the editorial text an album's (or single's) page shows
/// under its cover. The record is found with the iTunes search API by artist and album name,
/// then its music.apple.com page is read; the text sits in the page's embedded JSON as the
/// "modalPresentationDescriptor" of the header (its "paragraphText"). Apple writes the text in
/// the storefront's language, so the storefront of the app's language is asked first and the
/// US one after it. Nothing is cached here: <see cref="LastFmAlbumDescriptions"/> owns the cache
/// and asks this source before Last.fm.
/// </summary>
public sealed class AppleMusicDescriptions
{
    private const string SearchUrl = "https://itunes.apple.com/search";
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
                var (pageUrl, searched) = await FindAlbumPageAsync(artistName, albumName, storefront, ct);
                answered &= searched;
                if (pageUrl == null) continue;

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

    private async Task<(string? PageUrl, bool Answered)> FindAlbumPageAsync(
        string artistName, string albumName, string storefront, CancellationToken ct)
    {
        // The base name finds every edition; the best-named one is picked below.
        var term = $"{PrimaryCredit(artistName)} {BaseName(albumName)}".Trim();
        var url = $"{SearchUrl}?term={Uri.EscapeDataString(term)}&entity=album&limit=25&country={storefront}";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode)
            return (null, IsAnswer(resp));

        var json = await HttpSafety.ReadStringBoundedAsync(resp.Content, ct: ct);
        return (PickAlbumPage(json, artistName, albumName), true);
    }

    /// <summary>A server error, a rate limit or a refusal is no answer; "not found" is one.</summary>
    private static bool IsAnswer(HttpResponseMessage resp)
    {
        var code = (int)resp.StatusCode;
        return code == 404 || code == 410;
    }

    /// <summary>
    /// The page of the search result that is this album by this artist, or null. The same full
    /// name beats a name that only agrees once an edition tag ("(Deluxe)", "- Single") is taken
    /// off either side; a different title or another artist never matches.
    /// </summary>
    internal static string? PickAlbumPage(string searchJson, string artistName, string albumName)
    {
        using var doc = JsonDocument.Parse(searchJson);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return null;

        var wantFull = Key(StripReleaseKind(albumName));
        var wantBase = Key(BaseName(albumName));
        if (wantBase.Length == 0) return null;

        string? best = null;
        var bestScore = 0;
        foreach (var r in results.EnumerateArray())
        {
            var name = r.TryGetProperty("collectionName", out var n) ? n.GetString() : null;
            var artist = r.TryGetProperty("artistName", out var a) ? a.GetString() : null;
            var page = r.TryGetProperty("collectionViewUrl", out var u) ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(page)) continue;
            if (!SameArtist(artist, artistName)) continue;

            var full = Key(StripReleaseKind(name));
            var score = full == wantFull ? 3
                : full == wantBase || Key(BaseName(name)) == wantFull ? 2
                : Key(BaseName(name)) == wantBase ? 1
                : 0;
            if (score <= bestScore) continue;

            var clean = CleanPageUrl(page);
            if (clean == null) continue;
            best = clean;
            bestScore = score;
            if (score == 3) break;
        }

        return best;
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
                "nl" => "nl",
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
