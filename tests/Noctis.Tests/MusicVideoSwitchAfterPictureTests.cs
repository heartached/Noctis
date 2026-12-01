using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 11-29 (Halil): "There's a noticeable moment where it seems to find one, then fails to
/// load it properly and causes the lyrics page to kind of reload." The Audio / Video switch, its
/// round buttons, the clear band of the lyrics' edge mask and the narrow header's room for them
/// came with the stream's address, before any picture: a stream that never played (403, a hung
/// upstream: 36 s with the switch up and no picture, measured 12-01 b) put them up and took them
/// down again, and each of the three retries did it once more. They now follow "the song's music
/// video has shown a picture": a failed load and its retries show nothing at all, and once shown
/// they stay through the Audio / Video hand-over, a refreshed address or a new quality of the
/// same song's video, a seek or a pause, and the page leaving and coming back.
/// </summary>
public class MusicVideoSwitchAfterPictureTests
{
    private const string StreamUrl = "https://rr1---sn-x.googlevideo.com/videoplayback?expire=1795679982&itag=137";
    private const string RefreshedUrl = "https://rr2---sn-y.googlevideo.com/videoplayback?expire=1795690000&itag=137";

    private sealed class StubLrcLib : ILrcLibService
    {
        public Task<LrcLibResult?> GetLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
        public Task<List<LrcLibResult>> SearchLyricsAsync(string artist, string trackName, CancellationToken ct = default)
            => Task.FromResult(new List<LrcLibResult>());
    }

    private sealed class StubNetEase : INetEaseService
    {
        public Task<LrcLibResult?> SearchLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
    }

