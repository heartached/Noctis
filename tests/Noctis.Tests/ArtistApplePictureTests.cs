using System.Net;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Layout;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-05 ("fetch the artist profile images from apple music, and have the same like in the
/// middle"): Apple Music's picture of the artist (the page header's circleArtwork). Owner 12-06:
/// Apple is the only automatic source; with no artist of that name or no picture the artist keeps
/// the placeholder and a picture Deezer supplied before is taken away. A picked picture (a file, an
/// album cover, a Deezer account) is never replaced; the artist page reads the page once for the
/// picture, the wide header image (wideArtwork), the logo and the video. Pages recorded 12-05, trimmed.
/// </summary>
public class ArtistApplePictureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "applepic-" + Guid.NewGuid().ToString("N"));
    private readonly TestPersistenceService _persistence = new();
    private DateTime _clock = DateTime.UtcNow;
    private int _searches, _heads, _pages, _imageDownloads, _deezer, _videoLookups;
    private Func<string, (ArtistVideoOutcome, long)> _match = _ => (ArtistVideoOutcome.Found, 479756766);
    private AppleArtistImage? _headPicture = Picture("aaa");
    private bool _headAnswered = true;
    private AppleArtistPage? _page = new(null, Picture("aaa"), Wide);

    private static AppleArtistImage Picture(string tag) => AppleArtistFake.Picture(tag);

    private static readonly AppleArtistImage Wide = new(
        "https://is1-ssl.mzstatic.com/image/thumb/Features/v4/f6/wide.png/{w}x{h}{c}.{f}", "f1ecf3", 4320, 2160);

    public ArtistApplePictureTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        ArtistImageService.AppleChecksPerSweep = 20;
        _persistence.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static string Fixture(string name) =>
        System.IO.File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AppleMusic", "ArtistVideo", name));

    /// <summary>Image bytes that say which address they came from (a JPEG start, then the address).</summary>
    private static byte[] Jpeg(string from) => AppleArtistFake.Jpeg(from);

    private ArtistVideoAutoFetcher Apple() => AppleArtistFake.Create(_persistence, _dir, () => _clock,
        videoLookup: (_, _, _, _, _, _) => { _videoLookups++; return Task.FromResult(new ArtistVideoLookup(ArtistVideoOutcome.NoVideo, 479756766)); },
        pageLookup: (_, _, _) => { _pages++; return Task.FromResult((true, _page)); },
        idLookup: (name, _, _, _) => { _searches++; return Task.FromResult(_match(name)); },
        pictureLookup: (_, _, _) => { _heads++; return Task.FromResult((_headAnswered, _headAnswered ? _headPicture : null)); },
        imageDownload: async (url, part, ct) => { _imageDownloads++; await System.IO.File.WriteAllBytesAsync(part, Jpeg(url), ct); return true; });

    /// <summary>Deezer: a name search finds the artist asked for by that very name (account 7), and
    /// account 7 asked by its id (a picked account) answers with its photo. Only a picked account
    /// may be asked now.</summary>
    private sealed class DeezerHttp(Action count) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            count();
            var url = request.RequestUri!.ToString();
            if (url == "https://api.deezer.com/artist/7")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"id\":7,\"name\":\"The Weeknd\",\"nb_fan\":5,\"picture_xl\":\"https://images.example/deezer.jpg\"}"),
                });
            if (url.Contains("api.deezer.com/search/artist", StringComparison.Ordinal))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    // The artist asked for, by that very name.
                    Content = new StringContent("{\"data\":[{\"id\":7,\"name\":" + System.Text.Json.JsonSerializer.Serialize(
                        System.Web.HttpUtility.ParseQueryString(request.RequestUri!.Query)["q"]?.Trim('"') ?? "")
                        + ",\"nb_fan\":5,\"picture_xl\":\"https://images.example/deezer.jpg\"}]}"),
                });
            var content = new ByteArrayContent(Jpeg("deezer"));
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/jpeg");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
        }
    }

    private ArtistImageService Service(ArtistVideoAutoFetcher? apple)
    {
        var service = new ArtistImageService(new HttpClient(new DeezerHttp(() => Interlocked.Increment(ref _deezer))), _persistence);
        service.AppleProvider = () => apple;
        return service;
    }

    private static Artist Weeknd() => new() { Id = LibraryService.ComputeArtistId("The Weeknd"), Name = "The Weeknd" };

    private static string Source(string path) => AppleArtistFake.Source(path);

    private string ArtworkFile(Artist artist, string extension) =>
        Path.Combine(_persistence.DataDirectory, "artwork", "artists", $"{artist.Id}.{extension}");

    /// <summary>A picture Deezer supplied before 12-06: the portrait and its Deezer source record.</summary>
    private string DeezerPictureOnDisk(ArtistImageService service, Artist artist)
    {
        var path = service.GetCachedImagePath(artist.Id);
        System.IO.File.WriteAllBytes(path, Jpeg("deezer"));
        System.IO.File.WriteAllText(ArtworkFile(artist, "src"), "v3\nhttps://images.example/deezer.jpg\n");
        return path;
    }

    // ── The page ──

    [Fact]
    public void ThePageHeader_HasThePicture_TheWideImage_AndTheHeadNamesThePictureToo()
    {
        var weeknd = ArtistMotionPage.Parse(Fixture("artist-479756766-the-weeknd.html"), 479756766);
        Assert.NotNull(weeknd.Picture);
        Assert.Contains("/AMCArtistImages211/", weeknd.Picture!.Template);
        Assert.Equal((3237, 3237, "efebf2"), (weeknd.Picture.Width, weeknd.Picture.Height, weeknd.Picture.Color));
        Assert.EndsWith("_cropped.png/1800x1800bb.jpg", weeknd.Picture.UrlFor(ArtistImageService.ApplePictureSize));
        Assert.NotNull(weeknd.Wide);
        Assert.Equal(2.0, weeknd.Wide!.Aspect);
        Assert.EndsWith("/2048x1024bb.jpg", weeknd.Wide.UrlFor(ArtistImageService.AppleWideWidth));

        var billie = ArtistMotionPage.Parse(Fixture("artist-1065981054-billie-eilish.html"), 1065981054);
        Assert.Null(billie.Wide);
        Assert.True(billie.HasVideo);
        // A 1181 px picture is asked for at its own size, never blown up.
        Assert.EndsWith("/1181x1181bb.jpg", billie.Picture!.UrlFor(ArtistImageService.ApplePictureSize));

        var jhene = ArtistMotionPage.Parse(Fixture("artist-198431322-jhene-aiko.html"), 198431322);
        Assert.Equal(2688, jhene.Picture!.Width);
        Assert.Null(jhene.Wide);

        // The head's og:image is the same picture (a 1200x630 crop of it): the sweep reads only that.
        foreach (var (file, id, page) in new[] { ("artist-479756766-the-weeknd.html", 479756766L, weeknd),
                     ("artist-1065981054-billie-eilish.html", 1065981054L, billie), ("artist-198431322-jhene-aiko.html", 198431322L, jhene) })
        {
            var head = ArtistMotionPage.ParseHeadPicture(Fixture(file), id);
            Assert.Equal(page.Picture!.Template, head!.Template);
            Assert.Null(ArtistMotionPage.ParseHeadPicture(Fixture(file), 42)); // another artist's page
        }
    }

    [Fact]
    public void AnAlbumCover_IsNeverTakenForThePicture()
    {
        // Apple's stand-in for an artist without a picture is an album cover (fallbackArtwork, "/Music…").
        const string page = """{"storeAdamID":"42","artistLogo":null,"circleArtwork":null,"fallbackArtwork":{"dictionary":{"url":"https://is1-ssl.mzstatic.com/image/thumb/Music221/v4/a/b.jpg/{w}x{h}{c}.{f}","width":3000,"height":3000}}}""";
        Assert.Null(ArtistMotionPage.Parse(page, 42).Picture);
        // A picture that is that very cover is the stand-in too.
        const string cover = """{"storeAdamID":"42","circleArtwork":{"dictionary":{"url":"https://is1-ssl.mzstatic.com/image/thumb/Music221/v4/a/b.jpg/{w}x{h}{c}.{f}","width":3000,"height":3000}},"fallbackArtwork":{"dictionary":{"url":"https://is1-ssl.mzstatic.com/image/thumb/Music221/v4/a/b.jpg/{w}x{h}{c}.{f}","width":3000,"height":3000}}}""";
        Assert.Null(ArtistMotionPage.Parse(cover, 42).Picture);
        // The head of a page whose image is under "Music…" does not say which it is: no picture
        // from the head, and the page is asked.
        const string head = """<meta name="apple:content_id" content="42"><meta property="og:image" content="https://is1-ssl.mzstatic.com/image/thumb/Music221/v4/a/b.jpg/1200x630cw.png">""";
        Assert.Null(ArtistMotionPage.ParseHeadPicture(head, 42));
        Assert.True(ArtistMotionPage.HeadLeavesPictureOpen(head, 42));
        Assert.False(ArtistMotionPage.HeadLeavesPictureOpen(head, 43)); // another artist's page
    }

    // ── Pictures outside "AMCArtistImages" (owner 12-06: Juice WRLD showed Deezer's picture, not
    // Apple's wide header image). The header keys and heads of music.apple.com/us/artist/<id> as
    // recorded 12-06, cut down to the keys that are read. ──

    private const string JuiceWrldPage = """{"storeAdamID":"1368733420","circleArtwork":{"dictionary":{"bgColor":"454545","height":2400,"url":"https://is1-ssl.mzstatic.com/image/thumb/Features115/v4/42/04/ae/4204ae87-e800-6b47-d95c-068e3bd52995/mzl.gwhtpegi.jpg/{w}x{h}{c}.{f}","width":2400}},"videoArtwork":null,"wideArtwork":{"dictionary":{"bgColor":"0c0c0c","height":2160,"url":"https://is1-ssl.mzstatic.com/image/thumb/Features128/v4/c7/49/12/c74912cd-e9b5-c327-1436-710cc6a1de30/pr_source.png/{w}x{h}{c}.{f}","width":4320}},"wideVideoArtwork":null,"fallbackArtwork":{"dictionary":{"bgColor":"a4aca5","height":3000,"url":"https://is1-ssl.mzstatic.com/image/thumb/Music221/v4/bb/79/3d/bb793d2e-ff8e-576c-1ce7-1dd1ae82bd95/24UM1IM10947.rgb.jpg/{w}x{h}{c}.{f}","width":3000}}}""";
    private const string JuiceWrldHead = """<meta name="apple:content_id" content="1368733420"><meta property="og:image" content="https://is1-ssl.mzstatic.com/image/thumb/Features115/v4/42/04/ae/4204ae87-e800-6b47-d95c-068e3bd52995/mzl.gwhtpegi.jpg/1200x630cw.png">""";

    // His own picture (a black square) sits beside album covers, under "Music115".
    private const string KanyeWestPage = """{"storeAdamID":"2715720","circleArtwork":{"dictionary":{"bgColor":"000000","height":1158,"url":"https://is1-ssl.mzstatic.com/image/thumb/Music115/v4/6b/ca/47/6bca47fd-8a58-0652-8de8-475394e8159d/pr_source.png/{w}x{h}{c}.{f}","width":1158}},"wideArtwork":{"dictionary":{"bgColor":"111111","height":2160,"url":"https://is1-ssl.mzstatic.com/image/thumb/Features115/v4/91/30/5f/91305f22-6853-bdbe-5caf-93dd8d2abd67/pr_source.png/{w}x{h}{c}.{f}","width":4320}},"fallbackArtwork":{"dictionary":{"bgColor":"020202","height":3072,"url":"https://is1-ssl.mzstatic.com/image/thumb/Music221/v4/a4/ef/33/a4ef3370-c56d-97bc-efbf-34f3684b0884/712132042055_cover.jpg/{w}x{h}{c}.{f}","width":3072}}}""";
    private const string KanyeWestHead = """<meta name="apple:content_id" content="2715720"><meta property="og:image" content="https://is1-ssl.mzstatic.com/image/thumb/Music115/v4/6b/ca/47/6bca47fd-8a58-0652-8de8-475394e8159d/pr_source.png/1200x630cw.png">""";

    // No picture of the band: the head's image is one of their album covers.
    private const string WhirrPage = """{"storeAdamID":"463980313","circleArtwork":null,"wideArtwork":null,"fallbackArtwork":{"dictionary":{"bgColor":"000004","height":3000,"url":"https://is1-ssl.mzstatic.com/image/thumb/Music211/v4/91/f8/19/91f819b0-6574-e869-6903-02ed6d98c494/199079905726.jpg/{w}x{h}{c}.{f}","width":3000}}}""";
    private const string WhirrHead = """<meta name="apple:content_id" content="463980313"><meta property="og:image" content="https://is1-ssl.mzstatic.com/image/thumb/Music211/v4/26/ec/db/26ecdb44-e5d1-898d-33af-bfa50b7b5009/199066773178.jpg/1200x630cw.png">""";

    // No picture, and the head's image is Apple Music's own badge.
    private const string GardenGnomesHead = """<meta name="apple:content_id" content="1329195717"><meta property="og:image" content="https://music.apple.com/assets/meta/apple-music.png">""";

    [Fact]
    public void ThePicture_CountsInAnyFolderOfApplesImageHost()
    {
        var juice = ArtistMotionPage.Parse(JuiceWrldPage, 1368733420);
        Assert.Equal("Features115", ArtistMotionPage.ImageStore(juice.Picture!.Template));
        Assert.Equal((2400, 2400, "454545"), (juice.Picture.Width, juice.Picture.Height, juice.Picture.Color));
        Assert.EndsWith("/mzl.gwhtpegi.jpg/1800x1800bb.jpg", juice.Picture.UrlFor(ArtistImageService.ApplePictureSize));
        // The wide header image Apple Music shows behind his name.
        Assert.Equal(2.0, juice.Wide!.Aspect);
        Assert.EndsWith("/pr_source.png/2048x1024bb.jpg", juice.Wide.UrlFor(ArtistImageService.AppleWideWidth));

        var kanye = ArtistMotionPage.Parse(KanyeWestPage, 2715720);
        Assert.Equal("Music115", ArtistMotionPage.ImageStore(kanye.Picture!.Template));
        Assert.NotNull(kanye.Wide);

        var whirr = ArtistMotionPage.Parse(WhirrPage, 463980313);
        Assert.Null(whirr.Picture);
        Assert.Null(whirr.Wide);
    }

    [Fact]
    public void TheHead_NamesThePicture_OnlyUnderAFolderOfArtistPictures()
    {
        // "Features…": the picture, from the head alone.
        var juice = ArtistMotionPage.ParseHeadPicture(JuiceWrldHead, 1368733420);
        Assert.Equal(ArtistMotionPage.Parse(JuiceWrldPage, 1368733420).Picture!.Template, juice!.Template);
        Assert.False(ArtistMotionPage.HeadLeavesPictureOpen(JuiceWrldHead, 1368733420));

        // "Music…": a picture (Kanye West) or a cover (Whirr). The head leaves it open, the page says.
        Assert.Null(ArtistMotionPage.ParseHeadPicture(KanyeWestHead, 2715720));
        Assert.True(ArtistMotionPage.HeadLeavesPictureOpen(KanyeWestHead, 2715720));
        Assert.Null(ArtistMotionPage.ParseHeadPicture(WhirrHead, 463980313));
        Assert.True(ArtistMotionPage.HeadLeavesPictureOpen(WhirrHead, 463980313));

        // Not on Apple's image host at all: no picture, nothing to ask the page.
        Assert.Null(ArtistMotionPage.ParseHeadPicture(GardenGnomesHead, 1329195717));
        Assert.False(ArtistMotionPage.HeadLeavesPictureOpen(GardenGnomesHead, 1329195717));
    }

    private string AppleMarker(Artist artist) =>
        Path.Combine(_persistence.DataDirectory, "artwork", "artists", $"{artist.Id}.apple");

    [Fact]
    public async Task ANoneFromTheOldRule_IsCheckedAgain_AndAPictureItFoundStands()
    {
        _headPicture = null;
        var service = Service(Apple());
        var artist = Weeknd();
        DeezerPictureOnDisk(service, artist);
        await service.FetchAndCacheAsync(new[] { artist });
        Assert.False(service.IsAppleSourced(artist.Id));
        Assert.Equal(1, _heads);
        // Apple has no picture: the one Deezer supplied goes, and Deezer is not asked.
        Assert.Null(artist.ImagePath);
        Assert.False(System.IO.File.Exists(service.GetCachedImagePath(artist.Id)));
        Assert.Equal(0, _deezer);

        // Today's "none" stands for a month.
        await service.FetchAndCacheAsync(new[] { Weeknd() });
        Assert.Equal(1, _heads);

        // The same "none" written before 12-06 (only "AMCArtistImages" counted then): asked again.
        System.IO.File.WriteAllText(AppleMarker(artist), "a1" + Environment.NewLine + Environment.NewLine);
        _headPicture = Picture("bbb");
        var again = Weeknd();
        await service.FetchAndCacheAsync(new[] { again });
        Assert.Equal(2, _heads);
        Assert.True(service.IsAppleSourced(artist.Id));
        Assert.EndsWith("/bbb/x_cropped.png/1800x1800bb.jpg", Source(service.GetCachedImagePath(artist.Id)));

        // A picture an old marker names is still Apple's, and is not fetched again.
        var url = System.IO.File.ReadAllLines(AppleMarker(artist))[1];
        System.IO.File.WriteAllText(AppleMarker(artist), "a1" + Environment.NewLine + url + Environment.NewLine);
        Assert.True(service.IsAppleSourced(artist.Id));
        await service.FetchAndCacheAsync(new[] { Weeknd() });
        Assert.Equal((2, 1), (_heads, _imageDownloads));

        // 1.8.0's markers ("a2", before a guest artist with namesakes could be matched): its
        // pictures stand, its "none" is asked again.
        System.IO.File.WriteAllText(AppleMarker(artist), "a2" + Environment.NewLine + url + Environment.NewLine);
        Assert.True(service.IsAppleSourced(artist.Id));
        await service.FetchAndCacheAsync(new[] { Weeknd() });
        Assert.Equal((2, 1), (_heads, _imageDownloads));
        System.IO.File.WriteAllText(AppleMarker(artist), "a2" + Environment.NewLine + Environment.NewLine);
        await service.FetchAndCacheAsync(new[] { Weeknd() });
        Assert.Equal(3, _heads);
    }

    [Fact]
    public async Task APageRecordWithoutAPicture_FromTheOldRule_IsReadAgainOnce()
    {
        // The page as the old rule recorded Juice WRLD's: a wide image, no picture.
        _page = new AppleArtistPage(null, null, Wide);
        var service = Service(Apple());
        Assert.NotNull(await service.FetchAppleHeaderAsync(Weeknd(), CancellationToken.None));
        Assert.Equal(1, _pages);
        var index = Path.Combine(_dir, ArtistVideoAutoFetcher.PageIndexFile);
        var saved = System.IO.File.ReadAllText(index);
        Assert.Contains($"\"Rule\":{ArtistVideoAutoFetcher.PictureRule}", saved);

        // Recorded by today's rule: a new session trusts it.
        Assert.NotNull(await Service(Apple()).FetchAppleHeaderAsync(Weeknd(), CancellationToken.None));
        Assert.Equal(1, _pages);

        // The same record from before the rules were numbered: read again, and the picture is taken.
        System.IO.File.WriteAllText(index, saved.Replace($",\"Rule\":{ArtistVideoAutoFetcher.PictureRule}", string.Empty));
        _page = new AppleArtistPage(null, Picture("ccc"), Wide);
        var next = Service(Apple());
        var artist = Weeknd();
        var header = await next.FetchAppleHeaderAsync(artist, CancellationToken.None);
        Assert.Equal(2, _pages);
        Assert.True(next.IsAppleSourced(artist.Id));
        Assert.NotNull(header!.WidePath);

        // An old record that has a picture needs no second read.
        System.IO.File.WriteAllText(index, System.IO.File.ReadAllText(index).Replace($",\"Rule\":{ArtistVideoAutoFetcher.PictureRule}", string.Empty));
        Assert.NotNull(await Service(Apple()).FetchAppleHeaderAsync(Weeknd(), CancellationToken.None));
        Assert.Equal(2, _pages);
    }

    // ── The picture sweep (Artists tab, Home, a new artist page) ──

    [Fact]
    public async Task ANewArtist_GetsApplesPicture_NotDeezers()
    {
        var service = Service(Apple());
        var artist = Weeknd();
        await service.FetchAndCacheAsync(new[] { artist });

        Assert.Equal(service.GetCachedImagePath(artist.Id), artist.ImagePath);
        Assert.EndsWith("/aaa/x_cropped.png/1800x1800bb.jpg", Source(artist.ImagePath!));
        Assert.True(service.IsAppleSourced(artist.Id));
        Assert.Equal((1, 1, 1, 0, 0), (_searches, _heads, _imageDownloads, _pages, _deezer));

        // The next sweeps (a day, a week later): no Apple request, and Deezer never replaces it.
        _clock = _clock.AddDays(7);
        System.IO.File.SetLastWriteTimeUtc(service.GetCachedImagePath(artist.Id), DateTime.UtcNow.AddDays(-7));
        await service.FetchAndCacheAsync(new[] { Weeknd() });
        Assert.Equal((1, 1, 1, 0), (_searches, _heads, _imageDownloads, _deezer));
    }

    /// <summary>Owner 12-06: no artist of exactly that name on Apple Music (or namesakes nothing
    /// tells apart) leaves the placeholder, and a picture Deezer supplied before is deleted; the
    /// sweep reports it with an empty path, so a shown tile lets go of it.</summary>
    [Fact]
    public async Task NoCertainMatch_LeavesThePlaceholder_AndDeletesTheDeezerPicture()
    {
        _match = _ => (ArtistVideoOutcome.NoArtist, 0);
        var service = Service(Apple());
        var artist = Weeknd();
        var path = DeezerPictureOnDisk(service, artist);
        var reported = new List<string>();
        await service.FetchAndCacheAsync(new[] { artist }, (_, p) => reported.Add(p));

        Assert.Null(artist.ImagePath);
        Assert.False(System.IO.File.Exists(path));
        Assert.False(System.IO.File.Exists(ArtworkFile(artist, "src")));
        Assert.False(service.IsAppleSourced(artist.Id));
        // Shown until Apple answered, then reported taken away (an empty path).
        Assert.Equal(new[] { path, string.Empty }, reported);
        Assert.Equal((1, 0, 0, 0), (_searches, _heads, _imageDownloads, _deezer));

        // A "no such artist" is not asked again for a month, and nothing comes back.
        var again = Weeknd();
        await service.FetchAndCacheAsync(new[] { again });
        Assert.Equal(1, _searches);
        Assert.Null(again.ImagePath);
        Assert.False(System.IO.File.Exists(path));
    }

    /// <summary>Apple not answering (offline, an error) is no answer: the picture on disk stays,
    /// and Apple is asked again on the next sweep.</summary>
    [Fact]
    public async Task AppleNotAnswering_KeepsThePicture_AndIsAskedAgain()
    {
        _match = _ => (ArtistVideoOutcome.Failed, 0);
        var service = Service(Apple());
        var artist = Weeknd();
        var path = DeezerPictureOnDisk(service, artist);
        await service.FetchAndCacheAsync(new[] { artist });
        Assert.Equal(path, artist.ImagePath);
        Assert.Equal("deezer", Source(path));
        Assert.False(System.IO.File.Exists(ArtworkFile(artist, "apple")));
        Assert.Equal((1, 0, 0, 0), (_searches, _heads, _imageDownloads, _deezer));

        await service.FetchAndCacheAsync(new[] { Weeknd() });
        Assert.Equal(2, _searches);

        // Matched, but the page head is not answered: the same.
        _match = _ => (ArtistVideoOutcome.Found, 479756766);
        _headAnswered = false;
        var matched = Weeknd();
        await service.FetchAndCacheAsync(new[] { matched });
        Assert.Equal((3, 1, 0), (_searches, _heads, _imageDownloads));
        Assert.Equal(path, matched.ImagePath);
        Assert.Equal("deezer", Source(path));
        Assert.False(System.IO.File.Exists(ArtworkFile(artist, "apple")));
    }

    /// <summary>Lead 12-05: "3 artists named "The Weeknd" ... none stands out" was logged twice in a
    /// minute for one artist. An uncertain match is remembered in the shared fetcher for 30 days:
    /// no page visit or sweep searches again, until Find Picture Online; the video lookup's own
    /// "no artist" goes into it too (TheVideoLookupsNoArtist_SparesThePictureItsSearch).</summary>
    [Fact]
    public async Task AnUncertainMatch_IsRemembered_UntilFindPictureOnline()
    {
        _match = _ => (ArtistVideoOutcome.NoArtist, 0);
        var apple = Apple();
        var service = Service(apple);
        var artist = Weeknd();
        await service.FetchAndCacheAsync(new[] { artist });
        Assert.Equal(1, _searches);
        Assert.True(apple.IsUnmatched(artist.Id));

        // The page visit's header fetch: no search.
        Assert.Null(await service.FetchAppleHeaderAsync(Weeknd(), CancellationToken.None));
        Assert.Equal(1, _searches);

        // A new session, even with the picture's own record gone: still remembered.
        var next = Apple();
        System.IO.File.Delete(Path.Combine(_persistence.DataDirectory, "artwork", "artists", $"{artist.Id}.apple"));
        await Service(next).FetchAndCacheAsync(new[] { Weeknd() });
        Assert.Null(await Service(next).FetchAppleHeaderAsync(Weeknd(), CancellationToken.None));
        Assert.Equal(1, _searches);

        // Find Picture Online asks again.
        await Service(next).RefetchImageAsync(Weeknd());
        Assert.Equal(2, _searches);

        // And after 30 days.
        _clock = _clock.AddDays(31);
        Assert.False(next.IsUnmatched(artist.Id));
    }

    [Fact]
    public async Task TheVideoLookupsNoArtist_SparesThePictureItsSearch()
    {
        var apple = new ArtistVideoAutoFetcher(
            (_, _, _, _, _, _) => { _videoLookups++; return Task.FromResult(new ArtistVideoLookup(ArtistVideoOutcome.NoArtist)); },
            (_, _, _) => Task.FromResult(false),
            new AnimatedArtworkCache(_persistence, null, () => _clock), null, null, new PoliteGate(TimeSpan.Zero), new SemaphoreSlim(1, 1), () => _clock,
            idLookup: (name, _, _, _) => { _searches++; return Task.FromResult(_match(name)); });
        Assert.Null(await apple.FetchAsync(Weeknd().Id, "The Weeknd", long.MaxValue, CancellationToken.None));
        await Service(apple).FetchAndCacheAsync(new[] { Weeknd() });
        Assert.Null(await Service(apple).FetchAppleHeaderAsync(Weeknd(), CancellationToken.None));
        Assert.Equal((1, 0), (_videoLookups, _searches));
    }

    [Fact]
    public async Task AppleWithoutAPicture_LeavesThePlaceholder_AndDeletesTheDeezerPicture()
    {
        _headPicture = null;
        var service = Service(Apple());
        var artist = Weeknd();
        var path = DeezerPictureOnDisk(service, artist);
        string? reported = null;
        await service.FetchAndCacheAsync(new[] { artist }, (_, p) => reported = p);
        Assert.Null(artist.ImagePath);
        Assert.False(System.IO.File.Exists(path));
        Assert.Equal(string.Empty, reported);
        Assert.Equal((1, 1, 0, 0), (_searches, _heads, _imageDownloads, _deezer));

        // A new artist Apple has no picture of: the placeholder, nothing downloaded.
        var newcomer = new Artist { Id = Guid.NewGuid(), Name = "Nobody Pictured" };
        await service.FetchAndCacheAsync(new[] { newcomer });
        Assert.Null(newcomer.ImagePath);
        Assert.False(System.IO.File.Exists(service.GetCachedImagePath(newcomer.Id)));
        Assert.Equal((0, 0), (_imageDownloads, _deezer));
    }

    /// <summary>A picture Deezer supplied before, with Apple's "none" already on record (written
    /// by the artist page, or by a sweep that was stopped): never shown, and deleted by the next
    /// sweep, even one with no Apple Music at hand.</summary>
    [Fact]
    public async Task ALeftoverDeezerPicture_WithApplesNoneOnRecord_IsNotShown_AndTheSweepDeletesIt()
    {
        var service = Service(null);
        var artist = Weeknd();
        var path = DeezerPictureOnDisk(service, artist);
        System.IO.File.WriteAllText(ArtworkFile(artist, "apple"), "a3\n\n");
        var reported = new List<string>();
        await service.FetchAndCacheAsync(new[] { artist }, (_, p) => reported.Add(p));
        Assert.Equal(new[] { string.Empty }, reported);
        Assert.Null(artist.ImagePath);
        Assert.False(System.IO.File.Exists(path));
        Assert.False(System.IO.File.Exists(ArtworkFile(artist, "src")));

        // One with no Deezer source record is deleted by the sweep too.
        var other = new Artist { Id = Guid.NewGuid(), Name = "Other" };
        var otherPath = service.GetCachedImagePath(other.Id);
        System.IO.File.WriteAllBytes(otherPath, Jpeg("deezer"));
        System.IO.File.WriteAllText(ArtworkFile(other, "apple"), "a3\n\n");
        string? last = null;
        await service.FetchAndCacheAsync(new[] { other }, (_, p) => last = p);
        Assert.Equal(string.Empty, last);
        Assert.Null(other.ImagePath);
        Assert.False(System.IO.File.Exists(otherPath));
        Assert.Equal(0, _deezer);
    }

    [Fact]
    public async Task AnExistingDeezerPicture_MovesToApples_OnTheSweep()
    {
        // Today's library: a Deezer portrait with its source sidecar.
        var service = Service(Apple());
        var artist = Weeknd();
        var path = DeezerPictureOnDisk(service, artist);

        var shown = Weeknd();
        await service.FetchAndCacheAsync(new[] { shown });
        Assert.EndsWith("1800x1800bb.jpg", Source(path));
        Assert.Equal(path, shown.ImagePath);
        Assert.Equal(0, _deezer); // Apple's replaced it; Deezer was not asked
        Assert.True(service.IsAppleSourced(artist.Id));
        Assert.False(System.IO.File.Exists(ArtworkFile(artist, "src")));
    }

    /// <summary>A picked Deezer account (Search Artist Info) is the user's: Apple is never asked
    /// about it and never takes it away, and its photo still follows Deezer (asked again while the
    /// account has no saved photo).</summary>
    [Fact]
    public async Task APinnedDeezerAccount_IsNeverAskedOfApple_NorRemoved()
    {
        _match = _ => (ArtistVideoOutcome.NoArtist, 0);
        _headPicture = null;
        var service = Service(Apple());
        var artist = Weeknd();
        var path = DeezerPictureOnDisk(service, artist);
        System.IO.File.WriteAllText(ArtworkFile(artist, "deezer"), "7");

        await service.FetchAndCacheAsync(new[] { artist });
        Assert.Null(await service.FetchAppleHeaderAsync(Weeknd(), CancellationToken.None));
        Assert.Equal(path, artist.ImagePath);
        Assert.Equal("deezer", Source(path));
        Assert.Equal((0, 0, 0, 0), (_searches, _pages, _heads, _imageDownloads));
        Assert.Equal(0, _deezer); // its record is fresh

        // The account's photo was never saved: the sweep asks Deezer for it by the account's id.
        System.IO.File.Delete(path);
        System.IO.File.Delete(ArtworkFile(artist, "src"));
        var again = Weeknd();
        string? reported = null;
        await service.FetchAndCacheAsync(new[] { again }, (_, p) => reported = p);
        Assert.Equal(path, again.ImagePath);
        Assert.Equal(path, reported);
        Assert.Equal("deezer", Source(path));
        Assert.Equal(2, _deezer); // the account, then its photo
        Assert.Equal(0, _searches);
    }

    [Fact]
    public async Task APickedPicture_IsNeverReplaced_NorAskedAbout()
    {
        var service = Service(Apple());
        var custom = Weeknd();
        var mine = Enumerable.Repeat((byte)7, 9000).ToArray();
        await service.SetCustomImageAsync(custom, mine);
        await service.FetchAndCacheAsync(new[] { Weeknd() });
        Assert.Equal(mine, System.IO.File.ReadAllBytes(service.GetCachedImagePath(custom.Id)));
        Assert.Equal((0, 0, 0), (_searches, _heads, _imageDownloads));
        Assert.Null(await service.FetchAppleHeaderAsync(Weeknd(), CancellationToken.None));
        Assert.Equal(mine, System.IO.File.ReadAllBytes(service.GetCachedImagePath(custom.Id)));
        Assert.Equal((0, 0, 0, 0), (_searches, _pages, _heads, _imageDownloads));
    }

    /// <summary>Owner 12-06: with no other source, an artist's first Apple check is never held
    /// back (a new library gets every picture in one sweep); checks made again (a month-old
    /// picture or "none") are limited per sweep, so a large library is gone over a little at a
    /// time. A "none" written by the old rule ("a1") counts as never checked.</summary>
    [Fact]
    public async Task TheSweep_FirstChecksAreNotLimited_ChecksMadeAgainAre()
    {
        ArtistImageService.AppleChecksPerSweep = 3;
        var service = Service(Apple());
        var artists = Enumerable.Range(0, 5).Select(i => new Artist { Id = Guid.NewGuid(), Name = $"Artist {i}" }).ToList();
        await service.FetchAndCacheAsync(artists);
        Assert.Equal(5, artists.Count(a => service.IsAppleSourced(a.Id)));
        Assert.All(artists, a => Assert.EndsWith("/aaa/x_cropped.png/1800x1800bb.jpg", Source(a.ImagePath!)));
        Assert.Equal((5, 5, 5), (_searches, _heads, _imageDownloads));

        // A month later Apple has new pictures: three are looked at again per sweep.
        foreach (var a in artists)
            System.IO.File.SetLastWriteTimeUtc(ArtworkFile(a, "apple"), DateTime.UtcNow.AddDays(-31));
        _headPicture = Picture("bbb");
        await service.FetchAndCacheAsync(artists);
        Assert.Equal(8, _heads);
        Assert.Equal(3, artists.Count(a => Source(a.ImagePath!).Contains("/bbb/", StringComparison.Ordinal)));
        Assert.Equal(2, artists.Count(a => Source(a.ImagePath!).Contains("/aaa/", StringComparison.Ordinal)));

        // The next sweep looks at the other two.
        await service.FetchAndCacheAsync(artists);
        Assert.Equal(10, _heads);
        Assert.All(artists, a => Assert.Contains("/bbb/", Source(a.ImagePath!)));
        Assert.Equal(5, _searches); // matched once, remembered

        // Old "none" answers are first checks: four in one sweep.
        var old = Enumerable.Range(0, 4).Select(i => new Artist { Id = Guid.NewGuid(), Name = $"Old {i}" }).ToList();
        foreach (var a in old)
            System.IO.File.WriteAllText(ArtworkFile(a, "apple"), "a1\n\n");
        await service.FetchAndCacheAsync(old);
        Assert.Equal(4, old.Count(a => service.IsAppleSourced(a.Id)));
    }

    [Fact]
    public async Task FindPictureOnline_ReplacesACustomPicture_WithApples()
    {
        var service = Service(Apple());
        var artist = Weeknd();
        await service.SetCustomImageAsync(artist, Enumerable.Repeat((byte)7, 9000).ToArray());
        var path = await service.RefetchImageAsync(artist);
        Assert.EndsWith("1800x1800bb.jpg", Source(path!));
        Assert.True(service.IsAppleSourced(artist.Id));
        Assert.False(System.IO.File.Exists(ArtworkFile(artist, "custom")));
        Assert.Equal(0, _deezer);
    }

    /// <summary>Find Picture Online gives a custom picture (a file, an album cover) up only for a
    /// picture that was found: with none on Apple Music it stays, and null says nothing was found.
    /// An automatic picture Apple has none for (one Deezer supplied before) is taken away.</summary>
    [Theory]
    [InlineData(ArtistVideoOutcome.NoArtist)]
    [InlineData(ArtistVideoOutcome.Found)] // the artist, without a picture
    public async Task FindPictureOnline_AppleHasNone_KeepsACustomPicture_TakesAnAutomaticOneAway(ArtistVideoOutcome outcome)
    {
        _match = _ => (outcome, outcome == ArtistVideoOutcome.Found ? 479756766 : 0);
        _headPicture = null;
        var service = Service(Apple());
        var artist = Weeknd();
        var mine = Enumerable.Repeat((byte)7, 9000).ToArray();
        var path = await service.SetCustomImageAsync(artist, mine);

        Assert.Null(await service.RefetchImageAsync(artist));
        Assert.Equal(mine, System.IO.File.ReadAllBytes(path!));
        Assert.True(System.IO.File.Exists(ArtworkFile(artist, "custom")));
        Assert.Equal(path, artist.ImagePath);

        var automatic = new Artist { Id = Guid.NewGuid(), Name = "Automatic" };
        var deezerPath = DeezerPictureOnDisk(service, automatic);
        automatic.ImagePath = deezerPath;
        Assert.Null(await service.RefetchImageAsync(automatic));
        Assert.False(System.IO.File.Exists(deezerPath));
        Assert.Null(automatic.ImagePath);
        Assert.Equal(0, _deezer);
    }

    // ── The artist page's header ──

    [Fact]
    public async Task TheArtistPage_ReadsThePageOnce_ForThePictureAndTheWideImage()
    {
        var service = Service(Apple());
        var artist = Weeknd();
        var header = await service.FetchAppleHeaderAsync(artist, CancellationToken.None);
        Assert.NotNull(header);
        Assert.Equal(service.GetCachedImagePath(artist.Id), header!.NewPortraitPath);
        Assert.Equal(service.GetWideImagePath(artist.Id), header.WidePath);
        Assert.Equal(2.0, header.WideAspect);
        Assert.EndsWith("/wide.png/2048x1024bb.jpg", Source(header.WidePath!));
        Assert.Equal((1, 1, 0, 2), (_searches, _pages, _heads, _imageDownloads));

        // Next visit: from the record and the files, no request; the sweep reads no head for it.
        var again = await service.FetchAppleHeaderAsync(Weeknd(), CancellationToken.None);
        Assert.Null(again!.NewPortraitPath);
        Assert.Equal(header.WidePath, again.WidePath);
        Assert.Equal(header.WidePath, service.CachedAppleHeader(Weeknd())!.WidePath);
        await service.FetchAndCacheAsync(new[] { Weeknd() });
        Assert.Equal((1, 1, 0, 2), (_searches, _pages, _heads, _imageDownloads));
    }

    [Fact]
    public async Task TheWideImage_OnlyBesideApplesPicture()
    {
        var service = Service(Apple());
        var artist = Weeknd();
        await service.FetchAppleHeaderAsync(artist, CancellationToken.None);
        Assert.NotNull(service.CachedAppleHeader(Weeknd()));

        // Use Album Cover / Choose from File: the picked picture, and no wide Apple photo with it.
        await service.SetCustomImageAsync(artist, Enumerable.Repeat((byte)7, 9000).ToArray());
        Assert.Null(service.CachedAppleHeader(Weeknd()));
        Assert.Null((await service.FetchAppleHeaderAsync(Weeknd(), CancellationToken.None))?.WidePath);
        Assert.False(System.IO.File.Exists(service.GetWideImagePath(artist.Id)));
    }

    // Recorded 12-07, cut down to the keys that are read: his wideArtwork is his circleArtwork again.
    private const string JackHarlowPage = """{"storeAdamID":"1047679432","circleArtwork":{"dictionary":{"bgColor":"393939","height":3339,"url":"https://is1-ssl.mzstatic.com/image/thumb/AMCArtistImages221/v4/d5/c3/06/d5c30602-ffe1-48a5-054f-31d05b4a9fca/x_cropped.png/{w}x{h}{c}.{f}","width":3339}},"videoArtwork":null,"wideArtwork":{"dictionary":{"bgColor":"393939","height":3339,"url":"https://is1-ssl.mzstatic.com/image/thumb/AMCArtistImages221/v4/d5/c3/06/d5c30602-ffe1-48a5-054f-31d05b4a9fca/x_cropped.png/{w}x{h}{c}.{f}","width":3339}},"wideVideoArtwork":null}""";

    /// <summary>Owner 12-07 (Jack Harlow's page showed a strip of his hair): a "wide" image that is
    /// the artist's square picture again is not a wide header image.</summary>
    [Fact]
    public void AWideImage_ThatIsThePictureAgain_OrIsNotWide_IsNoWideHeader()
    {
        var jack = ArtistMotionPage.Parse(JackHarlowPage, 1047679432).Header!;
        Assert.NotNull(jack.Picture);
        Assert.Equal(jack.Picture!.Template, jack.Wide!.Template);
        Assert.Null(jack.WideHeader);

        Assert.Same(Wide, new AppleArtistPage(null, Picture("aaa"), Wide).WideHeader);
        Assert.Same(Wide, new AppleArtistPage(null, null, Wide).WideHeader);
        // Another square file, a size that is not known, and the picture's own file at a wide size.
        Assert.Null(new AppleArtistPage(null, Picture("aaa"), Picture("bbb")).WideHeader);
        Assert.Null(new AppleArtistPage(null, Picture("aaa"), Wide with { Width = 0, Height = 0 }).WideHeader);
        Assert.Null(new AppleArtistPage(null, Wide with { Color = null }, Wide).WideHeader);
        Assert.Null(new AppleArtistPage(null, Picture("aaa"), null).WideHeader);
    }

    [Fact]
    public async Task ASquareWideImage_IsNotSaved_AndOneSavedBefore_Goes()
    {
        _page = new AppleArtistPage(null, Picture("aaa"), Picture("aaa"));
        var service = Service(Apple());
        var artist = Weeknd();
        var header = await service.FetchAppleHeaderAsync(artist, CancellationToken.None);
        Assert.NotNull(header!.NewPortraitPath);
        Assert.Null(header.WidePath);
        Assert.False(System.IO.File.Exists(service.GetWideImagePath(artist.Id)));
        Assert.Equal(1, _imageDownloads);

        // The file an earlier build saved from that square: not shown, and removed on the next visit.
        Directory.CreateDirectory(Path.GetDirectoryName(service.GetWideImagePath(artist.Id))!);
        System.IO.File.WriteAllBytes(service.GetWideImagePath(artist.Id), Enumerable.Repeat((byte)7, 9000).ToArray());
        Assert.Null(service.CachedAppleHeader(Weeknd()));
        Assert.Null((await service.FetchAppleHeaderAsync(Weeknd(), CancellationToken.None))!.WidePath);
        Assert.False(System.IO.File.Exists(service.GetWideImagePath(artist.Id)));
        Assert.Equal(1, _imageDownloads);
    }

    /// <summary>The page header says when it took the automatic portrait away (Apple has no
    /// picture of the artist, or no artist of that name), so the page drops it too.</summary>
    [Fact]
    public async Task TheArtistPage_AppleHasNoPicture_ReportsThePortraitRemoved()
    {
        _page = new AppleArtistPage(null, null, Wide);
        var service = Service(Apple());
        var artist = Weeknd();
        var path = DeezerPictureOnDisk(service, artist);
        artist.ImagePath = path;
        var header = await service.FetchAppleHeaderAsync(artist, CancellationToken.None);
        Assert.True(header!.PortraitRemoved);
        Assert.Null(header.NewPortraitPath);
        Assert.Null(header.WidePath);
        Assert.Null(artist.ImagePath);
        Assert.False(System.IO.File.Exists(path));

        // Nothing left to take away on the next visit.
        Assert.False((await service.FetchAppleHeaderAsync(Weeknd(), CancellationToken.None))?.PortraitRemoved ?? false);

        // No artist of that name: the same.
        _match = _ => (ArtistVideoOutcome.NoArtist, 0);
        var stranger = new Artist { Id = Guid.NewGuid(), Name = "Stranger" };
        var strangerPath = DeezerPictureOnDisk(service, stranger);
        Assert.True((await service.FetchAppleHeaderAsync(stranger, CancellationToken.None))!.PortraitRemoved);
        Assert.False(System.IO.File.Exists(strangerPath));

        // Apple not answering takes nothing away.
        _match = _ => (ArtistVideoOutcome.Failed, 0);
        var offline = new Artist { Id = Guid.NewGuid(), Name = "Offline" };
        var offlinePath = DeezerPictureOnDisk(service, offline);
        Assert.Null(await service.FetchAppleHeaderAsync(offline, CancellationToken.None));
        Assert.True(System.IO.File.Exists(offlinePath));
        Assert.Equal(0, _deezer);
    }

    [AvaloniaTheory]
    [InlineData(ArtistVideoOutcome.Found)]    // the artist, without a picture
    [InlineData(ArtistVideoOutcome.NoArtist)] // no artist of that name
    public void TheArtistPage_DropsThePortrait_WhenTheHeaderSaysItWasRemoved(ArtistVideoOutcome outcome)
    {
        _match = _ => (outcome, outcome == ArtistVideoOutcome.Found ? 479756766 : 0);
        _page = new AppleArtistPage(null, null, Wide);
        var service = Service(Apple());
        var path = DeezerPictureOnDisk(service, Weeknd());
        var lib = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, _persistence, new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel("The Weeknd", lib, player, images: service) { ArtistVideoFetcherProvider = () => null };
        try
        {
            Assert.Equal(path, vm.ImagePath);
            var end = Environment.TickCount64 + 5000;
            while (!(vm.AppleHeaderTask.IsCompleted && vm.ImagePath == null) && Environment.TickCount64 < end)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.AppleHeaderTask.IsCompletedSuccessfully);
            Assert.Null(vm.ImagePath);
            Assert.False(vm.HasHeroWide);
            Assert.False(System.IO.File.Exists(path));
        }
        finally { vm.Dispose(); }
    }

    [Fact]
    public async Task ARemovedPicture_StaysRemoved()
    {
        var service = Service(Apple());
        var artist = Weeknd();
        service.RemoveImage(artist);
        Assert.Null(await service.FetchAppleHeaderAsync(artist, CancellationToken.None));
        await service.FetchAndCacheAsync(new[] { Weeknd() });
        Assert.False(System.IO.File.Exists(service.GetCachedImagePath(artist.Id)));
        Assert.Equal((0, 0, 0, 0), (_searches, _pages, _heads, _imageDownloads));
    }

    // ── The hero ──

    private (ArtistDetailView View, Window Win, ArtistDetailViewModel Vm) Mount(int width, ThemeVariant? theme = null, string artist = "The Weeknd")
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel(artist, lib, player) { ArtistVideoFetcherProvider = () => null };
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window { Width = width, Height = 900, Content = view, RequestedThemeVariant = theme ?? ThemeVariant.Dark };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        return (view, win, vm);
    }

    /// <summary>A real file for the hero's images; headless bitmaps have no real size, so they
    /// decode at a square (portrait) or 2:1 (wide) shape.</summary>
    private string HeroFile(string name)
    {
        var path = Path.Combine(_dir, name);
        System.IO.File.WriteAllBytes(path, Jpeg(name));
        ArtworkCache.ClearForTests();
        ArtworkCache.DecoderOverride = (p, w) => new Avalonia.Media.Imaging.WriteableBitmap(
            new PixelSize(w, p.Contains("wide", StringComparison.Ordinal) ? w / 2 : w), new Vector(96, 96),
            Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        return path;
    }

    private static void Settle(Window win)
    {
        for (var i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            win.UpdateLayout();
        }
    }

    private static void Layout(Window win, CachedImage image)
    {
        var end = Environment.TickCount64 + 3000;
        while (image.Source == null && Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            CachedImage.WaitForLoadsForTests(TimeSpan.FromMilliseconds(50));
        }
        Dispatcher.UIThread.RunJobs();
        win.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Owner 12-07: "make the artist profile center/middle". In the centre and the middle
    /// of the band; where the name runs under the centre, in the middle and right of the name.</summary>
    [AvaloniaTheory]
    [InlineData(560, "The Weeknd", false)]  // the window at its least width with the sidebar open
    [InlineData(780, "The Weeknd", false)]
    [InlineData(1280, "The Weeknd", true)]
    [InlineData(3400, "The Weeknd", true)]
    [InlineData(560, "Florence and the Machine", false)]
    [InlineData(1280, "Florence and the Machine", false)]
    [InlineData(3400, "Florence and the Machine", true)]
    // 12-13: a long name in a narrow window, the picture grown past 190 with the band: the name's
    // fixed 300 px column left no room right of it and the picture fell back to the centre, under it.
    [InlineData(780, "Florence and the Machine", false)]
    [InlineData(780, "Godspeed You! Black Emperor and the Silver Mt. Zion Memorial Orchestra", false)]
    [InlineData(1000, "Godspeed You! Black Emperor and the Silver Mt. Zion Memorial Orchestra", false)]
    public void Hero_ThePicture_IsARoundProfile_InTheCentreAndMiddle_ClearOfTheName(int width, string artist, bool centred)
    {
        var (view, win, vm) = Mount(width, artist: artist);
        try
        {
            vm.ImagePath = HeroFile("portrait.jpg");
            var portrait = view.FindControl<CachedImage>("HeroPortrait")!;
            Layout(win, portrait);
            var hero = view.FindControl<Grid>("Hero")!;
            Assert.True(portrait.IsVisible);
            Assert.Same(hero, portrait.Parent);
            var box = portrait.Bounds;
            // 12-12: it grows with the band (244 in this 900 px window's 513 px band).
            var size = ArtistDetailView.HeroPortraitSizeFor(hero.Bounds.Height);
            Assert.True(size > ArtistDetailView.HeroPortraitSize, $"size {size} in a band of {hero.Bounds.Height}");
            // Owner 12-06: a round profile like Apple Music's, not the square photo with soft sides.
            Assert.Equal(new Size(size, size), box.Size);
            Assert.Equal(Stretch.UniformToFill, portrait.Stretch);
            Assert.Equal(new Rect(0, 0, size, size), Assert.IsType<EllipseGeometry>(portrait.Clip).Rect);
            Assert.Null(portrait.OpacityMask);
            // Never over the genre line, the name or the fans line, nor past the band's edges.
            var text = view.FindControl<StackPanel>("HeroText")!;
            var name = view.FindControl<TextBlock>("HeroName")!;
            var nameBox = new Rect(name.TranslatePoint(default, hero)!.Value, new Size(name.DesiredSize.Width, name.Bounds.Height));
            Assert.True(nameBox.Width > 60, $"name {nameBox}");
            foreach (var line in text.Children.Where(c => c.IsVisible))
            {
                var lineBox = new Rect(line.TranslatePoint(default, hero)!.Value, new Size(line.DesiredSize.Width, line.Bounds.Height));
                Assert.False(box.Intersects(lineBox), $"portrait {box} over {line.Name ?? line.GetType().Name} {lineBox} at {width}px");
            }
            Assert.True(box.X >= 0 && box.Right <= hero.Bounds.Width - ArtistDetailView.HeroPortraitRightMargin + 0.5, $"portrait {box}");
            // In the middle, and in the centre unless the name runs under it.
            Assert.Equal((hero.Bounds.Height - size) / 2, box.Y, 0.5);
            // 12-12: in the taller band the name block sits under the picture, not beside it, so a
            // name that runs under the centre no longer pushes the picture aside. It moves right
            // only for the lines level with it (within HeroPortraitClear), as the page decides.
            double beside = 0;
            foreach (var line in text.Children.Where(c => c.IsVisible))
            {
                var at = line.TranslatePoint(default, hero)!.Value;
                if (at.Y < box.Bottom + ArtistDetailView.HeroPortraitClear && at.Y + line.Bounds.Height > box.Y - ArtistDetailView.HeroPortraitClear)
                    beside = Math.Max(beside, Math.Min(line.DesiredSize.Width, text.Bounds.Width));
            }
            Assert.Equal(ArtistDetailView.HeroPortraitPlace(hero.Bounds.Width, hero.Bounds.Height, beside), (box.X, box.Y));
            if (centred || beside == 0) Assert.Equal(hero.Bounds.Width / 2, box.Center.X, 0.5);
            else Assert.True(box.Center.X > hero.Bounds.Width / 2 && box.X >= nameBox.Right + ArtistDetailView.HeroPortraitGap - 0.5, $"portrait {box}, name {nameBox}");
            // Over the scrim and the fade into the page (they washed its lower half out), and it
            // goes with the stills while a video plays.
            var layers = hero.Children.ToList();
            Assert.True(layers.IndexOf(portrait) > layers.IndexOf(view.FindControl<Border>("HeroPageFade")!));
            Assert.False(portrait.IsHitTestVisible);
            var stills = view.FindControl<Panel>("HeroStills")!;
            stills.Transitions = null;
            stills.Opacity = 0;
            Assert.Equal(0, portrait.Opacity);
            stills.Opacity = 1;
            Assert.Equal(1, portrait.Opacity);
            Assert.False(view.FindControl<CachedImage>("HeroWide")!.IsVisible);
        }
        finally
        {
            win.Close();
            ArtworkCache.DecoderOverride = null;
            ArtworkCache.ClearForTests();
        }
    }

    /// <summary>Owner 12-12: "move the contents more down so users are able to experience the
    /// background video and artist profile picture better ... like apple music". The band was
    /// 400 high whatever the window; it now takes 57% of the page's height (never under 400;
    /// 62% at first, then "just a little bit up").</summary>
    [Theory]
    [InlineData(600, 400)]     // a small window: the old height
    [InlineData(700, 400)]
    [InlineData(900, 513)]
    [InlineData(1070, 610)]    // the owner's window (2560x1440 at 125%, maximized)
    [InlineData(1440, 821)]
    [InlineData(2160, 900)]    // capped
    [InlineData(0, 400)]
    [InlineData(double.NaN, 400)]
    public void HeroHeight_FollowsThePagesHeight(double viewport, double expected)
        => Assert.Equal(expected, ArtistDetailView.HeroHeightFor(viewport));

    [Theory]
    [InlineData(400, 190)]
    [InlineData(558, 265)]
    [InlineData(663, 300)]     // capped
    [InlineData(900, 300)]
    public void HeroPortrait_GrowsWithTheBand(double band, double expected)
        => Assert.Equal(expected, ArtistDetailView.HeroPortraitSizeFor(band));

    [AvaloniaFact]
    public void Hero_IsAsTallAsItsShareOfThePage_AndFollowsTheWindow_ThePageFadeStaysAtItsFoot()
    {
        var (view, win, vm) = Mount(1400);
        try
        {
            var hero = view.FindControl<Grid>("Hero")!;
            var scroller = view.FindControl<ScrollViewer>("PageScrollViewer")!;
            Settle(win);
            Assert.True(scroller.Bounds.Height > 800, $"page {scroller.Bounds}");
            Assert.Equal(ArtistDetailView.HeroHeightFor(scroller.Bounds.Height), hero.Bounds.Height);
            Assert.True(hero.Bounds.Height > 480, $"hero {hero.Bounds}");

            // The fade into the page keeps its old depth at the band's foot: the video above it is clear.
            var fade = view.FindControl<Border>("HeroPageFade")!;
            Assert.Equal(400, fade.Bounds.Height);
            Assert.Equal(hero.Bounds.Height, fade.Bounds.Bottom, 0.5);
            // The name and the buttons stay at the band's foot, over that fade.
            var text = view.FindControl<StackPanel>("HeroText")!;
            var textBottom = text.TranslatePoint(new Point(0, text.Bounds.Height), hero)!.Value.Y;
            Assert.Equal(hero.Bounds.Height - 22, textBottom, 0.5);

            // A shorter window: a shorter band, never under 400.
            win.Height = 700;
            Settle(win);
            Assert.Equal(ArtistDetailView.HeroHeightFor(scroller.Bounds.Height), hero.Bounds.Height);
            win.Height = 500;
            Settle(win);
            Assert.Equal(ArtistDetailView.HeroMinHeight, hero.Bounds.Height);
            Assert.Equal(400, fade.Bounds.Height);
        }
        finally
        {
            win.Close();
            ArtworkCache.DecoderOverride = null;
            ArtworkCache.ClearForTests();
        }
    }

    [Theory]
    [InlineData(3400, 300, 1605, 105)] // centre and middle
    [InlineData(1280, 380, 545, 105)]
    [InlineData(1280, 0, 545, 105)]    // nothing beside it
    [InlineData(1000, 400, 464, 105)]  // right of the name: 32 + 400 + 32
    [InlineData(690, 358, 422, 105)]   // the name's column at its widest (690 - 332): room still
    [InlineData(560, 228, 292, 105)]
    [InlineData(250, 0, 30, 105)]      // a band narrower than the window can be: the centre
    public void HeroPortraitPlace_CentreAndMiddle_OrRightOfTheName(double width, double text, double left, double top)
        => Assert.Equal((left, top), ArtistDetailView.HeroPortraitPlace(width, 400, text));

    [AvaloniaTheory]
    [InlineData(780)]
    [InlineData(1280)]
    [InlineData(2560)]
    [InlineData(3400)]
    public void Hero_TheWideImage_FillsTheBand_AtItsShape_CroppedFromAQuarterDown(int width)
    {
        var (view, win, vm) = Mount(width);
        try
        {
            vm.ImagePath = HeroFile("portrait.jpg");
            vm.HeroWideAspect = 2;
            vm.HeroWidePath = HeroFile("wide.jpg");
            var wide = view.FindControl<CachedImage>("HeroWide")!;
            Layout(win, wide);
            var hero = view.FindControl<Grid>("Hero")!;
            Assert.True(wide.IsVisible);
            Assert.False(view.FindControl<CachedImage>("HeroPortrait")!.IsVisible);
            var band = hero.Bounds.Height;
            var expected = Math.Max(band, hero.Bounds.Width / 2);
            Assert.Equal(expected, wide.Height, 0.5);
            Assert.Equal(-(expected - band) * ArtistDetailView.HeroWideCropFromTop, wide.Margin.Top, 0.5);
            Assert.Equal(hero.Bounds.Width, wide.Bounds.Width, 0.5);
        }
        finally
        {
            win.Close();
            ArtworkCache.DecoderOverride = null;
            ArtworkCache.ClearForTests();
        }
    }

    [Fact]
    public void Hero_SideScrim_IsBlackOnADarkPage_ThePageColourOnALightOne()
    {
        var dark = (LinearGradientBrush)ArtistDetailView.HeroSideScrimBrush(new SolidColorBrush(Color.Parse("#252525")))!;
        Assert.Equal(Color.FromArgb(0xA6, 0, 0, 0), dark.GradientStops[0].Color);
        var light = (LinearGradientBrush)ArtistDetailView.HeroSideScrimBrush(new SolidColorBrush(Color.Parse("#F5F5F5")))!;
        Assert.Equal(Color.FromArgb(0xE0, 0xF5, 0xF5, 0xF5), light.GradientStops[0].Color);
        var beige = (LinearGradientBrush)ArtistDetailView.HeroSideScrimBrush(new SolidColorBrush(Color.Parse("#E9DFC9")))!;
        Assert.Equal(Color.Parse("#E9DFC9").R, beige.GradientStops[0].Color.R);
    }
}
