using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 11-29 (Halil, v1.7.4): "the MV should always override the flowing lyrics background,
/// the two seem like they clash sometimes". The flowing layer was parked the moment a music
/// video layer was switched on, before the video had a picture (a stream takes seconds to open):
/// the moving cover stopped, the video layer's scrim darkened the still cover, and only then did
/// the video cut in; a failed stream and each track change went back through the same still
/// state. A clip in the cover slot left the flowing layer running under it all song. Now a video
/// layer fades in with its first frame over the still-moving cover, and the flowing layer parks
/// when that fade is done; it comes back at once when the video goes.
/// </summary>
public class MusicVideoFlowingClashTests
{
    private const string StreamUrl = "https://rr1---sn-x.googlevideo.com/videoplayback?expire=1795679982&itag=137";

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

    private static (Window Window, LyricsView View, PlayerViewModel Player) Mount(string style, bool flowing = true)
    {
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService())
        {
            LyricsCenterWhenNoLyrics = false,
            MusicVideosEnabled = true,
            LyricsFlowingLightEnabled = flowing,
            LyricsFlowingStyle = style,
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
        var win = new Window { Width = 1400, Height = 850, Content = host };
        win.Show();
        host.Content = vm;
        Pump();
        return (win, win.GetVisualDescendants().OfType<LyricsView>().Single(), player);
    }

