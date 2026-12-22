using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using System.Xml.Linq;
using Noctis.Models;
using Noctis.Services.Server;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// End-to-end over real Kestrel on a random loopback port (plain HTTP — TLS is covered by the
/// certificate tests): auth rules, JSON and XML envelopes, browsing, search, star/scrobble
/// side effects, playlists, streaming with range requests, and the id scheme.
/// </summary>
public class NoctisServerTests : IAsyncLifetime
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-server-" + Guid.NewGuid().ToString("N"));
    private ServerUserStore _users = null!;
    private FakeServerLibrary _lib = null!;
    private NoctisServer _server = null!;
    private HttpClient _http = null!;
    private string _apiKey = "";

    private static readonly Guid AlbumA = Guid.NewGuid(), AlbumB = Guid.NewGuid();
    private static readonly Guid ArtistX = Guid.NewGuid(), ArtistY = Guid.NewGuid();

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(_dir);
        _users = new ServerUserStore(Path.Combine(_dir, "users.db"));
        _users.Create("alice", "correct horse", isAdmin: true);
        _apiKey = _users.RegenerateApiKey("alice");

        var audio = Path.Combine(_dir, "song.mp3");
        File.WriteAllBytes(audio, Enumerable.Range(0, 5000).Select(i => (byte)(i % 251)).ToArray());
        var art = Path.Combine(_dir, "cover.jpg");
        File.WriteAllBytes(art, new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3 });

        var t1 = new Track { Id = Guid.NewGuid(), Title = "Alpha", Artist = "The Xylophones", AlbumArtist = "The Xylophones", Album = "First", AlbumId = AlbumA, FilePath = audio, Duration = TimeSpan.FromSeconds(200), TrackNumber = 1, Year = 2001, Genre = "Rock", FileSize = 5000, Bitrate = 320, ReplayGainTrackDb = -7.5, ReplayGainTrackPeak = 0.98, ReplayGainAlbumDb = -6.25, IsExplicit = true };
        var t2 = new Track { Id = Guid.NewGuid(), Title = "Beta", Artist = "The Xylophones", AlbumArtist = "The Xylophones", Album = "First", AlbumId = AlbumA, FilePath = audio, Duration = TimeSpan.FromSeconds(100), TrackNumber = 2, Year = 2001, Genre = "Rock", FileSize = 5000 };
        var t3 = new Track { Id = Guid.NewGuid(), Title = "Gamma", Artist = "Yolanda", AlbumArtist = "Yolanda", Album = "Second", AlbumId = AlbumB, FilePath = audio, Duration = TimeSpan.FromSeconds(50), TrackNumber = 1, Year = 2010, Genre = "Jazz; Rock", FileSize = 5000, IsFavorite = true };
        _lib = new FakeServerLibrary(
            new[] { t1, t2, t3 },
            new[]
            {
                new Album { Id = AlbumA, Name = "First", Artist = "The Xylophones", Year = 2001, Genre = "Rock", TrackCount = 2 },
                new Album { Id = AlbumB, Name = "Second", Artist = "Yolanda", Year = 2010, Genre = "Jazz; Rock", TrackCount = 1 },
            },
            new[] { new Artist { Id = ArtistX, Name = "The Xylophones", AlbumCount = 1 }, new Artist { Id = ArtistY, Name = "Yolanda", AlbumCount = 1 } },
            new List<Playlist> { new() { Name = "Mix", TrackIds = { t1.Id, t3.Id } } },
            artworkPath: art);

        _server = new NoctisServer(_lib, _users, "test");
        await _server.StartAsync(0, certificate: null, bindAddress: IPAddress.Loopback);
        _http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{_server.Port}/") };
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        await _server.StopAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private Task<JsonElement> Get(string method, string query = "", bool auth = true)
        => GetJson($"rest/{method}.view?f=json{(auth ? "&apiKey=" + _apiKey : "")}{(query.Length > 0 ? "&" + query : "")}");

    private async Task<JsonElement> GetJson(string url)
    {
        var json = await _http.GetStringAsync(url);
        return JsonDocument.Parse(json).RootElement.GetProperty("subsonic-response");
    }

    [Fact]
    public async Task Ping_NeedsNoAuth_AndAdvertisesOpenSubsonic()
    {
        var r = await Get("ping", auth: false);
        Assert.Equal("ok", r.GetProperty("status").GetString());
        Assert.Equal("Noctis", r.GetProperty("type").GetString());
        Assert.True(r.GetProperty("openSubsonic").GetBoolean());
    }

    [Fact]
    public async Task Xml_IsTheDefault_WithTheSubsonicNamespace()
    {
        var xml = await _http.GetStringAsync($"rest/getMusicFolders.view?apiKey={_apiKey}");
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://subsonic.org/restapi";
        Assert.Equal("ok", doc.Root!.Attribute("status")!.Value);
        Assert.Equal(ns + "subsonic-response", doc.Root.Name);
        Assert.Equal("Library", doc.Root.Element(ns + "musicFolders")!.Element(ns + "musicFolder")!.Attribute("name")!.Value);
    }

    [Fact]
    public async Task Auth_ApiKey_Password_EncPassword_Work_TokenIsRefused_WrongIsRefused()
    {
        Assert.Equal("ok", (await GetJson($"rest/ping.view?f=json&apiKey={_apiKey}")).GetProperty("status").GetString());
        Assert.Equal("ok", (await GetJson("rest/getLicense.view?f=json&u=alice&p=correct%20horse")).GetProperty("status").GetString());
        var hex = Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes("correct horse"));
        Assert.Equal("ok", (await GetJson($"rest/getLicense.view?f=json&u=alice&p=enc:{hex}")).GetProperty("status").GetString());

        var token = await GetJson("rest/getLicense.view?f=json&u=alice&t=deadbeef&s=salt");
        Assert.Equal("failed", token.GetProperty("status").GetString());
        Assert.Equal(41, token.GetProperty("error").GetProperty("code").GetInt32());

        var wrong = await GetJson("rest/getLicense.view?f=json&u=alice&p=nope");
        Assert.Equal(40, wrong.GetProperty("error").GetProperty("code").GetInt32());

        var badKey = await GetJson("rest/getLicense.view?f=json&apiKey=nk_garbage");
        Assert.Equal(40, badKey.GetProperty("error").GetProperty("code").GetInt32());

        var none = await GetJson("rest/getLicense.view?f=json");
        Assert.Equal(10, none.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Browse_ArtistsAlbumsSongs_AreLinkedByIds()
    {
        var artists = await Get("getArtists");
        var index = artists.GetProperty("artists").GetProperty("index").EnumerateArray().ToList();
        // "The Xylophones" sorts under X (article ignored), "Yolanda" under Y.
        Assert.Equal(new[] { "X", "Y" }, index.Select(i => i.GetProperty("name").GetString()).ToArray());
        var xId = index[0].GetProperty("artist")[0].GetProperty("id").GetString()!;
        Assert.StartsWith("ar-", xId);

        var artist = await Get("getArtist", $"id={xId}");
        var album = artist.GetProperty("artist").GetProperty("album")[0];
        Assert.Equal("First", album.GetProperty("name").GetString());
        var albumId = album.GetProperty("id").GetString()!;
        Assert.Equal(xId, album.GetProperty("artistId").GetString());

        var full = await Get("getAlbum", $"id={albumId}");
        var songs = full.GetProperty("album").GetProperty("song").EnumerateArray().ToList();
        Assert.Equal(new[] { "Alpha", "Beta" }, songs.Select(s => s.GetProperty("title").GetString()).ToArray());
        Assert.Equal("audio/mpeg", songs[0].GetProperty("contentType").GetString());
        Assert.Equal(albumId, songs[0].GetProperty("coverArt").GetString());

        var one = await Get("getSong", $"id={songs[1].GetProperty("id").GetString()}");
        Assert.Equal("Beta", one.GetProperty("song").GetProperty("title").GetString());

        var missing = await Get("getSong", "id=tr-00000000000000000000000000000000");
        Assert.Equal(70, missing.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Songs_CarryTheirReplayGain_OnlyWhenTagged()
    {
        // OpenSubsonic's replayGain object: the phone levels a desktop song by it.
        var songs = (await Get("search3", "query=&songCount=500")).GetProperty("searchResult3").GetProperty("song").EnumerateArray().ToList();
        var alpha = songs.Single(s => s.GetProperty("title").GetString() == "Alpha").GetProperty("replayGain");
        Assert.Equal(-7.5, alpha.GetProperty("trackGain").GetDouble());
        Assert.Equal(0.98, alpha.GetProperty("trackPeak").GetDouble());
        Assert.Equal(-6.25, alpha.GetProperty("albumGain").GetDouble());
        Assert.False(songs.Single(s => s.GetProperty("title").GetString() == "Beta").TryGetProperty("replayGain", out _));
    }

    [Fact]
    public async Task Songs_SayWhenTheyAreExplicit()
    {
        // An album that holds the explicit and the clean copy of each song lists both: only this
        // (OpenSubsonic's explicitStatus) lets the phone mark the explicit one.
        var songs = (await Get("search3", "query=&songCount=500")).GetProperty("searchResult3").GetProperty("song").EnumerateArray().ToList();
        Assert.Equal("explicit", songs.Single(s => s.GetProperty("title").GetString() == "Alpha").GetProperty("explicitStatus").GetString());
        Assert.False(songs.Single(s => s.GetProperty("title").GetString() == "Beta").TryGetProperty("explicitStatus", out _));
    }

    [Fact]
    public async Task Search_Lists_Genres_Starred()
    {
        var search = await Get("search3", "query=gam");
        Assert.Equal("Gamma", search.GetProperty("searchResult3").GetProperty("song")[0].GetProperty("title").GetString());

        var everything = await Get("search3", "query=&songCount=500");
        Assert.Equal(3, everything.GetProperty("searchResult3").GetProperty("song").GetArrayLength());

        var newest = await Get("getAlbumList2", "type=alphabeticalByName&size=1");
        Assert.Equal("First", newest.GetProperty("albumList2").GetProperty("album")[0].GetProperty("name").GetString());

        var genres = await Get("getGenres");
        Assert.Equal(new[] { "Jazz", "Rock" }, genres.GetProperty("genres").GetProperty("genre").EnumerateArray().Select(g => g.GetProperty("value").GetString()).ToArray());

        var starred = await Get("getStarred2");
        Assert.Equal("Gamma", starred.GetProperty("starred2").GetProperty("song")[0].GetProperty("title").GetString());
        Assert.Equal("Second", starred.GetProperty("starred2").GetProperty("album")[0].GetProperty("name").GetString()); // all its tracks are starred
    }

    /// <summary>search3's albums carry their cover file's version (noctisCover, its last write in
    /// hex ticks) for the phone to tell a changed cover; an album without a cover has none.</summary>
    [Fact]
    public async Task Search3Albums_CarryTheirCoverVersion_OnlyWhenTheyHaveACover()
    {
        var albums = (await Get("search3", "query=&albumCount=500")).GetProperty("searchResult3").GetProperty("album")
            .EnumerateArray().ToDictionary(a => a.GetProperty("name").GetString()!);
        var path = _lib.ArtworkPath(AlbumA)!;
        Assert.Equal(File.GetLastWriteTimeUtc(path).Ticks.ToString("x"), albums["First"].GetProperty("noctisCover").GetString());
        Assert.False(albums["Second"].TryGetProperty("noctisCover", out _));
    }

    /// <summary>Discord (Halil, "deluxe track linking"): an album linked on the computer (Link Tracks
    /// From) lists the linked songs at their disc and track places, as the desktop album page does;
    /// the linked songs stay their own album's, and the original album is unchanged. search3 names
    /// the albums it borrows from (noctisLinks, additive) for the phone to link the same way.</summary>
    [Fact]
    public async Task LinkedAlbum_ListsTheLinkedSongsInAlbumOrder_AndSearch3NamesItsSources()
    {
        Noctis.Services.AlbumLinks.Attach(_lib.Albums.ToDictionary(a => a.Id), new[] { new AlbumLink { AlbumId = AlbumB, SourceAlbumId = AlbumA } });
        var first = $"al-{AlbumA:N}";

        var album = (await Get("getAlbum", $"id=al-{AlbumB:N}")).GetProperty("album");
        var songs = album.GetProperty("song").EnumerateArray().ToList();
        // Gamma is Second's own track 1 with no count of a longer list: the same place as Alpha's,
        // so it is a bonus set and follows the linked songs (12-13; it came first before).
        Assert.Equal(new[] { "Alpha", "Beta", "Gamma" }, songs.Select(s => s.GetProperty("title").GetString()).ToArray());
        Assert.Equal(first, songs[1].GetProperty("albumId").GetString());
        Assert.Equal(3, album.GetProperty("songCount").GetInt32());
        Assert.Equal(350, album.GetProperty("duration").GetInt32());
        Assert.False(album.TryGetProperty("starred", out _));   // Gamma is a favourite, Alpha and Beta are not

        var original = (await Get("getAlbum", $"id={first}")).GetProperty("album");
        Assert.Equal(new[] { "Alpha", "Beta" }, original.GetProperty("song").EnumerateArray().Select(s => s.GetProperty("title").GetString()).ToArray());

        var albums = (await Get("search3", "query=&albumCount=500")).GetProperty("searchResult3").GetProperty("album")
            .EnumerateArray().ToDictionary(a => a.GetProperty("name").GetString()!);
        Assert.Equal(new[] { first }, albums["Second"].GetProperty("noctisLinks").EnumerateArray().Select(l => l.GetString()).ToArray());
        Assert.False(albums["First"].TryGetProperty("noctisLinks", out _));
    }

    /// <summary>Discord (Halil, 12-13): an album that lists single songs of another release
    /// (AlbumSongLink) lists them as the desktop album page does: Alpha at the place its link names
    /// (3, after the own Gamma 1, though its own tag is 1), Beta at its own number 2. Each song keeps
    /// its own album and tags (getSong and search3 say the same of it). search3 names the songs and
    /// places (noctisSongLinks, additive) for the phone to link the same way; the album's count,
    /// length and heart cover them.</summary>
    [Fact]
    public async Task SongLinkedAlbum_ListsTheSongsAtTheirPlaces_AndSearch3NamesThem()
    {
        foreach (var a in _lib.Albums) a.Tracks = _lib.Tracks.Where(t => t.AlbumId == a.Id).ToList();
        var alpha = _lib.Tracks.Single(t => t.Title == "Alpha");
        var beta = _lib.Tracks.Single(t => t.Title == "Beta");
        Noctis.Services.AlbumLinks.Attach(_lib.Albums.ToDictionary(a => a.Id), null, new[]
        {
            new AlbumSongLink { AlbumId = AlbumB, TrackId = alpha.Id, TrackNumber = 3 },
            new AlbumSongLink { AlbumId = AlbumB, TrackId = beta.Id },
        }, _lib.Tracks.ToDictionary(t => t.Id));
        var desktop = _lib.Albums.Single(a => a.Id == AlbumB).EditionTracks.Select(t => t.Title).ToArray();

        var album = (await Get("getAlbum", $"id=al-{AlbumB:N}")).GetProperty("album");
        var songs = album.GetProperty("song").EnumerateArray().ToList();
        Assert.Equal(new[] { "Gamma", "Beta", "Alpha" }, songs.Select(s => s.GetProperty("title").GetString()).ToArray());
        Assert.Equal(desktop, songs.Select(s => s.GetProperty("title").GetString()).ToArray());
        Assert.Equal($"al-{AlbumA:N}", songs[2].GetProperty("albumId").GetString());
        Assert.Equal(1, songs[2].GetProperty("track").GetInt32());
        Assert.Equal(3, album.GetProperty("songCount").GetInt32());
        Assert.Equal(350, album.GetProperty("duration").GetInt32());
        Assert.False(album.TryGetProperty("noctisLinks", out _));   // no whole album is linked

        var directory = (await Get("getMusicDirectory", $"id=al-{AlbumB:N}")).GetProperty("directory");
        Assert.Equal(desktop, directory.GetProperty("child").EnumerateArray().Select(s => s.GetProperty("title").GetString()).ToArray());

        var albums = (await Get("search3", "query=&albumCount=500")).GetProperty("searchResult3").GetProperty("album")
            .EnumerateArray().ToDictionary(a => a.GetProperty("name").GetString()!);
        var links = albums["Second"].GetProperty("noctisSongLinks").EnumerateArray().ToList();
        Assert.Equal(new[] { $"tr-{beta.Id:N}", $"tr-{alpha.Id:N}" }, links.Select(l => l.GetProperty("id").GetString()).ToArray());
        Assert.Equal((1, 3), (links[1].GetProperty("discNumber").GetInt32(), links[1].GetProperty("track").GetInt32()));
        Assert.False(links[0].TryGetProperty("track", out _));
        Assert.False(albums["First"].TryGetProperty("noctisSongLinks", out _));
    }

    /// <summary>GitHub #136: Gamma is tagged "Jazz; Rock". It counts under Jazz and Rock, not
    /// as a third "Jazz; Rock" genre, and browsing either genre finds it.</summary>
    [Fact]
    public async Task MultiGenreSong_IsListedAndBrowsedUnderEachGenre()
    {
        var genres = (await Get("getGenres")).GetProperty("genres").GetProperty("genre").EnumerateArray()
            .ToDictionary(g => g.GetProperty("value").GetString()!, g => (Songs: g.GetProperty("songCount").GetInt32(), Albums: g.GetProperty("albumCount").GetInt32()));
        Assert.Equal(new[] { "Jazz", "Rock" }, genres.Keys.ToArray());
        Assert.Equal((1, 1), genres["Jazz"]);
        Assert.Equal((3, 2), genres["Rock"]);

        async Task<string[]> SongsIn(string genre) => (await Get("getSongsByGenre", $"genre={Uri.EscapeDataString(genre)}&count=50"))
            .GetProperty("songsByGenre").GetProperty("song").EnumerateArray().Select(s => s.GetProperty("title").GetString()!).OrderBy(s => s).ToArray();
        Assert.Equal(new[] { "Alpha", "Beta", "Gamma" }, await SongsIn("rock"));
        Assert.Equal(new[] { "Gamma" }, await SongsIn("Jazz"));
        Assert.Equal(new[] { "Gamma" }, await SongsIn("Jazz; Rock")); // a client holding the old combined name

        var byGenre = await Get("getAlbumList2", "type=byGenre&genre=Rock&size=50");
        Assert.Equal(new[] { "First", "Second" }, byGenre.GetProperty("albumList2").GetProperty("album").EnumerateArray()
            .Select(a => a.GetProperty("name").GetString()!).OrderBy(n => n).ToArray());
    }

    [Fact]
    public async Task Star_And_Scrobble_ReachTheLibrary()
    {
        var alpha = _lib.Tracks[0];
        var r = await Get("star", $"id=tr-{alpha.Id:N}");
        Assert.Equal("ok", r.GetProperty("status").GetString());
        Assert.Equal(new[] { alpha.Id }, _lib.LastStar!.Value.Tracks);
        Assert.True(_lib.LastStar.Value.Starred);

        await Get("unstar", $"albumId=al-{AlbumA:N}");
        Assert.Equal(AlbumA, _lib.LastStar!.Value.Albums.Single());
        Assert.False(_lib.LastStar.Value.Starred);

        await Get("scrobble", $"id=tr-{alpha.Id:N}&submission=true");
        Assert.Equal(new[] { alpha.Id }, _lib.Scrobbled);
        await Get("scrobble", $"id=tr-{alpha.Id:N}&submission=false"); // "now playing" only: not counted
        Assert.Single(_lib.Scrobbled);

        var bad = await Get("star");
        Assert.Equal(10, bad.GetProperty("error").GetProperty("code").GetInt32());
    }

    [Fact]
    public async Task Playlists_Read_Create_Update_Delete()
    {
        var lists = await Get("getPlaylists");
        var mix = lists.GetProperty("playlists").GetProperty("playlist")[0];
        Assert.Equal("Mix", mix.GetProperty("name").GetString());
        Assert.Equal(2, mix.GetProperty("songCount").GetInt32());
        Assert.Equal("alice", mix.GetProperty("owner").GetString());

        var detail = await Get("getPlaylist", $"id={mix.GetProperty("id").GetString()}");
        Assert.Equal(2, detail.GetProperty("playlist").GetProperty("entry").GetArrayLength());

        var beta = _lib.Tracks[1];
        var created = await Get("createPlaylist", $"name=Fresh&songId=tr-{beta.Id:N}");
        Assert.Equal("Fresh", created.GetProperty("playlist").GetProperty("name").GetString());
        Assert.Equal("Beta", created.GetProperty("playlist").GetProperty("entry")[0].GetProperty("title").GetString());
        var freshId = created.GetProperty("playlist").GetProperty("id").GetString()!;

        await Get("updatePlaylist", $"playlistId={freshId}&name=Fresher&songIdToAdd=tr-{_lib.Tracks[2].Id:N}&songIndexToRemove=0");
        var fresher = _lib.Playlists.Single(p => p.Name == "Fresher");
        Assert.Equal(new[] { _lib.Tracks[2].Id }, fresher.TrackIds);

        await Get("deletePlaylist", $"id={freshId}");
        Assert.DoesNotContain(_lib.Playlists, p => p.Name == "Fresher");
    }

    [Fact]
    public async Task Stream_ServesTheFile_WithRangeSupport_AndCoverArt()
    {
        var alpha = _lib.Tracks[0];
        var full = await _http.GetAsync($"rest/stream.view?apiKey={_apiKey}&id=tr-{alpha.Id:N}");
        Assert.Equal(HttpStatusCode.OK, full.StatusCode);
        Assert.Equal("audio/mpeg", full.Content.Headers.ContentType!.MediaType);
        Assert.Equal(5000, (await full.Content.ReadAsByteArrayAsync()).Length);

        var req = new HttpRequestMessage(HttpMethod.Get, $"rest/stream.view?apiKey={_apiKey}&id=tr-{alpha.Id:N}");
        req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(1000, 1999);
        var partial = await _http.SendAsync(req);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
        var bytes = await partial.Content.ReadAsByteArrayAsync();
        Assert.Equal(1000, bytes.Length);
        Assert.Equal((byte)(1000 % 251), bytes[0]);

        var art = await _http.GetAsync($"rest/getCoverArt.view?apiKey={_apiKey}&id=al-{AlbumA:N}");
        Assert.Equal(HttpStatusCode.OK, art.StatusCode);
        Assert.Equal("image/jpeg", art.Content.Headers.ContentType!.MediaType);

        // Never by path: an unknown id is 70, not a filesystem probe.
        var probe = await _http.GetStringAsync($"rest/stream.view?f=json&apiKey={_apiKey}&id=../../etc/passwd");
        Assert.Contains("\"code\":70", probe);

        // Unauthenticated streaming is refused.
        var anon = await _http.GetStringAsync($"rest/stream.view?f=json&id=tr-{alpha.Id:N}");
        Assert.Contains("\"code\":10", anon);
    }

    [Fact]
    public async Task Download_NonAsciiFileName_ServesTheFile_WithAnEncodedAttachmentName()
    {
        // Kestrel rejects raw non-ASCII header values, so the name must travel as RFC 5987 filename*.
        const string name = "Beyoncé - 夜.mp3";
        var audio = Path.Combine(_dir, name);
        File.WriteAllBytes(audio, new byte[] { 1, 2, 3, 4 });
        var track = new Track { Id = Guid.NewGuid(), Title = "Delta", Artist = "Yolanda", AlbumArtist = "Yolanda", Album = "Second", AlbumId = AlbumB, FilePath = audio, Duration = TimeSpan.FromSeconds(10), FileSize = 4 };
        _lib.Tracks.Add(track);

        var res = await _http.GetAsync($"rest/download.view?apiKey={_apiKey}&id=tr-{track.Id:N}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, await res.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        var disposition = res.Content.Headers.ContentDisposition!;
        Assert.Equal("attachment", disposition.DispositionType);
        Assert.Equal(name, disposition.FileNameStar);
    }

    [Fact]
    public async Task RepeatedBadLogins_LockTheClientOut_EvenWithTheRightPassword()
    {
        for (var i = 0; i < LoginThrottle.MaxFailures; i++)
            await _http.GetStringAsync("rest/getLicense.view?f=json&u=alice&p=wrong");

        var locked = await _http.GetAsync("rest/getLicense.view?f=json&u=alice&p=correct%20horse");
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
        Assert.NotNull(locked.Headers.RetryAfter);
        Assert.Contains("Too many failed login attempts", await locked.Content.ReadAsStringAsync());

        // ping stays reachable (no auth) so clients can still tell the server is alive.
        Assert.Equal("ok", (await Get("ping", auth: false)).GetProperty("status").GetString());
    }

    [Fact]
    public async Task LoginLockout_IsPerAccount_OtherAccountsAndApiKeysStillSignIn()
    {
        _users.Create("bob", "battery staple");
        for (var i = 0; i < LoginThrottle.MaxFailures; i++)
            await _http.GetStringAsync("rest/getLicense.view?f=json&u=alice&p=wrong", TestContext.Current.CancellationToken);

        // The name is matched like the user store does (case-insensitive).
        var locked = await _http.GetAsync("rest/getLicense.view?f=json&u=ALICE&p=correct%20horse", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);

        // Same address, as every client behind a reverse proxy: other accounts and API keys still work.
        Assert.Equal("ok", (await GetJson("rest/getLicense.view?f=json&u=bob&p=battery%20staple")).GetProperty("status").GetString());
        Assert.Equal("ok", (await Get("getLicense")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task MissingPassword_And_TokenAuthProbes_DoNotConsumeThrottleBudget()
    {
        for (var i = 0; i < LoginThrottle.MaxFailures + 2; i++)
        {
            var missingPw = await _http.GetAsync("rest/getLicense.view?f=json&u=alice", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, missingPw.StatusCode);
            Assert.Equal(41, JsonDocument.Parse(await missingPw.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
                .RootElement.GetProperty("subsonic-response").GetProperty("error").GetProperty("code").GetInt32());

            var tokenAuth = await _http.GetAsync("rest/getLicense.view?f=json&u=alice&t=deadbeef&s=salt", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, tokenAuth.StatusCode);
            Assert.Equal(41, JsonDocument.Parse(await tokenAuth.Content.ReadAsStringAsync(TestContext.Current.CancellationToken))
                .RootElement.GetProperty("subsonic-response").GetProperty("error").GetProperty("code").GetInt32());
        }

        // Valid password still succeeds after repeated missing-p and token-auth probes.
        Assert.Equal("ok", (await GetJson("rest/getLicense.view?f=json&u=alice&p=correct%20horse")).GetProperty("status").GetString());
    }

    [Fact]
    public async Task RealWrongPasswordAttempts_StillLockOutAfterInvalidProbes()
    {
        for (var i = 0; i < LoginThrottle.MaxFailures; i++)
            await _http.GetAsync("rest/getLicense.view?f=json&u=alice&t=deadbeef&s=salt", TestContext.Current.CancellationToken);

        for (var i = 0; i < LoginThrottle.MaxFailures; i++)
            await _http.GetStringAsync("rest/getLicense.view?f=json&u=alice&p=wrong", TestContext.Current.CancellationToken);

        var locked = await _http.GetAsync("rest/getLicense.view?f=json&u=alice&p=correct%20horse", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.TooManyRequests, locked.StatusCode);
    }

    [Fact]
    public void UserStore_HashesPasswords_AndApiKeysAreOneWay()
    {
        var store = new ServerUserStore(Path.Combine(_dir, "users2.db"));
        store.Create("bob", "password123");
        Assert.NotNull(store.Verify("bob", "password123"));
        Assert.NotNull(store.Verify("BOB", "password123")); // names are case-insensitive
        Assert.Null(store.Verify("bob", "password124"));
        Assert.Equal(ServerUserProblem.PasswordTooShort, Assert.Throws<ServerUserException>(() => store.Create("carol", "short")).Problem);
        Assert.Equal(ServerUserProblem.NameTaken, Assert.Throws<ServerUserException>(() => store.Create("Bob", "another one")).Problem);

        var key = store.RegenerateApiKey("bob");
        Assert.StartsWith("nk_", key);
        Assert.Equal("bob", store.ByApiKey(key)!.Name);
        var key2 = store.RegenerateApiKey("bob");
        Assert.Null(store.ByApiKey(key)); // old key dead
        Assert.NotNull(store.ByApiKey(key2));
        store.RevokeApiKey("bob");
        Assert.Null(store.ByApiKey(key2));

        store.ChangePassword("bob", "newpassword!");
        Assert.Null(store.Verify("bob", "password123"));
        Assert.NotNull(store.Verify("bob", "newpassword!"));
        Assert.True(store.Delete("bob"));
        Assert.False(store.Exists("bob"));

        // The database never holds the secret itself. (Pooled connections keep the file open.)
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        var raw = File.ReadAllBytes(Path.Combine(_dir, "users2.db"));
        Assert.False(Contains(raw, System.Text.Encoding.UTF8.GetBytes("password123")));
    }

    [Fact]
    public void Certificate_IsCreatedOnce_AndReloaded()
    {
        var dir = Path.Combine(_dir, "cert");
        using var first = ServerCertificate.LoadOrCreate(dir);
        Assert.True(first.HasPrivateKey);
        Assert.Equal("CN=Noctis", first.Subject);
        var fp = ServerCertificate.Fingerprint(first);
        Assert.Matches("^([0-9A-F]{2}:){31}[0-9A-F]{2}$", fp);
        using var second = ServerCertificate.LoadOrCreate(dir);
        Assert.Equal(fp, ServerCertificate.Fingerprint(second));
    }

    [Fact]
    public void Certificate_KeyFile_DoesNotOpenThePfx_OnWindows_AndAPlainKeyFileIsProtectedInPlace()
    {
        if (!OperatingSystem.IsWindows()) return; // DPAPI: elsewhere the key file stays owner-only plain text

        // A fresh install: the two files copied elsewhere (another user, a backup) are not the server's identity.
        var dir = Path.Combine(_dir, "cert-dpapi");
        using var first = ServerCertificate.LoadOrCreate(dir);
        var fp = ServerCertificate.Fingerprint(first);
        var pfx = Path.Combine(dir, ServerCertificate.FileName);
        var keyFile = Path.Combine(dir, ServerCertificate.KeyFileName);
        var stored = File.ReadAllText(keyFile).Trim();
        Assert.ThrowsAny<System.Security.Cryptography.CryptographicException>(() =>
            System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12FromFile(pfx, stored,
                System.Security.Cryptography.X509Certificates.X509KeyStorageFlags.EphemeralKeySet).Dispose());
        using var second = ServerCertificate.LoadOrCreate(dir);
        Assert.Equal(fp, ServerCertificate.Fingerprint(second)); // still the same certificate (the phone's pin holds)

        // An install from before: the password in plain text beside the PFX. Loaded as before
        // (same certificate, so no re-pairing), and protected on the way.
        var legacy = Path.Combine(_dir, "cert-legacy");
        Directory.CreateDirectory(legacy);
        const string password = "legacy-password";
        string legacyFp;
        using (var created = ServerCertificate.Create())
        {
            legacyFp = ServerCertificate.Fingerprint(created);
            File.WriteAllBytes(Path.Combine(legacy, ServerCertificate.FileName),
                created.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pkcs12, password));
        }
        File.WriteAllText(Path.Combine(legacy, ServerCertificate.KeyFileName), password);
        using var migrated = ServerCertificate.LoadOrCreate(legacy);
        Assert.Equal(legacyFp, ServerCertificate.Fingerprint(migrated));
        Assert.NotEqual(password, File.ReadAllText(Path.Combine(legacy, ServerCertificate.KeyFileName)).Trim());
        using var again = ServerCertificate.LoadOrCreate(legacy);
        Assert.Equal(legacyFp, ServerCertificate.Fingerprint(again));

        // Protected once, then left alone: DPAPI output differs on every call, so comparing a
        // fresh blob with the stored one rewrote the file on every server start.
        var once = File.ReadAllText(Path.Combine(legacy, ServerCertificate.KeyFileName));
        using var third = ServerCertificate.LoadOrCreate(legacy);
        Assert.Equal(once, File.ReadAllText(Path.Combine(legacy, ServerCertificate.KeyFileName)));
    }

    [Fact]
    public async Task AnUnhandledRequestError_NeverShowsAStackTrace_EvenInADevelopmentEnvironment()
    {
        // ASP.NET Core adds its developer exception page (stack trace, source paths) when the
        // process runs with ASPNETCORE_ENVIRONMENT=Development, as a dev box may; the server
        // answers the network, so it must never pick that up.
        var previous = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Development");
        var server = new NoctisServer(_lib, _users, "test");
        try { await server.StartAsync(0, certificate: null, bindAddress: IPAddress.Loopback); }
        finally { Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", previous); }
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };
            // 1025 form values: past the form reader's limit, which throws before the handler's own try.
            var fields = Enumerable.Range(0, 1025).Select(_ => new KeyValuePair<string, string>("id", "x"));
            var res = await http.PostAsync("rest/ping.view?f=json", new FormUrlEncodedContent(fields), TestContext.Current.CancellationToken);
            var body = await res.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
            Assert.DoesNotContain("Exception", body);
            Assert.DoesNotContain("   at ", body);
        }
        finally { await server.StopAsync(); }
    }

    [Fact]
    public async Task Https_Handshake_Succeeds_WithFreshAndReloadedCertificate()
    {
        // Schannel refuses ephemeral private keys for a server credential: Kestrel still starts,
        // but every TLS handshake fails. Other platforms' TLS stacks accept either key storage.
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS()) return; // macOS: verified to pass there (12-14)
        var dir = Path.Combine(_dir, "tls");
        using var created = ServerCertificate.LoadOrCreate(dir);  // Create() path
        using var reloaded = ServerCertificate.LoadOrCreate(dir); // stored PFX path
        foreach (var cert in new[] { created, reloaded })
        {
            var fp = ServerCertificate.Fingerprint(cert);
            await using var server = new NoctisServer(_lib, _users, "test");
            await server.StartAsync(0, cert, TestContext.Current.CancellationToken, IPAddress.Loopback);
            using var handler = new HttpClientHandler
            {
                // Pin the fingerprint, as the phone does.
                ServerCertificateCustomValidationCallback = (_, c, _, _) => c is not null && ServerCertificate.Fingerprint(c) == fp,
            };
            using var https = new HttpClient(handler) { BaseAddress = new Uri($"https://127.0.0.1:{server.Port}/") };
            var json = await https.GetStringAsync("rest/ping.view?f=json", TestContext.Current.CancellationToken);
            Assert.Equal("ok", JsonDocument.Parse(json).RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        }
    }

    /// <summary>A phone must not read a mid-scan (partial) catalog as the whole library.</summary>
    [Fact]
    public async Task GetScanStatus_ReportsARunningScan()
    {
        var idle = (await Get("getScanStatus")).GetProperty("scanStatus");
        Assert.False(idle.GetProperty("scanning").GetBoolean());
        Assert.Equal(3, idle.GetProperty("count").GetInt32());

        _lib.IsScanning = true;
        Assert.True((await Get("getScanStatus")).GetProperty("scanStatus").GetProperty("scanning").GetBoolean());
    }

    /// <summary>
    /// Every method the server answers (read from its source, so a method added later is in the
    /// sweep too) refuses a caller with no credential, a wrong key, a wrong password and the
    /// md5 token scheme, as a GET and as a form POST; and no answer to them carries library data.
    /// Only ping and getOpenSubsonicExtensions are open; the QR sign-in has its own credential.
    /// </summary>
    [Fact]
    public async Task EveryMethod_RefusesCallersWithoutAValidCredential()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "Noctis.sln"))) root = root.Parent;
        Assert.NotNull(root);
        var methods = Directory.GetFiles(Path.Combine(root!.FullName, "src", "Noctis.Core.Server", "Services", "Server"), "NoctisServer*.cs")
            .SelectMany(f => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(f), "case \"([a-z0-9]+)\":").Select(m => m.Groups[1].Value))
            .Where(m => m is not ("ping" or "getopensubsonicextensions"))
            // Remote-control action names (toggle, play, …) and album-list types are not methods.
            .Where(m => !m.All(char.IsLower) || m.StartsWith("get") || m.StartsWith("noctis") || m.StartsWith("search")
                        || m is "stream" or "download" or "star" or "unstar" or "scrobble" or "createplaylist" or "updateplaylist"
                            or "deleteplaylist" or "saveplayqueue" or "pushnoctissyncchanges")
            .Where(m => m != NoctisServer.PairSignInMethod.ToLowerInvariant())
            .Distinct().ToList();
        Assert.Contains("stream", methods);
        Assert.Contains("pushnoctissyncchanges", methods);
        Assert.Contains("noctisremotecontrol", methods);
        Assert.True(methods.Count >= 50, $"only {methods.Count} methods found: {string.Join(", ", methods)}");

        var hex = Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes("wrong password"));
        var credentials = new (string Query, int Code)[]
        {
            ("", 10),
            ("apiKey=nk_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", 40),
            ("u=alice&p=wrong%20password", 40),
            ($"u=alice&p=enc:{hex}", 40),
            ("u=alice&t=26719a1196d2a940705a59634eb18eab&s=c19b2d", 41),
        };
        var ct = TestContext.Current.CancellationToken;
        foreach (var method in methods)
        {
            foreach (var (query, code) in credentials)
            {
                var url = $"rest/{method}.view?f=json&id=tr-{Guid.Empty:N}{(query.Length > 0 ? "&" + query : "")}";
                foreach (var post in new[] { false, true })
                {
                    using var response = post
                        ? await _http.PostAsync(url, new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "x" }), ct)
                        : await _http.GetAsync(url, ct);
                    var body = await response.Content.ReadAsStringAsync(ct);
                    var envelope = JsonDocument.Parse(body).RootElement.GetProperty("subsonic-response");
                    Assert.True(envelope.GetProperty("status").GetString() == "failed", $"{method} ({query}, {(post ? "POST" : "GET")}) answered: {body}");
                    // After eight bad passwords the brake answers first (40 with a 429), token or not.
                    var got = envelope.GetProperty("error").GetProperty("code").GetInt32();
                    // noctisSignIn turns any key away before looking at it (42: sign in with the password).
                    Assert.True(got == code || (code == 41 && got == 40) || (method == "noctissignin" && code == 40 && got == 42), $"{method} ({query}): error {got}, expected {code}");
                    Assert.DoesNotContain("Xylophones", body);
                }
            }
        }
        // None of those bad passwords may stop alice herself (the brake is per address + name, and
        // the right key is never braked).
        Assert.Equal("ok", (await Get("getUser")).GetProperty("status").GetString());
    }

    /// <summary>
    /// The client address is the TCP peer's, never a request header: X-Forwarded-For, Forwarded
    /// and X-Real-IP neither make a caller look like another address (here a public one, which
    /// the home-network rule would refuse) nor give each bad password a fresh login brake.
    /// </summary>
    [Fact]
    public async Task ClientAddress_IsTheConnection_NotAForwardedHeader()
    {
        await using var server = new NoctisServer(_lib, _users, "test") { PrivateClientsOnly = true };
        await server.StartAsync(0, certificate: null, bindAddress: IPAddress.Loopback);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/") };
        var ct = TestContext.Current.CancellationToken;

        HttpRequestMessage Spoofed(string url, string address)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("X-Forwarded-For", address);
            request.Headers.TryAddWithoutValidation("Forwarded", $"for={address}");
            request.Headers.TryAddWithoutValidation("X-Real-IP", address);
            return request;
        }

        // A public address in the headers: still answered (the peer is loopback).
        using (var r = await http.SendAsync(Spoofed($"rest/ping.view?f=json&apiKey={_apiKey}", "8.8.8.8"), ct))
            Assert.Equal(HttpStatusCode.OK, r.StatusCode);

        // Eight bad passwords, each "from" another address: the brake still holds the ninth.
        for (var i = 1; i <= LoginThrottle.MaxFailures; i++)
            using (await http.SendAsync(Spoofed("rest/getLicense.view?f=json&u=alice&p=nope", $"203.0.113.{i}"), ct)) { }
        using (var r = await http.SendAsync(Spoofed("rest/getLicense.view?f=json&u=alice&p=nope", "203.0.113.99"), ct))
            Assert.Equal((HttpStatusCode)429, r.StatusCode);
    }

    private static bool Contains(byte[] haystack, byte[] needle)
        => Enumerable.Range(0, haystack.Length - needle.Length + 1).Any(i => haystack.Skip(i).Take(needle.Length).SequenceEqual(needle));

    /// <summary>In-memory library with recorded side effects.</summary>
    private sealed class FakeServerLibrary : IServerLibrary
    {
        public List<Track> Tracks { get; }
        public List<Album> Albums { get; }
        public List<Artist> Artists { get; }
        public List<Playlist> Playlists { get; }
        private readonly string _artworkPath;
        public (IReadOnlyList<Guid> Tracks, IReadOnlyList<Guid> Albums, IReadOnlyList<Guid> Artists, bool Starred)? LastStar;
        public List<Guid> Scrobbled { get; } = new();

        public FakeServerLibrary(IEnumerable<Track> tracks, IEnumerable<Album> albums, IEnumerable<Artist> artists, List<Playlist> playlists, string artworkPath)
        {
            Tracks = tracks.ToList(); Albums = albums.ToList(); Artists = artists.ToList(); Playlists = playlists; _artworkPath = artworkPath;
            foreach (var a in Albums) a.Tracks = Tracks.Where(t => t.AlbumId == a.Id).ToList();
        }

        public bool IsScanning { get; set; }
        public Task<LibrarySnapshot> SnapshotAsync() => Task.FromResult(new LibrarySnapshot(Tracks.ToList(), Albums.ToList(), Artists.ToList(), Playlists.ToList()));
        public string? ArtworkPath(Guid albumId) => albumId == AlbumA ? _artworkPath : null;
        public Task SetStarredAsync(IReadOnlyList<Guid> trackIds, IReadOnlyList<Guid> albumIds, IReadOnlyList<Guid> artistIds, bool starred)
        { LastStar = (trackIds, albumIds, artistIds, starred); return Task.CompletedTask; }
        public Task ScrobbleAsync(Guid trackId) { Scrobbled.Add(trackId); return Task.CompletedTask; }
        public Task<Playlist> CreatePlaylistAsync(string name, IReadOnlyList<Guid> trackIds)
        { var p = new Playlist { Name = name, TrackIds = trackIds.ToList() }; Playlists.Add(p); return Task.FromResult(p); }
        public Task<bool> UpdatePlaylistAsync(Guid id, string? name, IReadOnlyList<Guid> add, IReadOnlyList<int> removeIndexes)
        {
            var p = Playlists.FirstOrDefault(x => x.Id == id); if (p is null) return Task.FromResult(false);
            if (name is not null) p.Name = name;
            foreach (var i in removeIndexes.OrderByDescending(i => i)) if (i < p.TrackIds.Count) p.TrackIds.RemoveAt(i);
            p.TrackIds.AddRange(add); return Task.FromResult(true);
        }
        public Task<bool> DeletePlaylistAsync(Guid id) => Task.FromResult(Playlists.RemoveAll(x => x.Id == id) > 0);

        public List<(Guid Id, Noctis.Services.Sync.TrackSyncState State)> AppliedTracks { get; } = new();
        public List<(Guid Id, Noctis.Services.Sync.PlaylistSyncState State)> AppliedPlaylists { get; } = new();
        public Task ApplyTrackStateAsync(Guid trackId, Noctis.Services.Sync.TrackSyncState state)
        {
            AppliedTracks.Add((trackId, state));
            var t = Tracks.FirstOrDefault(x => x.Id == trackId);
            if (t is not null) { t.Rating = state.Rating; t.IsFavorite = state.Favorite; }
            return Task.CompletedTask;
        }
        public Task ApplyPlaylistStateAsync(Guid playlistId, Noctis.Services.Sync.PlaylistSyncState state)
        {
            AppliedPlaylists.Add((playlistId, state));
            var p = Playlists.FirstOrDefault(x => x.Id == playlistId);
            if (state.Deleted) { if (p is not null) Playlists.Remove(p); }
            else
            {
                if (p is null) { p = new Playlist { Id = playlistId }; Playlists.Add(p); }
                p.Name = state.Name; p.TrackIds = state.TrackIds.ToList(); p.ModifiedAt = state.ModifiedAt;
            }
            return Task.CompletedTask;
        }
    }
}
