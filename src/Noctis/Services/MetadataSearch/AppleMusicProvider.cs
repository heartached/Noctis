using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Noctis.Models;

namespace Noctis.Services.MetadataSearch;

/// <summary>
/// Apple Music catalogue through the public iTunes Search/Lookup API (keyless). Best source
/// for presentation: clean store titles, copyright line, explicit flag, track/disc numbers
/// with counts, a single curated genre, and the largest covers (the artwork CDN serves any
/// requested size up to the master — 3000 px is asked for). No ISRC, label or composer, and
/// no ISRC lookup (verified 2026-10-08 and again 11-30: <c>lookup?isrc=</c> returns 0 results
/// for a valid code); <c>lookup?upc=</c> does find a release by its barcode.
/// Apple asks for ~20 calls/minute, so at most two requests per search (three when a track
/// search knows the user's edition and the song sits on two albums).
/// </summary>
public sealed partial class AppleMusicProvider : IMetadataProvider
{
    private const string Api = "https://itunes.apple.com";
    private const string Country = "us";
    private const int AlbumLookupTop = 2;

    private readonly ProviderHttp _http;

    public AppleMusicProvider(HttpClient http, LruCache<string, string>? cache = null, RequestPacer? pacer = null)
        => _http = new ProviderHttp(http, pacer ?? RequestPacer.AppleMusic, cache);

    public string Name => ProviderNames.AppleMusic;
    public TimeSpan Timeout => TimeSpan.FromSeconds(12);
    public bool IsEnabled(AppSettings settings) => settings.AppleMusicMetadataEnabled;

    public Task<IReadOnlyList<MetadataCandidate>> SearchAsync(MetadataQuery query, CancellationToken ct)
        => query.AlbumScope ? SearchAlbumsAsync(query, ct) : SearchSongsAsync(query, ct);

