using System.Net;
using System.Text.Json;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Album descriptions come from Apple Music first (the editorial text of the album's page, in
/// the app's language where Apple has it) and from Last.fm as the backup. Last.fm has refused
/// every read with the app's key since 12-2026 ("Pro Required", error 33): that refusal must
/// not be cached as "this album has no description", and descriptions cached before Apple was
/// a source are asked about once more.
/// </summary>
public class AppleMusicDescriptionsTests : IDisposable
{
    private readonly string _dir =
        Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public AppleMusicDescriptionsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string CachePath => Path.Combine(_dir, "cache", "lastfm_album_descriptions.json");

    private sealed class Handler(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request.RequestUri!);
            return Task.FromResult(respond(request.RequestUri!));
        }

        public int Count(string host) { lock (Requests) return Requests.Count(u => u.Host == host); }

        public HttpResponseMessage Respond(Uri uri) => respond(uri);
    }

    private static HttpResponseMessage Ok(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body) };

    private static string Search(params (string Name, string Artist, string Url)[] results) =>
        JsonSerializer.Serialize(new
        {
            results = results.Select(r => new { collectionName = r.Name, artistName = r.Artist, collectionViewUrl = r.Url }),
        });

    private static string Page(string? paragraph)
    {
        var item = paragraph == null
            ? (object)new { title = "x" }
            : new { title = "x", modalPresentationDescriptor = new { headerTitle = "x", paragraphText = paragraph } };
        var data = JsonSerializer.Serialize(new
        {
            data = new[] { new { data = new { sections = new[] { new { items = new[] { item } } } } } },
        });
        return "<html><head><script type=\"application/json\" id=\"serialized-server-data\">" + data + "</script></head></html>";
    }

    private const string ProRequired =
        "{\"message\":\"Pro Required - The owner of this API key must have an active Pro subscription to call this method\",\"error\":33}";

    private const string LastFmWiki =
        "{\"album\":{\"wiki\":{\"summary\":\"From Last.fm.\",\"content\":\"From Last.fm.\\n\\nMore.\"}}}";

    [Fact]
    public async Task AppleText_IsUsedFirst_Cleaned_AndLastFmIsNotAsked()
    {
        var handler = new Handler(u => u.Host switch
        {
            "itunes.apple.com" => Ok(Search(("Midnights", "Taylor Swift", "https://music.apple.com/us/album/midnights/1649434004?uo=4"))),
            "music.apple.com" => Ok(Page("Let’s start with <i>that</i> speech.\n\nSecond paragraph.")),
            _ => Ok(LastFmWiki),
        });
        var http = new HttpClient(handler);
        var store = new LastFmAlbumDescriptions(http, CachePath, apple: new AppleMusicDescriptions(http));

        // The album page asks for both at once: one lookup answers both.
        var summary = store.GetAsync("Taylor Swift", "Midnights", preferFullText: false);
        var full = store.GetAsync("Taylor Swift", "Midnights", preferFullText: true);
        Assert.Equal("Let’s start with that speech.\n\nSecond paragraph.", await full);
        // The short text keeps the paragraphs apart, one line each (lead 12-16: they ran together).
        Assert.Equal("Let’s start with that speech.\nSecond paragraph.", await summary);

        Assert.Equal(1, handler.Count("itunes.apple.com"));
        Assert.Equal(1, handler.Count("music.apple.com"));
        Assert.Equal(0, handler.Count("ws.audioscrobbler.com"));
        // The page is asked for without the tracking query.
        Assert.Equal("https://music.apple.com/us/album/midnights/1649434004", handler.Requests.Single(u => u.Host == "music.apple.com").ToString());

        using var doc = JsonDocument.Parse(File.ReadAllText(CachePath));
        Assert.Equal("apple", doc.RootElement.GetProperty("taylor swift::midnights").GetProperty("Source").GetString());
    }

    [Fact]
    public async Task NoAppleText_FallsBackToLastFm()
    {
        var handler = new Handler(u => u.Host switch
        {
            "itunes.apple.com" => Ok(Search(("Album", "Artist", "https://music.apple.com/us/album/album/1"))),
            "music.apple.com" => Ok(Page(null)),
            _ => Ok(LastFmWiki),
        });
        var http = new HttpClient(handler);
        var store = new LastFmAlbumDescriptions(http, CachePath, apple: new AppleMusicDescriptions(http));

        Assert.Equal("From Last.fm.\n\nMore.", await store.GetAsync("Artist", "Album", preferFullText: true));
        using var doc = JsonDocument.Parse(File.ReadAllText(CachePath));
        Assert.Equal("lastfm", doc.RootElement.GetProperty("artist::album").GetProperty("Source").GetString());
    }

    [Fact]
    public async Task LastFmRefusingTheKey_IsNotCachedAsNone_WithoutApple_OnThePhone()
    {
        var handler = new Handler(_ => Ok(ProRequired));
        var phone = new LastFmAlbumDescriptions(new HttpClient(handler), CachePath, rememberFailedLookups: false);

        Assert.Null(await phone.GetAsync("Artist", "Deluxe Album (Deluxe)", preferFullText: true));
        Assert.False(File.Exists(CachePath));
        // The refusal is about the key, not the name: the other spellings are not tried.
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task EntryCachedBeforeApple_IsAskedOnceMore_AndAGoodLastFmTextSurvives()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
        // "poisoned": Last.fm's refusal was stored as "no description". "kept": a real wiki text.
        File.WriteAllText(CachePath,
            "{\"artist::poisoned\":{\"Summary\":\"\",\"FullContent\":\"\",\"UserOverride\":null,\"UpdatedUtc\":\"2026-12-01T00:00:00Z\"}," +
            "\"artist::kept\":{\"Summary\":\"Old text.\",\"FullContent\":\"Old text.\",\"UserOverride\":null,\"UpdatedUtc\":\"2026-12-01T00:00:00Z\"}," +
            "\"artist::mine\":{\"Summary\":\"\",\"FullContent\":\"\",\"UserOverride\":\"My words.\",\"UpdatedUtc\":\"2026-12-01T00:00:00Z\"}}");

        var handler = new Handler(u => u.Host switch
        {
            "itunes.apple.com" => Ok(Search(("Poisoned", "Artist", "https://music.apple.com/us/album/poisoned/2"))),
            "music.apple.com" => Ok(Page("Apple's words.")),
            _ => Ok(ProRequired),
        });
        var http = new HttpClient(handler);
        var store = new LastFmAlbumDescriptions(http, CachePath, apple: new AppleMusicDescriptions(http));

        Assert.Equal("Apple's words.", await store.GetAsync("Artist", "Poisoned", preferFullText: true));

        // Apple has no such album and Last.fm refuses: the text already held stays, and the
        // album is not asked about again at the next visit.
        Assert.Equal("Old text.", await store.GetAsync("Artist", "Kept", preferFullText: true));
        var asked = handler.Requests.Count;
        Assert.Equal("Old text.", await store.GetAsync("Artist", "Kept", preferFullText: true));
        Assert.Equal(asked, handler.Requests.Count);

        // The user's own text is never looked up over.
        Assert.Equal("My words.", await store.GetAsync("Artist", "Mine", preferFullText: true));
        Assert.Equal(asked, handler.Requests.Count);

        // A fresh store reads the same answers from the file without the network.
        var offline = new LastFmAlbumDescriptions(new HttpClient(new Handler(_ => throw new HttpRequestException("offline"))), CachePath,
            apple: new AppleMusicDescriptions(new HttpClient(new Handler(_ => throw new HttpRequestException("offline")))));
        Assert.Equal("Apple's words.", await offline.GetAsync("Artist", "Poisoned", preferFullText: true));
        Assert.Equal("Old text.", await offline.GetAsync("Artist", "Kept", preferFullText: true));
    }

    [Fact]
    public async Task AppLanguage_AsksItsStorefrontFirst_ThenTheUsOne()
    {
        var handler = new Handler(u => u.Host switch
        {
            "itunes.apple.com" => Ok(Search(("Album", "Artist",
                u.Query.Contains("country=de") ? "https://music.apple.com/de/album/album/1" : "https://music.apple.com/us/album/album/1"))),
            "music.apple.com" => Ok(Page(u.AbsolutePath.StartsWith("/de/") ? null : "English words.")),
            _ => Ok(ProRequired),
        });
        var apple = new AppleMusicDescriptions(new HttpClient(handler), () => "de");

        var (text, answered) = await apple.FindAsync("Artist", "Album");
        Assert.Equal("English words.", text);
        Assert.True(answered);
        Assert.Contains("country=de", handler.Requests[0].Query);
        // The German page has no text: Apple's German artists are asked for the album's other
        // records (none here), then the US storefront.
        Assert.Equal(new[] { "/search", "/de/album/album/1", "/search", "/search", "/us/album/album/1" },
            handler.Requests.Select(u => u.AbsolutePath));
        Assert.Contains("entity=musicArtist", handler.Requests[2].Query);
        Assert.Contains("country=de", handler.Requests[2].Query);
        Assert.Contains("entity=album", handler.Requests[3].Query);
        Assert.Contains("country=us", handler.Requests[3].Query);

        Assert.Equal(new[] { "us" }, AppleMusicDescriptions.Storefronts("en"));
        Assert.Equal(new[] { "us" }, AppleMusicDescriptions.Storefronts(null));
        Assert.Equal(new[] { "jp", "us" }, AppleMusicDescriptions.Storefronts("ja"));
        Assert.Equal(new[] { "cn", "us" }, AppleMusicDescriptions.Storefronts("zh-Hans"));
        Assert.Equal(new[] { "tw", "us" }, AppleMusicDescriptions.Storefronts("zh-Hant"));
        Assert.Equal(new[] { "us" }, AppleMusicDescriptions.Storefronts("fa"));
    }

    [Fact]
    public async Task AppleUnreachable_IsNoAnswer_AndNothingIsCachedOnThePhone()
    {
        var handler = new Handler(u => u.Host == "ws.audioscrobbler.com"
            ? Ok(ProRequired)
            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var http = new HttpClient(handler);
        var phone = new LastFmAlbumDescriptions(http, CachePath, rememberFailedLookups: false, apple: new AppleMusicDescriptions(http));

        Assert.Null(await phone.GetAsync("Artist", "Album", preferFullText: true));
        Assert.False(File.Exists(CachePath));
    }

    [Theory]
    // The same name wins over an edition of it.
    [InlineData("Red", "https://music.apple.com/us/album/red/1")]
    [InlineData("Red (Deluxe Edition)", "https://music.apple.com/us/album/red-deluxe/2")]
    // An edition Apple does not list reads the base record's text.
    [InlineData("Red (Expanded Edition)", "https://music.apple.com/us/album/red/1")]
    // A single is filed as "Name - Single".
    [InlineData("Only One", "https://music.apple.com/us/album/only-one-single/3")]
    // A soundtrack single keeps its film in the name on Apple Music, rarely in the tags.
    [InlineData("What Was I Made For", "https://music.apple.com/us/album/what-was-i-made-for-single/4")]
    public void PickAlbumPage_FindsTheRecord(string album, string expected)
    {
        var json = Search(
            ("Red (Deluxe Edition)", "Taylor Swift", "https://music.apple.com/us/album/red-deluxe/2?uo=4"),
            ("Red", "Taylor Swift", "https://music.apple.com/us/album/red/1?uo=4"),
            ("Only One - Single", "Taylor Swift", "https://music.apple.com/us/album/only-one-single/3?uo=4"),
            ("What Was I Made For? (From The Motion Picture \"Barbie\") - Single", "Taylor Swift", "https://music.apple.com/us/album/what-was-i-made-for-single/4?uo=4"));
        Assert.Equal(expected, AppleMusicDescriptions.PickAlbumPage(json, "Taylor Swift", album));
    }

    [Fact]
    public void PickAlbumPage_NeverTakesAnotherRecord()
    {
        var json = Search(
            ("Greatest Hits, Vol. 2", "Queen", "https://music.apple.com/us/album/a/1"),
            ("Greatest Hits (Vol. 2)", "Queen", "https://music.apple.com/us/album/a/2"),
            ("Greatest Hits", "ABBA", "https://music.apple.com/us/album/a/3"),
            ("Greatest Hits", "Queen", "https://evil.example.com/us/album/a/4"),
            ("Greatest Hits", "Queen", "http://music.apple.com/us/album/a/5"));
        // Another volume, another artist, and a page that is not Apple Music's over https.
        Assert.Null(AppleMusicDescriptions.PickAlbumPage(json, "Queen", "Greatest Hits"));

        // A collaboration is found under one of its names; a voiced kana is another letter.
        Assert.True(AppleMusicDescriptions.SameArtist("Bruno Mars, Anderson .Paak & Silk Sonic", "Silk Sonic"));
        Assert.True(AppleMusicDescriptions.SameArtist("Silk Sonic, Bruno Mars & Anderson .Paak", "Bruno Mars, Anderson .Paak & Silk Sonic"));
        Assert.False(AppleMusicDescriptions.SameArtist("Simon & Garfunkel", "Hall & Oates"));
        Assert.True(AppleMusicDescriptions.SameArtist("Beyoncé", "Beyonce"));
        Assert.False(AppleMusicDescriptions.SameArtist("Yes", "Yesterday"));
        Assert.NotEqual(AppleMusicDescriptions.Key("ハート"), AppleMusicDescriptions.Key("パート"));
    }

    // ── Editions of one album each read their own page (owner 12-20) ──
    // What Apple answered on 12-20 for Juice WRLD's "Goodbye & Good Riddance": the search by
    // artist and album listed the two edited ("cleaned") records only; the artist's album list
    // (lookup) named all eight. The clean 5 Year record's page carries another album's text,
    // and the first record named plainly "Goodbye & Good Riddance" carries none.

    private const string Stranger = "God making the impossible possible suffuses this communal praise set.";
    private const string DebutText = "Like hearing a stranger overshare on the bus, it's impossible to ignore Juice WRLD's laments.";
    private const string FiveYearText = "Since Chicago-born rapper and singer Juice WRLD tragically passed away in 2019 at age 21, there have been numerous posthumous releases.";
    private const long JuiceId = 1368733420;

    private static string Records(params (long Id, string Name, string Explicitness)[] records) =>
        JsonSerializer.Serialize(new
        {
            results = records.Select(r => new
            {
                artistId = JuiceId,
                artistName = "Juice WRLD",
                collectionName = r.Name,
                collectionExplicitness = r.Explicitness,
                collectionViewUrl = $"https://music.apple.com/us/album/x/{r.Id}?uo=4",
            }),
        });

    private static readonly (long Id, string Name, string Explicitness)[] Searched =
    {
        (1618089374, "Goodbye & Good Riddance (Anniversary)", "cleaned"),
        (1687712597, "Goodbye & Good Riddance (5 Year Anniversary Edition)", "cleaned"),
    };

    private static readonly (long Id, string Name, string Explicitness)[] Listed =
    {
        (1445927022, "Goodbye & Good Riddance", "explicit"),
        (1407165109, "Goodbye & Good Riddance", "explicit"),
        (1687734628, "Goodbye & Good Riddance (5 Year Anniversary Edition) [Deluxe]", "explicit"),
        (1569747578, "Goodbye & Good Riddance (Anniversary Edition)", "explicit"),
        (1594727807, "Goodbye & Good Riddance (Anniversary)", "explicit"),
        (1618089374, "Goodbye & Good Riddance (Anniversary)", "cleaned"),
        (1571796953, "Goodbye & Good Riddance (Anniversary Edition)", "cleaned"),
        (1687712597, "Goodbye & Good Riddance (5 Year Anniversary Edition)", "cleaned"),
    };

    private static Handler JuiceWrld() => new(u => u.Host switch
    {
        "itunes.apple.com" => Ok(u.AbsolutePath == "/lookup" ? Records(Listed) : Records(Searched)),
        "music.apple.com" => Ok(Page(u.Segments[^1] switch
        {
            "1445927022" => null,
            "1687712597" => Stranger,
            "1687734628" => FiveYearText,
            _ => DebutText,
        })),
        _ => Ok(ProRequired),
    });

    [Fact]
    public async Task EditionsTheSearchLeavesOut_AreFoundInTheArtistsList_AndEachReadsItsOwnPage()
    {
        var handler = JuiceWrld();
        var apple = new AppleMusicDescriptions(new HttpClient(handler));

        // The edition's own record, which only the artist's list names.
        Assert.Equal((FiveYearText, true),
            await apple.FindAsync("Juice WRLD", "Goodbye & Good Riddance (5 Year Anniversary Edition) [Deluxe]"));
        Assert.Equal("https://music.apple.com/us/album/x/1687734628",
            handler.Requests.Single(u => u.Host == "music.apple.com").ToString());

        // The first record of the plain name has no text: the next one of that name is read.
        Assert.Equal((DebutText, true), await apple.FindAsync("Juice WRLD", "Goodbye & Good Riddance"));
        Assert.Equal(new[] { "1687734628", "1445927022", "1407165109" },
            handler.Requests.Where(u => u.Host == "music.apple.com").Select(u => u.Segments[^1]));

        // The search lists a record of exactly this name, but it is the edited copy: the
        // explicit one of the artist's list is the album.
        Assert.Equal((DebutText, true), await apple.FindAsync("Juice WRLD", "Goodbye & Good Riddance (Anniversary)"));
        Assert.Equal("1594727807", handler.Requests.Last(u => u.Host == "music.apple.com").Segments[^1]);

        // An edition Apple only has an edited copy of reads the nearest full record instead.
        Assert.Equal((FiveYearText, true),
            await apple.FindAsync("Juice WRLD", "Goodbye & Good Riddance (5 Year Anniversary Edition)"));

        // The artist's list was read once for the four albums.
        Assert.Equal(1, handler.Requests.Count(u => u.AbsolutePath == "/lookup"));
        Assert.Contains("id=1368733420", handler.Requests.Single(u => u.AbsolutePath == "/lookup").Query);
        Assert.DoesNotContain(handler.Requests, u => u.Segments[^1] == "1687712597");
    }

    [Fact]
    public void RankAlbumPages_OwnNameFirst_NearestEditionNext_EditedCopiesLast()
    {
        static string[] Rank(string album) => AppleMusicDescriptions
            .RankAlbumPages(AppleMusicDescriptions.ParseRecords(Records(Listed)), "Juice WRLD", album)
            .Select(p => p[(p.LastIndexOf('/') + 1)..]).ToArray();

        Assert.Equal(new[] { "1445927022", "1407165109" }, Rank("Goodbye & Good Riddance").Take(2));
        // "(Anniversary)" is nearer to "(Anniversary Edition)" than the plain album is.
        Assert.Equal(new[] { "1569747578", "1594727807", "1445927022" }, Rank("Goodbye & Good Riddance (Anniversary Edition)").Take(3));
        Assert.Equal(new[] { "1687734628", "1445927022" }, Rank("Goodbye & Good Riddance (5 Year Anniversary Edition)").Take(2));
        // Every record once, the three edited copies at the end.
        var all = Rank("Goodbye & Good Riddance");
        Assert.Equal(8, all.Length);
        Assert.Equal(new[] { "1618089374", "1571796953", "1687712597" }, all.Skip(5));

        // The search alone names an own record only for a full copy of exactly this name.
        var searched = AppleMusicDescriptions.ParseRecords(Records(Searched));
        Assert.False(AppleMusicDescriptions.HasOwnRecord(searched, "Juice WRLD", "Goodbye & Good Riddance (Anniversary)"));
        Assert.True(AppleMusicDescriptions.HasOwnRecord(
            AppleMusicDescriptions.ParseRecords(Records(Listed)), "Juice WRLD", "Goodbye & Good Riddance (Anniversary)"));
        Assert.Equal(JuiceId, AppleMusicDescriptions.ArtistIdFor(searched, "Juice WRLD", "Goodbye & Good Riddance"));
        Assert.Equal(0L, AppleMusicDescriptions.ArtistIdFor(searched, "Taylor Acorn", "Goodbye, Good Riddance"));
    }

    [Fact]
    public async Task AnswerStoredByTheOldLookup_IsAskedOnceMore_AndEachEditionGetsItsOwnText()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
        // What the owner's file held on 12-20: both editions with the clean copy's wrong text,
        // stored as Apple's. "mine" is a text the user wrote; "new" was stored by this lookup.
        string Old(string text) => "{\"Summary\":\"" + text + "\",\"FullContent\":\"" + text + "\",\"UserOverride\":null,\"Source\":\"apple\",\"UpdatedUtc\":\"2026-12-17T02:16:42Z\"}";
        File.WriteAllText(CachePath,
            "{\"juice wrld::goodbye & good riddance\":" + Old(Stranger) + "," +
            "\"juice wrld::goodbye & good riddance (5 year anniversary edition) [deluxe]\":" + Old(Stranger) + "," +
            "\"juice wrld::mine\":{\"Summary\":\"\",\"FullContent\":\"\",\"UserOverride\":\"My words.\",\"Source\":\"apple\",\"UpdatedUtc\":\"2026-12-17T02:16:42Z\"}," +
            "\"juice wrld::new\":{\"Summary\":\"Kept.\",\"FullContent\":\"Kept.\",\"UserOverride\":null,\"Source\":\"apple\",\"Rev\":" + LastFmAlbumDescriptions.LookupRev + ",\"UpdatedUtc\":\"2026-12-20T00:00:00Z\"}}");

        var handler = JuiceWrld();
        var http = new HttpClient(handler);
        var store = new LastFmAlbumDescriptions(http, CachePath, apple: new AppleMusicDescriptions(http));

        Assert.Equal(DebutText, await store.GetAsync("Juice WRLD", "Goodbye & Good Riddance", preferFullText: true));
        Assert.Equal(FiveYearText, await store.GetAsync("Juice WRLD", "Goodbye & Good Riddance (5 Year Anniversary Edition) [Deluxe]", preferFullText: true));

        // Asked once: the next visit reads the file's answer.
        var asked = handler.Requests.Count;
        Assert.Equal(DebutText, await store.GetAsync("Juice WRLD", "Goodbye & Good Riddance", preferFullText: false));
        Assert.Equal("My words.", await store.GetAsync("Juice WRLD", "Mine", preferFullText: true));
        Assert.Equal("Kept.", await store.GetAsync("Juice WRLD", "New", preferFullText: true));
        Assert.Equal(asked, handler.Requests.Count);

        using var doc = JsonDocument.Parse(File.ReadAllText(CachePath));
        Assert.Equal(LastFmAlbumDescriptions.LookupRev, doc.RootElement.GetProperty("juice wrld::goodbye & good riddance").GetProperty("Rev").GetInt32());
    }

    [Fact]
    public async Task OldAnswer_StaysWhenAppleCannotBeAsked_AndIsAskedAgainLater()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CachePath)!);
        File.WriteAllText(CachePath,
            "{\"juice wrld::goodbye & good riddance\":{\"Summary\":\"Old.\",\"FullContent\":\"Old.\",\"UserOverride\":null,\"Source\":\"apple\",\"UpdatedUtc\":\"2026-12-17T02:16:42Z\"}}");

        var online = false;
        var juice = JuiceWrld();
        var handler = new Handler(u => online
            ? juice.Respond(u)
            : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var http = new HttpClient(handler);
        var store = new LastFmAlbumDescriptions(http, CachePath, apple: new AppleMusicDescriptions(http));

        Assert.Equal("Old.", await store.GetAsync("Juice WRLD", "Goodbye & Good Riddance", preferFullText: true));
        using (var doc = JsonDocument.Parse(File.ReadAllText(CachePath)))
            Assert.False(doc.RootElement.GetProperty("juice wrld::goodbye & good riddance").TryGetProperty("Rev", out var rev) && rev.GetInt32() > 0);

        // A fresh start (the 20 s pause between two lookups of one album is the store's own).
        online = true;
        var later = new LastFmAlbumDescriptions(http, CachePath, apple: new AppleMusicDescriptions(http));
        Assert.Equal(DebutText, await later.GetAsync("Juice WRLD", "Goodbye & Good Riddance", preferFullText: true));
    }

    // What Apple answered on 12-20 for "Bad Bunny Chambea": other people's records only. His
    // "Chambea - Single" (explicit, with a text) is in his own album list; Apple has a second
    // artist called Bad Bunny (a metal band).
    [Fact]
    public async Task AlbumTheSearchDoesNotListAtAll_IsFoundThroughTheArtistsName()
    {
        const string text = "Bass to burst your eardrums, and Bunny's hardest rhymes of 2017.";
        var handler = new Handler(u =>
        {
            if (u.Host == "music.apple.com") return Ok(Page(u.Segments[^1] == "1470498166" ? text : "Someone else's."));
            if (u.Host != "itunes.apple.com") return Ok(ProRequired);
            if (u.AbsolutePath == "/lookup")
                return Ok(u.Query.Contains("id=1126808565")
                    ? "{\"results\":[{\"wrapperType\":\"artist\",\"artistName\":\"Bad Bunny\",\"artistId\":1126808565}," +
                      "{\"artistId\":1126808565,\"artistName\":\"Bad Bunny\",\"collectionName\":\"Chambea - Single\",\"collectionExplicitness\":\"explicit\",\"collectionViewUrl\":\"https://music.apple.com/us/album/chambea-single/1470498166?uo=4\"}]}"
                    : "{\"results\":[]}");
            if (u.Query.Contains("entity=musicArtist"))
                return Ok("{\"results\":[{\"artistName\":\"Dead Bad Bunny\",\"artistId\":3},{\"artistName\":\"Bad Bunny\",\"artistId\":1561207917},{\"artistName\":\"Bad Bunny\",\"artistId\":1126808565},{\"artistName\":\"Bad Bunny\",\"artistId\":4}]}");
            return Ok("{\"results\":[" +
                "{\"artistId\":290814601,\"artistName\":\"Tainy, Bad Bunny & Julieta Venegas\",\"collectionName\":\"Lo Siento BB:/ - Single\",\"collectionExplicitness\":\"notExplicit\",\"collectionViewUrl\":\"https://music.apple.com/us/album/lo-siento-bb-single/1586673102?uo=4\"}," +
                "{\"artistId\":5,\"artistName\":\"Jose lopez\",\"collectionName\":\"Chambea - Single\",\"collectionExplicitness\":\"notExplicit\",\"collectionViewUrl\":\"https://music.apple.com/us/album/chambea-single/1848599632?uo=4\"}]}");
        });
        var apple = new AppleMusicDescriptions(new HttpClient(handler));

        Assert.Equal((text, true), await apple.FindAsync("Bad Bunny", "Chambea - Single"));
        // The first artist of that name has no such album, the second has; a third is not read.
        Assert.Equal(new[] { "id=1561207917", "id=1126808565" },
            handler.Requests.Where(u => u.AbsolutePath == "/lookup").Select(u => u.Query.TrimStart('?').Split('&')[0]));
        Assert.Equal("1470498166", handler.Requests.Single(u => u.Host == "music.apple.com").Segments[^1]);

        // Asked again within the minutes the lists are kept: only the album search runs.
        var before = handler.Requests.Count;
        Assert.Equal((text, true), await apple.FindAsync("Bad Bunny", "Chambea"));
        Assert.Equal(2, handler.Requests.Count - before);

        Assert.Equal(new long[] { 7, 9 }, AppleMusicDescriptions.ParseArtistIds(
            "{\"results\":[{\"artistName\":\"A\",\"artistId\":7},{\"artistName\":\"A\",\"artistId\":7},{\"artistName\":\"a\",\"artistId\":9},{\"artistName\":\"A\",\"artistId\":11}]}", "A"));
    }
}
