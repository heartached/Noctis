using System.Net;
using System.Text;
using System.Text.Json;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #277: the artist's releases from Deezer for the Not in Library tab. Same shape as
/// Similar Artists: the account by name (or the pinned one), the album pages bounded, a cache per
/// artist so a second visit costs nothing, a failure never cached as "nothing found".
/// </summary>
public class ArtistDiscographyServiceTests
{
    /// <summary>A trimmed real answer of GET api.deezer.com/artist/259/albums?limit=100 (12-06).</summary>
    internal const string MichaelJacksonPage = """
    {"data":[
      {"id":72819,"title":"Thriller 25 Super Deluxe Edition","cover_medium":"https://cdn-images.dzcdn.net/images/cover/92a024220a9532489c75c9d994835697/250x250-000000-80-0-0.jpg","md5_image":"92a024220a9532489c75c9d994835697","genre_id":132,"fans":132123,"release_date":"2008-02-08","record_type":"album","explicit_lyrics":false,"type":"album"},
      {"id":1398927,"title":"Invincible","cover_medium":"https://cdn-images.dzcdn.net/images/cover/4e98a7af653c67d1030a763a20976c57/250x250-000000-80-0-0.jpg","fans":85678,"release_date":"2001-10-29","record_type":"album","explicit_lyrics":false,"type":"album"},
      {"id":5814011,"title":"Bad 25th Anniversary","cover_medium":"https://cdn-images.dzcdn.net/images/cover/fb0a49a91ab8137ec9d028c4dbb04021/250x250-000000-80-0-0.jpg","fans":200104,"release_date":"2012-09-17","record_type":"album","explicit_lyrics":false,"type":"album"},
      {"id":5814031,"title":"Bad (Remastered)","cover_medium":"https://cdn-images.dzcdn.net/images/cover/cad261eafd0c6c15811200d5039b5b50/250x250-000000-80-0-0.jpg","fans":135720,"release_date":"2012-09-17","record_type":"album","explicit_lyrics":false,"type":"album"},
      {"id":96126,"title":"Thriller","cover_medium":"https://cdn-images.dzcdn.net/images/cover/f01e09ceb8ad1e96707c1b4aadb5911b/250x250-000000-80-0-0.jpg","fans":399125,"release_date":"1983-08-01","record_type":"album","explicit_lyrics":false,"type":"album"},
      {"id":375513297,"title":"Thriller 40","cover_medium":"https://cdn-images.dzcdn.net/images/cover/ad147d71933eb449a3bc3417e2f8b62d/250x250-000000-80-0-0.jpg","fans":16010,"release_date":"2022-11-18","record_type":"album","explicit_lyrics":false,"type":"album"},
      {"id":8014994,"title":"Love Never Felt So Good (David Morales and Eric Kupper Def Mix)","cover_medium":"https://cdn-images.dzcdn.net/images/cover/c1c35fe420f356db0bb4bd0c5b4a7c9e/250x250-000000-80-0-0.jpg","fans":32687,"release_date":"2014-07-08","record_type":"ep","explicit_lyrics":false,"type":"album"},
      {"id":49012482,"title":"Thriller (Steve Aoki Midnight Hour Remix)","cover_medium":"https://cdn-images.dzcdn.net/images/cover/8d4b8fa7bc6dd4bc96115c9ebb1a6651/250x250-000000-80-0-0.jpg","fans":8445,"release_date":"2017-09-29","record_type":"single","explicit_lyrics":true,"type":"album"}
    ],"total":8}
    """;