    private async Task<IReadOnlyList<MetadataCandidate>> SearchSongsAsync(MetadataQuery q, CancellationToken ct)
    {
        var title = MatchText.StripFeaturing(q.Title);
        var country = Storefront(q);
        // The file's barcode names its exact release (owner 11-30: "Difficult - Single",
        // UPC 00602448633637, was never offered: Apple's text search lists the song only on
        // "Good Riddance (Deluxe)", while lookup?upc= returns the single).
        var exact = q.Barcode.Length > 0 ? await TryBarcodeAsync(q, country, ct).ConfigureAwait(false) : null;
        if (title.Length == 0) return exact is null ? Array.Empty<MetadataCandidate>() : new[] { exact };

        var term = DeezerProvider.BuildTerm(q.Artist.Length > 0 ? q.Artist : q.AlbumArtist, title);
        var rows = ParseSongRows(await _http.GetStringAsync(SongSearchUrl(term, country), ct).ConfigureAwait(false));
        if (rows.Count == 0 && country != Country)
        {
            country = Country;
            rows = ParseSongRows(await _http.GetStringAsync(SongSearchUrl(term, country), ct).ConfigureAwait(false));
        }
        var songs = rows.Select(r => r.Candidate).Where(c => exact is null || c.ProviderId != exact.ProviderId).ToList();
        // The best text hit still gets its album record: without it the song row's stale track
        // count kept it from merging with the same release from the other sources (bench:
        // "Peaches" lost its copyright line when this lookup was skipped).
        if (exact is not null) songs.Insert(0, exact);

        // Only the album record carries the copyright line, the album's own date and its real
        // track count; fetch it for the best hit (by our score). When the user's edition is
        // known, also for the best hit's twin on another collection: Apple lists the same song
        // on its explicit and clean albums, and the song rows can't tell them apart (live
        // 10-08: "Talk Of The Town" sits on a 17-track explicit and a 15-track clean album, and
        // both rows say trackCount 15).
        var ranked = songs.Where(c => c != exact).Select(c => CandidateScorer.ScoreTrack(q, c)).OrderByDescending(c => c.Confidence).ToList();
        if (ranked.Count == 0) return songs;
        var best = ranked[0];
        var picks = ranked
            .Where(c => c.ProviderId == best.ProviderId || (EditionMatch.HasContext(q) && SameRecording(c, best)))
            .Select(c => (c.ProviderId, CollectionId: rows.First(r => r.Candidate.ProviderId == c.ProviderId).CollectionId))
            .Where(p => p.CollectionId.Length > 0)
            .DistinctBy(p => p.CollectionId)
            .Take(EditionMatch.HasContext(q) ? AlbumLookupTop : 1)
            .ToList();
        foreach (var (songId, collectionId) in picks)
        {
            try
            {
                var lookup = await _http.GetStringAsync(LookupUrl(collectionId, country), ct).ConfigureAwait(false);
                if (lookup is not null)
                {
                    var i = songs.FindIndex(s => s.ProviderId == songId);
                    songs[i] = ApplyCollection(songs[i], lookup);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { /* keep the search hit */ }
        }
        return songs;
    }

    /// <summary>The song on the release with the file's barcode, or null. A failed lookup is
    /// no answer: the text search still runs.</summary>
    private async Task<MetadataCandidate?> TryBarcodeAsync(MetadataQuery q, string country, CancellationToken ct)
    {
        var code = MatchText.NormalizeCode(q.Barcode);
        if (code.Length < 8) return null;
        try
        {
            var json = await _http.GetStringAsync(BarcodeUrl(code, country), ct).ConfigureAwait(false);
            if (ParseBarcodeLookup(json, q) is { } hit) return hit;
            if (country == Country) return null;
            json = await _http.GetStringAsync(BarcodeUrl(code, Country), ct).ConfigureAwait(false);
            return ParseBarcodeLookup(json, q);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception) { return null; }
    }

    private static string BarcodeUrl(string code, string country)
        => $"{Api}/lookup?upc={Uri.EscapeDataString(code)}&entity=song&country={country}";

    /// <summary>
    /// The query's song on a <c>lookup?upc=…&amp;entity=song</c> release: the row with its title,
    /// else its disc and track number. Apple sometimes lists a single with no song row at all
    /// (verified 11-30: UPC 00602448633637 "Difficult - Single" returns only its collection;
    /// the song now lives on the album), so a one-track release stands for its song, named as
    /// Apple names the single. The barcode is the file's own.
    /// </summary>
    public static MetadataCandidate? ParseBarcodeLookup(string? json, MetadataQuery q)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        var rows = ParseSongs(json);
        var song = rows.FirstOrDefault(r => Relevance.TitleMatches(q.Title, r.Title))
                   ?? rows.FirstOrDefault(r => q.TrackNumber is > 0 && r.TrackNumber == q.TrackNumber && (r.DiscNumber ?? 1) == (q.DiscNumber ?? 1))
                   ?? (rows.Count == 1 ? rows[0] : null);
        var barcode = q.Barcode.Trim();
        if (song is not null)
            return ApplyCollection(song, json) with { Barcode = barcode };

        using var doc = JsonDocument.Parse(json);
        var album = Json.Arr(doc.RootElement, "results").Select(ReadCollection).FirstOrDefault(c => c is not null);
        if (album is null || album.TrackCount != 1) return null;
        return album with
        {
            Title = AlbumTitleNormalizer.Normalize(album.Album),
            TrackNumber = 1,
            DiscNumber = 1,
            DiscCount = 1,
            Barcode = barcode,
        };
    }

    /// <summary>
    /// The store whose catalogue speaks the query's script. The US store names Japanese
    /// releases in romaji ("Gurenge" for 紅蓮華) and Russian ones often in Latin letters, so a
    /// file tagged in the original script never matched them (verified 11-30: jp returns
    /// 紅蓮華 · LiSA and プラスティック・ラブ · 竹内まりや, ru returns Кукла колдуна · Король и Шут).
    /// Korean and Arabic are not here: the kr store answered with nothing and eg/ae with the
    /// same Latin names as us. When the store has no hit the US one is asked.
    /// </summary>
    internal static string Storefront(MetadataQuery q)
    {
        bool kana = false, han = false, hangul = false, cyrillic = false;
        foreach (var ch in q.Title + " " + q.Artist + " " + q.Album)
        {
            if (ch is >= '぀' and <= 'ヿ') kana = true;
            else if (ch is >= '一' and <= '鿿') han = true;
            else if (ch is >= '가' and <= '힯') hangul = true;
            else if (ch is >= 'Ѐ' and <= 'ӿ') cyrillic = true;
        }
        if (kana || (han && !hangul)) return "jp";
        if (cyrillic) return "ru";
        return Country;
    }

    private static string SongSearchUrl(string term, string country)
        => $"{Api}/search?term={Uri.EscapeDataString(term)}&media=music&entity=song&country={country}&limit=15";

    // Same title (with version markers) and length: the same song on another album.
    private static bool SameRecording(MetadataCandidate a, MetadataCandidate b)
    {
        var x = MatchText.AnalyzeTitle(a.Title);
        var y = MatchText.AnalyzeTitle(b.Title);
        return x.Base == y.Base && x.Markers.SetEquals(y.Markers)
               && a.Duration is { } da && b.Duration is { } db && Math.Abs((da - db).TotalSeconds) <= 3;
    }

    private async Task<IReadOnlyList<MetadataCandidate>> SearchAlbumsAsync(MetadataQuery q, CancellationToken ct)
    {
        var artist = q.AlbumArtist.Length > 0 ? q.AlbumArtist : q.Artist;
        var term = DeezerProvider.BuildTerm(artist, q.Album);
        // The album's barcode names the release (lookup?upc= returns it with its songs).
        MetadataCandidate? exact = null;
        if (MatchText.NormalizeCode(q.Barcode) is { Length: >= 8 } code)
        {
            try
            {
                var json = await _http.GetStringAsync(BarcodeUrl(code, Country), ct).ConfigureAwait(false);
                if (json is not null && ParseAlbumLookup(json) is { } release) exact = release with { Barcode = q.Barcode.Trim() };
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { /* the text search below */ }
        }
        if (q.Album.Trim().Length == 0) return exact is null ? Array.Empty<MetadataCandidate>() : new[] { exact };
        var hits = ParseCollections(await _http.GetStringAsync(AlbumSearchUrl(term), ct).ConfigureAwait(false));
        if (exact is not null) hits = hits.Where(h => h.ProviderId != exact.ProviderId).ToList();
        var normalized = AlbumTitleNormalizer.Normalize(q.Album);
        if (hits.Count == 0 && !string.Equals(normalized, q.Album.Trim(), StringComparison.OrdinalIgnoreCase))
            hits = ParseCollections(await _http.GetStringAsync(AlbumSearchUrl(DeezerProvider.BuildTerm(artist, normalized)), ct).ConfigureAwait(false));

        var top = hits.Select(c => CandidateScorer.ScoreAlbum(q, c))
            .OrderByDescending(c => c.Confidence)
            .Take(AlbumLookupTop)
            .Select(c => c.ProviderId)
            .ToList();
        var result = new List<MetadataCandidate>(hits.Count + 1);
        if (exact is not null) result.Add(exact);
        foreach (var hit in hits)
        {
            if (!top.Contains(hit.ProviderId) || exact is not null) { result.Add(hit); continue; }
            try
            {
                var json = await _http.GetStringAsync(LookupUrl(hit.ProviderId), ct).ConfigureAwait(false);
                result.Add(json is null ? hit : ParseAlbumLookup(json) ?? hit);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { result.Add(hit); }
        }
        return result;
    }

    private static string AlbumSearchUrl(string term)
        => $"{Api}/search?term={Uri.EscapeDataString(term)}&media=music&entity=album&country={Country}&limit=10";

    private static string LookupUrl(string collectionId, string country = Country)
        => $"{Api}/lookup?id={Uri.EscapeDataString(collectionId)}&entity=song&country={country}";

    // ── Parsing (pure; tested against recorded responses) ──

    [GeneratedRegex(@"/\d+x\d+bb\.(?:jpg|jpeg|png|webp)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ArtworkSize();

    /// <summary>Rewrites an Apple artwork URL ("…/100x100bb.jpg") to another square size.</summary>
    public static Uri? ResizeArtwork(string url, int size)
    {
        if (string.IsNullOrWhiteSpace(url) || !ArtworkSize().IsMatch(url)) return Json.Url(url);
        return Json.Url(ArtworkSize().Replace(url, $"/{size}x{size}bb.jpg"));
    }

    /// <summary>Parses song rows from a <c>/search?entity=song</c> or <c>/lookup</c> payload.</summary>
    public static IReadOnlyList<MetadataCandidate> ParseSongs(string? json)
        => ParseSongRows(json).Select(r => r.Candidate).ToList();

    /// <summary>Song rows with their album (collection) id, for the album lookup.</summary>
    internal static IReadOnlyList<(MetadataCandidate Candidate, string CollectionId)> ParseSongRows(string? json)
    {
        var list = new List<(MetadataCandidate, string)>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        using var doc = JsonDocument.Parse(json);
        foreach (var r in Json.Arr(doc.RootElement, "results"))
        {
            if (Json.Str(r, "wrapperType") != "track" || Json.Str(r, "kind") != "song") continue;
            var id = Json.Long(r, "trackId");
            var title = Json.Str(r, "trackName");
            if (id is null || title.Length == 0) continue;
            var (date, year) = MatchText.ParseDate(Json.Str(r, "releaseDate"));
            var artist = Json.Str(r, "artistName");
            var collectionArtist = Json.Str(r, "collectionArtistName");
            var art = Json.Str(r, "artworkUrl100");
            var collectionId = Json.Long(r, "collectionId")?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
            list.Add((new MetadataCandidate
            {
                Provider = ProviderNames.AppleMusic,
                ProviderId = id.Value.ToString(CultureInfo.InvariantCulture),
                WebUrl = Json.Url(Json.Str(r, "trackViewUrl")),
                Title = title,
                Artist = artist,
                Album = Json.Str(r, "collectionName"),
                AlbumArtist = collectionArtist.Length > 0 ? collectionArtist : artist,
                ReleaseDate = date,
                Year = year,
                Genre = Json.Str(r, "primaryGenreName"),
                TrackNumber = Json.Int(r, "trackNumber") is > 0 and var tn ? tn : null,
                TrackCount = Json.Int(r, "trackCount") is > 0 and var tc ? tc : null,
                DiscNumber = Json.Int(r, "discNumber") is > 0 and var dn ? dn : null,
                DiscCount = Json.Int(r, "discCount") is > 0 and var dc ? dc : null,
                Explicit = Explicitness(Json.Str(r, "trackExplicitness")),
                ExplicitEdition = Edition(Json.Str(r, "collectionExplicitness")),
                Duration = Json.Millis(Json.Long(r, "trackTimeMillis")),
                ArtworkUrl = ResizeArtwork(art, 3000),
                ArtworkThumbUrl = ResizeArtwork(art, 300),
            }, collectionId));
        }
        return list;
    }

    /// <summary>Parses album rows from a <c>/search?entity=album</c> payload.</summary>
    public static IReadOnlyList<MetadataCandidate> ParseCollections(string? json)
    {
        var list = new List<MetadataCandidate>();
        if (string.IsNullOrWhiteSpace(json)) return list;
        using var doc = JsonDocument.Parse(json);
        foreach (var r in Json.Arr(doc.RootElement, "results"))
            if (ReadCollection(r) is { } c) list.Add(c);
        return list;
    }

    private static MetadataCandidate? ReadCollection(JsonElement r)
    {
        if (Json.Str(r, "wrapperType") != "collection") return null;
        var id = Json.Long(r, "collectionId");
        var title = Json.Str(r, "collectionName");
        if (id is null || title.Length == 0) return null;
        var (date, year) = MatchText.ParseDate(Json.Str(r, "releaseDate"));
        var artist = Json.Str(r, "artistName");
        var art = Json.Str(r, "artworkUrl100");
        return new MetadataCandidate
        {
            Provider = ProviderNames.AppleMusic,
            ProviderId = id.Value.ToString(CultureInfo.InvariantCulture),
            WebUrl = Json.Url(Json.Str(r, "collectionViewUrl")),
            Album = title,
            Artist = artist,
            AlbumArtist = artist,
            ReleaseDate = date,
            Year = year,
            Genre = Json.Str(r, "primaryGenreName"),
            Copyright = Json.Str(r, "copyright"),
            TrackCount = Json.Int(r, "trackCount") is > 0 and var tc ? tc : null,
            Explicit = Explicitness(Json.Str(r, "collectionExplicitness")),
            ExplicitEdition = Edition(Json.Str(r, "collectionExplicitness")),
            ArtworkUrl = ResizeArtwork(art, 3000),
            ArtworkThumbUrl = ResizeArtwork(art, 300),
        };
    }

    /// <summary>Parses a <c>/lookup?id={collectionId}&amp;entity=song</c> payload into a full
    /// release candidate with its track list.</summary>
    public static MetadataCandidate? ParseAlbumLookup(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var rows = Json.Arr(doc.RootElement, "results").ToList();
        var album = rows.Select(ReadCollection).FirstOrDefault(c => c is not null);
        if (album is null) return null;
        var songs = ParseSongs(json);
        var tracks = songs
            .OrderBy(s => s.DiscNumber ?? 1).ThenBy(s => s.TrackNumber ?? int.MaxValue)
            .Select(s => new CandidateTrack
            {
                Title = s.Title,
                Artist = s.Artist,
                TrackNumber = s.TrackNumber,
                DiscNumber = s.DiscNumber,
                Duration = s.Duration,
                Explicit = s.Explicit,
            }).ToList();
        return album with
        {
            Tracks = tracks,
            DiscCount = songs.Select(s => s.DiscCount).FirstOrDefault(d => d is > 0),
            TrackCount = album.TrackCount ?? (tracks.Count > 0 ? tracks.Count : null),
        };
    }

    /// <summary>Adds the album record's copyright, date, album artist and real track/disc
    /// counts to a song candidate.</summary>
    public static MetadataCandidate ApplyCollection(MetadataCandidate song, string lookupJson)
    {
        var album = ParseAlbumLookup(lookupJson);
        if (album is null) return song;
        return song with
        {
            TrackCount = DiscTrackCount(lookupJson, song.DiscNumber ?? 1) ?? song.TrackCount,
            DiscCount = album.DiscCount ?? song.DiscCount,
            Copyright = album.Copyright,
            // A song's own releaseDate is when it first came out (often its single); the album
            // date is what an album track is tagged with.
            ReleaseDate = album.ReleaseDate.Length > 0 ? album.ReleaseDate : song.ReleaseDate,
            Year = album.Year ?? song.Year,
            AlbumArtist = album.AlbumArtist.Length > 0 ? album.AlbumArtist : song.AlbumArtist,
        };
    }

    /// <summary>
    /// The real size of one disc of a looked-up album. A song row's trackCount is the album's
    /// size when that song was added, not now: verified live 10-08 on the 17-track "Come Home
    /// The Kids Miss You" (1618136433) — the 15 song rows say 15, the two items added after
    /// them (music videos, tracks 16-17) say 17, and so does the collection. Every track row
    /// counts, videos included, as Apple's (and the downloaded files') numbering does.
    /// </summary>
    internal static int? DiscTrackCount(string lookupJson, int disc)
    {
        using var doc = JsonDocument.Parse(lookupJson);
        var rows = Json.Arr(doc.RootElement, "results").ToList();
        var onDisc = rows.Where(r => Json.Str(r, "wrapperType") == "track" && (Json.Int(r, "discNumber") ?? 1) == disc).ToList();
        if (onDisc.Count == 0) return null;
        var count = Math.Max(onDisc.Count, onDisc.Max(r => Math.Max(Json.Int(r, "trackCount") ?? 0, Json.Int(r, "trackNumber") ?? 0)));
        // A one-disc album's collection count is that disc's count.
        var collection = rows.FirstOrDefault(r => Json.Str(r, "wrapperType") == "collection");
        var discs = onDisc.Max(r => Json.Int(r, "discCount") ?? 1);
        if (discs <= 1 && Json.Int(collection, "trackCount") is > 0 and var total) count = Math.Max(count, total);
        return count;
    }

    /// <summary>Apple's collectionExplicitness: "explicit" / "cleaned" name the two editions;
    /// "notExplicit" is an album without such a pair.</summary>
    private static bool? Edition(string collectionExplicitness) => collectionExplicitness switch
    {
        "explicit" => true,
        "cleaned" => false,
        _ => null,
    };

    private static bool? Explicitness(string value) => value switch
    {
        "explicit" => true,
        "cleaned" or "notExplicit" => false,
        _ => null,
    };
}
