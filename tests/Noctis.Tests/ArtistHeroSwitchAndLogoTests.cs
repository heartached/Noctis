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
    private Func<ArtistVideoLookup> _answer = () => Found(LogoUrl);
    private Func<(bool, string?)> _logoAnswer = () => (true, LogoUrl);

    private const long AppleId = 879496517;
    private const string LogoUrl = "https://is1-ssl.mzstatic.com/image/thumb/Features/v4/logo.png/1200x182bb.png";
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

    private static ArtistVideoLookup Found(string? logo) => new(ArtistVideoOutcome.Found, AppleId,
        new AnimatedArtworkVariant("1080p", "https://mvod.itunes.apple.com/w.m3u8", 1920, 1080, "avc1.640028", 4_223_697, true),
        LogoUrl: logo);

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
            logoLookup: (_, _, _) => { _logoLookups++; return Task.FromResult(_logoAnswer()); },
            logoDownload: async (_, part, ct) => { _logoDownloads++; await File.WriteAllBytesAsync(part, TinyPng, ct); return true; },
            logoIndexPath: Path.Combine(_dir, ArtistVideoAutoFetcher.LogoIndexFile));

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
        // Another artist's page is not read at all.
        Assert.Null(ArtistMotionPage.Parse(Fixture("artist-198431322-jhene-aiko.html"), 42).LogoUrl);
    }

    [Fact]
    public void NoLogo_NullLogo_ADarkLogo_OrAnotherHost_GiveNone()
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
        // Black lettering would vanish into the hero's dark side.
        Assert.Null(ArtistMotionPage.Parse(Logo("101010", apple), 42).LogoUrl);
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
        Assert.Equal(fetcher.Cache.ArtistLogoPathFor(AppleId), logo);
        Assert.True(File.Exists(logo));
        Assert.Equal(logo, Fetcher().CachedLogoPath(Chase)); // next session: from the cache
        Assert.Equal(logo, await Fetcher().FetchLogoAsync(Chase, CancellationToken.None));
        Assert.Equal((1, 0, 1), (_lookups, _logoLookups, _logoDownloads));

        // Settings › Clear takes the logo with the videos; its address is known, so no page read.
        fetcher.Cache.Clear();
        Assert.Null(fetcher.CachedLogoPath(Chase));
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
        File.Delete(Path.Combine(_dir, ArtistVideoAutoFetcher.LogoIndexFile));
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

    [Fact]
    public async Task ShowsPicture_IsKeptOnDisk_AndRemoveForgetsItWithTheLogo()
    {
        var fetcher = Fetcher();
        await fetcher.FetchAsync(Chase, "Chase Atlantic", long.MaxValue, CancellationToken.None);
        var logo = (await fetcher.FetchLogoAsync(Chase, CancellationToken.None))!;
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

    private async Task<ArtistDetailViewModel> OpenAsync(ArtistVideoAutoFetcher? fetcher = null)
    {
        await _persistence.SaveSettingsAsync(new AppSettings { EnableAnimatedCovers = true, ArtistVideos = true });
        var lib = new FakeLibraryService();
        var settings = new SettingsViewModel(_persistence, lib, new FakeHistoryLog());
        await settings.LoadAsync();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, _persistence, new FakeAnimatedCoverService());
        var page = new ArtistDetailViewModel("Chase Atlantic", lib, player, settings: settings);
        var f = fetcher ?? Fetcher();
        page.ArtistVideoFetcherProvider = () => f;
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
        // and decoder are torn down, as on leaving the page); the logo goes with it; the pill stays.
        page.ShowsArtistPicture = true;
        Assert.Null(page.ArtistVideoPath);
        Assert.False(page.HasArtistVideo);
        Assert.False(page.HasArtistLogo);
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
    public async Task NoVideo_NoPill()
    {
        _answer = () => new ArtistVideoLookup(ArtistVideoOutcome.NoVideo, AppleId);
        var page = await OpenAsync();
        Assert.False(page.CanSwitchArtistVideo);
        Assert.False(page.HasArtistLogo);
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
        var win = new Window { Width = 1280, Height = 900, Content = view };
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
            vm.ArtistLogoPath = Path.Combine(Path.GetTempPath(), "NoctisTests", "no-such-logo.png");
            Dispatcher.UIThread.RunJobs();
            Assert.True(pill.IsVisible);
            Assert.True(video.IsChecked);
            Assert.False(picture.IsChecked);
            Assert.True(backdrop.IsActive);
            // The logo stands in for the name and carries it as its accessible name.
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
            Assert.True(name.IsVisible);
            Assert.False(logo.IsVisible);
        }
        finally { win.Close(); }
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
    /// The pill sits in the hero's top right corner, clear of the name, the Play / Shuffle row and
    /// the tabs, from a narrow window to a very wide one. Interface Size is a layout transform of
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
            Assert.True(pill.Width > 0 && pill.Right <= hero.Right - 16 && pill.Y >= hero.Y);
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
}
