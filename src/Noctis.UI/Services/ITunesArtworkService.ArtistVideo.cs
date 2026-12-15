using System.Text.Json;
using System.Text.RegularExpressions;

namespace Noctis.Services;

/// <summary>What an artist video lookup came to.</summary>
public enum ArtistVideoOutcome
{
    /// <summary>The artist was matched and their page has a wide motion video.</summary>
    Found,
    /// <summary>No artist of exactly that name (or more than one): never guessed.</summary>
    NoArtist,
    /// <summary>The artist was matched; Apple has no motion video for them.</summary>
    NoVideo,
    /// <summary>Apple did not answer (offline, an error): not a miss worth remembering.</summary>
    Failed,
}

/// <summary>One artist video lookup: the Apple artist and, when found, the stream to save.</summary>
/// <param name="Page">What the artist's page header held besides the video (logo, picture, wide
/// image), when a page was read; null when none was.</param>
public sealed record ArtistVideoLookup(
    ArtistVideoOutcome Outcome,
    long ArtistId = 0,
    ITunesArtworkService.AnimatedArtworkVariant? Variant = null,
    string? PageUrl = null,
    AppleArtistPage? Page = null);

/// <summary>An image on Apple's image host: its template (<c>…/{w}x{h}{c}.{f}</c>), the colour
/// Apple gives it (<c>bgColor</c>, "rrggbb" or null) and its full size.</summary>
public sealed record AppleArtistImage(string Template, string? Color, int Width, int Height)
{
    /// <summary>The image at <paramref name="width"/> px wide (its own aspect; never wider than it
    /// is), cropped as Apple's "bb" (the whole image) in <paramref name="format"/>.</summary>
    public string UrlFor(int width, string format = "jpg")
    {
        var w = Width > 0 ? Math.Min(width, Width) : width;
        var h = Width > 0 && Height > 0 ? Math.Max(1, (int)Math.Round(w * (double)Height / Width)) : w;
        return Template
            .Replace("{w}", w.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{h}", h.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{c}", "bb", StringComparison.Ordinal)
            .Replace("{f}", format, StringComparison.Ordinal);
    }

    /// <summary>Width over height (2 for Apple's 4320x2160 wide images; 1 when not known).</summary>
    public double Aspect => Width > 0 && Height > 0 ? (double)Width / Height : 1;
}

/// <summary>
/// An Apple Music artist page's header, besides the video: the artist's logo, their own picture
/// (<c>circleArtwork</c>, square) and the wide header image (<c>wideArtwork</c>, many artists
/// have none). Recorded 12-05: Billie Eilish 1181 px and Jhené Aiko 2688 px pictures, no wide
/// image; The Weeknd a 3237 px picture and a 4320x2160 wide image.
/// </summary>
public sealed record AppleArtistPage(ArtistLogoRef? Logo, AppleArtistImage? Picture, AppleArtistImage? Wide)
{
    /// <summary>The least width over height of an image that can fill the header band.</summary>
    public const double MinWideAspect = 1.5;

    /// <summary>
    /// <see cref="Wide"/> when it is a wide header image: wider than tall by
    /// <see cref="MinWideAspect"/> and not the picture again. Recorded 12-07: Jack Harlow's
    /// <c>wideArtwork</c> is his <c>circleArtwork</c> (the same file, 3339x3339); across the band
    /// that square showed a strip of his hair. Such an artist has no wide image (the round picture).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public AppleArtistImage? WideHeader
        => Wide is { } wide && wide.Aspect >= MinWideAspect && wide.Template != Picture?.Template ? wide : null;
}

/// <summary>An artist's logo on Apple Music: the PNG's address and the lettering's own colour
/// ("rrggbb", the logo's <c>bgColor</c>; null when the page gives none). Whether it reads is
/// decided where it is shown, against the surface under it.</summary>
public sealed record ArtistLogoRef(string Url, string? Color);

