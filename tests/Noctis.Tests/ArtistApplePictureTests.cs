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
/// middle"): Apple Music's picture of the artist (the page header's circleArtwork) is the first
/// choice, Deezer's the fall-back; a picked picture is never replaced; the library's sweep moves
/// existing pictures over a few at a time; the artist page reads the page once for the picture,
/// the wide header image (wideArtwork), the logo and the video. Pages recorded 12-05, trimmed.
/// </summary>
public class ArtistApplePictureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "applepic-" + Guid.NewGuid().ToString("N"));
    private readonly TestPersistenceService _persistence = new();
    private DateTime _clock = DateTime.UtcNow;
    private int _searches, _heads, _pages, _imageDownloads, _deezer, _videoLookups;
    private Func<string, (ArtistVideoOutcome, long)> _match = _ => (ArtistVideoOutcome.Found, 479756766);
    private AppleArtistImage? _headPicture = Picture("aaa");
    private AppleArtistPage? _page = new(null, Picture("aaa"), Wide);

    private static AppleArtistImage Picture(string tag) => new(
        $"https://is1-ssl.mzstatic.com/image/thumb/AMCArtistImages211/v4/{tag}/x_cropped.png/{{w}}x{{h}}{{c}}.{{f}}", "efebf2", 3237, 3237);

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
    private static byte[] Jpeg(string from)
    {
        var tail = System.Text.Encoding.UTF8.GetBytes(from);
        var bytes = new byte[6000 + tail.Length];
        bytes[0] = 0xFF; bytes[1] = 0xD8; bytes[2] = 0xFF; bytes[3] = 0xE0;
        tail.CopyTo(bytes, 6000);
        return bytes;
    }

    private ArtistVideoAutoFetcher Apple() => new(
        (_, _, _, _, _, _) => { _videoLookups++; return Task.FromResult(new ArtistVideoLookup(ArtistVideoOutcome.NoVideo, 479756766)); },
        (_, _, _) => Task.FromResult(false),
        new AnimatedArtworkCache(_persistence, Path.Combine(_dir, ArtistVideoAutoFetcher.BlockListFile), () => _clock),
        null, Path.Combine(_dir, ArtistVideoAutoFetcher.IndexFile), new PoliteGate(TimeSpan.Zero), new SemaphoreSlim(1, 1), () => _clock,
        pageLookup: (_, _, _) => { _pages++; return Task.FromResult((true, _page)); },
        pageIndexPath: Path.Combine(_dir, ArtistVideoAutoFetcher.PageIndexFile),
        idLookup: (name, _, _, _) => { _searches++; return Task.FromResult(_match(name)); },
        pictureLookup: (_, _, _) => { _heads++; return Task.FromResult((true, _headPicture)); },
        imageDownload: async (url, part, ct) => { _imageDownloads++; await System.IO.File.WriteAllBytesAsync(part, Jpeg(url), ct); return true; },
        noMatchPath: Path.Combine(_dir, ArtistVideoAutoFetcher.NoMatchFile));

    private sealed class DeezerHttp(Action count) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            count();
            var url = request.RequestUri!.ToString();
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

    private static string Source(string path) => System.Text.Encoding.UTF8.GetString(System.IO.File.ReadAllBytes(path)[6000..]);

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
        const string cover = """{"storeAdamID":"42","circleArtwork":{"dictionary":{"url":"https://is1-ssl.mzstatic.com/image/thumb/Music221/v4/a/b.jpg/{w}x{h}{c}.{f}","width":3000,"height":3000}}}""";
        Assert.Null(ArtistMotionPage.Parse(cover, 42).Picture);
        const string head = """<meta name="apple:content_id" content="42"><meta property="og:image" content="https://is1-ssl.mzstatic.com/image/thumb/Music221/v4/a/b.jpg/1200x630cw.png">""";
        Assert.Null(ArtistMotionPage.ParseHeadPicture(head, 42));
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

    [Theory]
    [InlineData(ArtistVideoOutcome.NoArtist)] // no artist of exactly that name, or namesakes nothing tells apart
    [InlineData(ArtistVideoOutcome.Failed)]   // Apple did not answer
    public async Task NoCertainMatch_KeepsDeezer(ArtistVideoOutcome outcome)
    {
        _match = _ => (outcome, 0);
        var service = Service(Apple());
        var artist = Weeknd();
        await service.FetchAndCacheAsync(new[] { artist });
        Assert.Equal("deezer", Source(artist.ImagePath!));
        Assert.False(service.IsAppleSourced(artist.Id));
        Assert.Equal((1, 0, 0), (_searches, _heads, _imageDownloads));

        // A "no such artist" is not asked again for a month; Apple not answering is asked next time.
        await service.FetchAndCacheAsync(new[] { Weeknd() });
        Assert.Equal(outcome == ArtistVideoOutcome.NoArtist ? 1 : 2, _searches);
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
    public async Task AppleWithoutAPicture_KeepsDeezer()
    {
        _headPicture = null;
        var service = Service(Apple());
        var artist = Weeknd();
        await service.FetchAndCacheAsync(new[] { artist });
        Assert.Equal("deezer", Source(artist.ImagePath!));
        Assert.Equal((1, 1, 0), (_searches, _heads, _imageDownloads));
    }

    [Fact]
    public async Task AnExistingDeezerPicture_MovesToApples_OnTheSweep()
    {
        // Today's library: a Deezer portrait with its source sidecar (checked an hour ago).
        var noApple = Service(null);
        var artist = Weeknd();
        await noApple.FetchAndCacheAsync(new[] { artist });
        Assert.Equal("deezer", Source(artist.ImagePath!));
        var deezerRequests = _deezer;

        var service = Service(Apple());
        await service.FetchAndCacheAsync(new[] { Weeknd() });
        Assert.EndsWith("1800x1800bb.jpg", Source(service.GetCachedImagePath(artist.Id)));
        Assert.Equal(deezerRequests, _deezer); // Apple's replaced it; Deezer was not asked
        Assert.True(service.IsAppleSourced(artist.Id));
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

    [Fact]
    public async Task TheSweep_ChecksAFewArtistsWithApple_TheRestStayOnDeezer()
    {
        ArtistImageService.AppleChecksPerSweep = 3;
        var service = Service(Apple());
        var artists = Enumerable.Range(0, 5).Select(i => new Artist { Id = Guid.NewGuid(), Name = $"Artist {i}" }).ToList();
        await service.FetchAndCacheAsync(artists);
        Assert.Equal(3, artists.Count(a => service.IsAppleSourced(a.Id)));
        Assert.Equal(2, artists.Count(a => Source(a.ImagePath!) == "deezer"));
        Assert.Equal((3, 3, 3), (_searches, _heads, _imageDownloads));

        // The next sweep moves the other two.
        await service.FetchAndCacheAsync(artists);
        Assert.Equal(5, artists.Count(a => service.IsAppleSourced(a.Id)));
    }

    [Fact]
    public async Task FindPictureOnline_AsksAppleFirst()
    {
        var service = Service(Apple());
        var artist = Weeknd();
        await service.SetCustomImageAsync(artist, Enumerable.Repeat((byte)7, 9000).ToArray());
        var path = await service.RefetchImageAsync(artist);
        Assert.EndsWith("1800x1800bb.jpg", Source(path!));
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

    private (ArtistDetailView View, Window Win, ArtistDetailViewModel Vm) Mount(int width, ThemeVariant? theme = null)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel("The Weeknd", lib, player) { ArtistVideoFetcherProvider = () => null };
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

    [AvaloniaTheory]
    [InlineData(780)]
    [InlineData(1280)]
    [InlineData(3400)]
    public void Hero_ThePicture_StandsInTheMiddle_WholeInHeight(int width)
    {
        var (view, win, vm) = Mount(width);
        try
        {
            vm.ImagePath = HeroFile("portrait.jpg");
            var portrait = view.FindControl<CachedImage>("HeroPortrait")!;
            Layout(win, portrait);
            var hero = view.FindControl<Grid>("Hero")!;
            Assert.True(portrait.IsVisible);
            Assert.Equal(HorizontalAlignment.Center, portrait.HorizontalAlignment);
            Assert.Equal((400.0, 400.0), (portrait.Bounds.Width, portrait.Bounds.Height));
            Assert.Equal(Stretch.Uniform, portrait.Stretch);
            Assert.Equal(hero.Bounds.Width / 2, portrait.Bounds.X + 200, 0.5);
            Assert.False(view.FindControl<CachedImage>("HeroWide")!.IsVisible);
        }
        finally
        {
            win.Close();
            ArtworkCache.DecoderOverride = null;
            ArtworkCache.ClearForTests();
        }
    }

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
            var expected = Math.Max(400, hero.Bounds.Width / 2);
            Assert.Equal(expected, wide.Height, 0.5);
            Assert.Equal(-(expected - 400) * ArtistDetailView.HeroWideCropFromTop, wide.Margin.Top, 0.5);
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
