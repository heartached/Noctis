using System.Net;
using System.Text;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-15 (Otter): the album page's missing songs come from Deezer, lazily and cached for
/// long. The releases are picked from the artist's list the Not in Library tab already uses (one
/// cache for both); then one request per edition of this album. Nothing is asked for while
/// Deezer is switched off; a failure is never cached.
/// </summary>
public class AlbumTracklistServiceTests
{
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Deezer", "MissingSongs");

    /// <summary>Deezer with The Weeknd's real answers (artist list and the After Hours editions).</summary>
    private sealed class DeezerFake : HttpMessageHandler
    {
        public bool Offline;
        public List<string> Urls { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.ToString();
            lock (Urls) Urls.Add(url);
            if (Offline) throw new HttpRequestException("offline");
            if (url.StartsWith("https://api.deezer.com/search/artist", StringComparison.Ordinal))
                return Json("""{ "data": [ { "id": 4050205, "name": "The Weeknd", "nb_fan": 30000000 } ] }""");
            if (url.StartsWith("https://api.deezer.com/artist/4050205/albums", StringComparison.Ordinal))
                return Json(File.ReadAllText(Path.Combine(Dir, "artist_4050205.albums.json")));
            if (url.StartsWith("https://api.deezer.com/album/", StringComparison.Ordinal) && url.Contains("/tracks?", StringComparison.Ordinal))
            {
                var id = url.Split('/')[4];
                var file = Path.Combine(Dir, $"album_{id}.tracks.json");
                return Json(File.Exists(file) ? File.ReadAllText(file) : """{"data":[],"total":0}""");
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Json(string json)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
    }

    private static AlbumTracklistService Create(HttpMessageHandler handler, TestPersistenceService persistence)
    {
        var http = new HttpClient(handler);
        return new AlbumTracklistService(http, persistence, new ArtistDiscographyService(http, persistence));
    }

    [Fact]
    public async Task FirstOpen_FetchesTheEditionsOfThisAlbumOnly_ThenTheCacheAnswers()
    {
        using var persistence = new TestPersistenceService();
        var handler = new DeezerFake();
        var albumId = Guid.NewGuid();
        var artistId = Guid.NewGuid();

        var first = await Create(handler, persistence).GetAsync(albumId, artistId, "The Weeknd", null, "After Hours", allowNetwork: true);

        Assert.False(first.Failed);
        // The three "After Hours" albums; not "After Hours (Remixes)" (another title) or any other album.
        Assert.Equal(new long[] { 137272602, 139881992, 304182267 }, first.Releases.Select(r => r.Id).OrderBy(i => i));
        Assert.Equal(14, first.Releases.Single(r => r.Id == 137272602).Songs.Count);
        var trackRequests = handler.Urls.Count(u => u.Contains("/tracks?", StringComparison.Ordinal));
        Assert.Equal(3, trackRequests);

        handler.Urls.Clear();
        var again = await Create(handler, persistence).GetAsync(albumId, artistId, "The Weeknd", null, "After Hours", allowNetwork: true);
        Assert.Empty(handler.Urls); // cached on disk: a restart costs nothing
        Assert.Equal(3, again.Releases.Count);
        Assert.True(File.Exists(Path.Combine(persistence.DataDirectory, "artist_info", $"{albumId}.tracklists.json")));
    }

    [Fact]
    public async Task DeezerOff_NothingIsFetched_TheCacheIsStillUsed()
    {
        using var persistence = new TestPersistenceService();
        var handler = new DeezerFake();
        var albumId = Guid.NewGuid();

        var off = await Create(handler, persistence).GetAsync(albumId, Guid.NewGuid(), "The Weeknd", null, "After Hours", allowNetwork: false);
        Assert.Empty(handler.Urls);
        Assert.Empty(off.Releases);
        Assert.False(off.Failed);

        var artistId = Guid.NewGuid();
        await Create(handler, persistence).GetAsync(albumId, artistId, "The Weeknd", null, "After Hours", allowNetwork: true);
        handler.Urls.Clear();
        var cached = await Create(handler, persistence).GetAsync(albumId, artistId, "The Weeknd", null, "After Hours", allowNetwork: false);
        Assert.Empty(handler.Urls);
        Assert.Equal(3, cached.Releases.Count);
    }

    [Fact]
    public async Task Offline_IsAFailure_NotCached_TheNextOpenTriesAgain()
    {
        using var persistence = new TestPersistenceService();
        var handler = new DeezerFake { Offline = true };
        var albumId = Guid.NewGuid();
        var artistId = Guid.NewGuid();
        var service = Create(handler, persistence);

        var failed = await service.GetAsync(albumId, artistId, "The Weeknd", null, "After Hours", allowNetwork: true);
        Assert.True(failed.Failed);
        Assert.Empty(failed.Releases);
        Assert.False(File.Exists(service.CachePath(albumId)));

        handler.Offline = false;
        var ok = await service.GetAsync(albumId, artistId, "The Weeknd", null, "After Hours", allowNetwork: true);
        Assert.False(ok.Failed);
        Assert.Equal(3, ok.Releases.Count);
    }

    [Fact]
    public async Task ARenamedAlbumOrAnotherPinnedAccount_IsFetchedAgain()
    {
        using var persistence = new TestPersistenceService();
        var handler = new DeezerFake();
        var albumId = Guid.NewGuid();
        var artistId = Guid.NewGuid();
        await Create(handler, persistence).GetAsync(albumId, artistId, "The Weeknd", null, "After Hours", allowNetwork: true);

        handler.Urls.Clear();
        var renamed = await Create(handler, persistence).GetAsync(albumId, artistId, "The Weeknd", null, "Starboy", allowNetwork: true);
        Assert.Contains(handler.Urls, u => u.Contains("/tracks?", StringComparison.Ordinal));
        Assert.All(renamed.Releases, r => Assert.StartsWith("Starboy", r.Title, StringComparison.Ordinal));

        handler.Urls.Clear();
        await Create(handler, persistence).GetAsync(albumId, artistId, "The Weeknd", 4050205, "Starboy", allowNetwork: true);
        Assert.NotEmpty(handler.Urls);
    }

    [Theory]
    [InlineData("Various Artists", "After Hours")]
    [InlineData("Unknown Artist", "After Hours")]
    [InlineData("The Weeknd", "")]
    public async Task NoLookupName_NoRequest(string artist, string album)
    {
        using var persistence = new TestPersistenceService();
        var handler = new DeezerFake();
        var r = await Create(handler, persistence).GetAsync(Guid.NewGuid(), Guid.NewGuid(), artist, null, album, allowNetwork: true);
        Assert.Empty(handler.Urls);
        Assert.Empty(r.Releases);
    }
}
