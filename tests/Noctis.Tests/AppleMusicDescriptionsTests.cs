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
        Assert.Contains("country=us", handler.Requests[2].Query);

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
}