    [Fact]
    public void ParseAlbums_ReadsARealPage()
    {
        using var doc = JsonDocument.Parse(MichaelJacksonPage);
        var list = ArtistDiscographyService.ParseAlbums(doc.RootElement);

        Assert.Equal(8, list.Count);
        Assert.Equal("Thriller 25 Super Deluxe Edition", list[0].Title);
        Assert.Equal(72819, list[0].DeezerId);
        Assert.Equal("album", list[0].Kind);
        Assert.Equal("2008-02-08", list[0].ReleaseDate);
        Assert.Equal(2008, list[0].Year);
        Assert.StartsWith("https://cdn-images.dzcdn.net/images/cover/92a0", list[0].CoverUrl);
        Assert.Equal("ep", list[6].Kind);
        Assert.True(list[6].IsSingleOrEp);
        Assert.Equal("single", list[7].Kind);
        Assert.True(list[7].Explicit);
        Assert.False(list[0].Explicit);
    }

    [Fact]
    public void ParseAlbums_SkipsBrokenEntries_UnknownDatesAndKinds()
    {
        using var doc = JsonDocument.Parse("""
        {"data":[
          {"id":0,"title":"no id"},
          {"id":5,"title":"  "},
          {"id":6,"title":"Odd","record_type":"mixtape","release_date":"0000-00-00","cover_medium":"https://e-cdns-images.dzcdn.net/images/cover//250x250-000000-80-0-0.jpg"},
          {"id":7,"title":"Comp","record_type":"compile","release_date":"1999"},
          "not an object"
        ]}
        """);
        var list = ArtistDiscographyService.ParseAlbums(doc.RootElement);
        Assert.Equal(new[] { "Odd", "Comp" }, list.Select(r => r.Title));
        Assert.Equal("album", list[0].Kind);         // unknown kind reads as an album
        Assert.Equal("", list[0].ReleaseDate);       // Deezer's "unknown"
        Assert.Equal(0, list[0].Year);
        Assert.Equal("", list[0].CoverUrl);          // the empty-picture placeholder
        Assert.Equal("compile", list[1].Kind);
        Assert.Equal(1999, list[1].Year);
        Assert.Empty(ArtistDiscographyService.ParseAlbums(JsonDocument.Parse("{}").RootElement));
    }

    [Theory]
    [InlineData("https://cdn-images.dzcdn.net/images/cover/x/250x250.jpg", true)]
    [InlineData("https://e-cdns-images.dzcdn.net/images/cover/x/250x250.jpg", true)]
    [InlineData("http://cdn-images.dzcdn.net/images/cover/x/250x250.jpg", false)]
    [InlineData("https://evil.example/dzcdn.net/x.jpg", false)]
    [InlineData("https://dzcdn.net.evil.example/x.jpg", false)]
    [InlineData("file:///C:/x.jpg", false)]
    [InlineData("", false)]
    public void CoverUrl_OnlyDeezersPictureServers(string url, bool ok) => Assert.Equal(ok, ArtistDiscographyService.IsCoverUrl(url));

    [Theory]
    [InlineData("Michael Jackson", true)]
    [InlineData("Unknown Artist", false)]
    [InlineData("various artists", false)]
    [InlineData("  ", false)]
    public void IsLookupName(string name, bool ok) => Assert.Equal(ok, ArtistDiscographyService.IsLookupName(name));