    private static (Window Window, ContentControl Host, LyricsView View, LyricsViewModel Vm, PlayerViewModel Player) Mount(double width = 1400)
    {
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService())
        {
            LyricsCenterWhenNoLyrics = false,
            MusicVideosEnabled = true,
        };
        player.CurrentTrack = new Track { Title = "Probe", Artist = "Test", Album = "Test" };
        var vm = new LyricsViewModel(player, new StubLrcLib(), new StubNetEase(), new MetadataService(),
            new TestPersistenceService(), new FakeLibraryService())
        {
            ShowLyricsSearchDialog = _ => Task.CompletedTask,
            ExtraLyricsSources = Array.Empty<Services.Lyrics.OnlineLyricsSource>(),
        };
        var host = new ContentControl();
        host.DataTemplates.Add(new CachedViewLocator(new Dictionary<Type, Func<Control>>
        {
            [typeof(LyricsViewModel)] = () => new LyricsView(),
        }));
        var win = new Window { Width = width, Height = 850, Content = host };
        win.Show();
        host.Content = vm;
        Pump();
        return (win, host, win.GetVisualDescendants().OfType<LyricsView>().Single(), vm, player);
    }

    private static void Pump()
    {
        for (var i = 0; i < 4; i++)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static WriteableBitmap Frame() =>
        new(new PixelSize(16, 9), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

    private static VideoBackdrop Layer(LyricsView view, string name) => view.FindControl<VideoBackdrop>(name)!;

    private static bool SwitchShows(LyricsView view) => view.FindControl<Border>("MusicVideoSwitch")!.IsEffectivelyVisible;

    private static void SetStream(PlayerViewModel player, string? url)
    {
        if (url == null) { player.CurrentMusicVideoPath = null; player.IsStreamingMusicVideo = false; }
        else { player.IsStreamingMusicVideo = true; player.CurrentMusicVideoPath = url; }
        Pump();
    }

    /// <summary>The lyrics' edge mask keeps a clear band at the page's top (the switch's room).</summary>
    private static bool BandReserved(LyricsView view)
    {
        var host = view.FindControl<Border>("LyricsContentHost")!;
        var mask = Assert.IsType<LinearGradientBrush>(host.OpacityMask);
        return mask.GradientStops.Count > 0 && mask.GradientStops[0].Color.A == 0
               && mask.GradientStops.Count > 1 && mask.GradientStops[1].Color.A == 0 && mask.GradientStops[1].Offset > 0;
    }

    [AvaloniaFact]
    public void AStreamThatNeverShowsAPicture_PutsNothingOnThePage_ThroughItsRetries()
    {
        var (win, _, view, _, player) = Mount();
        try
        {
            var bandBefore = BandReserved(view);
            // Found, failed, retried three times: no frame ever.
            foreach (var _ in Enumerable.Range(0, 4))
            {
                SetStream(player, StreamUrl);
                Assert.False(SwitchShows(view));
                Assert.False(view.FindControl<Button>("WrongMusicVideoButton")!.IsEffectivelyVisible);
                Assert.Equal(bandBefore, BandReserved(view));
                SetStream(player, null);
                Assert.False(SwitchShows(view));
            }

            // One that plays: with its first picture.
            SetStream(player, StreamUrl);
            Layer(view, "MusicVideoBackdrop").PresentForTests(Frame());
            Pump();
            Assert.True(SwitchShows(view));
            Assert.True(view.FindControl<Button>("WrongMusicVideoButton")!.IsEffectivelyVisible);
            Assert.True(view.IsMusicVideoChromeShown);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void NarrowLayout_TheHeaderMakesRoom_OnlyOnceThereIsAPicture()
    {
        var (win, _, view, _, player) = Mount(700);
        try
        {
            var cover = view.FindControl<Border>("AlbumArtBorder")!;
            var top = cover.TranslatePoint(default, view)!.Value.Y;
            SetStream(player, StreamUrl);
            Assert.Equal(top, cover.TranslatePoint(default, view)!.Value.Y, 0.5); // no jump for an address
            Layer(view, "MusicVideoBackdrop").PresentForTests(Frame());
            Pump();
            Assert.True(cover.TranslatePoint(default, view)!.Value.Y > top + 10);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void OnceShown_ItStays_ThroughTheHandOver_ARefresh_AndThePageComingBack()
    {
        var (win, host, view, vm, player) = Mount();
        try
        {
            SetStream(player, StreamUrl);
            Layer(view, "MusicVideoBackdrop").PresentForTests(Frame());
            Pump();
            Assert.True(SwitchShows(view));

            // Video: the full-size layer has no picture yet (5-40 ms live).
            player.ShowMusicVideoFullSizeCommand.Execute(null);
            Pump();
            Assert.False(Layer(view, "MusicVideoFullSize").HasFrame);
            Assert.True(SwitchShows(view));
            player.ShowMusicVideoAudioCommand.Execute(null);
            Pump();
            Assert.True(SwitchShows(view));

            // The same song's video at a new address (expiry refresh, another quality).
            SetStream(player, RefreshedUrl);
            Assert.True(SwitchShows(view));

            // The page leaves and comes back on the same video.
            host.Content = null;
            Pump();
            host.Content = vm;
            Pump();
            Assert.True(SwitchShows(view));

            // Next song: gone until its own video shows a picture.
            player.CurrentTrack = new Track { Title = "Next", Artist = "Test", Album = "Test" };
            SetStream(player, null);
            SetStream(player, StreamUrl);
            Assert.False(SwitchShows(view));
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void LocalClip_InTheCoverSlot_ShowsTheSwitch_WithItsPicture_ABackgroundVideoNever()
    {
        var (win, _, view, _, player) = Mount();
        try
        {
            // The user's lyrics background video is not a music video: never a switch.
            player.SetLyricsBackgroundSources(Path.Combine(Path.GetTempPath(), "noctis-missing-bg.mp4"), new Dictionary<string, string>());
            Pump();
            Layer(view, "MediaBackdrop").PresentForTests(Frame());
            Pump();
            Assert.False(SwitchShows(view));

            player.CurrentMusicVideoPath = Path.Combine(Path.GetTempPath(), "noctis-missing-clip.mp4");
            Pump();
            Assert.True(player.ShowsMusicVideoInCover);
            Assert.False(SwitchShows(view));
            Layer(view, "MusicVideo").PresentForTests(Frame());
            Pump();
            Assert.True(SwitchShows(view));
        }
        finally { win.Close(); }
    }
}
