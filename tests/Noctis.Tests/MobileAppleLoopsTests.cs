using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Noctis.Mobile.Services;
using Noctis.Mobile.Services.Account;
using Noctis.Mobile.ViewModels;
using Noctis.Mobile.Views;
using Noctis.Models;
using Noctis.Services;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-14: the phone fetches Apple Music's animated covers for its own albums itself, with the
/// desktop's lookup (clear matches only, the album's own cover compared with the store's), only as
/// Settings › Animated Covers allows (Wi-Fi Only: unmetered networks), into the bounded loop cache;
/// and the album page plays the loop over its still cover only while the page is on top, at the
/// top, uncovered and the app in front. Apple is stubbed (AnimatedArtworkChooserTests.Apple).
/// </summary>
public class MobileAppleLoopsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "phone-apple-" + Guid.NewGuid().ToString("N"));
    private DateTime _now = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    public MobileAppleLoopsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static readonly SKColor Red = new(225, 10, 10), DarkRed = new(70, 0, 0);
    private static readonly SKColor Pale = new(215, 205, 215), Skin = new(190, 140, 120);

    // A cover-like picture (CoverLikenessTests' shape): a background, a darker figure, a light patch.
    private static byte[] Picture(SKColor background, SKColor figure, int size = 300)
    {
        using var bitmap = new SKBitmap(size, size);
        using (var canvas = new SKCanvas(bitmap))
        using (var paint = new SKPaint { IsAntialias = true })
        {
            canvas.Clear(background);
            paint.Color = figure;
            canvas.DrawOval(size * 0.35f, size * 0.6f, size * 0.25f, size * 0.3f, paint);
            paint.Color = new SKColor(230, 220, 210);
            canvas.DrawRect(size * 0.6f, size * 0.15f, size * 0.2f, size * 0.15f, paint);
        }
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    /// <summary>Apple's "Short n' Sweet" surfaces, every store picture (covers, the loop's still) a red one.</summary>
    private static HttpClient Http(AnimatedArtworkChooserTests.Apple apple)
    {
        var storePicture = Picture(Red, DarkRed);
        return new HttpClient(new AnimatedArtworkChooserTests.StubHandler(async req =>
        {
            var url = req.RequestUri!.ToString();
            if (url.StartsWith("https://is1-ssl.mzstatic.com/image/thumb/", StringComparison.Ordinal))
            {
                apple.Requests.Enqueue(url);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(storePicture) };
            }
            return await apple.Respond(req);
        }));
    }

    private AnimatedCoverCache Cache() => new(Path.Combine(_dir, "cache"), now: () => _now);

    private AppleMusicLoops Loops(AnimatedArtworkChooserTests.Apple apple) =>
        new(AnimatedArtworkBulkService.LookupOnly(new ITunesArtworkService(Http(apple))), Path.Combine(_dir, "cache", "apple_music_misses.json"),
            () => _now, (t, _) => { _now += t; return Task.CompletedTask; });

    private AnimatedCoverSource Source(AnimatedArtworkChooserTests.Apple apple, Func<bool> wifi, AnimatedCoverCache? cache = null) =>
        new(cache ?? Cache(), wifi, () => _now) { Apple = Loops(apple) };

    /// <summary>One of the phone's own songs of "Short n' Sweet", its cover file of the given colours.</summary>
    private Track Song(Guid album, SKColor background, SKColor figure)
    {
        var cover = Path.Combine(_dir, $"cover-{Guid.NewGuid():N}.jpg");
        File.WriteAllBytes(cover, Picture(background, figure, 600));
        return new Track
        {
            Id = Guid.NewGuid(), Title = "Taste", Album = "Short n' Sweet", AlbumArtist = "Sabrina Carpenter",
            Artist = "Sabrina Carpenter", AlbumId = album, Year = 2024, SourceType = SourceType.Local,
            FilePath = "content://x/taste", AlbumArtworkPath = cover,
        };
    }

    private static bool Downloaded(AnimatedArtworkChooserTests.Apple apple) =>
        apple.Requests.Any(u => u.EndsWith("_seg.mp4", StringComparison.Ordinal));

    // ── When the phone asks Apple ──

    [Fact]
    public async Task Off_AsksAppleNothing()
    {
        var apple = new AnimatedArtworkChooserTests.Apple();
        var source = Source(apple, () => true);

        Assert.Null(await source.ResolveAsync(Song(Guid.NewGuid(), Red, DarkRed), AnimatedCoversSetting.Off, CancellationToken.None));
        Assert.Empty(apple.Requests);
    }

    [Fact]
    public async Task WifiOnly_OnAMeteredNetwork_AsksNothing_OnWifi_DownloadsTheMatchIntoTheCache()
    {
        var apple = new AnimatedArtworkChooserTests.Apple();
        var wifi = false;
        var cache = Cache();
        var source = Source(apple, () => wifi, cache);
        var song = Song(Guid.NewGuid(), Red, DarkRed);

        Assert.Null(await source.ResolveAsync(song, AnimatedCoversSetting.WifiOnly, CancellationToken.None));
        Assert.Empty(apple.Requests);                                       // mobile data: not one request

        wifi = true;
        var path = await source.ResolveAsync(song, AnimatedCoversSetting.WifiOnly, CancellationToken.None);

        Assert.Equal(cache.PathFor(song.AlbumId), path);
        Assert.Equal("fake-mp4-bytesfake-mp4-bytes", File.ReadAllText(path!));
        Assert.True(Downloaded(apple));
        Assert.Contains(apple.Requests, u => u.EndsWith("_1080.m3u8", StringComparison.Ordinal));   // the desktop's default tier
        Assert.False(File.Exists(cache.PartPathFor(song.AlbumId)));
    }

    [Fact]
    public async Task Always_DownloadsOnMobileData()
    {
        var apple = new AnimatedArtworkChooserTests.Apple();
        var source = Source(apple, () => false);

        Assert.NotNull(await source.ResolveAsync(Song(Guid.NewGuid(), Red, DarkRed), AnimatedCoversSetting.Always, CancellationToken.None));
        Assert.True(Downloaded(apple));
    }

    [Fact]
    public async Task ASavedLoop_PlaysOffline_WithoutAskingAppleAgain()
    {
        var album = Guid.NewGuid();
        var first = new AnimatedArtworkChooserTests.Apple();
        var saved = await Source(first, () => true).ResolveAsync(Song(album, Red, DarkRed), AnimatedCoversSetting.WifiOnly, CancellationToken.None);
        Assert.NotNull(saved);

        // The next run, on mobile data: the saved loop, no request.
        var second = new AnimatedArtworkChooserTests.Apple();
        var again = await Source(second, () => false).ResolveAsync(Song(album, Red, DarkRed), AnimatedCoversSetting.WifiOnly, CancellationToken.None);

        Assert.Equal(saved, again);
        Assert.Empty(second.Requests);
    }

    /// <summary>The desktop's own-cover check: a store album whose pictures are clearly not the
    /// album's cover keeps its loop out, and Apple is not asked about the album again for two weeks.</summary>
    [Fact]
    public async Task AnotherCover_IsRefused_AndNotAskedAboutAgainForTwoWeeks()
    {
        var album = Guid.NewGuid();
        var apple = new AnimatedArtworkChooserTests.Apple();
        var cache = Cache();

        Assert.Null(await Source(apple, () => true, cache).ResolveAsync(Song(album, Pale, Skin), AnimatedCoversSetting.WifiOnly, CancellationToken.None));
        Assert.Contains(apple.Requests, u => u.StartsWith("https://is1-ssl.mzstatic.com/", StringComparison.Ordinal));   // compared
        Assert.False(Downloaded(apple));
        Assert.Null(cache.Get(album));

        var later = new AnimatedArtworkChooserTests.Apple();
        _now += TimeSpan.FromDays(13);
        Assert.Null(await Source(later, () => true, cache).ResolveAsync(Song(album, Pale, Skin), AnimatedCoversSetting.WifiOnly, CancellationToken.None));
        Assert.Empty(later.Requests);

        _now += TimeSpan.FromDays(2);
        Assert.Null(await Source(later, () => true, cache).ResolveAsync(Song(album, Pale, Skin), AnimatedCoversSetting.WifiOnly, CancellationToken.None));
        Assert.NotEmpty(later.Requests);                                    // two weeks on: asked again
    }

    [Fact]
    public async Task AComputersSong_IsNotLookedUpOnApple()
    {
        var apple = new AnimatedArtworkChooserTests.Apple();
        var source = new AnimatedCoverSource(Cache(), () => true, () => _now)
        {
            Apple = Loops(apple),
            IsComputerSong = _ => true,
            Fetch = (_, _, _, _) => Task.FromResult(new AnimatedCoverDownload(AnimatedCoverFetch.None, null)),
        };

        Assert.Null(await source.ResolveAsync(Song(Guid.NewGuid(), Red, DarkRed), AnimatedCoversSetting.Always, CancellationToken.None));
        Assert.Empty(apple.Requests);
    }

    // ── The album page ──

    private (MobileFixtures.Rig Rig, ShellViewModel Shell, Album Album, string Loop) AlbumRig()
    {
        var song = MobileFixtures.Song("Loop");
        var album = MobileFixtures.MakeAlbum("Motion", "Artist", song);
        var rig = MobileFixtures.MakeRig(new[] { song }, new[] { album });
        var loop = Path.Combine(_dir, "cover.mp4");
        File.WriteAllBytes(loop, new byte[] { 1 });
        var shell = new ShellViewModel(rig.Shell.Library, rig.Shell.Player, rig.Shell.Lyrics)
        {
            Marshal = x => x(),
            TintFactory = rig.Shell.TintFactory,
            AnimatedCoverSource = new AnimatedCoverSource(Cache(), () => false, () => _now) { FindSidecar = _ => loop },
        };
        return (rig, shell, album, loop);
    }

    [Fact]
    public async Task TheAlbumPage_LooksItsLoopUp_WhenOnTop_AndNotWithTheSettingOff()
    {
        var (rig, shell, album, loop) = AlbumRig();
        using var _ = rig;
        shell.AnimatedCovers = AnimatedCoversSetting.Off;
        shell.OpenAlbumCommand.Execute(album);
        var page = Assert.IsType<AlbumPageViewModel>(shell.CurrentPage);
        await page.MotionLookup;
        Assert.Null(page.MotionPath);

        shell.AnimatedCovers = AnimatedCoversSetting.WifiOnly;
        await page.MotionLookup;
        Assert.Equal(loop, page.MotionPath);

        shell.AnimatedCovers = AnimatedCoversSetting.Off;
        Assert.Null(page.MotionPath);
    }

    [AvaloniaFact]
    public async Task TheAlbumPagesCover_Moves_OnlyOnTopAtTheTopUncoveredAndInFront()
    {
        var (rig, shell, album, loop) = AlbumRig();
        using var _ = rig;
        var window = MobileFixtures.Mount(shell, out var view);
        shell.OpenAlbumCommand.Execute(album);
        var vm = Assert.IsType<AlbumPageViewModel>(shell.CurrentPage);
        await vm.MotionLookup;
        MobileFixtures.Land(window);
        var page = MobileFixtures.Find<AlbumPage>(MobileFixtures.PageView(view, vm));
        var cover = MobileFixtures.Named<AnimatedCoverView>(page, "MotionCover");

        Assert.Equal(loop, cover.Source);
        Assert.True(cover.IsSeen);
        Assert.Equal(0, cover.CornerShare);                                   // the full-bleed cover's square corners
        Assert.True(cover.Margin.Top > 0 && cover.Margin.Bottom > 0);        // under the floating buttons, above the title

        shell.IsNowPlayingOpen = true;
        Assert.False(cover.IsSeen);
        shell.IsNowPlayingOpen = false;
        Assert.True(cover.IsSeen);

        shell.IsSuspended = true;                                            // home, task switch, screen off
        Assert.False(cover.IsSeen);
        shell.IsSuspended = false;
        Assert.True(cover.IsSeen);

        // Scrolled: the native video does not follow the page, so it stays still.
        Assert.False(AlbumPage.IsMotionSeen(vm, scrollOffset: 40, held: false));
        Assert.False(AlbumPage.IsMotionSeen(vm, scrollOffset: 0, held: true));
        Assert.True(AlbumPage.IsMotionSeen(vm, scrollOffset: 0, held: false));

        // Another page over it: still at once; back on top: moving again.
        shell.Navigate(new AlbumPageViewModel(shell, album));
        Assert.False(cover.IsSeen);
        shell.GoBack();
        MobileFixtures.Land(window);
        Assert.True(cover.IsSeen);

        // Closed: nothing left to decode.
        shell.GoBack();
        MobileFixtures.Land(window);
        Assert.False(cover.IsSeen);
        window.Close();
    }
}