/// <summary>
/// The motion video an Apple Music artist page carries (Apple Music's moving artist header).
/// The page's inline JSON has <c>"videoArtwork":{"dictionary":{"motionArtistSquare1x1":…}}</c>
/// and <c>"wideVideoArtwork":{"dictionary":{"motionArtistFullscreen16x9":…,
/// "motionArtistWide16x9":…}}</c>, each an HLS master in <c>video</c>, or
/// <c>"wideVideoArtwork":null</c> for an artist without one (recorded 11-26: Chase Atlantic
/// has one, Taylor Swift has null). Only the page's first <c>wideVideoArtwork</c> block is
/// read: it is the page header's, and anything later belongs to other shelves.
/// <para>The header item also carries <c>"artistLogo"</c>: the artist's own lettering of their
/// name as a transparent PNG (recorded 12-05: Jhené Aiko has one, 2836x430; Billie Eilish and
/// The Weeknd have <c>"artistLogo":null</c>). <see cref="Logo"/> is it at
/// <see cref="LogoWidth"/> px wide, with its colour.</para>
/// </summary>
internal sealed record ArtistMotionPage(string? WideVideoUrl, string? WidePosterUrl, bool IsArtistPage, ArtistLogoRef? Logo = null,
    AppleArtistImage? Picture = null, AppleArtistImage? Wide = null)
{
    internal string? LogoUrl => Logo?.Url;

    /// <summary>The header's images, null for a page that is not the artist's.</summary>
    internal AppleArtistPage? Header => IsArtistPage ? new AppleArtistPage(Logo, Picture, Wide) : null;

    /// <summary>
    /// The folders of Apple's image host that hold artists' own pictures and nothing else: a
    /// page head's <c>og:image</c> under one of them is the artist's picture. Recorded 12-06 on
    /// 21 artist pages: the picture (<c>circleArtwork</c>) is under "AMCArtistImages…" (Drake,
    /// Daft Punk, The Weeknd), under "Features…" (Juice WRLD, Eminem, Nirvana, Lil Peep, Mac
    /// Miller) or under "Music…" (Kanye West, Duster, Sewerslvt: <c>pr_source.png</c>). Album
    /// covers are under "Music…" too, and an artist without a picture (<c>circleArtwork</c> is
    /// null: Whirr) can have one as <c>og:image</c>, so a "Music…" image is not decided by the
    /// head (<see cref="HeadLeavesPictureOpen"/>).
    /// </summary>
    private static readonly string[] ArtistOnlyStores = { "AMCArtistImages", "Features" };

    /// <summary>The image host's folder of an address ("…/image/thumb/Features115/v4/…" gives
    /// "Features115"); empty when the address has none.</summary>
    internal static string ImageStore(string? url)
    {
        const string marker = "/image/thumb/";
        var at = url?.IndexOf(marker, StringComparison.Ordinal) ?? -1;
        if (at < 0) return string.Empty;
        var start = at + marker.Length;
        var end = url!.IndexOf('/', start);
        return end > start ? url[start..end] : string.Empty;
    }

    private static bool IsArtistOnlyStore(string? url)
    {
        var store = ImageStore(url);
        return ArtistOnlyStores.Any(s => store.StartsWith(s, StringComparison.Ordinal));
    }

    /// <summary>The first <c>"<paramref name="key"/>":{"dictionary":{…}}</c> (the header's) as an
    /// image on Apple's host, null for <c>null</c>, a missing template or another host.</summary>
    internal static AppleArtistImage? ParseImage(string html, string key)
    {
        var m = Regex.Match(html, "\"" + key + "\"\\s*:\\s*(?<v>null|\\{)");
        if (!m.Success || m.Groups["v"].Value == "null") return null;
        try
        {
            var start = m.Groups["v"].Index;
            var bytes = System.Text.Encoding.UTF8.GetBytes(html.Substring(start, Math.Min(html.Length - start, 16 * 1024)));
            var reader = new Utf8JsonReader(bytes, isFinalBlock: false, state: default);
            using var doc = JsonDocument.ParseValue(ref reader);
            if (!doc.RootElement.TryGetProperty("dictionary", out var dict) || dict.ValueKind != JsonValueKind.Object) return null;
            var template = dict.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            var width = dict.TryGetProperty("width", out var w) && w.TryGetInt32(out var wv) ? wv : 0;
            var height = dict.TryGetProperty("height", out var h) && h.TryGetInt32(out var hv) ? hv : 0;
            var color = dict.TryGetProperty("bgColor", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            return Image(template, IsHexColor(color) ? color!.ToLowerInvariant() : null, width, height);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static AppleArtistImage? Image(string? template, string? color, int width, int height)
    {
        if (string.IsNullOrWhiteSpace(template)
            || !template.Contains("{w}", StringComparison.Ordinal) || !template.Contains("{h}", StringComparison.Ordinal)
            || !template.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
            || !ITunesArtworkService.IsAppleMediaHost(template))
            return null;
        return new AppleArtistImage(template, color, Math.Max(0, width), Math.Max(0, height));
    }

    /// <summary>
    /// The artist's own picture: the header's <c>circleArtwork</c>, whatever folder of Apple's
    /// image host it is in (owner 12-06: Juice WRLD kept Deezer's picture and lost Apple's wide
    /// header image, because his picture is under "Features115" and only "AMCArtistImages" was
    /// taken). Apple's stand-in for an artist without a picture is a separate key
    /// (<c>fallbackArtwork</c>, an album cover) and <c>circleArtwork</c> is then null; a
    /// <c>circleArtwork</c> that is that same cover is not a picture either.
    /// </summary>
    internal static AppleArtistImage? ParsePicture(string html)
    {
        var picture = ParseImage(html, "circleArtwork");
        if (picture == null) return null;
        return ParseImage(html, "fallbackArtwork") is { } cover && cover.Template == picture.Template ? null : picture;
    }

    private static readonly Regex OgImageRegex = new(
        "<meta\\s+property=\"og:image\"\\s+content=\"(?<u>[^\"]+)\"", RegexOptions.Compiled);

    private static readonly Regex ContentIdRegex = new(
        "<meta\\s+name=\"apple:content_id\"\\s+content=\"(?<id>\\d+)\"", RegexOptions.Compiled);

    /// <summary>
    /// The artist's picture from the page's head alone (its first ~8 KB, the rest is never read):
    /// <c>og:image</c> is the header's <c>circleArtwork</c> as a 1200x630 crop
    /// (<c>…/file_cropped.png/1200x630cw.png</c>, recorded 12-05 on all three pages), so its last
    /// segment becomes the template again. Only a head whose <c>apple:content_id</c> is
    /// <paramref name="artistId"/>, and only an image under a folder that holds nothing but
    /// artists' pictures (<see cref="ArtistOnlyStores"/>). Its size and colour are not in the
    /// head (0, null).
    /// </summary>
    internal static AppleArtistImage? ParseHeadPicture(string head, long artistId)
        => HeadImage(head, artistId) is { } image && IsArtistOnlyStore(image.Template) ? image : null;

    /// <summary>
    /// The head's <c>og:image</c> is on Apple's image host but under a folder that also holds
    /// album covers: it is the artist's picture (Kanye West) or a cover standing in for one
    /// (Whirr), and only the page itself says which (<see cref="ParsePicture"/>).
    /// </summary>
    internal static bool HeadLeavesPictureOpen(string head, long artistId)
        => HeadImage(head, artistId) is { } image && !IsArtistOnlyStore(image.Template);

    private static AppleArtistImage? HeadImage(string head, long artistId)
    {
        var id = ContentIdRegex.Match(head);
        if (!id.Success || id.Groups["id"].Value != artistId.ToString(System.Globalization.CultureInfo.InvariantCulture)) return null;
        var og = OgImageRegex.Match(head);
        if (!og.Success) return null;
        var url = System.Net.WebUtility.HtmlDecode(og.Groups["u"].Value);
        var slash = url.LastIndexOf('/');
        if (slash <= 0) return null;
        return Image(url[..(slash + 1)] + "{w}x{h}{c}.{f}", null, 0, 0);
    }

    private static readonly Regex WideBlockRegex = new(
        "\"wideVideoArtwork\"\\s*:\\s*(?<v>null|\\{)", RegexOptions.Compiled);

    private static readonly Regex LogoBlockRegex = new(
        "\"artistLogo\"\\s*:\\s*(?<v>null|\\{)", RegexOptions.Compiled);

    /// <summary>The logo's saved width: the hero shows it at most ~480 px wide, so this is sharp
    /// up to Interface Size 200 % on a 125 % screen.</summary>
    internal const int LogoWidth = 1200;

    internal bool HasVideo => WideVideoUrl != null;

    /// <param name="artistId">The artist the page was asked for: a page whose own intent names
    /// another artist (a redirect somewhere unexpected) is not read at all.</param>
    internal static ArtistMotionPage Parse(string html, long artistId)
    {
        var isArtist = artistId > 0 && html.Contains($"\"storeAdamID\":\"{artistId}\"", StringComparison.Ordinal);
        if (!isArtist)
            return new ArtistMotionPage(null, null, false);

        var logo = ParseLogo(html);
        var picture = ParsePicture(html);
        var wideImage = ParseImage(html, "wideArtwork");
        var block = WideBlockRegex.Match(html);
        if (!block.Success || block.Groups["v"].Value == "null")
            return new ArtistMotionPage(null, null, true, logo, picture, wideImage);

        var start = block.Groups["v"].Index;
        string? wide = null, widePoster = null, full = null, fullPoster = null;
        try
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes(html.Substring(start, Math.Min(html.Length - start, 64 * 1024)));
            var reader = new Utf8JsonReader(bytes, isFinalBlock: false, state: default);
            using var doc = JsonDocument.ParseValue(ref reader);
            if (doc.RootElement.TryGetProperty("dictionary", out var dict) && dict.ValueKind == JsonValueKind.Object)
            {
                (wide, widePoster) = Read(dict, "motionArtistWide16x9");
                (full, fullPoster) = Read(dict, "motionArtistFullscreen16x9");
            }
        }
        catch (Exception)
        {
            return new ArtistMotionPage(null, null, true, logo, picture, wideImage);
        }

        return wide != null
            ? new ArtistMotionPage(wide, widePoster, true, logo, picture, wideImage)
            : new ArtistMotionPage(full, fullPoster, true, logo, picture, wideImage);
    }

    /// <summary>
    /// The page's first <c>"artistLogo"</c> (the header's): its image template
    /// (<c>…/{w}x{h}{c}.{f}</c> on Apple's image host) filled in as a PNG <see cref="LogoWidth"/>
    /// wide at the logo's own aspect, with its colour (<c>bgColor</c>: Jhené Aiko's "fffbd5" is
    /// the cream of her lettering's pixels, 255,250,208). Null for <c>null</c>, a missing size or
    /// another host.
    /// </summary>
    internal static ArtistLogoRef? ParseLogo(string html)
    {
        var block = LogoBlockRegex.Match(html);
        if (!block.Success || block.Groups["v"].Value == "null") return null;
        try
        {
            var start = block.Groups["v"].Index;
            var bytes = System.Text.Encoding.UTF8.GetBytes(html.Substring(start, Math.Min(html.Length - start, 16 * 1024)));
            var reader = new Utf8JsonReader(bytes, isFinalBlock: false, state: default);
            using var doc = JsonDocument.ParseValue(ref reader);
            if (!doc.RootElement.TryGetProperty("dictionary", out var dict) || dict.ValueKind != JsonValueKind.Object) return null;
            var template = dict.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
            var width = dict.TryGetProperty("width", out var w) && w.TryGetInt32(out var wv) ? wv : 0;
            var height = dict.TryGetProperty("height", out var h) && h.TryGetInt32(out var hv) ? hv : 0;
            var color = dict.TryGetProperty("bgColor", out var c) && c.ValueKind == JsonValueKind.String ? c.GetString() : null;
            if (string.IsNullOrWhiteSpace(template) || width <= 0 || height <= 0) return null;
            if (!template.Contains("{w}", StringComparison.Ordinal) || !template.Contains("{h}", StringComparison.Ordinal)) return null;
            var outHeight = Math.Max(1, (int)Math.Round(LogoWidth * (double)height / width));
            var url = template
                .Replace("{w}", LogoWidth.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{h}", outHeight.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
                .Replace("{c}", "bb", StringComparison.Ordinal)
                .Replace("{f}", "png", StringComparison.Ordinal);
            if (!ITunesArtworkService.IsAppleMediaHost(url) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return null;
            return new ArtistLogoRef(url, IsHexColor(color) ? color!.ToLowerInvariant() : null);
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static bool IsHexColor(string? hex)
        => hex is { Length: 6 } && int.TryParse(hex, System.Globalization.NumberStyles.HexNumber,
            System.Globalization.CultureInfo.InvariantCulture, out _);

    private static (string? Video, string? Poster) Read(JsonElement dict, string key)
    {
        if (!dict.TryGetProperty(key, out var o) || o.ValueKind != JsonValueKind.Object)
            return (null, null);
        var video = o.TryGetProperty("video", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
        var poster = o.TryGetProperty("previewFrame", out var f) && f.ValueKind == JsonValueKind.Object &&
                     f.TryGetProperty("url", out var u) && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
        if (string.IsNullOrWhiteSpace(video) || !ITunesArtworkService.IsAppleMediaHost(video))
            return (null, null);
        return (video, string.IsNullOrWhiteSpace(poster) ? null : poster);
    }
}

public sealed partial class ITunesArtworkService
{
    /// <summary>One row of a /search?entity=musicArtist answer.</summary>
    internal sealed record ArtistHit(string Name, long Id, string? LinkUrl);

    /// <summary>The largest frame the Standard quality saves: 1080p, never 4K. Its hero decodes
    /// at <c>VideoBackdrop.MaxLongSide</c> (960 px) anyway.</summary>
    internal const int ArtistVideoMaxWidth = 1920;
    internal const int ArtistVideoMaxHeight = 1080;

    /// <summary>The hero's decode width (<c>VideoBackdrop.MaxLongSide</c>): the smallest frame
    /// at least this wide is saved, since every pixel above it is decoded and thrown away.
    /// Defined here (shared with the phone); the desktop's VideoBackdrop takes its cap from it.</summary>
    internal const int ArtistVideoWantedWidth = 960;

    private static readonly Regex ArtistSlugRegex = new(
        @"/artist/(?<slug>[^/?#]+)/(?<id>\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Settings › Artwork › Artist videos: finds the artist's Apple Music motion video. The
    /// artist is the store's artist of EXACTLY this name (case and accents aside): none, or two
    /// different artists of that name, is <see cref="ArtistVideoOutcome.NoArtist"/>, never a
    /// guess, so a stranger's video can never land on the page. <paramref name="knownArtistId"/>
    /// skips the search (an id resolved before). The artist page is read in the album loops'
    /// storefront order (home and US, then GB and DE); the wide 16:9 loop is preferred, the
    /// fullscreen one taken when it is missing, and the variant is picked by
    /// <see cref="PickArtistVideoVariant"/> for <paramref name="quality"/>. Every request waits its turn at
    /// <paramref name="gate"/> when given. Cancellation propagates; nothing else throws.
    /// </summary>
    public async Task<ArtistVideoLookup> FindArtistVideoAsync(
        string artistName, long knownArtistId = 0, PoliteGate? gate = null, CancellationToken ct = default,
        IReadOnlyList<string>? libraryAlbums = null, string? quality = null)
    {
        var name = (artistName ?? string.Empty).Trim();
        if (name.Length == 0 && knownArtistId <= 0)
            return new ArtistVideoLookup(ArtistVideoOutcome.NoArtist);

        try
        {
            var artistId = knownArtistId;
            string? slug = null;
            if (artistId <= 0)
            {
                var (outcome, id, foundSlug) = await ResolveArtistIdAsync(name, gate, ct, libraryAlbums).ConfigureAwait(false);
                if (outcome != ArtistVideoOutcome.Found) return new ArtistVideoLookup(outcome);
                artistId = id;
                slug = foundSlug;
            }

            var pageAnswered = false;
            AppleArtistPage? header = null;
            foreach (var sf in AnimatedSearchStorefronts(false).Concat(AnimatedSearchStorefronts(true)))
            {
                var pageUrl = ArtistPageUrl(sf, slug, artistId);
                if (gate != null) await gate.WaitTurnAsync(ct).ConfigureAwait(false);
                var html = await GetPageAsync(pageUrl, ct).ConfigureAwait(false);
                if (html == null) continue;
                // Answered: a page that reads as someone else's (or moved its markup) is a miss
                // to remember, not an outage to retry on every visit.
                pageAnswered = true;
                var page = ArtistMotionPage.Parse(html, artistId);
                header ??= page.Header;
                if (!page.HasVideo) continue;

                if (gate != null) await gate.WaitTurnAsync(ct).ConfigureAwait(false);
                var variants = await ParseHlsMasterAllVariantsAsync(page.WideVideoUrl!, ct).ConfigureAwait(false);
                var pick = PickArtistVideoVariant(variants, quality);
                if (pick == null)
                {
                    DebugLog.Write(LogSource, $"artist video {artistId} ({sf}): {variants.Count} variant(s), none usable");
                    continue;
                }
                DebugLog.Write(LogSource, $"artist video {artistId} ({sf}): {pick.Width}x{pick.Height} {GetCodecFamily(pick.Codec)} of {variants.Count} variant(s)");
                return new ArtistVideoLookup(ArtistVideoOutcome.Found, artistId, pick, pageUrl, header);
            }

            if (!pageAnswered) return new ArtistVideoLookup(ArtistVideoOutcome.Failed, artistId);
            DebugLog.Write(LogSource, $"artist video {artistId}: Apple has none");
            return new ArtistVideoLookup(ArtistVideoOutcome.NoVideo, artistId, Page: header);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            DebugLog.Write(LogSource, $"artist video lookup for \"{name}\" failed: {ex.Message}");
            return new ArtistVideoLookup(ArtistVideoOutcome.Failed);
        }
    }

    /// <summary>
    /// The Apple artist of EXACTLY this name (case, accents and punctuation aside): the store
    /// search in the home storefront and the US; two different artists of that name are told
    /// apart by the library's album titles among their releases, or by one having by far the
    /// largest catalogue (<see cref="PickNamesakeByAlbumsAsync"/>), else
    /// <see cref="ArtistVideoOutcome.NoArtist"/>: never a guess between two that are close. Failed when no search
    /// answered. Shared by the artist video, the artist picture and the header lookups.
    /// </summary>
    internal async Task<(ArtistVideoOutcome Outcome, long Id, string? Slug)> ResolveArtistIdAsync(
        string name, PoliteGate? gate, CancellationToken ct, IReadOnlyList<string>? libraryAlbums)
    {
        name = (name ?? string.Empty).Trim();
        if (name.Length == 0) return (ArtistVideoOutcome.NoArtist, 0, null);
        var answered = false;
        foreach (var sf in AnimatedSearchStorefronts(otherStorefronts: false))
        {
            if (gate != null) await gate.WaitTurnAsync(ct).ConfigureAwait(false);
            var hits = await SearchArtistHitsAsync(name, sf, ct).ConfigureAwait(false);
            if (hits == null) continue;
            answered = true;
            var match = MatchArtistExactly(name, hits, out var ambiguous);
            if (ambiguous)
            {
                // Namesakes ("Drake" is several store artists): the one whose releases
                // are the albums in the library, when exactly one stands out.
                match = await PickNamesakeByAlbumsAsync(name, hits, libraryAlbums, sf, gate, ct).ConfigureAwait(false);
                if (match == null)
                {
                    DebugLog.Write(LogSource, $"artist lookup: more than one artist named \"{name}\" in {sf}; not guessing");
                    return (ArtistVideoOutcome.NoArtist, 0, null);
                }
            }
            if (match == null) continue;
            return (ArtistVideoOutcome.Found, match.Id, SlugOf(match.LinkUrl));
        }
        if (!answered) return (ArtistVideoOutcome.Failed, 0, null);
        DebugLog.Write(LogSource, $"artist lookup: no artist named exactly \"{name}\"");
        return (ArtistVideoOutcome.NoArtist, 0, null);
    }

    /// <summary>
    /// The artist's page header (logo, picture, wide image) alone, for an artist whose page has
    /// not been read for it yet: the first storefront whose page answers. Answered false when no
    /// page did (offline). Cancellation propagates; nothing else throws.
    /// </summary>
    internal async Task<(bool Answered, AppleArtistPage? Header)> FindArtistPageAsync(long artistId, PoliteGate? gate, CancellationToken ct)
    {
        if (artistId <= 0) return (false, null);
        foreach (var sf in AnimatedSearchStorefronts(false).Concat(AnimatedSearchStorefronts(true)))
        {
            if (gate != null) await gate.WaitTurnAsync(ct).ConfigureAwait(false);
            var html = await GetPageAsync(ArtistPageUrl(sf, null, artistId), ct).ConfigureAwait(false);
            if (html == null) continue;
            var page = ArtistMotionPage.Parse(html, artistId);
            DebugLog.Write(LogSource, $"artist page {artistId} ({sf}): logo {(page.Logo != null ? "yes" : "no")}, " +
                $"picture {(page.Picture != null ? "yes" : "no")}, wide image {(page.Header?.WideHeader != null ? "yes" : "no")}");
            return (true, page.Header);
        }
        return (false, null);
    }

    /// <summary>How much of a page the picture check reads at most: the head (with og:image) ends
    /// at ~7 KB on the pages recorded 12-05; the whole page is 0.7-0.8 MB.</summary>
    internal const int PageHeadMaxBytes = 32 * 1024;

    /// <summary>
    /// The artist's picture from the head of their page only (<see cref="ArtistMotionPage.ParseHeadPicture"/>):
    /// the artist picture check of the library's picture sweep, a few KB instead of the whole
    /// page. A head that cannot say whether its image is the artist's picture or an album cover
    /// (<see cref="ArtistMotionPage.HeadLeavesPictureOpen"/>) has the whole page read for it.
    /// Answered false when no page answered (offline); a page without a picture answers null.
    /// </summary>
    internal async Task<(bool Answered, AppleArtistImage? Picture)> FindArtistPictureAsync(long artistId, PoliteGate? gate, CancellationToken ct)
    {
        if (artistId <= 0) return (false, null);
        foreach (var sf in AnimatedSearchStorefronts(false))
        {
            if (gate != null) await gate.WaitTurnAsync(ct).ConfigureAwait(false);
            var head = await GetPageHeadAsync(ArtistPageUrl(sf, null, artistId), ct).ConfigureAwait(false);
            if (head == null) continue;
            var picture = ArtistMotionPage.ParseHeadPicture(head, artistId);
            if (picture == null && ArtistMotionPage.HeadLeavesPictureOpen(head, artistId))
            {
                if (gate != null) await gate.WaitTurnAsync(ct).ConfigureAwait(false);
                var html = await GetPageAsync(ArtistPageUrl(sf, null, artistId), ct).ConfigureAwait(false);
                if (html == null) continue;
                picture = ArtistMotionPage.Parse(html, artistId).Picture;
                DebugLog.Write(LogSource, $"artist picture {artistId} ({sf}): {(picture != null ? "found" : "none")} (whole page)");
                return (true, picture);
            }
            DebugLog.Write(LogSource, $"artist picture {artistId} ({sf}): {(picture != null ? "found" : "none")}");
            return (true, picture);
        }
        return (false, null);
    }

    /// <summary>The page up to its <c>&lt;/head&gt;</c> (at most <see cref="PageHeadMaxBytes"/>); the
    /// rest is never read. Null on any failure.</summary>
    private async Task<string?> GetPageHeadAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(AppleMusicHtmlUserAgent);
            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) return null;
            if (resp.RequestMessage?.RequestUri is { } final &&
                !final.Host.Equals("music.apple.com", StringComparison.OrdinalIgnoreCase))
                return null;
            await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            var buffer = new byte[PageHeadMaxBytes];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
                if (n == 0) break;
                read += n;
                if (System.Text.Encoding.UTF8.GetString(buffer, 0, read).Contains("</head>", StringComparison.Ordinal)) break;
            }
            return System.Text.Encoding.UTF8.GetString(buffer, 0, read);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DebugLog.Write(LogSource, $"artist page head {url} failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>Saves an artist picture or wide image to <paramref name="partPath"/>: Apple's image
    /// host only, and only real image bytes.</summary>
    internal async Task<bool> DownloadArtistImageAsync(string url, string partPath, CancellationToken ct)
    {
        if (!IsAppleMediaHost(url)) return false;
        var bytes = await DownloadAsync(url, ct).ConfigureAwait(false);
        if (bytes is not { Length: > 0 } || !HttpSafety.LooksLikeImage(bytes)) return false;
        await File.WriteAllBytesAsync(partPath, bytes, ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Saves a logo image to <paramref name="partPath"/>: Apple's image host only, and only
    /// a PNG (the logo is drawn over the hero through its transparency).</summary>
    internal async Task<bool> DownloadArtistLogoAsync(string url, string partPath, CancellationToken ct)
    {
        if (!IsAppleMediaHost(url)) return false;
        var bytes = await DownloadAsync(url, ct).ConfigureAwait(false);
        if (!IsPng(bytes)) return false;
        await File.WriteAllBytesAsync(partPath, bytes!, ct).ConfigureAwait(false);
        return true;
    }

    internal static bool IsPng(byte[]? bytes)
        => bytes is { Length: > 8 } && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47;

    /// <summary>The artist page in a storefront; Apple redirects a missing or stale slug.</summary>
    internal static string ArtistPageUrl(string storefront, string? slug, long artistId)
        => $"{AppleMusicHost}/{Storefront(storefront)}/artist/{(string.IsNullOrWhiteSpace(slug) ? "artist" : slug)}/{artistId}";

    internal static string? SlugOf(string? linkUrl)
    {
        if (string.IsNullOrWhiteSpace(linkUrl)) return null;
        var m = ArtistSlugRegex.Match(linkUrl);
        return m.Success ? m.Groups["slug"].Value : null;
    }

    /// <summary>
    /// The one store artist whose name is exactly <paramref name="name"/> (case, accents and
    /// punctuation aside: <see cref="AnimatedArtworkMatcher.Normalize"/>). Two different
    /// artists of that name set <paramref name="ambiguous"/> and return null.
    /// </summary>
    internal static ArtistHit? MatchArtistExactly(string name, IReadOnlyList<ArtistHit> hits, out bool ambiguous)
    {
        ambiguous = false;
        var wanted = AnimatedArtworkMatcher.Normalize(name);
        if (wanted.Length == 0) return null;
        var exact = hits
            .Where(h => h.Id > 0 && AnimatedArtworkMatcher.Normalize(h.Name) == wanted)
            .GroupBy(h => h.Id)
            .Select(g => g.First())
            .ToList();
        if (exact.Count > 1)
        {
            ambiguous = true;
            return null;
        }
        return exact.FirstOrDefault();
    }

    /// <summary>How many same-name store artists have their releases read to tell them apart.</summary>
    internal const int MaxNamesakes = 5;

    /// <summary>The store artists named exactly <paramref name="name"/>, one row per id.</summary>
    internal static IReadOnlyList<ArtistHit> ExactNameHits(string name, IReadOnlyList<ArtistHit> hits)
    {
        var wanted = AnimatedArtworkMatcher.Normalize(name);
        return hits
            .Where(h => h.Id > 0 && AnimatedArtworkMatcher.Normalize(h.Name) == wanted)
            .GroupBy(h => h.Id)
            .Select(g => g.First())
            .ToList();
    }

    /// <summary>
    /// How many of the library's album titles are among a store artist's release titles. A
    /// release counts when the titles are equal (<see cref="AnimatedArtworkMatcher.Normalize"/>)
    /// or one is the other plus an edition ("Take Care" / "Take Care (Deluxe)").
    /// </summary>
    internal static int CountAlbumsInCommon(IReadOnlyList<string> libraryAlbums, IEnumerable<string> storeReleases)
    {
        var store = storeReleases.Select(AnimatedArtworkMatcher.Normalize).Where(t => t.Length > 0).Distinct().ToList();
        var count = 0;
        foreach (var title in libraryAlbums.Select(AnimatedArtworkMatcher.Normalize).Where(t => t.Length > 0).Distinct())
        {
            if (store.Any(r => r == title
                               || (title.Length >= 4 && r.StartsWith(title + " ", StringComparison.Ordinal))
                               || (r.Length >= 4 && title.StartsWith(r + " ", StringComparison.Ordinal))))
                count++;
        }
        return count;
    }

    /// <summary>The namesake with the most library albums among its releases: at least one, and
    /// more than every other namesake (a tie is no answer). Null otherwise.</summary>
    internal static ArtistHit? PickNamesake(IReadOnlyList<(ArtistHit Hit, int InCommon)> scored)
    {
        var ranked = scored.OrderByDescending(s => s.InCommon).ToList();
        if (ranked.Count == 0 || ranked[0].InCommon == 0) return null;
        if (ranked.Count > 1 && ranked[1].InCommon == ranked[0].InCommon) return null;
        return ranked[0].Hit;
    }

    /// <summary>
    /// Several store artists share the name (owner 11-27: "Drake" and "Juice WRLD" never got a
    /// video, the lookup would not guess between namesakes): each one's releases are read and
    /// the artist whose releases are the library's albums is taken (<see cref="PickNamesake"/>).
    /// When the library's albums say nothing (an artist who is only a guest on other people's
    /// albums has none of their own there), the namesake with by far the largest catalogue is
    /// taken (<see cref="PickNamesakeByCatalogue"/>). Otherwise null: still never a guess.
    /// </summary>
    private async Task<ArtistHit?> PickNamesakeByAlbumsAsync(
        string name, IReadOnlyList<ArtistHit> hits, IReadOnlyList<string>? libraryAlbums,
        string storefront, PoliteGate? gate, CancellationToken ct)
    {
        var albums = libraryAlbums ?? Array.Empty<string>();
        var scored = new List<(ArtistHit Hit, int InCommon)>();
        var sized = new List<(ArtistHit Hit, int Releases)>();
        foreach (var hit in ExactNameHits(name, hits).Take(MaxNamesakes))
        {
            if (gate != null) await gate.WaitTurnAsync(ct).ConfigureAwait(false);
            var releases = await LookupArtistReleasesAsync(hit.Id, storefront, ct).ConfigureAwait(false);
            scored.Add((hit, albums.Count == 0 ? 0 : CountAlbumsInCommon(albums, releases.Select(r => r.CollectionName))));
            sized.Add((hit, releases.Count));
        }
        var pick = PickNamesake(scored);
        var how = "library albums";
        // Only when no namesake shares an album with the library: two that do stay undecided.
        if (pick == null && scored.All(s => s.InCommon == 0))
        {
            pick = PickNamesakeByCatalogue(sized);
            how = "catalogue size";
        }
        DebugLog.Write(LogSource, $"artist video: {scored.Count} artists named \"{name}\" in {storefront}; library albums in common: " +
            string.Join(", ", scored.Select(x => $"{x.Hit.Id}={x.InCommon}")) + "; releases: " +
            string.Join(", ", sized.Select(x => $"{x.Hit.Id}={x.Releases}")) + (pick == null ? "; none stands out" : $"; taking {pick.Id} by {how}"));
        return pick;
    }

    /// <summary>The fewest releases a namesake needs to be taken by its catalogue alone.</summary>
    internal const int NamesakeLeadReleases = 20;

    /// <summary>How many times the runner-up's releases the leading namesake must have.</summary>
    internal const int NamesakeLeadFactor = 4;

    /// <summary>
    /// Discord 12-15 (Riri, after 1.8.0: "online artist lookup just broke"): an artist the library
    /// has only as a guest (Rick Ross, Gunna, Gucci Mane, Juicy J in the owner's own) has no album
    /// there to tell Apple's namesakes apart, so the lookup said "no artist", and the picture went.
    /// Measured 12-15: the known artist had 200 releases (the lookup's limit), the others of that
    /// name 0 to 46 ("Nacho"), mostly under 10. So the namesake with at least
    /// <see cref="NamesakeLeadReleases"/> releases and <see cref="NamesakeLeadFactor"/> times the
    /// next one's is taken; anything closer stays undecided.
    /// </summary>
    internal static ArtistHit? PickNamesakeByCatalogue(IReadOnlyList<(ArtistHit Hit, int Releases)> sized)
    {
        var ranked = sized.OrderByDescending(s => s.Releases).ToList();
        if (ranked.Count == 0 || ranked[0].Releases < NamesakeLeadReleases) return null;
        if (ranked.Count > 1 && ranked[0].Releases < ranked[1].Releases * NamesakeLeadFactor) return null;
        return ranked[0].Hit;
    }

    /// <summary>The artist rows of a /search?entity=musicArtist answer, with their page links.</summary>
    internal static IReadOnlyList<ArtistHit> ParseArtistHits(string json)
    {
        var list = new List<ArtistHit>();
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return list;
        foreach (var item in results.EnumerateArray())
        {
            if (item.TryGetProperty("wrapperType", out var w) && w.GetString() == "artist" &&
                item.TryGetProperty("artistId", out var idNode) && idNode.TryGetInt64(out var id) &&
                item.TryGetProperty("artistName", out var n) && n.GetString() is { Length: > 0 } artist)
            {
                var link = item.TryGetProperty("artistLinkUrl", out var l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
                list.Add(new ArtistHit(artist, id, link));
            }
        }
        return list;
    }

    /// <summary>The artist search in one storefront; null when Apple did not answer.</summary>
    private async Task<IReadOnlyList<ArtistHit>?> SearchArtistHitsAsync(string term, string country, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync(ArtistSearchUrl(term, country), ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                DebugLog.Write(LogSource, $"artist video: artist search in {country} returned HTTP {(int)resp.StatusCode}");
                return null;
            }
            var json = await HttpSafety.ReadStringBoundedAsync(resp.Content, ct: ct).ConfigureAwait(false);
            return ParseArtistHits(json);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DebugLog.Write(LogSource, $"artist video: artist search in {country} failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>An Apple Music page as the browser gets it; null on any failure.</summary>
    private async Task<string?> GetPageAsync(string url, CancellationToken ct)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.UserAgent.ParseAdd(AppleMusicHtmlUserAgent);
            using var resp = await _http.SendAsync(req, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                DebugLog.Write(LogSource, $"artist page {url} returned HTTP {(int)resp.StatusCode}");
                return null;
            }
            // A redirect must stay on Apple Music.
            if (resp.RequestMessage?.RequestUri is { } final &&
                !final.Host.Equals("music.apple.com", StringComparison.OrdinalIgnoreCase))
                return null;
            return await HttpSafety.ReadStringBoundedAsync(resp.Content, ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            DebugLog.Write(LogSource, $"artist page {url} failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The variant an artist video is saved at: SDR only, never above 1920x1080; H.264 when
    /// there is one (H.265 only when the master has no H.264 at all); the smallest frame at
    /// least <see cref="ArtistVideoWantedWidth"/> wide (else the largest there is); and of that
    /// frame the lightest stream: the hero shows it darkened and decoded at 960 px, so a bigger
    /// frame or a heavier encode only costs CPU and cache space. Owner 11-26 "slow and choppy":
    /// LibVLC software decode of a 24 fps H.264 clip into the 960x540 buffer measured ~30% of a
    /// core at 1920x1080 against ~8-11% at 960x540 (ArtistVideoPerfProbeTests).
    /// </summary>
    /// <param name="quality">Settings › Artwork › Artist Video Quality
    /// (<see cref="Noctis.Models.ArtistVideoQualities"/>): 1080p and 2160p take the stream of that
    /// size (<see cref="PickArtistVideoTier"/>); a master without it falls back a step (2160p to
    /// 1080p, 1080p to the hero-size stream described above).</param>
    internal static AnimatedArtworkVariant? PickArtistVideoVariant(
        IReadOnlyList<AnimatedArtworkVariant> variants, string? quality = null)
    {
        var q = Noctis.Models.ArtistVideoQualities.Normalize(quality);
        if (q == Noctis.Models.ArtistVideoQualities.P2160 &&
            PickArtistVideoTier(variants, Noctis.Models.ArtistVideoQualities.WantedLongSide(q)) is { } uhd)
            return uhd;
        if (q != Noctis.Models.ArtistVideoQualities.Standard &&
            PickArtistVideoTier(variants, Noctis.Models.ArtistVideoQualities.WantedLongSide(Noctis.Models.ArtistVideoQualities.P1080)) is { } fhd)
            return fhd;

        var pool = variants
            .Where(v => v.IsHls && v.Width > 0 && v.Height > 0
                        && v.Width <= ArtistVideoMaxWidth && v.Height <= ArtistVideoMaxHeight
                        && (v.VideoRange.Length == 0 || v.VideoRange.Equals("SDR", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var h264 = pool.Where(v => GetCodecFamily(v.Codec) == "h.264").ToList();
        if (h264.Count > 0) pool = h264;
        var wideEnough = pool.Where(v => v.Width >= ArtistVideoWantedWidth).ToList();
        if (wideEnough.Count > 0)
            return wideEnough
                .OrderBy(v => (long)v.Width * v.Height)
                .ThenBy(v => v.Bandwidth)
                .FirstOrDefault();
        return pool
            .OrderByDescending(v => (long)v.Width * v.Height)
            .ThenBy(v => v.Bandwidth)
            .FirstOrDefault();
    }

    /// <summary>
    /// The SDR stream whose long side is <paramref name="longSide"/> (within 10%), null when the
    /// master has none. H.264 before H.265 (8-bit, lighter to decode in software: at 1080p ~200 MB
    /// against ~370 MB of decoder memory, ArtistVideoPerfProbeTests.DecodeCost_PerQuality), and of
    /// those the lightest of Apple's bitrates: 11-30 masters carry four 1080p and three 2160p
    /// bitrates, the top ones about 3x the file of the lightest, which already plays clean behind
    /// the hero's darkening.
    /// </summary>
    internal static AnimatedArtworkVariant? PickArtistVideoTier(IReadOnlyList<AnimatedArtworkVariant> variants, int longSide)
    {
        var tier = variants
            .Where(v => v.IsHls && v.Width > 0 && v.Height > 0
                        && Math.Abs(Math.Max(v.Width, v.Height) - longSide) <= longSide / 10
                        && (v.VideoRange.Length == 0 || v.VideoRange.Equals("SDR", StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var h264 = tier.Where(v => GetCodecFamily(v.Codec) == "h.264").ToList();
        if (h264.Count > 0) tier = h264;
        return tier.OrderBy(v => v.Bandwidth).FirstOrDefault();
    }
}
