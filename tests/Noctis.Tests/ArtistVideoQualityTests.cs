using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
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
/// Settings › Artwork › Artist Video Quality (owner 11-30: "choose whether the background video
/// is high quality 1080p or 2160"): the stream each quality picks from Apple's ladder, the
/// fallbacks, the setting's default and persistence, the cached videos it replaces, and the row
/// under the Artist Videos switch. No network: Apple is a recorded master or a fake lookup.
/// </summary>
public class ArtistVideoQualityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "avquality-" + Guid.NewGuid().ToString("N"));
    private readonly PersistenceService _persistence;
    private DateTime _clock = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);
    private int _lookups, _downloads;
    private readonly List<string> _qualities = new();
    private Func<string, ArtistVideoLookup> _answer = q => Found(q == ArtistVideoQualities.P2160 ? 3840 : q == ArtistVideoQualities.P1080 ? 1920 : 1024);
    private const long AppleId = 879496517;
    private static readonly Guid Chase = LibraryService.ComputeArtistId("Chase Atlantic");

    public ArtistVideoQualityTests()
    {
        _persistence = new PersistenceService(_dir);
        VideoBackdrop.SkipDecoderForTests = true;
    }

    public void Dispose()
    {
        VideoBackdrop.SkipDecoderForTests = false;
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static ArtistVideoLookup Found(int width)
    {
        var height = width * 9 / 16;
        return new ArtistVideoLookup(ArtistVideoOutcome.Found, AppleId,
            new AnimatedArtworkVariant($"{height}p", $"https://mvod.itunes.apple.com/{width}x{height}.m3u8", width, height,
                width > 1920 ? "hvc1.2.20000000.H150.B0" : "avc1.640028", 4_000_000, true) { VideoRange = "SDR" });
    }

    private static AnimatedArtworkVariant V(int w, int h, string codec, long bw, string range = "SDR")
        => new($"{w}x{h}", $"https://mvod.itunes.apple.com/{w}x{h}_{codec}_{bw}_{range}.m3u8", w, h, codec, bw, true) { VideoRange = range };

    /// <summary>The ladder every artist video master carried on 11-30 (9 of 9 artists probed):
    /// H.264 up to 1920x1080 (four bitrates), H.265 up to 3840x2160 (three), plus 2560x1440.</summary>
    private static AnimatedArtworkVariant[] AppleLadder(bool with2160 = true, bool with1080 = true)
    {
        var list = new List<AnimatedArtworkVariant>
        {
            V(480, 270, "avc1.64001f", 348_796), V(768, 432, "avc1.64001f", 1_420_570),
            V(1024, 576, "avc1.64001f", 2_547_477), V(1024, 576, "hvc1.2.20000000.L123.B0", 1_695_284),
            V(1280, 720, "avc1.64001f", 3_183_394), V(1280, 720, "avc1.64001f", 4_204_622),
            V(2560, 1440, "hvc1.2.20000000.H150.B0", 12_491_605),
            V(1920, 1080, "avc1.640028", 2_000_000, "PQ"),
        };
        if (with1080)
            list.AddRange(new[]
            {
                V(1920, 1080, "avc1.640028", 10_431_889), V(1920, 1080, "avc1.640028", 3_945_129),
                V(1920, 1080, "avc1.640028", 6_690_698), V(1920, 1080, "hvc1.2.20000000.L123.B0", 2_906_035),
            });
        if (with2160)
            list.AddRange(new[]
            {
                V(3840, 2160, "hvc1.2.20000000.H150.B0", 24_136_148), V(3840, 2160, "hvc1.2.20000000.H150.B0", 7_976_824),
                V(3840, 2160, "hvc1.2.20000000.H150.B0", 13_644_134), V(3840, 2160, "hvc1.2.20000000.H150.B0", 4_000_000, "PQ"),
            });
        return list.ToArray();
    }

    // ── Which stream each quality takes ──

    [Theory]
    // Standard (and a missing or unknown value): today's pick, the smallest H.264 that fills 960 px.
    [InlineData(null, 1024, 576, "avc1", 2_547_477L)]
    [InlineData("standard", 1024, 576, "avc1", 2_547_477L)]
    [InlineData("4k", 1024, 576, "avc1", 2_547_477L)]
    // 1080p: the lightest SDR H.264 at 1920x1080 (H.265 and the PQ one are passed over).
    [InlineData("1080p", 1920, 1080, "avc1", 3_945_129L)]
    // 2160p: only H.265 exists at that size; the lightest SDR one.
    [InlineData("2160p", 3840, 2160, "hvc1", 7_976_824L)]
    public void Picker_TakesTheQualitysStream(string? quality, int w, int h, string codec, long bandwidth)
    {
        var pick = PickArtistVideoVariant(AppleLadder(), quality)!;
        Assert.Equal((w, h, bandwidth, "SDR"), (pick.Width, pick.Height, pick.Bandwidth, pick.VideoRange));
        Assert.StartsWith(codec, pick.Codec);
    }

    [Fact]
    public void Picker_FallsBackAStep_WhenTheWantedSizeIsMissing()
    {
        // No 2160p: 2160p gets the 1080p stream ("artists without 2160p use 1080p").
        var noUhd = PickArtistVideoVariant(AppleLadder(with2160: false), ArtistVideoQualities.P2160)!;
        Assert.Equal((1920, 1080, 3_945_129L), (noUhd.Width, noUhd.Height, noUhd.Bandwidth));
        // Neither: the Standard pick, never the 1440p H.265 stream or nothing.
        foreach (var q in new[] { ArtistVideoQualities.P1080, ArtistVideoQualities.P2160 })
        {
            var neither = PickArtistVideoVariant(AppleLadder(with2160: false, with1080: false), q)!;
            Assert.Equal((1024, 576), (neither.Width, neither.Height));
        }
        // A tier with only H.265 at 1080p: that one rather than a step down.
        var hevcOnly = PickArtistVideoVariant(new[] { V(1920, 1080, "hvc1.2", 3), V(1024, 576, "avc1", 2) }, ArtistVideoQualities.P1080)!;
        Assert.Equal((1920, 1080), (hevcOnly.Width, hevcOnly.Height));
        // Only HDR at the wanted size: not taken.
        var hdr = PickArtistVideoVariant(new[] { V(3840, 2160, "hvc1.2", 9, "PQ"), V(1920, 1080, "avc1", 5) }, ArtistVideoQualities.P2160)!;
        Assert.Equal((1920, 1080), (hdr.Width, hdr.Height));
    }

    private HttpResponseMessage Route(HttpRequestMessage request)
    {
        var url = request.RequestUri!.ToString();
        string? body = null;
        if (url.StartsWith("https://itunes.apple.com/search", StringComparison.Ordinal))
            body = Fixture("search-chase-atlantic.json");
        else if (url.StartsWith("https://music.apple.com/", StringComparison.Ordinal) && url.EndsWith("/879496517", StringComparison.Ordinal))
            body = Fixture("artist-879496517-chase-atlantic.html");
        else if (url.EndsWith("/P1197232327_default.m3u8", StringComparison.Ordinal))
            body = Fixture("master-P1197232327.m3u8");
        return body == null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8) };
    }

    private static string Fixture(string name)
        => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "AppleMusic", "ArtistVideo", name));

    [Theory]
    [InlineData("standard", 1024, 576, "avc1")]
    [InlineData("1080p", 1920, 1080, "avc1")]
    [InlineData("2160p", 3840, 2160, "hvc1")]
    public async Task RecordedMaster_EachQualityGetsItsSize(string quality, int w, int h, string codec)
    {
        var svc = new ITunesArtworkService(new HttpClient(new Stub(Route))) { HomeStorefront = "us" };
        var found = await svc.FindArtistVideoAsync("Chase Atlantic", quality: quality);
        Assert.Equal(ArtistVideoOutcome.Found, found.Outcome);
        Assert.Equal((w, h, "SDR"), (found.Variant!.Width, found.Variant.Height, found.Variant.VideoRange));
        Assert.StartsWith(codec, found.Variant.Codec);
    }

    [Theory]
    [InlineData("standard", 1024, 576, false)]
    [InlineData("standard", 1920, 1080, true)]
    [InlineData("standard", 3840, 2160, true)]
    [InlineData("1080p", 1920, 1080, false)]
    [InlineData("1080p", 1024, 576, true)]
    [InlineData("1080p", 3840, 2160, true)]
    [InlineData("2160p", 3840, 2160, false)]
    [InlineData("2160p", 1920, 1080, true)]
    [InlineData("2160p", 0, 0, false)]
    public void NeedsReplacing_ComparesTheClipWithTheQuality(string quality, int w, int h, bool expected)
        => Assert.Equal(expected, ArtistVideoAutoFetcher.NeedsReplacing(w, h, quality));

    // ── The cache follows the setting ──

    private ArtistVideoAutoFetcher Fetcher(Func<string, Task<bool>>? download = null)
        => new(
            (_, _, _, _, _, q) => { _lookups++; _qualities.Add(q); return Task.FromResult(_answer(q)); },
            async (v, part, ct) =>
            {
                _downloads++;
                if (download != null && !await download(part)) return false;
                await File.WriteAllBytesAsync(part, new byte[v.Width / 64], ct);
                return true;
            },
            new AnimatedArtworkCache(_persistence, Path.Combine(_dir, ArtistVideoAutoFetcher.BlockListFile), () => _clock),
            Path.Combine(_dir, ArtistVideoAutoFetcher.MissLedgerFile),
            Path.Combine(_dir, ArtistVideoAutoFetcher.IndexFile),
            new PoliteGate(TimeSpan.Zero, () => _clock, (_, _) => Task.CompletedTask),
            new SemaphoreSlim(1, 1),
            () => _clock,
            Path.Combine(_dir, ArtistVideoAutoFetcher.ShrinkLedgerFile));

    private Task<bool> Replace(ArtistVideoAutoFetcher f, int w, string quality)
        => f.ReplaceForQualityAsync(Chase, "Chase Atlantic", w, w * 9 / 16, quality, long.MaxValue, CancellationToken.None);

    [Fact]
    public async Task FirstDownload_TakesTheQualityAsked()
    {
        var path = await Fetcher().FetchAsync(Chase, "Chase Atlantic", long.MaxValue, CancellationToken.None, quality: ArtistVideoQualities.P2160);
        Assert.Equal(new[] { "2160p" }, _qualities);
        Assert.Equal(3840 / 64, new FileInfo(path!).Length);
    }

    [Fact]
    public async Task AnotherQuality_GetsItsOwnFile_TheOldOneStandsInMeanwhile_AndSwitchingBackReusesIt()
    {
        var fetcher = Fetcher();
        var std = (await fetcher.FetchAsync(Chase, "Chase Atlantic", long.MaxValue, CancellationToken.None))!;
        Assert.Equal(1024 / 64, new FileInfo(std).Length); // Standard

        // 2160p: until its file is there, the Standard one stands in; then it is its own file.
        Assert.Equal(std, fetcher.CachedPath(Chase, ArtistVideoQualities.P2160));
        Assert.True(await Replace(fetcher, 1024, ArtistVideoQualities.P2160));
        var uhd = fetcher.CachedPath(Chase, ArtistVideoQualities.P2160)!;
        Assert.Equal(fetcher.Cache.ArtistVideoPathFor(AppleId, ArtistVideoQualities.P2160), uhd);
        Assert.Equal(3840 / 64, new FileInfo(uhd).Length);
        Assert.True(File.Exists(std));
        Assert.False(await Replace(fetcher, 3840, ArtistVideoQualities.P2160)); // what it saves: nothing to do

        // 1080p: the nearest stands in (on a tie the lighter: Standard, not 2160p), then its own.
        Assert.Equal(std, fetcher.CachedPath(Chase, ArtistVideoQualities.P1080));
        Assert.True(await Replace(fetcher, 1024, ArtistVideoQualities.P1080));
        Assert.Equal(1920 / 64, new FileInfo(fetcher.CachedPath(Chase, ArtistVideoQualities.P1080)!).Length);

        // Back to 2160p and to Standard: their files are still cached, nothing is downloaded.
        Assert.Equal(uhd, fetcher.CachedPath(Chase, ArtistVideoQualities.P2160));
        Assert.Equal(std, fetcher.CachedPath(Chase, ArtistVideoQualities.Standard));
        Assert.Equal(3, _downloads);
        Assert.Empty(Directory.GetFiles(fetcher.Cache.Folder, "*.part"));
        Assert.Empty(Directory.GetFiles(fetcher.Cache.Folder, "*.next.mp4"));
        // Settings › Cache Size counts all of them; Remove Artist Video takes them all.
        Assert.Equal((1024 + 1920 + 3840) / 64, fetcher.Cache.SizeBytes());
        await fetcher.RemoveAsync(Chase);
        Assert.Equal(0, fetcher.Cache.SizeBytes());
    }

    [Fact]
    public async Task TwoComputersOnDifferentQualities_SharingTheDataFolder_DoNotDownloadInALoop()
    {
        var desktop = Fetcher();
        var laptop = Fetcher(); // the same data folder, another computer
        for (var visit = 0; visit < 4; visit++)
        {
            var big = await desktop.FetchAsync(Chase, "Chase Atlantic", long.MaxValue, CancellationToken.None, quality: ArtistVideoQualities.P2160);
            var bigWidth = (int)new FileInfo(big!).Length * 64;
            await desktop.ReplaceForQualityAsync(Chase, "Chase Atlantic", bigWidth, bigWidth * 9 / 16,
                ArtistVideoQualities.P2160, long.MaxValue, CancellationToken.None);
            var small = await laptop.FetchAsync(Chase, "Chase Atlantic", long.MaxValue, CancellationToken.None, quality: ArtistVideoQualities.Standard);
            var smallWidth = (int)new FileInfo(small!).Length * 64;
            await laptop.ReplaceForQualityAsync(Chase, "Chase Atlantic", smallWidth, smallWidth * 9 / 16,
                ArtistVideoQualities.Standard, long.MaxValue, CancellationToken.None);
        }
        // The desktop's first visit saves its 2160p file; the laptop's first visit shows that one
        // in its place once and saves its own Standard file. Nothing after that, either side.
        Assert.Equal(2, _downloads);
        Assert.Equal(3840 / 64, new FileInfo(desktop.CachedPath(Chase, ArtistVideoQualities.P2160)!).Length);
        Assert.Equal(1024 / 64, new FileInfo(laptop.CachedPath(Chase, ArtistVideoQualities.Standard)!).Length);
    }

    [Fact]
    public async Task NoUhdOnApple_The1080pFileStays_AndIsNotAskedAboutEveryVisit()
    {
        var fetcher = Fetcher();
        _answer = q => Found(q == ArtistVideoQualities.Standard ? 1024 : 1920); // the artist has no 2160p
        await fetcher.FetchAsync(Chase, "Chase Atlantic", long.MaxValue, CancellationToken.None, quality: ArtistVideoQualities.P1080);
        _lookups = _downloads = 0;

        Assert.False(await Replace(fetcher, 1920, ArtistVideoQualities.P2160));
        Assert.False(await Replace(fetcher, 1920, ArtistVideoQualities.P2160));
        Assert.False(await Replace(Fetcher(), 1920, ArtistVideoQualities.P2160)); // remembered on disk
        Assert.Equal((1, 0), (_lookups, _downloads));
    }

    [Fact]
    public async Task OfflineOrAFailedDownload_KeepsShowingTheCachedVideo_AndAsksAgainNextTime()
    {
        var fail = true;
        var fetcher = Fetcher(_ => Task.FromResult(!fail));
        fail = false;
        var path = (await fetcher.FetchAsync(Chase, "Chase Atlantic", long.MaxValue, CancellationToken.None))!;

        var answer = _answer;
        _answer = _ => new ArtistVideoLookup(ArtistVideoOutcome.Failed, AppleId);
        Assert.False(await Replace(fetcher, 1024, ArtistVideoQualities.P1080));
        _answer = answer;
        fail = true;
        Assert.False(await Replace(fetcher, 1024, ArtistVideoQualities.P1080));
        Assert.Equal(path, fetcher.CachedPath(Chase, ArtistVideoQualities.P1080)); // still showing the old one
        Assert.Empty(Directory.GetFiles(fetcher.Cache.Folder, "*.part"));

        fail = false;
        Assert.True(await Replace(fetcher, 1024, ArtistVideoQualities.P1080));
        Assert.Equal(1920 / 64, new FileInfo(fetcher.CachedPath(Chase, ArtistVideoQualities.P1080)!).Length);
    }

    [Fact]
    public async Task AnOldOversizedStandardFile_IsStillReplacedBesideThePlayingOne()
    {
        var fetcher = Fetcher();
        _answer = _ => Found(1920); // saved before the hero-size picker
        var path = (await fetcher.FetchAsync(Chase, "Chase Atlantic", long.MaxValue, CancellationToken.None))!;
        _answer = _ => Found(1024);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)) // held without delete sharing
        {
            Assert.True(await Replace(fetcher, 1920, ArtistVideoQualities.Standard));
            if (OperatingSystem.IsWindows())
            {
                Assert.Equal(1920 / 64, new FileInfo(path).Length);
                Assert.True(File.Exists(ArtistVideoAutoFetcher.NextPathFor(path)));
                Assert.Equal((1920 + 1024) / 64, fetcher.Cache.SizeBytes()); // the waiting file counts
            }
            else
            {
                // macOS / Linux: an open file does not stop a rename over its name (the reader
                // keeps the old bytes), so the smaller one takes the name at once.
                Assert.Equal(1024 / 64, new FileInfo(path).Length);
                Assert.False(File.Exists(ArtistVideoAutoFetcher.NextPathFor(path)));
                Assert.Equal(1024 / 64, fetcher.Cache.SizeBytes());
            }
        }
        Assert.Equal(path, fetcher.CachedPath(Chase));
        Assert.Equal(1024 / 64, new FileInfo(path).Length);
    }

    [Fact]
    public async Task ALedgerSavedBeforeTheSetting_ReadsAsStandardAnswers()
    {
        var fetcher = Fetcher();
        await fetcher.FetchAsync(Chase, "Chase Atlantic", long.MaxValue, CancellationToken.None);
        File.WriteAllText(Path.Combine(_dir, ArtistVideoAutoFetcher.ShrinkLedgerFile), $"[{AppleId}]");
        _lookups = 0;
        var fresh = Fetcher();
        Assert.False(await Replace(fresh, 1920, ArtistVideoQualities.Standard)); // asked before the setting
        Assert.Equal(0, _lookups);
        Assert.True(await Replace(fresh, 1024, ArtistVideoQualities.P1080));      // another quality: asked
        Assert.Equal(1, _lookups);
    }

    // ── The page ──

    private async Task<(ArtistDetailViewModel Page, SettingsViewModel Settings, ArtistVideoAutoFetcher Fetcher)> OpenAsync(string quality)
    {
        await _persistence.SaveSettingsAsync(new AppSettings { EnableAnimatedCovers = true, ArtistVideos = true, ArtistVideoQuality = quality });
        var lib = new FakeLibraryService();
        var settings = new SettingsViewModel(_persistence, lib, new FakeHistoryLog());
        await settings.LoadAsync();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, _persistence, new FakeAnimatedCoverService());
        var page = new ArtistDetailViewModel("Chase Atlantic", lib, player, settings: settings);
        var fetcher = Fetcher();
        page.ArtistVideoFetcherProvider = () => fetcher;
        Dispatcher.UIThread.RunJobs();
        return (page, settings, fetcher);
    }

    [AvaloniaTheory]
    [InlineData("standard", 960)]
    [InlineData("1080p", 1920)]
    [InlineData("2160p", 3840)]
    public async Task ThePage_FetchesAtTheQuality_AndSetsTheDecodeSizeBeforeThePath(string quality, int side)
    {
        var (page, _, _) = await OpenAsync(quality);
        var sideWhenPathSet = 0;
        page.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ArtistDetailViewModel.ArtistVideoPath) && page.HasArtistVideo)
                sideWhenPathSet = page.ArtistVideoDecodeSide;
        };
        page.StartArtistVideo();
        await page.ArtistVideoTask;
        Assert.True(page.HasArtistVideo);
        Assert.Equal(new[] { quality }, _qualities);
        Assert.Equal(side, sideWhenPathSet);
    }

    [AvaloniaFact]
    public async Task ChangingTheQuality_WhileTheVideoPlays_FetchesTheNewOneInTheBackground_WithoutStoppingIt()
    {
        var (page, settings, fetcher) = await OpenAsync(ArtistVideoQualities.Standard);
        page.StartArtistVideo();
        await page.ArtistVideoTask;
        var path = page.ArtistVideoPath!;
        page.OnArtistVideoClipSize(1024, 576); // the hero started it
        await page.ArtistVideoShrinkTask;
        Assert.Equal(0, _downloads - 1);

        settings.SelectedArtistVideoQualityOption = settings.ArtistVideoQualityOptions.Single(o => o.Value == ArtistVideoQualities.P2160);
        Dispatcher.UIThread.RunJobs();
        await page.ArtistVideoShrinkTask;

        Assert.Equal(path, page.ArtistVideoPath); // still playing the old one
        Assert.Equal(2, _downloads);
        Assert.Equal(3840 / 64, new FileInfo(fetcher.CachedPath(Chase, ArtistVideoQualities.P2160)!).Length); // next visit's
        Assert.True(File.Exists(path));
    }

    // ── Eviction (11-30: LibVLC lets the playing clip be deleted, so being open was no guard) ──

    [AvaloniaFact]
    public async Task ThePlayingVideo_IsNotEvicted_ByAFullCacheOrClear_UntilThePageLetsGo()
    {
        var (page, _, fetcher) = await OpenAsync(ArtistVideoQualities.Standard);
        page.StartArtistVideo();
        await page.ArtistVideoTask;
        var path = page.ArtistVideoPath!;
        var other = Path.Combine(fetcher.Cache.Folder, "artist_1.mp4");
        File.WriteAllBytes(other, new byte[10]);

        Assert.Equal(1, fetcher.Cache.Trim(0)); // the other file goes, the playing one stays
        Assert.True(File.Exists(path));
        fetcher.Cache.Clear();
        Assert.True(File.Exists(path));

        page.StopArtistVideo(); // left the page
        fetcher.Cache.Clear();
        Assert.False(File.Exists(path));
    }

    // ── Decoder threads (lead 11-30: LibVLC's own count kept a 2160p clip at ~1.43 GB) ──

    [Fact]
    public void TheHeroDecoderThreads_ArePinnedPerQuality_AndTheOtherBackdropsKeepLibVlcsOwn()
    {
        Assert.Equal(2, ArtistDetailViewModel.DecoderThreadsFor(ArtistVideoQualities.Standard));
        Assert.Equal(2, ArtistDetailViewModel.DecoderThreadsFor(ArtistVideoQualities.P1080));
        Assert.Equal(3, ArtistDetailViewModel.DecoderThreadsFor(ArtistVideoQualities.P2160));
        // A 2160p file standing in at Standard still gets a 2160p decoder.
        Assert.Equal(3, ArtistDetailViewModel.DecoderThreadsFor(ArtistVideoQualities.Standard, @"C:\c\artist_1.2160p.mp4"));
        Assert.Equal(2, ArtistDetailViewModel.DecoderThreadsFor(ArtistVideoQualities.P1080, @"C:\c\artist_1.mp4"));

        Assert.Equal(new[] { ":no-audio", ":input-repeat=65535", ":avcodec-threads=3" }, VideoBackdrop.MediaOptions(false, false, 3));
        // 0 (every backdrop but the hero): the options they always had.
        Assert.Equal(new[] { ":no-audio", ":input-repeat=65535" }, VideoBackdrop.MediaOptions(false, false, 0));
        // A stream (12-01): libavformat reads it (LibVLC's MP4 reader seeked by reading its way there).
        Assert.Equal(new[] { ":no-audio", ":network-caching=1500", ":demux=avformat" }, VideoBackdrop.MediaOptions(true, true, 0));
        Assert.Equal(new[] { ":no-audio" }, VideoBackdrop.MediaOptions(true, false, 0));
    }

    // ── A held video is let go ──

    private static void EnsureAppStyles()
    {
        var app = Avalonia.Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = Avalonia.Media.FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/"))
        { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://Noctis/"))
        { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static async Task Settle(int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            await Task.Delay(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public async Task AHeldVideo_IsLetGoAfterTheDelay_UnderAStillOfItsLastFrame_AndPlaysAgainWhenShown()
    {
        var was = ArtistDetailViewModel.ArtistVideoParkDelay;
        ArtistDetailViewModel.ArtistVideoParkDelay = TimeSpan.FromMilliseconds(100);
        try
        {
            EnsureAppStyles();
            var (page, _, _) = await OpenAsync(ArtistVideoQualities.P2160);
            var view = new ArtistDetailView { DataContext = page };
            var win = new Window { Width = 1280, Height = 500, Content = view };
            win.Show();
            Dispatcher.UIThread.RunJobs();
            view.OnHeroWindowActiveChanged(true);
            page.StartArtistVideo();
            await page.ArtistVideoTask;
            Dispatcher.UIThread.RunJobs();

            var video = view.FindControl<VideoBackdrop>("HeroVideo")!;
            var still = view.FindControl<Image>("HeroVideoStill")!;
            Assert.True(video.IsActive);
            Assert.Equal(3, video.DecoderThreads);
            var frames = ArtistVideoPerfProbeTests.Frames(64, 36);
            video.PresentForTests(frames[0]);
            await Settle(400);

            // A short hold (under the delay) keeps the player.
            view.OnHeroWindowActiveChanged(false);
            await Settle(30);
            view.OnHeroWindowActiveChanged(true);
            await Settle(250);
            Assert.False(page.IsArtistVideoParked);
            Assert.True(video.IsActive);

            // Held longer: the player goes, a still of its last frame stays where it was.
            view.OnHeroWindowActiveChanged(false);
            await Settle(400);
            Assert.True(page.IsArtistVideoParked);
            Assert.False(video.IsActive);
            Assert.NotNull(still.Source);
            Assert.Equal(1, still.Opacity);
            Assert.True(page.HasArtistVideo);

            // Shown again: the clip starts anew; on its first frame the still fades out and goes.
            view.OnHeroWindowActiveChanged(true);
            Dispatcher.UIThread.RunJobs();
            Assert.False(page.IsArtistVideoParked);
            Assert.True(video.IsActive);
            Assert.Equal(1, still.Opacity);
            video.PresentForTests(frames[1]);
            await Settle(700);
            Assert.Equal(0, still.Opacity);
            Assert.Null(still.Source);
            Assert.Equal(1, video.Opacity);

            // Parked, then the page is left: no still stays behind.
            view.OnHeroWindowActiveChanged(false);
            await Settle(400);
            Assert.NotNull(still.Source);
            page.StopArtistVideo();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(still.Source);
            win.Close();
        }
        finally
        {
            ArtistDetailViewModel.ArtistVideoParkDelay = was;
        }
    }

    /// <summary>
    /// Owner 12-07 ("it still shows the video and after that it glitches the profile"): the round
    /// picture lies over the hero's layers (since 12-07), so it has to stay out of sight under the
    /// video and under the still of a parked video's last frame. It showed on top of that still
    /// for as long as the video was parked (Settings open 30 s, the window in the background) and
    /// until the restarted clip's first frame. Picture, picked at any point, leaves no frame behind.
    /// </summary>
    [AvaloniaFact]
    public async Task TheRoundPicture_IsNeverOverTheVideoOrItsStill_AndPictureLeavesNoFrame()
    {
        var was = ArtistDetailViewModel.ArtistVideoParkDelay;
        ArtistDetailViewModel.ArtistVideoParkDelay = TimeSpan.FromMilliseconds(100);
        try
        {
            EnsureAppStyles();
            var (page, _, _) = await OpenAsync(ArtistVideoQualities.P1080);
            var view = new ArtistDetailView { DataContext = page };
            var win = new Window { Width = 1280, Height = 500, Content = view };
            win.Show();
            Dispatcher.UIThread.RunJobs();
            view.OnHeroWindowActiveChanged(true);
            page.ImagePath = Path.Combine(_dir, "no-such-portrait.jpg");
            page.StartArtistVideo();
            await page.ArtistVideoTask;
            Dispatcher.UIThread.RunJobs();
            var video = view.FindControl<VideoBackdrop>("HeroVideo")!;
            var still = view.FindControl<Image>("HeroVideoStill")!;
            var stills = view.FindControl<Panel>("HeroStills")!;
            var portrait = view.FindControl<Noctis.Controls.CachedImage>("HeroPortrait")!;
            var frames = ArtistVideoPerfProbeTests.Frames(64, 36);
            bool PortraitShown() => portrait.IsVisible && portrait.Opacity > 0.01;
            bool FrameShown() => (still.Source != null && still.Opacity > 0.01) || (video.IsVisible && video.HasFrame && video.Opacity > 0.01);
            void VideoOnly(string step)
            {
                Assert.True(FrameShown(), step + ": a frame of the video is up");
                Assert.False(PortraitShown(), step + ": the round picture is over the video");
            }
            void PictureOnly(string step)
            {
                Assert.True(page.ShowsArtistPicture, step);
                Assert.False(page.HasArtistVideo, step);
                Assert.Null(still.Source);
                Assert.False(video.IsVisible, step);
                Assert.False(FrameShown(), step + ": a frame of the video stayed");
                Assert.Equal(1, stills.Opacity);
                Assert.True(PortraitShown(), step + ": the round picture is back");
                Assert.Equal(1, portrait.Opacity);
            }
            async Task PlayAgain(int frame)
            {
                page.ShowsArtistVideo = true;
                await page.ArtistVideoTask;
                await Settle(100);
                video.PresentForTests(frames[frame]);
                await Settle(500);
                VideoOnly("playing");
            }

            video.PresentForTests(frames[0]);
            await Settle(500);
            VideoOnly("playing");

            // Held past the delay: the player goes, the still of its last frame is up, alone.
            view.OnHeroWindowActiveChanged(false);
            await Settle(500);
            Assert.True(page.IsArtistVideoParked);
            Assert.Equal(1, still.Opacity);
            VideoOnly("parked");
            // Shown again, before the restarted clip has a frame: still the still, alone.
            view.OnHeroWindowActiveChanged(true);
            await Settle(100);
            Assert.False(video.HasFrame);
            VideoOnly("shown again, no frame yet");
            // Picture at that moment.
            page.ShowsArtistPicture = true;
            await Settle(600);
            PictureOnly("Picture before the first frame");

            // Picture while parked, and the window coming back after it.
            await PlayAgain(1);
            view.OnHeroWindowActiveChanged(false);
            await Settle(500);
            VideoOnly("parked again");
            page.ShowsArtistPicture = true;
            await Settle(600);
            PictureOnly("Picture while parked");
            view.OnHeroWindowActiveChanged(true);
            await Settle(300);
            PictureOnly("shown again after that");

            // Picture while the still fades out over the restarted clip.
            await PlayAgain(2);
            view.OnHeroWindowActiveChanged(false);
            await Settle(500);
            view.OnHeroWindowActiveChanged(true);
            await Settle(50);
            video.PresentForTests(frames[0]);
            await Settle(100);
            VideoOnly("the still fading over the clip");
            page.ShowsArtistPicture = true;
            await Settle(700);
            PictureOnly("Picture during the still's fade");

            // And a plain switch while it plays.
            await PlayAgain(1);
            page.ShowsArtistPicture = true;
            await Settle(600);
            PictureOnly("Picture while playing");
            win.Close();
        }
        finally
        {
            ArtistDetailViewModel.ArtistVideoParkDelay = was;
        }
    }

    /// <summary>
    /// The hero yields its player to any other video backdrop (the lyrics page's video over the
    /// artist page): that hold went through VideoBackdrop's own priority list, which the page never
    /// saw, so a 2160p decoder (~1 GB) stayed for as long as the lyrics page was open. The About
    /// pop-up covers the page like Settings and parks it too.
    /// </summary>
    [AvaloniaFact]
    public async Task AHeroYieldingToALyricsVideo_OrUnderTheAboutPopUp_IsParkedToo_AndComesBack()
    {
        var was = ArtistDetailViewModel.ArtistVideoParkDelay;
        ArtistDetailViewModel.ArtistVideoParkDelay = TimeSpan.FromMilliseconds(100);
        var clip = Path.Combine(_dir, "lyrics-video.mp4");
        Directory.CreateDirectory(_dir);
        File.WriteAllBytes(clip, new byte[10]);
        try
        {
            EnsureAppStyles();
            var (page, _, _) = await OpenAsync(ArtistVideoQualities.P2160);
            var view = new ArtistDetailView { DataContext = page };
            var win = new Window { Width = 1280, Height = 500, Content = view };
            win.Show();
            Dispatcher.UIThread.RunJobs();
            view.OnHeroWindowActiveChanged(true);
            page.StartArtistVideo();
            await page.ArtistVideoTask;
            Dispatcher.UIThread.RunJobs();
            var video = view.FindControl<VideoBackdrop>("HeroVideo")!;
            var still = view.FindControl<Image>("HeroVideoStill")!;
            video.PresentForTests(ArtistVideoPerfProbeTests.Frames(64, 36)[0]);
            await Settle(300);

            // The lyrics page's video starts: the hero yields, and after the delay is parked.
            var lyrics = new VideoBackdrop { LogName = "Backdrop" };
            var lyricsWin = new Window { Width = 320, Height = 180, Content = lyrics };
            lyricsWin.Show();
            lyrics.Source = clip;
            await Settle(400);
            Assert.True(video.IsYielding || page.IsArtistVideoParked);
            Assert.True(page.IsArtistVideoParked);
            Assert.False(video.IsActive);
            Assert.NotNull(still.Source);
            await Settle(400); // parked stays parked while the lyrics video plays (no restart loop)
            Assert.True(page.IsArtistVideoParked);

            // The lyrics page closes: the hero plays again.
            lyricsWin.Close();
            await Settle(200);
            Assert.False(page.IsArtistVideoParked);
            Assert.True(video.IsActive);

            // The About pop-up covers the page as Settings does.
            video.PresentForTests(ArtistVideoPerfProbeTests.Frames(64, 36)[1]);
            await Settle(300);
            page.IsCovered = true;
            await Settle(400);
            Assert.True(page.IsArtistVideoParked);
            page.IsCovered = false;
            await Settle(100);
            Assert.False(page.IsArtistVideoParked);
            win.Close();
        }
        finally
        {
            ArtistDetailViewModel.ArtistVideoParkDelay = was;
        }
    }

    // ── Leftover downloads ──

    /// <summary>A download cut off by a crash or a killed app left its ".part" behind: never
    /// counted in the cache's size, never trimmed, only Clear took it. One older than an hour (no
    /// download runs that long) goes with the next trim and at start-up; a fresh one is a
    /// download in progress and stays.</summary>
    [AvaloniaFact]
    public async Task StalePartFiles_GoWithTheTrimAndAtStartUp_ARunningDownloadsStays()
    {
        var cache = new AnimatedArtworkCache(_persistence, null, () => _clock);
        Directory.CreateDirectory(cache.Folder);
        string Part(string name, TimeSpan age)
        {
            var p = Path.Combine(cache.Folder, name);
            File.WriteAllBytes(p, new byte[50]);
            File.SetLastWriteTimeUtc(p, _clock - age);
            return p;
        }
        var stale = Part("artist_1.mp4.part", TimeSpan.FromHours(3));
        var staleShrink = Part("artist_2.shrink.part", TimeSpan.FromHours(2));
        var running = Part("artist_3.mp4.part", TimeSpan.FromMinutes(2));

        cache.Trim(long.MaxValue);
        Assert.False(File.Exists(stale));
        Assert.False(File.Exists(staleShrink));
        Assert.True(File.Exists(running));

        // Start-up: the Settings load sweeps them too (its cache runs on the real clock).
        File.SetLastWriteTimeUtc(running, DateTime.UtcNow - TimeSpan.FromMinutes(2));
        var leftover = Part("0b5e7f0e-0000-0000-0000-000000000000.mp4.part", TimeSpan.FromDays(1));
        var vm = new SettingsViewModel(_persistence, new FakeLibraryService(), new FakeHistoryLog());
        await vm.LoadAsync();
        for (var i = 0; i < 100 && File.Exists(leftover); i++) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
        Assert.False(File.Exists(leftover));
        Assert.True(File.Exists(running));
    }

    // ── The setting ──

    [AvaloniaFact]
    public async Task Setting_DefaultsToStandard_Persists_Resets_AndAnOldFileReadsAsStandard()
    {
        // A settings.json from before the setting: no key.
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(Path.Combine(_dir, "settings.json"), "{\"artistVideos\":true}");
        var vm = new SettingsViewModel(_persistence, new FakeLibraryService(), new FakeHistoryLog());
        await vm.LoadAsync();
        Assert.True(vm.ArtistVideos);
        Assert.Equal(ArtistVideoQualities.Standard, vm.ArtistVideoQuality);
        Assert.Equal(new[] { "Standard", "1080p", "2160p (Max)" }, vm.ArtistVideoQualityOptions.Select(o => o.Label));
        Assert.Same(vm.ArtistVideoQualityOptions[0], vm.SelectedArtistVideoQualityOption);

        vm.SelectedArtistVideoQualityOption = vm.ArtistVideoQualityOptions[2];
        vm.SelectedArtistVideoQualityOption = null; // a ComboBox rebuilding its items
        await vm.SaveAsync();
        Assert.Equal("2160p", (await _persistence.LoadSettingsAsync()).ArtistVideoQuality);
        // Per computer (its processor and memory pay for it): SharedDataFolderTests.
        Assert.Contains(nameof(AppSettings.ArtistVideoQuality), PersistenceService.ComputerLocalSettings);

        var reloaded = new SettingsViewModel(_persistence, new FakeLibraryService(), new FakeHistoryLog());
        await reloaded.LoadAsync();
        Assert.Equal("2160p", reloaded.ArtistVideoQuality);
        Assert.Same(reloaded.ArtistVideoQualityOptions[2], reloaded.SelectedArtistVideoQualityOption);
        Assert.Equal(AnimatedArtworkQualities.Default, reloaded.AnimatedArtworkQuality); // the covers' own setting untouched

        reloaded.ResetSettingsToDefaults(new AppSettings());
        Assert.Equal(ArtistVideoQualities.Standard, reloaded.ArtistVideoQuality);
    }

    [Theory]
    [InlineData(null, "standard")]
    [InlineData("", "standard")]
    [InlineData("4k", "standard")]
    [InlineData(" 1080P ", "1080p")]
    [InlineData("2160p", "2160p")]
    public void HandEditedSetting_Snaps(string? stored, string expected)
        => Assert.Equal(expected, ArtistVideoQualities.Normalize(stored));

    // ── The row ──

    [AvaloniaFact]
    public async Task TheRow_FoldsUnderTheArtistVideosSwitch_AndTheSearchFindsIt()
    {
        var vm = new SettingsViewModel(_persistence, new FakeLibraryService(), new FakeHistoryLog());
        await vm.LoadAsync();
        vm.EnableAnimatedCovers = true;
        vm.ArtistVideos = true;
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 720, Content = view };
        window.Show();
        // Layout B (owner 12-19): the row sits in Appearance › Moving artwork.
        vm.ShowSettingsTab(SettingsViewModel.TabAppearance, SettingsViewModel.SubAppearanceArtwork);
        Dispatcher.UIThread.RunJobs();

        var combo = view.FindControl<ComboBox>("ArtistVideoQualityCombo")!;
        static bool Shown(Control c)
        {
            for (ILogical? v = c; v != null; v = v.LogicalParent)
                if (v is Avalonia.Visual { IsVisible: false }) return false;
            return true;
        }
        void Settle(Func<bool> done)
        {
            for (var i = 0; i < 120 && !done(); i++)
            {
                Dispatcher.UIThread.RunJobs();
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            }
        }
        Settle(() => combo.ItemsSource != null);
        Assert.Same(vm.ArtistVideoQualityOptions, combo.ItemsSource);
        Assert.True(Shown(combo));
        var box = view.FindControl<TextBox>("SettingsSearchBox")!;
        foreach (var query in new[] { "video", "quality", "2160", "1080", "4K", "artist video quality" })
        {
            box.Text = query;
            Assert.Contains(view.SearchIndexForTests!.Query(query), e => e.Card.GetLogicalDescendants().Contains(combo));
        }
        box.Text = "";

        // The switch off: the row folds away (as Animated Artwork Quality under its switch), and
        // the search still finds the card by the row's words: the card's own switch opens the
        // fold (search-while-folded, 12-13).
        vm.ArtistVideos = false;
        Settle(() => !Shown(combo));
        Assert.False(Shown(combo));
        box.Text = "4K";
        Assert.Contains(view.SearchIndexForTests!.Query("4K"), e => e.Card.GetLogicalDescendants().Contains(combo));
        box.Text = "";
        vm.ArtistVideos = true;
        Settle(() => Shown(combo));

        combo.SelectedIndex = 1;
        Assert.Equal(ArtistVideoQualities.P1080, vm.ArtistVideoQuality);
    }

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(respond(request));
    }
}
