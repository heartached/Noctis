using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;
using static Noctis.Services.ITunesArtworkService;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-03 (Duckyvictus, "Artist apple music video"): a Video | Picture pill on the artist
/// page's hero, remembered per artist, that really lets the video go; and the artist's own
/// lettering of the name (Apple Music's <c>artistLogo</c>, a transparent PNG on the same page the
/// video comes from) in place of the name while the video plays. No network: the lookups and
/// downloads are faked; the page parse runs on a response recorded 12-05.
/// </summary>
public class ArtistHeroSwitchAndLogoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "artisthero-" + Guid.NewGuid().ToString("N"));
    private readonly PersistenceService _persistence;
    private DateTime _clock = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);
    private int _lookups, _downloads, _logoLookups, _logoDownloads;
    private Func<ArtistVideoLookup> _answer = () => Found(CreamLogo);
    private Func<(bool, ArtistLogoRef?)> _logoAnswer = () => (true, CreamLogo);

    private const long AppleId = 879496517;
    private const string LogoUrl = "https://is1-ssl.mzstatic.com/image/thumb/Features/v4/logo.png/1200x182bb.png";
    /// <summary>Jhené Aiko's colours: cream lettering (fffbd5).</summary>
    private static readonly ArtistLogoRef CreamLogo = new(LogoUrl, "fffbd5");
    private static readonly Avalonia.Media.Color DarkPage = Avalonia.Media.Color.Parse("#252525");
    private static readonly Avalonia.Media.Color LightPage = Avalonia.Media.Color.Parse("#F5F5F5");
    private static readonly Guid Chase = LibraryService.ComputeArtistId("Chase Atlantic");

    private readonly ITestOutputHelper _out;

    public ArtistHeroSwitchAndLogoTests(ITestOutputHelper output)
    {
        _out = output;
        _persistence = new PersistenceService(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static ArtistVideoLookup Found(ArtistLogoRef? logo) => new(ArtistVideoOutcome.Found, AppleId,
        new AnimatedArtworkVariant("1080p", "https://mvod.itunes.apple.com/w.m3u8", 1920, 1080, "avc1.640028", 4_223_697, true),
        Page: new AppleArtistPage(logo, null, null));

    /// <summary>A fetcher on the data folder's files, as the app wires it (a second one is the next session).</summary>
    private ArtistVideoAutoFetcher Fetcher()
        => new(
            (_, _, _, _, _, _) => { _lookups++; return Task.FromResult(_answer()); },
            async (_, part, ct) => { _downloads++; await File.WriteAllBytesAsync(part, new byte[100], ct); return true; },
            new AnimatedArtworkCache(_persistence, Path.Combine(_dir, ArtistVideoAutoFetcher.BlockListFile), () => _clock),
            Path.Combine(_dir, ArtistVideoAutoFetcher.MissLedgerFile),
            Path.Combine(_dir, ArtistVideoAutoFetcher.IndexFile),
            new PoliteGate(TimeSpan.Zero),
            new SemaphoreSlim(1, 1),
            () => _clock,
            pictureListPath: Path.Combine(_dir, ArtistVideoAutoFetcher.PictureListFile),
            pageLookup: (_, _, _) => { _logoLookups++; return Task.FromResult(PageAnswer()); },
            logoDownload: async (_, part, ct) => { _logoDownloads++; await File.WriteAllBytesAsync(part, TinyPng, ct); return true; },
            pageIndexPath: Path.Combine(_dir, ArtistVideoAutoFetcher.PageIndexFile));

    private (bool, AppleArtistPage?) PageAnswer()
    {
        var (answered, logo) = _logoAnswer();
        return (answered, answered ? new AppleArtistPage(logo, null, null) : null);
    }

    private static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8/5+hHgAHggJ/PchI7wAAAABJRU5ErkJggg==");

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AppleMusic", "ArtistVideo", name));

    // ── The page's artistLogo ──

    [Fact]
    public void JheneAiko_HasALogo_ThePngAtItsOwnAspect()
    {
        // Recorded 12-05 (trimmed): "artistLogo":{"dictionary":{"bgColor":"fffbd5","height":430,
        // "url":"…/{w}x{h}{c}.{f}","width":2836,…}}, and no wide video in the US storefront.
        var page = ArtistMotionPage.Parse(Fixture("artist-198431322-jhene-aiko.html"), 198431322);
        Assert.True(page.IsArtistPage);
        Assert.False(page.HasVideo);
        Assert.Equal(
            "https://is1-ssl.mzstatic.com/image/thumb/Features/v4/8d/74/bf/8d74bfdc-6f6d-e215-13be-5f6d4a6b57f3/05d6578d-2d61-4dda-a7c2-87bbeedcb07a.png/1200x182bb.png",
            page.LogoUrl);
        Assert.Equal("fffbd5", page.Logo!.Color);
        // Another artist's page is not read at all.
        Assert.Null(ArtistMotionPage.Parse(Fixture("artist-198431322-jhene-aiko.html"), 42).LogoUrl);
    }

    [Fact]
    public void NoLogo_NullLogo_OrAnotherHost_GiveNone_ADarkLogoIsKeptWithItsColour()
    {
        // The pages recorded 11-26 carry no artistLogo; Billie Eilish's (12-05) has "artistLogo":null.
        Assert.Null(ArtistMotionPage.Parse(Fixture("artist-879496517-chase-atlantic.html"), 879496517).LogoUrl);
        Assert.NotNull(ArtistMotionPage.Parse(Fixture("artist-879496517-chase-atlantic.html"), 879496517).WideVideoUrl);
        Assert.Null(ArtistMotionPage.Parse("""{"storeAdamID":"42"},"artistLogo":null,"circleArtwork":{}""", 42).LogoUrl);

        static string Logo(string color, string url, int w = 2000, int h = 400) =>
            "{\"storeAdamID\":\"42\",\"artistLogo\":{\"dictionary\":{\"bgColor\":\"" + color + "\",\"height\":" + h
            + ",\"url\":\"" + url + "\",\"width\":" + w + "}}}";
        const string apple = "https://is1-ssl.mzstatic.com/image/thumb/Features/x.png/{w}x{h}{c}.{f}";
        Assert.Equal("https://is1-ssl.mzstatic.com/image/thumb/Features/x.png/1200x240bb.png",
            ArtistMotionPage.Parse(Logo("ffffff", apple), 42).LogoUrl);
        // Dark lettering is kept with its colour: whether it reads is decided where it shows.
        Assert.Equal(new ArtistLogoRef("https://is1-ssl.mzstatic.com/image/thumb/Features/x.png/1200x240bb.png", "101010"),
            ArtistMotionPage.Parse(Logo("101010", apple), 42).Logo);
        Assert.Null(ArtistMotionPage.Parse(Logo("nocolour", apple), 42).Logo!.Color);
        Assert.Null(ArtistMotionPage.Parse(Logo("ffffff", "https://evil.example/{w}x{h}{c}.{f}"), 42).LogoUrl);
        Assert.Null(ArtistMotionPage.Parse(Logo("ffffff", apple, w: 0), 42).LogoUrl);
    }

    // ── The fetcher ──

    [Fact]
    public async Task TheLogoOnTheVideosPage_IsDownloadedOnce_WithNoExtraPageRead()
    {
        var fetcher = Fetcher();
        Assert.NotNull(await fetcher.FetchAsync(Chase, "Chase Atlantic", long.MaxValue, CancellationToken.None));
        var logo = await fetcher.FetchLogoAsync(Chase, CancellationToken.None);
        Assert.Equal(new CachedArtistLogo(fetcher.Cache.ArtistLogoPathFor(AppleId), "fffbd5"), logo);
        Assert.True(File.Exists(logo!.Path));
        Assert.Equal(logo, Fetcher().CachedLogo(Chase)); // next session: from the cache
        Assert.Equal(logo, await Fetcher().FetchLogoAsync(Chase, CancellationToken.None));
        Assert.Equal((1, 0, 1), (_lookups, _logoLookups, _logoDownloads));

        // Settings › Clear takes the logo with the videos; its address is known, so no page read.
        fetcher.Cache.Clear();
        Assert.Null(fetcher.CachedLogo(Chase));
        Assert.NotNull(await Fetcher().FetchLogoAsync(Chase, CancellationToken.None));
        Assert.Equal((0, 2), (_logoLookups, _logoDownloads));
    }

    [Fact]
    public async Task AVideoCachedBeforeLogos_ReadsThePageOnce_AndNoneIsRemembered()
    {
        _answer = () => Found(null);
        var fetcher = Fetcher();
        await fetcher.FetchAsync(Chase, "Chase Atlantic", long.MaxValue, CancellationToken.None);
        // A video saved by an older build: no logo entry at all.
        File.Delete(Path.Combine(_dir, ArtistVideoAutoFetcher.PageIndexFile));
        fetcher = Fetcher();

        // Offline: nothing remembered, asked again next time.
        _logoAnswer = () => (false, null);
        Assert.Null(await fetcher.FetchLogoAsync(Chase, CancellationToken.None));
        Assert.Equal(1, _logoLookups);

        // The page has no logo: remembered on disk, never asked again.
        _logoAnswer = () => (true, null);
        Assert.Null(await fetcher.FetchLogoAsync(Chase, CancellationToken.None));
        Assert.Null(await Fetcher().FetchLogoAsync(Chase, CancellationToken.None));
        Assert.Equal((2, 0), (_logoLookups, _logoDownloads));
    }

    /// <summary>The logo index of the first 12-05 build held the address alone (no colour). That
    /// shape is skipped, not a crash: the page is read once for the colour, the file is kept.</summary>
    [Fact]
    public async Task AnIndexOfTheOldShape_IsReadAgainOnce_WithoutACrash()
    {
        var fetcher = Fetcher();
        await fetcher.FetchAsync(Chase, "Chase Atlantic", long.MaxValue, CancellationToken.None);
        var path = (await fetcher.FetchLogoAsync(Chase, CancellationToken.None))!.Path;
        File.WriteAllText(Path.Combine(_dir, ArtistVideoAutoFetcher.PageIndexFile), $"{{\"{AppleId}\":\"{LogoUrl}\",\"x\":3}}");

        fetcher = Fetcher();
        Assert.Null(fetcher.CachedLogo(Chase));
        Assert.Equal(new CachedArtistLogo(path, "fffbd5"), await fetcher.FetchLogoAsync(Chase, CancellationToken.None));
        Assert.Equal(new CachedArtistLogo(path, "fffbd5"), Fetcher().CachedLogo(Chase));
        Assert.Equal((1, 1), (_logoLookups, _logoDownloads)); // one page read, no second download

        File.WriteAllText(Path.Combine(_dir, ArtistVideoAutoFetcher.PageIndexFile), "not json");
        Assert.Null(Fetcher().CachedLogo(Chase));
    }

    [Fact]
    public async Task ShowsPicture_IsKeptOnDisk_AndRemoveForgetsItWithTheLogo()
    {
        var fetcher = Fetcher();
        await fetcher.FetchAsync(Chase, "Chase Atlantic", long.MaxValue, CancellationToken.None);
        var logo = (await fetcher.FetchLogoAsync(Chase, CancellationToken.None))!.Path;
        Assert.False(fetcher.ShowsPicture(Chase));

        fetcher.SetShowsPicture(Chase, true);
        Assert.True(Fetcher().ShowsPicture(Chase));
        Assert.False(Fetcher().ShowsPicture(Guid.NewGuid()));

        await fetcher.RemoveAsync(Chase);
        Assert.False(Fetcher().ShowsPicture(Chase));
        Assert.False(File.Exists(logo));
        Assert.Null(await Fetcher().FetchLogoAsync(Chase, CancellationToken.None));
    }

    // ── The artist page ──

    private async Task<ArtistDetailViewModel> OpenAsync(ArtistVideoAutoFetcher? fetcher = null, Avalonia.Media.Color? surface = null)
    {
        await _persistence.SaveSettingsAsync(new AppSettings { EnableAnimatedCovers = true, ArtistVideos = true });
        var lib = new FakeLibraryService();
        var settings = new SettingsViewModel(_persistence, lib, new FakeHistoryLog());
        await settings.LoadAsync();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, _persistence, new FakeAnimatedCoverService());
        var page = new ArtistDetailViewModel("Chase Atlantic", lib, player, settings: settings);
        var f = fetcher ?? Fetcher();
        page.ArtistVideoFetcherProvider = () => f;
        page.HeroSurfaceColor = surface ?? DarkPage; // what the view sets from the theme
        Dispatcher.UIThread.RunJobs();
        page.StartArtistVideo();
        await page.ArtistVideoTask;
        await page.ArtistLogoTask;
        Dispatcher.UIThread.RunJobs();
        return page;
    }

    [AvaloniaFact]
    public async Task Picture_LetsTheVideoGo_IsRemembered_AndVideoBringsItBack()
    {
        var page = await OpenAsync();
        Assert.True(page.HasArtistVideo);
        Assert.True(page.CanSwitchArtistVideo);
        Assert.True(page.ShowsArtistVideo);
        Assert.False(page.ShowsArtistPicture);
        Assert.True(page.HasArtistLogo);

        // Picture: the hero lets go of the file (the VideoBackdrop's Source goes null: its player
        // and decoder are torn down, as on leaving the page); the pill and the logo stay.
        page.ShowsArtistPicture = true;
        await page.ArtistLogoTask;
        Assert.Null(page.ArtistVideoPath);
        Assert.False(page.HasArtistVideo);
        Assert.True(page.HasArtistLogo);
        Assert.True(page.CanSwitchArtistVideo);
        Assert.True(page.ShowsArtistPicture);
        Assert.False(page.ShowsArtistVideo);

        // Leaving and coming back, and a new session: still the picture, nothing fetched or played.
        page.IsActive = false;
        page.IsActive = true;
        await page.ArtistVideoTask;
        Assert.Null(page.ArtistVideoPath);
        Assert.True(page.CanSwitchArtistVideo);
        var next = await OpenAsync();
        Assert.True(next.ShowsArtistPicture);
        Assert.Null(next.ArtistVideoPath);
        Assert.True(next.CanSwitchArtistVideo);
        Assert.True(next.HasArtistLogo);
        Assert.Equal(1, _lookups);

        // Video: from the cache, no new lookup; the pill never left.
        next.ShowsArtistVideo = true;
        Assert.True(next.CanSwitchArtistVideo);
        await next.ArtistVideoTask;
        await next.ArtistLogoTask;
        Assert.True(next.HasArtistVideo);
        Assert.True(next.HasArtistLogo);
        Assert.False(next.ShowsArtistPicture);
        Assert.Equal(1, _lookups);
        Assert.False(Fetcher().ShowsPicture(Chase));
    }

    [AvaloniaFact]
    public async Task NoVideo_NoPill_NoLogoWhenThePageHasNone()
    {
        _answer = () => new ArtistVideoLookup(ArtistVideoOutcome.NoVideo, AppleId);
        var page = await OpenAsync();
        Assert.False(page.CanSwitchArtistVideo);
        Assert.False(page.HasArtistLogo);
        Assert.Equal(0, _logoLookups);
    }

    /// <summary>Lead 12-05: Jhené Aiko has a logo and no video. The lookup that found no video
    /// read the page and kept its logo: the still header shows it, and neither this visit nor the
    /// next reads a page for it (one image download, once).</summary>
    [AvaloniaFact]
    public async Task NoVideo_ButALogo_ShowsItOnTheStillHeader_WithNoFurtherPageReads()
    {
        _answer = () => new ArtistVideoLookup(ArtistVideoOutcome.NoVideo, AppleId, Page: new AppleArtistPage(CreamLogo, null, null));
        var page = await OpenAsync();
        Assert.False(page.HasArtistVideo);
        Assert.False(page.CanSwitchArtistVideo);
        Assert.True(page.HasArtistLogo);
        Assert.Equal((1, 0, 1), (_lookups, _logoLookups, _logoDownloads));

        // Next visit (the miss is remembered, so no lookup either) and a new session.
        page.IsActive = false;
        page.IsActive = true;
        await page.ArtistVideoTask;
        await page.ArtistLogoTask;
        Assert.True(page.HasArtistLogo);
        var next = await OpenAsync();
        Assert.True(next.HasArtistLogo);
        Assert.Equal((1, 0, 1), (_lookups, _logoLookups, _logoDownloads));
    }

    /// <summary>Discord 12-15 (Settings › Artwork › Artist Logos): the lettering no longer
    /// goes with the video. Videos off keeps Apple Music's lettering on the still header (it came
    /// only with the video before); the Artist Logos source Off takes it away, Apple Music brings
    /// it back, all without another page read.</summary>
    [AvaloniaFact]
    public async Task VideosOff_KeepTheLettering_ArtistLogosOff_TakesIt()
    {
        var page = await OpenAsync();
        Assert.True(page.HasArtistLogo);
        var settings = (SettingsViewModel)typeof(ArtistDetailViewModel)
            .GetField("_settings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(page)!;
        settings.ArtistVideos = false;
        Dispatcher.UIThread.RunJobs();
        await page.ArtistLogoTask;
        Assert.False(page.HasArtistVideo);
        Assert.True(page.HasArtistLogo);

        settings.ArtistLogoSource = Noctis.Models.ArtistArtSources.None;
        Dispatcher.UIThread.RunJobs();
        await page.ArtistLogoTask;
        Assert.False(page.HasArtistLogo);
        settings.ArtistLogoSource = Noctis.Models.ArtistArtSources.Apple;
        Dispatcher.UIThread.RunJobs();
        await page.ArtistLogoTask;
        Assert.True(page.HasArtistLogo);
        Assert.Equal((0, 1), (_logoLookups, _logoDownloads));
    }

    // ── Does the logo read on the surface under the name ──

    [Theory]
    [InlineData("101010", "#252525", false)] // dark logo, dark page: the name
    [InlineData("101010", "#F5F5F5", true)]  // dark logo, light page: the logo
    [InlineData("fffbd5", "#F5F5F5", false)] // light logo, light page: the name
    [InlineData("fffbd5", "#252525", true)]  // light logo, dark page: the logo
    [InlineData("fffbd5", "#E9DFC9", false)] // Jhené Aiko's cream on a custom beige page
    [InlineData("fffbd5", "#592B3A", true)]  // on a custom wine page
    [InlineData(null, "#252525", false)]     // no colour on record
    public void LogoReadsOn_ThreeToOne(string? logo, string page, bool reads)
        => Assert.Equal(reads, ArtistDetailViewModel.LogoReadsOn(logo, Avalonia.Media.Color.Parse(page)));

    [AvaloniaFact]
    public async Task ThePageColour_DecidesLogoOrName_AndATheme_SwitchFlipsIt()
    {
        var page = await OpenAsync();
        var changes = new List<string?>();
        page.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        Assert.True(page.HasArtistLogo);       // cream on dark: as it is
        Assert.Null(page.ArtistLogoTint);
        // Owner 12-07: a light theme keeps the lettering (it showed the plain name), in a dark ink.
        page.HeroSurfaceColor = LightPage;
        Assert.True(page.HasArtistLogo);
        Assert.Equal(ArtistDetailViewModel.LogoInkOnLight, page.ArtistLogoTint);
        Assert.Contains(nameof(ArtistDetailViewModel.HasArtistLogo), changes);
        Assert.Contains(nameof(ArtistDetailViewModel.ArtistLogoTint), changes);
        page.HeroSurfaceColor = DarkPage;
        Assert.True(page.HasArtistLogo);
        Assert.Null(page.ArtistLogoTint);
        // A surface that is not known (a page that is not one colour): the name.
        page.HeroSurfaceColor = null;
        Assert.False(page.HasArtistLogo);
        Assert.Null(page.ArtistLogoTint);

        _answer = () => Found(CreamLogo with { Color = "101010" });
        var other = await OpenAsync(Fetcher2(), LightPage);
        Assert.True(other.HasArtistLogo);      // dark on light: as it is
        Assert.Null(other.ArtistLogoTint);
        other.HeroSurfaceColor = DarkPage;
        Assert.True(other.HasArtistLogo);      // dark on dark: in white
        Assert.Equal(Avalonia.Media.Colors.White, other.ArtistLogoTint);
        // A colour Apple did not give: drawn in the ink that reads.
        other.ArtistLogoColor = null;
        Assert.Equal(Avalonia.Media.Colors.White, other.ArtistLogoTint);
    }

    /// <summary>A second artist's fetcher on its own data folder (no logo on record yet).</summary>
    private ArtistVideoAutoFetcher Fetcher2()
    {
        var dir = Path.Combine(_dir, "second");
        return new(
            (_, _, _, _, _, _) => Task.FromResult(_answer()),
            async (_, part, ct) => { await File.WriteAllBytesAsync(part, new byte[100], ct); return true; },
            new AnimatedArtworkCache(new PersistenceService(dir), Path.Combine(dir, ArtistVideoAutoFetcher.BlockListFile), () => _clock),
            null, null, new PoliteGate(TimeSpan.Zero), new SemaphoreSlim(1, 1), () => _clock,
            pageLookup: (_, _, _) => Task.FromResult(PageAnswer()),
            logoDownload: async (_, part, ct) => { await File.WriteAllBytesAsync(part, TinyPng, ct); return true; });
    }

    [AvaloniaFact]
    public async Task RemoveArtistVideo_TakesThePillAndTheLogoAway()
    {
        var page = await OpenAsync();
        Assert.True(page.CanSwitchArtistVideo);
        await page.RemoveArtistVideoCommand.ExecuteAsync(null);
        Assert.False(page.CanSwitchArtistVideo);
        Assert.False(page.HasArtistLogo);
        page.StartArtistVideo();
        Assert.False(page.CanSwitchArtistVideo);
    }

    // ── The hero ──

    [AvaloniaFact]
    public void Hero_PillAndLogo_FollowThePage_AndPictureStopsTheBackdrop()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel("Chase Atlantic", lib, player) { ArtistVideoFetcherProvider = () => null };
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window { Width = 1280, Height = 900, Content = view, RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark };
        win.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var pill = view.FindControl<Border>("HeroVideoSwitch")!;
            var video = view.FindControl<RadioButton>("HeroVideoSegment")!;
            var picture = view.FindControl<RadioButton>("HeroPictureSegment")!;
            var name = view.FindControl<TextBlock>("HeroName")!;
            var logo = view.FindControl<CachedImage>("HeroLogo")!;
            var backdrop = view.FindControl<VideoBackdrop>("HeroVideo")!;

            // No video: no pill, the name.
            Assert.False(pill.IsVisible);
            Assert.True(name.IsVisible);
            Assert.False(logo.IsVisible);

            vm.ArtistVideoPath = Path.Combine(Path.GetTempPath(), "NoctisTests", "no-such-artist-video.mp4");
            vm.CanSwitchArtistVideo = true;
            vm.ArtistLogoColor = "fffbd5";
            vm.ArtistLogoPath = LogoFile();
            WaitForLogo(() => logo.Source != null);
            Assert.True(pill.IsVisible);
            Assert.True(video.IsChecked);
            Assert.False(picture.IsChecked);
            Assert.True(backdrop.IsActive);
            // The view gave the page its colour (dark here); the logo stands in for the name and
            // carries it as its accessible name.
            Assert.NotNull(vm.HeroSurfaceColor);
            Assert.True(vm.HasArtistLogo);
            Assert.False(name.IsVisible);
            Assert.True(logo.IsVisible);
            Assert.Equal("Chase Atlantic", AutomationProperties.GetName(logo));
            // Keyboard reachable, with names.
            Assert.True(video.Focusable && picture.Focusable);
            Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(video)));
            Assert.False(string.IsNullOrEmpty(AutomationProperties.GetName(picture)));

            // Clicking Picture (a click toggles through SetCurrentValue): the page switches, the
            // backdrop is let go (no source, inactive).
            picture.SetCurrentValue(Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty, true);
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.ShowsArtistPicture);
            Assert.False(video.IsChecked);
            Assert.Null(backdrop.Source);
            Assert.False(backdrop.IsActive);
            Assert.True(pill.IsVisible);
            // Picture keeps the lettering on the still header (the page reloads it; here by hand).
            vm.ArtistLogoColor = "fffbd5";
            vm.ArtistLogoPath = LogoFile();
            WaitForLogo(() => logo.Source != null);
            Assert.False(name.IsVisible);

            // The theme turns Light: cream on the light page does not read, so the lettering is
            // shown in a dark ink (owner 12-07; it was the plain name), a copy drawn once over the
            // logo, which keeps its place; and Dark again, the logo as it is.
            var tinted = view.FindControl<Image>("HeroLogoTinted")!;
            Assert.False(tinted.IsVisible);
            Assert.Equal(1, logo.Opacity);
            win.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.HasArtistLogo);
            Assert.Equal(ArtistDetailViewModel.LogoInkOnLight, vm.ArtistLogoTint);
            Assert.False(name.IsVisible);
            Assert.True(tinted.IsVisible);
            var copy = Assert.IsType<Avalonia.Media.Imaging.RenderTargetBitmap>(tinted.Source);
            Assert.Equal(((Avalonia.Media.Imaging.Bitmap)logo.Source!).PixelSize, copy.PixelSize);
            Assert.Equal(0, logo.Opacity);
            win.UpdateLayout();
            Assert.Equal(logo.Bounds, tinted.Bounds);
            Assert.True(tinted.Bounds.Width > 0);
            // Asked again with nothing changed: the same copy.
            view.UpdateHeroName();
            Assert.Same(copy, tinted.Source);
            win.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
            Dispatcher.UIThread.RunJobs();
            Assert.True(vm.HasArtistLogo);
            Assert.Null(vm.ArtistLogoTint);
            Assert.False(name.IsVisible);
            Assert.False(tinted.IsVisible);
            Assert.Null(tinted.Source);
            Assert.Equal(1, logo.Opacity);

            // A logo file that is gone, or does not decode: the name at once.
            vm.ArtistLogoPath = Path.Combine(_dir, "no-such-logo.png");
            WaitForLogo();
            Assert.True(vm.HasArtistLogo);
            Assert.True(name.IsVisible);
            var broken = Path.Combine(_dir, "broken.png");
            File.WriteAllBytes(broken, new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4, 5, 6, 7, 8 });
            vm.ArtistLogoPath = broken;
            WaitForLogo();
            Assert.True(name.IsVisible);
        }
        finally { win.Close(); }
    }

    private string LogoFile()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "logo-" + Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(path, TinyPng);
        return path;
    }

    /// <summary>Lets the logo's decode run (layout, the render tick, the decode thread, the
    /// result on the UI thread); with <paramref name="until"/>, until that holds (3 s at most).</summary>
    private static void WaitForLogo(Func<bool>? until = null)
    {
        var end = Environment.TickCount64 + (until == null ? 600 : 3000);
        while (Environment.TickCount64 < end)
        {
            Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            CachedImage.WaitForLoadsForTests(TimeSpan.FromMilliseconds(50));
            if (until?.Invoke() == true) break;
            Thread.Sleep(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Picture leaves no player behind: the app-wide count of backdrops that want a
    /// player (<see cref="VideoBackdrop.ActiveCount"/>, what the live player count settles at)
    /// drops back, and Video brings exactly one back.</summary>
    [AvaloniaFact]
    public async Task Picture_LeavesNoPlayer_VideoStartsOne()
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        VideoBackdrop.SkipDecoderForTests = true;
        var page = await OpenAsync();
        var view = new ArtistDetailView { DataContext = page };
        var win = new Window { Width = 1280, Height = 900, Content = view };
        var baseline = VideoBackdrop.ActiveCount;
        try
        {
            win.Show();
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(baseline + 1, VideoBackdrop.ActiveCount);

            page.ShowsArtistPicture = true;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(baseline, VideoBackdrop.ActiveCount);

            page.ShowsArtistVideo = true;
            await page.ArtistVideoTask;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(baseline + 1, VideoBackdrop.ActiveCount);
        }
        finally
        {
            win.Close();
            VideoBackdrop.SkipDecoderForTests = false;
        }
    }

    /// <summary>
    /// The real LibVLC path (off by default: NOCTIS_AV_CLIPS=dir with art_960x540.mp4, e.g. ffmpeg
    /// testsrc2, no audio): the hero plays the clip, Picture tears its player down (live players
    /// back to where they were, CPU back to idle), Video starts it again. Printed to the output.
    /// </summary>
    [AvaloniaFact]
    public async Task Picture_RealPlayer_IsLetGo_Probe()
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_AV_CLIPS") is not { Length: > 0 } dir) return;
        var clip = Path.Combine(dir, "art_960x540.mp4");
        Assert.True(File.Exists(clip), clip);
        ArtistOverviewShotsTests.EnsureAppStyles();
        var page = await OpenAsync();
        // The faked download wrote 100 bytes: play the real clip from the cache's own path.
        File.Copy(clip, page.ArtistVideoPath!, overwrite: true);
        page.IsActive = false;
        page.IsActive = true;
        await page.ArtistVideoTask;
        var view = new ArtistDetailView { DataContext = page };
        var win = new Window { Width = 1280, Height = 900, Content = view };
        var hero = view.FindControl<VideoBackdrop>("HeroVideo")!;
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        double Cpu(int ms)
        {
            proc.Refresh();
            var c0 = proc.TotalProcessorTime;
            ArtistOverviewShotsTests.Pump(ms);
            proc.Refresh();
            return (proc.TotalProcessorTime - c0).TotalMilliseconds / ms;
        }
        var before = VideoBackdrop.LiveSessionCount;
        var logging = Noctis.Services.DebugLogger.IsEnabled;
        Noctis.Services.DebugLogger.IsEnabled = true;
        try
        {
            win.Show();
            view.OnHeroWindowActiveChanged(true);
            for (var i = 0; i < 50 && !hero.HasFrame; i++) ArtistOverviewShotsTests.Pump(200);
            ArtistOverviewShotsTests.Pump(1000);
            _out.WriteLine($"hero: source {hero.Source != null}, active {hero.IsActive}, paused {hero.IsPaused}, visible {hero.IsEffectivelyVisible}, frame {hero.HasFrame}, live {VideoBackdrop.LiveSessionCount}");
            foreach (var e in Noctis.Services.DebugLogger.GetEntries().Where(e => e.Action.StartsWith("ArtistVideo") || e.Action.StartsWith("Backdrop")))
                _out.WriteLine($"  log: {e.Action} | {e.Metadata}");
            var f0 = hero.FramesPresented;
            var playing = Cpu(3000);
            var fps = (hero.FramesPresented - f0) / 3.0;
            var livePlaying = VideoBackdrop.LiveSessionCount;
            Assert.True(hero.HasFrame);
            Assert.Equal(before + 1, livePlaying);

            page.ShowsArtistPicture = true;
            ArtistOverviewShotsTests.Pump(1500);
            f0 = hero.FramesPresented;
            var picture = Cpu(3000);
            var livePicture = VideoBackdrop.LiveSessionCount;
            Assert.Equal(before, livePicture);
            Assert.Equal(f0, hero.FramesPresented);

            page.ShowsArtistVideo = true;
            await page.ArtistVideoTask;
            for (var i = 0; i < 50 && !hero.HasFrame; i++) ArtistOverviewShotsTests.Pump(200);
            var liveBack = VideoBackdrop.LiveSessionCount;
            Assert.Equal(before + 1, liveBack);
            Assert.True(hero.HasFrame);
            _out.WriteLine($"video: {fps:0.0} fps, CPU {playing * 100:0}% of a core, live players {livePlaying}; " +
                            $"picture: CPU {picture * 100:0}%, live players {livePicture}, frames 0; video again: live players {liveBack}");
        }
        finally
        {
            win.Close();
            ArtistOverviewShotsTests.Pump(500);
            Noctis.Services.DebugLogger.IsEnabled = logging;
        }
    }

    /// <summary>
    /// The pill sits at the tab row's trailing end (owner 12-17; the hero's top right corner until
    /// then), off the picture, clear of the name, the Play / Shuffle row and the tabs, from a narrow
    /// window (where it goes under the strip) to a very wide one. Interface Size is a layout transform of
    /// the whole window (UiScale), so 200 % of a 1200 px window lays the page out at 600 px: the
    /// narrow widths cover it.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(520)]
    [InlineData(800)]
    [InlineData(1280)]
    [InlineData(3400)]
    public void Hero_Pill_NeverOverlapsTheNameButtonsOrTabs(int width)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel("Gracie Abrams and the Extraordinarily Long Named Orchestra of Los Angeles", lib, player);
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window { Width = width, Height = 900, Content = view };
        win.Show();
        vm.ArtistVideoPath = Path.Combine(Path.GetTempPath(), "NoctisTests", "no-such-artist-video.mp4");
        vm.CanSwitchArtistVideo = true;
        vm.IsArtistVideoLoading = true; // the loading mark beside it, the widest the corner gets
        Dispatcher.UIThread.RunJobs();
        try
        {
            Rect R(Visual v) => new(v.TranslatePoint(new Point(0, 0), win)!.Value, v.Bounds.Size);
            var pill = R(view.FindControl<Border>("HeroVideoSwitch")!);
            var hero = R(view.FindControl<Grid>("Hero")!);
            var row = R(view.FindControl<Control>("TabRow")!);
            Assert.True(pill.Width > 0 && pill.Y >= hero.Bottom, $"pill {pill} over the hero {hero}");
            Assert.Equal(row.Right - 8, pill.Right, 1);
            var others = view.GetVisualDescendants().OfType<Control>()
                .Where(c => c.IsEffectivelyVisible && c.Bounds.Width > 0
                            && (c.Name == "HeroName" || c.Classes.Contains("album-header-action") || c.Classes.Contains("header-icon-btn")
                                || c.Classes.Contains("page-tab") || c.Classes.Contains("genre-link")))
                .ToList();
            Assert.Contains(others, c => c.Name == "HeroName");
            Assert.Contains(others, c => c.Classes.Contains("page-tab"));
            foreach (var c in others)
                Assert.False(R(c).Intersects(pill), $"{c.Name ?? c.GetType().Name} {R(c)} overlaps the pill {pill} at {width}px");
        }
        finally { win.Close(); }
    }

    /// <summary>A logo of Jhené Aiko's proportions (2836x430), saved at the app's 1200 px.</summary>
    private string WideLogoFile()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "wide-logo.png");
        using var bmp = new SkiaSharp.SKBitmap(1200, 182);
        bmp.Erase(new SkiaSharp.SKColor(255, 251, 213));
        using var img = SkiaSharp.SKImage.FromBitmap(bmp);
        using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 100);
        using (var fs = File.Create(path)) data.SaveTo(fs);
        return path;
    }

    /// <summary>
    /// The logo sits where the name was: inside the name's column (left of the hero's 300 px right
    /// margin), never under the pill, at 100 % and at Interface Size 200 %. The window carries the
    /// main window's MinWidth (780, MainWindow.axaml), as UiScaleHost reads it: the scale never
    /// lays the content out narrower than that, so "520 px at 200 %" is laid out at 780.
    /// </summary>
    [AvaloniaTheory]
    [InlineData(520, 2.0)]
    [InlineData(520, 1.0)]
    [InlineData(1280, 2.0)]
    [InlineData(1280, 1.0)]
    public void Hero_Logo_StaysInTheNamesColumn_AndClearOfThePill(int width, double scale)
    {
        ArtistOverviewShotsTests.EnsureAppStyles();
        Noctis.Helpers.UiScale.Install();
        Noctis.Helpers.UiScale.SetFactor(scale);
        var lib = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new ArtistDetailViewModel("Jhené Aiko", lib, player) { ArtistVideoFetcherProvider = () => null };
        var view = new ArtistDetailView { DataContext = vm };
        var win = new Window { MinWidth = 780, Width = width, Height = 1400, Content = view, RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark };
        // Headless bitmaps have no real size: the logo decodes at its 1200x182 proportions.
        Noctis.Services.ArtworkCache.ClearForTests();
        Noctis.Services.ArtworkCache.DecoderOverride = (_, w) => new Avalonia.Media.Imaging.WriteableBitmap(
            new PixelSize(w, Math.Max(1, w * 182 / 1200)), new Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
        try
        {
            win.Show();
            vm.CanSwitchArtistVideo = true;
            vm.ArtistLogoColor = "fffbd5";
            vm.ArtistLogoPath = WideLogoFile();
            var logo = view.FindControl<CachedImage>("HeroLogo")!;
            WaitForLogo(() => logo.Source != null);
            Rect R(Visual v) => new(v.TranslatePoint(new Point(0, 0), win)!.Value, v.TranslatePoint(new Point(v.Bounds.Width, v.Bounds.Height), win)!.Value);
            Assert.NotNull(logo.Source);
            Assert.False(view.FindControl<TextBlock>("HeroName")!.IsVisible);
            var column = R((Visual)logo.GetVisualParent()!);
            var l = R(logo);
            var pill = R(view.FindControl<Border>("HeroVideoSwitch")!);
            _out.WriteLine($"{width}px x{scale}: window {win.Bounds.Width}, applied x{Noctis.Helpers.UiScale.GetApplied(win)}, logo {l}, column {column}, pill {pill}");
            Assert.True(l.Width > 10 && l.Height > 3, $"logo {l}");
            Assert.True(l.X >= column.X - 0.5 && l.Right <= column.Right + 0.5, $"logo {l} leaves its column {column}");
            Assert.False(l.Intersects(pill), $"logo {l} runs under the pill {pill}");
        }
        finally
        {
            win.Close();
            Noctis.Helpers.UiScale.SetFactor(1.0);
            Noctis.Services.ArtworkCache.DecoderOverride = null;
            Noctis.Services.ArtworkCache.ClearForTests();
        }
    }
}