    private static void Pump()
    {
        for (var i = 0; i < 4; i++) Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Real time passes (the fade-in's one-shot timer), the dispatcher keeps running.</summary>
    private static async Task PumpFor(int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }
        Pump();
    }

    private static WriteableBitmap Frame() =>
        new(new PixelSize(16, 9), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);

    private static T Find<T>(LyricsView view, string name) where T : Control => view.FindControl<T>(name)!;

    /// <summary>The built-in Drift layers are on and their animator runs.</summary>
    private static bool DriftRuns(LyricsView view) => Find<Panel>(view, "FlowLayerHost").IsVisible;

    [AvaloniaFact]
    public async Task StreamArrivingLate_TheCoverKeepsFlowing_UntilTheVideoHasFadedIn()
    {
        var (win, view, player) = Mount(FlowingStyles.Drift);
        try
        {
            var layer = Find<Grid>(view, "MusicVideoBackdropLayer");
            Assert.True(DriftRuns(view));

            // The stream URL is known, no picture yet: nothing of the video shows, the cover moves on.
            player.CurrentMusicVideoPath = StreamUrl;
            player.IsStreamingMusicVideo = true;
            Pump();
            Assert.True(layer.IsVisible);
            Assert.Equal(0, layer.Opacity);
            Assert.True(DriftRuns(view));
            Assert.False(view.VideoCoversPage);

            // First frame: the video (and its scrim) fade in over the still-moving cover...
            Find<VideoBackdrop>(view, "MusicVideoBackdrop").PresentForTests(Frame());
            Pump();
            Assert.True(DriftRuns(view));
            Assert.False(view.VideoCoversPage);

            // ...and once faded in, the flowing layer is parked.
            await PumpFor((int)LyricsView.VideoFadeIn.TotalMilliseconds + 150);
            Assert.Equal(1, layer.Opacity, 3);
            Assert.True(view.VideoCoversPage);
            Assert.False(DriftRuns(view));

            // The stream breaks (MusicVideoStreamFailed drops the URL): the cover flows again at
            // once, and the next picture fades in from nothing again.
            player.IsStreamingMusicVideo = false;
            player.CurrentMusicVideoPath = null;
            Pump();
            Assert.True(DriftRuns(view));
            Assert.False(view.VideoCoversPage);
            Assert.Equal(0, layer.Opacity);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task Kawarp_IsParked_UnderAVideoWithAPicture_AndBack_WhenItGoes()
    {
        var (win, view, player) = Mount(FlowingStyles.Kawarp);
        try
        {
            var kawarp = Find<KawarpBackground>(view, "KawarpLayer");
            Assert.True(kawarp.IsVisible && kawarp.IsActive);

            player.CurrentMusicVideoPath = StreamUrl;
            player.IsStreamingMusicVideo = true;
            Pump();
            Assert.True(kawarp.IsVisible && kawarp.IsActive); // no picture yet

            Find<VideoBackdrop>(view, "MusicVideoBackdrop").PresentForTests(Frame());
            await PumpFor((int)LyricsView.VideoFadeIn.TotalMilliseconds + 150);
            Assert.False(kawarp.IsVisible);
            Assert.False(kawarp.IsActive);

            // Track change: the old song's video goes before the next one is looked up.
            player.IsStreamingMusicVideo = false;
            player.CurrentMusicVideoPath = null;
            Pump();
            Assert.True(kawarp.IsVisible && kawarp.IsActive);
        }
        finally { win.Close(); }
    }

    /// <summary>12-01 b: Kawarp (and a plugin layer) paint opaquely (KawarpBackground clears to
    /// black) and sat above the video layers in the page's stack, so a video fading in under a
    /// still-running Kawarp could not be seen until Kawarp was parked at the end of the fade, and
    /// then cut in. Every flowing layer now sits below every video layer.</summary>
    [AvaloniaFact]
    public void FlowingLayers_DrawBelowEveryVideoLayer()
    {
        var (win, view, _) = Mount(FlowingStyles.Kawarp);
        try
        {
            var grid = Find<Grid>(view, "MainLayoutGrid");
            int Order(string name)
            {
                var c = Find<Control>(view, name);
                Assert.Same(grid, c.Parent);
                // Same ZIndex: document order decides which draws on top.
                return c.ZIndex * 10_000 + grid.Children.IndexOf(c);
            }
            foreach (var flowing in new[] { "KawarpLayer", "PluginLayerHost", "LyricsBlurBackdrop" })
            foreach (var video in new[] { "LyricsMediaBackdrop", "MusicVideoBackdropLayer" })
                Assert.True(Order(flowing) < Order(video), $"{flowing} draws over {video}");
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public async Task ClipInTheCoverSlot_ParksTheFlowingBackground_WhileItShows()
    {
        // Before: the flowing layer ran under a cover-slot clip for the whole song.
        var (win, view, player) = Mount(FlowingStyles.Drift);
        try
        {
            player.CurrentMusicVideoPath = Path.Combine(Path.GetTempPath(), "noctis-missing-clip.mp4");
            Pump();
            Assert.True(player.ShowsMusicVideoInCover);
            Assert.True(DriftRuns(view));

            Find<VideoBackdrop>(view, "MusicVideo").PresentForTests(Frame());
            await PumpFor((int)LyricsView.VideoFadeIn.TotalMilliseconds + 150);
            Assert.False(DriftRuns(view));

            player.CurrentMusicVideoPath = null;
            Pump();
            Assert.True(DriftRuns(view));
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void FullSize_ParksTheFlowingBackground_AtOnce()
    {
        // The full-size player is an opaque black layer: nothing under it can be seen.
        var (win, view, player) = Mount(FlowingStyles.Drift);
        try
        {
            player.CurrentMusicVideoPath = StreamUrl;
            player.IsStreamingMusicVideo = true;
            player.ShowMusicVideoFullSizeCommand.Execute(null);
            Pump();
            Assert.False(DriftRuns(view));
            Assert.True(view.VideoCoversPage);
        }
        finally { win.Close(); }
    }

    /// <summary>Lead, 12-01: with Flowing Lyrics Background OFF (the default) no video layer ever
    /// showed: the layer sync sat behind a short-circuit on the flowing setting, and the layers
    /// start at opacity 0. Every layer, flowing off: in with its first frame, out when it goes.</summary>
    [AvaloniaTheory]
    [InlineData("background")]
    [InlineData("behind")]
    [InlineData("stream")]
    public async Task FlowingOff_EveryVideoLayer_FadesInWithItsFirstFrame_AndGoesWithIt(string kind)
    {
        var (win, view, player) = Mount(FlowingStyles.Drift, flowing: false);
        try
        {
            var clip = Path.Combine(Path.GetTempPath(), "noctis-missing-clip.mp4");
            Grid layer;
            VideoBackdrop video;
            switch (kind)
            {
                case "background":
                    player.SetLyricsBackgroundSources(clip, new Dictionary<string, string>());
                    layer = Find<Grid>(view, "LyricsMediaBackdrop");
                    video = Find<VideoBackdrop>(view, "MediaBackdrop");
                    break;
                case "behind":
                    player.MusicVideoAsBackground = true;
                    player.CurrentMusicVideoPath = clip;
                    layer = Find<Grid>(view, "MusicVideoBackdropLayer");
                    video = Find<VideoBackdrop>(view, "MusicVideoBackdrop");
                    break;
                default:
                    player.CurrentMusicVideoPath = StreamUrl;
                    player.IsStreamingMusicVideo = true;
                    layer = Find<Grid>(view, "MusicVideoBackdropLayer");
                    video = Find<VideoBackdrop>(view, "MusicVideoBackdrop");
                    break;
            }
            Pump();
            Assert.True(layer.IsVisible);
            Assert.Equal(0, layer.Opacity); // nothing before a picture

            video.PresentForTests(Frame());
            await PumpFor((int)LyricsView.VideoFadeIn.TotalMilliseconds + 150);
            Assert.Equal(1, layer.Opacity, 3);
            Assert.True(view.VideoCoversPage);

            if (kind == "background") player.SetLyricsBackgroundSources("", new Dictionary<string, string>());
            else { player.IsStreamingMusicVideo = false; player.CurrentMusicVideoPath = null; }
            Pump();
            Assert.Equal(0, layer.Opacity);
            Assert.False(view.VideoCoversPage);
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void BackgroundVideoThatNeverShows_LeavesTheCoverFlowing()
    {
        // Before: any background video path parked the flowing layer, even one that never
        // produced a picture (a file that cannot be decoded): the page stood still all song.
        var (win, view, player) = Mount(FlowingStyles.Drift);
        try
        {
            player.SetLyricsBackgroundSources(Path.Combine(Path.GetTempPath(), "noctis-missing-bg.mp4"),
                new Dictionary<string, string>());
            Pump();
            Assert.True(player.ShowsLyricsBackgroundMedia);
            Assert.Equal(0, Find<Grid>(view, "LyricsMediaBackdrop").Opacity);
            Assert.True(DriftRuns(view));
        }
        finally { win.Close(); }
    }
}