    /// <summary>Deezer: a search for "Nova" (id 1) and its album pages; "next" while more remain.</summary>
    internal sealed class DeezerFake : HttpMessageHandler
    {
        public int Searches, Pages, Covers;
        public bool Offline;
        public bool QuotaError;
        public int TotalReleases = 3;
        public List<string> Urls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            lock (Urls) Urls.Add(url);
            if (Offline) throw new HttpRequestException("offline");
            if (url.StartsWith("https://api.deezer.com/search/artist", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Searches);
                return Json("""{ "data": [ { "id": 1, "name": "Nova", "nb_fan": 900000 }, { "id": 9, "name": "Nova Tribute", "nb_fan": 9 } ] }""");
            }
            if (url.StartsWith("https://api.deezer.com/artist/", StringComparison.Ordinal) && url.Contains("/albums?", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Pages);
                if (QuotaError) return Json("""{"error":{"type":"Exception","message":"Quota limit exceeded","code":4}}""");
                var index = int.Parse(System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["index"] ?? "0");
                var id = url.Split('/')[4];
                var items = Enumerable.Range(index, Math.Max(0, Math.Min(100, TotalReleases - index)))
                    .Select(i => $$"""{"id":{{id}}{{i:000000}},"title":"Album {{i}}","record_type":"album","release_date":"2001-01-01","cover_medium":"https://cdn-images.dzcdn.net/images/cover/{{i}}/250x250.jpg"}""");
                var next = index + 100 < TotalReleases ? $",\"next\":\"https://api.deezer.com/artist/{id}/albums?limit=100&index={index + 100}\"" : "";
                return Json($"{{\"data\":[{string.Join(",", items)}],\"total\":{TotalReleases}{next}}}");
            }
            if (url.StartsWith("https://cdn-images.dzcdn.net/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref Covers);
                // A tiny JPEG header is enough for the picture check.
                var jpeg = new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0, 0xFF, 0xD9 };
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(jpeg) });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Json(string json)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    [Fact]
    public async Task GetAsync_SearchThenOnePage_ThenTheCache_NoMoreRequests()
    {
        using var persistence = new TestPersistenceService();
        var handler = new DeezerFake();
        var service = new ArtistDiscographyService(new HttpClient(handler), persistence);
        var id = Guid.NewGuid();

        var first = await service.GetAsync(id, "Nova");
        Assert.False(first.Failed);
        Assert.Equal(3, first.Releases.Count);
        Assert.Equal((1, 1), (handler.Searches, handler.Pages));
        Assert.Contains(handler.Urls, u => u == "https://api.deezer.com/artist/1/albums?limit=100&index=0");

        // A second open, and a new app run over the same data: no request.
        await service.GetAsync(id, "Nova");
        var restarted = new ArtistDiscographyService(new HttpClient(handler), persistence);
        Assert.Equal(3, (await restarted.GetAsync(id, "Nova")).Releases.Count);
        Assert.Equal(2, handler.Urls.Count);
        var bytes = new FileInfo(service.CachePath(id)).Length;
        Assert.True(bytes < 2000, $"{bytes} bytes");
    }

    [Fact]
    public async Task GetAsync_FollowsPages_UpToThreeRequests()
    {
        using var persistence = new TestPersistenceService();
        var handler = new DeezerFake { TotalReleases = 1000 };
        var service = new ArtistDiscographyService(new HttpClient(handler), persistence);

        var result = await service.GetAsync(Guid.NewGuid(), "Nova", pinnedDeezerId: 1);
        Assert.Equal(ArtistDiscographyService.MaxReleases, result.Releases.Count);
        Assert.Equal(0, handler.Searches);                 // a pinned account is asked directly
        Assert.Equal(ArtistDiscographyService.MaxPages, handler.Pages);
        Assert.Equal(300, result.Releases.Select(r => r.DeezerId).Distinct().Count());

        // 150 releases: two pages, the second without "next".
        var two = new DeezerFake { TotalReleases = 150 };
        var r2 = await new ArtistDiscographyService(new HttpClient(two), persistence).GetAsync(Guid.NewGuid(), "Nova", 1);
        Assert.Equal((150, 2), (r2.Releases.Count, two.Pages));
    }

    [Fact]
    public async Task GetAsync_PinnedAccount_RefetchesAListCachedForAnother()
    {
        using var persistence = new TestPersistenceService();
        var handler = new DeezerFake();
        var service = new ArtistDiscographyService(new HttpClient(handler), persistence);
        var id = Guid.NewGuid();
        await service.GetAsync(id, "Nova");
        await service.GetAsync(id, "Nova", pinnedDeezerId: 2);
        Assert.Contains(handler.Urls, u => u.StartsWith("https://api.deezer.com/artist/2/albums", StringComparison.Ordinal));
        Assert.Equal(1, handler.Searches);
    }

