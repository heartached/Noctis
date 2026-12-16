using System.Collections.Concurrent;
using System.Net;
using System.Text;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Settings › Artwork › Artist Logos (Discord 12-15): fanart.tv and TheAudioDB as sources of the
/// artist page's logo and wide image. The parsing runs on answers recorded from the real
/// services (fanart.tv's from the Internet Archive's copies, TheAudioDB's and MusicBrainz's read
/// 12-16 with TheAudioDB's development key); every other request is faked. No key, no request; a
/// MusicBrainz id the caller knows skips the name search; answers and misses are cached.
/// </summary>
public class ArtistArtServiceTests : IDisposable
{
    private const string GeorgeId = "ccb8f30e-4d71-40c4-8b1d-846dafe73e2c";
    private const string FanartUser = "fanart-user-key-123456";
    private const string AudioDbKey = "audiodb-user-key-654321";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "artistart-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ArtistArt", name));

    private sealed class Handler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _respond;
        public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();
        public Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) => _respond = respond;
        public string[] Urls => Requests.Select(r => r.RequestUri!.AbsoluteUri).ToArray();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Enqueue(request);
            return Task.FromResult(_respond(request));
        }
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static readonly byte[] Png = Enumerable.Repeat((byte)7, 64).ToArray().Also(b => new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(b, 0));
    private static readonly byte[] Jpeg = Enumerable.Repeat((byte)9, 64).ToArray().Also(b => { b[0] = 0xFF; b[1] = 0xD8; b[2] = 0xFF; });
    private static HttpResponseMessage Bytes(byte[] b) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(b) };

    private static bool Is(HttpRequestMessage r, string prefix) => r.RequestUri!.AbsoluteUri.StartsWith(prefix, StringComparison.Ordinal);

    /// <summary>The real services' answers for George Michael; images by their kind.</summary>
    private static Handler Real() => new(r =>
        Is(r, ArtistArtService.MusicBrainzUrl) ? Json(Fixture("musicbrainz-george-michael.json"))
        : Is(r, ArtistArtService.FanartUrl) ? Json(Fixture("fanart-george-michael.json"))
        : Is(r, ArtistArtService.TheAudioDbUrl) ? Json(Fixture(r.RequestUri!.AbsoluteUri.Contains("search.php") ? "theaudiodb-george-michael-search.json" : "theaudiodb-george-michael-mbid.json"))
        : r.RequestUri!.AbsolutePath.EndsWith(".png") ? Bytes(Png) : Bytes(Jpeg));

    private ArtistArtService Service(Handler handler, ArtistLogoKeys? keys = null, Func<string, IEnumerable<string>>? titles = null) =>
        new(new HttpClient(handler), _dir, () => keys ?? new ArtistLogoKeys(FanartClientKey: FanartUser, TheAudioDbKey: AudioDbKey), titles,
            musicBrainzSpacing: TimeSpan.Zero, utcNow: () => _now);

    // ── Parsing the recorded answers ──

    [Fact]
    public void Fanart_RecordedAnswer_HdLogosFirst_ByLikes_AndBackgroundsAsTheWideImage()
    {
        var offer = ArtistArtService.FanartOffer(Fixture("fanart-george-michael.json"));
        Assert.Equal(5, offer.Logos.Count); // 4 HD + 1 small
        Assert.Equal("https://assets.fanart.tv/fanart/music/ccb8f30e-4d71-40c4-8b1d-846dafe73e2c/hdmusiclogo/michael-george-538f88bf55729.png", offer.Logos[0]);
        Assert.Contains("/musiclogo/", offer.Logos[^1]);
        Assert.Equal(8, offer.Wides.Count);
        Assert.All(offer.Wides, u => Assert.Contains("/artistbackground/", u));
        Assert.Equal("https://assets.fanart.tv/fanart/music/ccb8f30e-4d71-40c4-8b1d-846dafe73e2c/artistbackground/michael-george-53fae0ad73cd2.jpg", offer.Wides[0]);
    }

    [Fact]
    public void Fanart_OlderAnswer_HttpAddresses_AreAskedOverHttps()
    {
        var offer = ArtistArtService.FanartOffer(Fixture("fanart-avenged-sevenfold-http.json"));
        Assert.Equal(14, offer.Logos.Count); // 11 HD + 3 small
        Assert.Equal(12, offer.Wides.Count);
        Assert.All(offer.Logos.Concat(offer.Wides), u => Assert.StartsWith("https://assets.fanart.tv/", u));
    }

    [Fact]
    public void TheAudioDb_RecordedAnswer_LogoFanartAndId()
    {
        var (mbid, offer) = ArtistArtService.TheAudioDbOffer(Fixture("theaudiodb-george-michael-mbid.json"), null);
        Assert.Equal(GeorgeId, mbid);
        Assert.Equal(new[] { "https://r2.theaudiodb.com/images/media/artist/logo/ssrxuu1486808267.png" }, offer.Logos);
        Assert.Equal(5, offer.Wides.Count);
        Assert.Contains("/fanart/", offer.Wides[0]);
        Assert.Contains("/widethumb/", offer.Wides[^1]);
        // A name search keeps only that exact name.
        Assert.Null(ArtistArtService.TheAudioDbOffer(Fixture("theaudiodb-george-michael-search.json"), "George Michaels").Mbid);
        Assert.Equal(GeorgeId, ArtistArtService.TheAudioDbOffer(Fixture("theaudiodb-george-michael-search.json"), "george michael").Mbid);
    }

    [Fact]
    public void MusicBrainz_RecordedAnswer_LowScoredNamesakes_DoNotCount()
    {
        // Three "George Michael"s in the answer; the other two score 68 (MinMusicBrainzScore 90).
        Assert.Equal(new[] { GeorgeId }, ArtistLogoService.SameNameArtists(Fixture("musicbrainz-george-michael.json"), "George Michael"));
    }

    // ── Lookups ──

    [Fact]
    public async Task NoKey_NoRequest()
    {
        var handler = Real();
        var service = Service(handler, new ArtistLogoKeys());
        Assert.False(service.IsEnabled(ArtistArtProvider.Fanart));
        Assert.False(service.IsEnabled(ArtistArtProvider.TheAudioDb));
        Assert.Null(await service.GetAsync(ArtistArtProvider.Fanart, "George Michael"));
        Assert.Null(await service.GetAsync(ArtistArtProvider.TheAudioDb, "George Michael"));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Fanart_ByName_MusicBrainzThenFanart_SavesLogoAndWide_ThenServesFromDisk()
    {
        var handler = Real();
        var service = Service(handler);
        var art = await service.GetAsync(ArtistArtProvider.Fanart, "George Michael");

        Assert.NotNull(art);
        Assert.EndsWith(".logo.png", art!.LogoPath);
        Assert.EndsWith(".wide.jpg", art.WidePath);
        Assert.Equal(Png, File.ReadAllBytes(art.LogoPath!));
        var urls = handler.Urls;
        Assert.StartsWith(ArtistArtService.MusicBrainzUrl + "artist/?query=artist%3A%22George%20Michael%22", urls[0]);
        Assert.Contains("Noctis/", handler.Requests.First().Headers.UserAgent.ToString());
        // The user's personal key travels as client_key; no project key in this build's test.
        Assert.Equal($"{ArtistArtService.FanartUrl}{GeorgeId}?client_key={FanartUser}", urls[1]);
        Assert.Equal(4, urls.Length); // + the best logo + the best background

        // The next visit, and a new session: from disk, no request.
        Assert.Equal(art, await service.GetAsync(ArtistArtProvider.Fanart, "george michael"));
        Assert.Equal(art, await Service(handler).GetAsync(ArtistArtProvider.Fanart, "George Michael"));
        Assert.Equal(4, handler.Requests.Count);
    }

    [Fact]
    public async Task TheProjectKey_GoesAsApiKey_WithTheUsersAsClientKey()
    {
        var handler = Real();
        await Service(handler, new ArtistLogoKeys(FanartProjectKey: "project-1", FanartClientKey: FanartUser))
            .GetAsync(ArtistArtProvider.Fanart, "George Michael", GeorgeId);
        Assert.Equal($"{ArtistArtService.FanartUrl}{GeorgeId}?api_key=project-1&client_key={FanartUser}", handler.Urls[0]);
    }

    [Fact]
    public async Task AKnownMusicBrainzId_SkipsTheNameSearch()
    {
        var handler = Real();
        var art = await Service(handler).GetAsync(ArtistArtProvider.TheAudioDb, "George Michael", GeorgeId);
        Assert.NotNull(art?.LogoPath);
        Assert.NotNull(art?.WidePath);
        Assert.DoesNotContain(handler.Urls, u => u.StartsWith(ArtistArtService.MusicBrainzUrl));
        Assert.Equal($"{ArtistArtService.TheAudioDbUrl}{AudioDbKey}/artist-mb.php?i={GeorgeId}", handler.Urls[0]);
    }

    [Fact]
    public async Task Namesakes_NothingTellsThemApart_NoArt_AndTheMissIsRemembered()
    {
        var two = """{ "artists": [ { "id": "11111111-1111-1111-1111-111111111111", "name": "Nova", "score": 100 }, { "id": "22222222-2222-2222-2222-222222222222", "name": "Nova", "score": 100 } ] }""";
        var handler = new Handler(r => Is(r, ArtistArtService.MusicBrainzUrl) ? Json(two) : Json(Fixture("fanart-george-michael.json")));
        var service = Service(handler);
        Assert.Null(await service.GetAsync(ArtistArtProvider.Fanart, "Nova"));
        Assert.Single(handler.Requests); // the search only: no fanart.tv request for an unsure artist
        Assert.Null(await service.GetAsync(ArtistArtProvider.Fanart, "Nova"));
        Assert.Single(handler.Requests);
        // Two weeks on it is asked again (artists gain art).
        _now += ArtistArtService.DefaultRetryAfter + TimeSpan.FromHours(1);
        await service.GetAsync(ArtistArtProvider.Fanart, "Nova");
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task Namesakes_TheLibrarysTitles_PickTheOne()
    {
        var two = """{ "artists": [ { "id": "11111111-1111-1111-1111-111111111111", "name": "Nova", "score": 100 }, { "id": "22222222-2222-2222-2222-222222222222", "name": "Nova", "score": 100 } ] }""";
        var recordings = """{ "recordings": [ { "title": "Bright Lights", "artist-credit": [ { "artist": { "id": "22222222-2222-2222-2222-222222222222" } } ] } ] }""";
        var handler = new Handler(r =>
            Is(r, ArtistArtService.MusicBrainzUrl + "artist/") ? Json(two)
            : Is(r, ArtistArtService.MusicBrainzUrl + "recording/") ? Json(recordings)
            : Is(r, ArtistArtService.FanartUrl) ? Json(Fixture("fanart-george-michael.json"))
            : Bytes(r.RequestUri!.AbsolutePath.EndsWith(".png") ? Png : Jpeg));
        var art = await Service(handler, titles: _ => new[] { "Bright Lights (feat. X)" }).GetAsync(ArtistArtProvider.Fanart, "Nova");
        Assert.NotNull(art);
        Assert.Contains(handler.Urls, u => u.StartsWith(ArtistArtService.FanartUrl + "22222222-2222-2222-2222-222222222222"));
    }

    [Fact]
    public async Task AFailedService_IsNotRemembered_ANoneIs()
    {
        var down = true;
        var handler = new Handler(r =>
            Is(r, ArtistArtService.MusicBrainzUrl) ? Json(Fixture("musicbrainz-george-michael.json"))
            : Is(r, ArtistArtService.FanartUrl) ? (down ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : new HttpResponseMessage(HttpStatusCode.NotFound))
            : Bytes(Png));
        var service = Service(handler);
        Assert.Null(await service.GetAsync(ArtistArtProvider.Fanart, "George Michael"));
        Assert.False(service.IsAnswered(ArtistArtProvider.Fanart, "George Michael"));
        down = false;
        Assert.Null(await service.GetAsync(ArtistArtProvider.Fanart, "George Michael"));
        Assert.True(service.IsAnswered(ArtistArtProvider.Fanart, "George Michael"));
        var count = handler.Requests.Count;
        await service.GetAsync(ArtistArtProvider.Fanart, "George Michael");
        Assert.Equal(count, handler.Requests.Count);
    }

    [Fact]
    public async Task ALogoThatIsNotAPng_IsNoLogo_TheWideImageStays()
    {
        var handler = new Handler(r =>
            Is(r, ArtistArtService.MusicBrainzUrl) ? Json(Fixture("musicbrainz-george-michael.json"))
            : Is(r, ArtistArtService.FanartUrl) ? Json(Fixture("fanart-george-michael.json"))
            : Bytes(Jpeg));
        var art = await Service(handler).GetAsync(ArtistArtProvider.Fanart, "George Michael");
        Assert.Null(art!.LogoPath);
        Assert.NotNull(art.WidePath);
    }

    [Fact]
    public async Task MusicBrainzDown_TheAudioDbsExactNameSearch_StandsIn()
    {
        var handler = new Handler(r =>
            Is(r, ArtistArtService.MusicBrainzUrl) ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
            : Is(r, ArtistArtService.TheAudioDbUrl) ? Json(Fixture("theaudiodb-george-michael-search.json"))
            : Bytes(r.RequestUri!.AbsolutePath.EndsWith(".png") ? Png : Jpeg));
        var art = await Service(handler).GetAsync(ArtistArtProvider.TheAudioDb, "George Michael");
        Assert.NotNull(art?.LogoPath);
        Assert.Contains(handler.Urls, u => u.Contains("/search.php?s=George%20Michael"));
    }

    [Fact]
    public async Task KeysNeverReachTheLog()
    {
        var handler = new Handler(r => throw new InvalidOperationException($"Failed {r.RequestUri}"));
        await Service(handler).GetAsync(ArtistArtProvider.Fanart, "George Michael", GeorgeId);
        await Service(handler).GetAsync(ArtistArtProvider.TheAudioDb, "George Michael", GeorgeId);
        var log = DebugLog.Snapshot();
        Assert.Contains("Artist art lookup failed", log);
        Assert.DoesNotContain(FanartUser, log);
        Assert.DoesNotContain(AudioDbKey, log);
    }
}

internal static class ArtistArtTestExtensions
{
    public static T Also<T>(this T value, Action<T> act) { act(value); return value; }
}