    [Fact]
    public async Task GetAsync_Offline_IsFailed_NotACachedMiss_AndAStaleListBeatsNothing()
    {
        using var persistence = new TestPersistenceService();
        var handler = new DeezerFake { Offline = true };
        var service = new ArtistDiscographyService(new HttpClient(handler), persistence);
        var id = Guid.NewGuid();

        var offline = await service.GetAsync(id, "Nova");
        Assert.True(offline.Failed);
        Assert.False(File.Exists(service.CachePath(id)));   // nothing cached: the next open asks again

        // Deezer's quota answer (HTTP 200 with an error) is a failure too.
        handler.Offline = false;
        handler.QuotaError = true;
        Assert.True((await service.GetAsync(id, "Nova")).Failed);
        Assert.False(File.Exists(service.CachePath(id)));

        handler.QuotaError = false;
        Assert.Equal(3, (await service.GetAsync(id, "Nova")).Releases.Count);

        // The list goes stale (older picker), the network is down: the old list is shown.
        var cache = JsonSerializer.Deserialize<ArtistDiscographyCache>(File.ReadAllText(service.CachePath(id)))!;
        cache.Picker = 0;
        File.WriteAllText(service.CachePath(id), JsonSerializer.Serialize(cache));
        handler.Offline = true;
        var stale = await service.GetAsync(id, "Nova");
        Assert.False(stale.Failed);
        Assert.Equal(3, stale.Releases.Count);
    }

    [Fact]
    public async Task GetAsync_UnknownOrVariousArtist_AsksNothing()
    {
        using var persistence = new TestPersistenceService();
        var handler = new DeezerFake();
        var service = new ArtistDiscographyService(new HttpClient(handler), persistence);
        Assert.Empty((await service.GetAsync(Guid.NewGuid(), "Unknown Artist")).Releases);
        Assert.Empty((await service.GetAsync(Guid.NewGuid(), "Various Artists")).Releases);
        Assert.Empty(handler.Urls);
    }

    [Fact]
    public async Task GetCoverAsync_DownloadsOnce_IntoItsFolder()
    {
        using var persistence = new TestPersistenceService();
        var handler = new DeezerFake();
        var service = new ArtistDiscographyService(new HttpClient(handler), persistence);
        var release = new DiscographyRelease { DeezerId = 42, Title = "X", CoverUrl = "https://cdn-images.dzcdn.net/images/cover/42/250x250.jpg" };

        Assert.Null(service.CachedCover(release));
        var path = await service.GetCoverAsync(release);
        Assert.Equal(Path.Combine(persistence.DataDirectory, "artwork", "discography", "42.jpg"), path);
        Assert.True(File.Exists(path));
        Assert.Equal(path, await service.GetCoverAsync(release));
        Assert.Equal(1, handler.Covers);

        // Not Deezer's picture servers: never asked.
        Assert.Null(await service.GetCoverAsync(new DiscographyRelease { DeezerId = 43, CoverUrl = "https://example.com/43.jpg" }));
        Assert.Equal(1, handler.Covers);
    }

    [Fact]
    public void PruneCovers_KeepsTheNewest()
    {
        var dir = Path.Combine(Path.GetTempPath(), "disco-prune-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            for (var i = 0; i < 10; i++)
            {
                var f = Path.Combine(dir, $"{i}.jpg");
                File.WriteAllText(f, "x");
                File.SetLastWriteTimeUtc(f, DateTime.UtcNow.AddMinutes(i - 10));
            }
            Assert.Equal(4, ArtistDiscographyService.PruneCovers(dir, 6));
            Assert.Equal(new[] { "4", "5", "6", "7", "8", "9" },
                Directory.GetFiles(dir).Select(Path.GetFileNameWithoutExtension).OrderBy(n => int.Parse(n!)).ToArray());
        }
        finally { Directory.Delete(dir, true); }
    }
}
