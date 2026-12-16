using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 11-29 (Halil, v1.7.4), the lyrics page's top pill:
/// "it should auto-hide when Noctis isn't hovered or active so the lyrics stay clean (especially
/// in fullscreen)", and "Wrong video?" is "definitely too big, even bigger than the two main,
/// actually used buttons. Making it a small icon button placed next to the pill instead of inside
/// it would look much cleaner" (his mock-up: the pill, and a round "?" beside it).
/// </summary>
public class MusicVideoChromeTests
{
    private const string StreamUrl = "https://rr1---sn-x.googlevideo.com/videoplayback?expire=1795679982&itag=137";

    // ── The state ──

    [Fact]
    public void Idle_HidesAfterTheIdleTime_AndNoTimerRunsWhileHidden()
    {
        var chrome = new IdleChrome(TimeSpan.FromSeconds(3));
        Assert.Equal(TimeSpan.FromSeconds(3), chrome.Wake(1_000, timerRunning: false));
        Assert.Null(chrome.Wake(2_000, timerRunning: true)); // moving the pointer restarts nothing
        Assert.Equal(TimeSpan.FromSeconds(1), chrome.Tick(4_000, held: false)); // 3 s after the last move
        Assert.True(chrome.IsShown);
        Assert.Null(chrome.Tick(5_000, held: false));
        Assert.False(chrome.IsShown);
        Assert.Null(chrome.Tick(9_000, held: false)); // hidden: no next tick
        Assert.Equal(TimeSpan.FromSeconds(3), chrome.Wake(10_000, timerRunning: false));
        Assert.True(chrome.IsShown);
    }

    [Fact]
    public void Idle_StaysWhileHoveredOrFocused_ThenCountsFromThere()
    {
        var chrome = new IdleChrome(TimeSpan.FromSeconds(3));
        chrome.Wake(0, false);
        Assert.Equal(TimeSpan.FromSeconds(3), chrome.Tick(10_000, held: true));
        Assert.True(chrome.IsShown);
        Assert.Equal(TimeSpan.FromSeconds(1), chrome.Tick(12_000, held: false));
        Assert.Null(chrome.Tick(13_000, held: false));
        Assert.False(chrome.IsShown);
    }

    [Fact]
    public void LeavingOrGoingInactive_HidesAtOnce_ExceptLeavingWithKeyboardFocus()
    {
        var chrome = new IdleChrome();
        chrome.Wake(0, false);
        chrome.PointerLeft(hasKeyboardFocus: true);
        Assert.True(chrome.IsShown);
        chrome.PointerLeft(hasKeyboardFocus: false);
        Assert.False(chrome.IsShown);

        chrome.Wake(0, false);
        chrome.Deactivated();
        Assert.False(chrome.IsShown);
    }

    // ── The page ──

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

    internal static (Window Window, LyricsView View, PlayerViewModel Player) Mount(double width = 1400, double height = 850, double interfaceSize = 1)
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
        // Interface Size scales the window's content (UiScaleHost is a LayoutTransformControl).
        Control content = interfaceSize == 1 ? host
            : new LayoutTransformControl { LayoutTransform = new ScaleTransform(interfaceSize, interfaceSize), Child = host };
        var win = new Window { Width = width, Height = height, Content = content };
        win.Show();
        host.Content = vm;
        Pump();
        return (win, win.GetVisualDescendants().OfType<LyricsView>().Single(), player);
    }

    internal static void Pump()
    {
        for (var i = 0; i < 4; i++)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
    }

    /// <summary>A stream behind the lyrics, with its first picture: the switch comes with the
    /// picture, not the address (12-01 b, MusicVideoSwitchAfterPictureTests).</summary>
    internal static void Stream(LyricsView view, PlayerViewModel player)
    {
        player.CurrentMusicVideoPath = StreamUrl;
        player.IsStreamingMusicVideo = true;
        Pump();
        Picture(view, "MusicVideoBackdrop");
    }

    /// <summary>The music video layer <paramref name="layer"/> shows its first frame (no decoder here).</summary>
    private static void Picture(LyricsView view, string layer)
    {
        view.FindControl<VideoBackdrop>(layer)!.PresentForTests(
            new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(16, 9), new Vector(96, 96),
                Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul));
        Pump();
    }

    [AvaloniaFact]
    public void Switch_FadesAfterThePointerRests_AndComesBackOnMovement()
    {
        var (win, view, player) = Mount();
        try
        {
            var now = 0L;
            view.ChromeNowMs = () => now;
            Stream(view, player);
            Assert.True(view.IsMusicVideoChromeShown);       // shows when it appears
            Assert.True(view.IsChromeTimerRunning);

            now += 3_100;
            view.FireChromeTimerForTests();
            Assert.False(view.IsMusicVideoChromeShown);
            Assert.False(view.IsChromeTimerRunning);         // nothing runs while hidden
            Assert.True(view.FindControl<Border>("MusicVideoSwitch")!.IsVisible); // faded, still reachable

            win.MouseMove(new Point(700, 400));
            Pump();
            Assert.True(view.IsMusicVideoChromeShown);
            Assert.True(view.IsChromeTimerRunning);

            view.DeactivateWindowForTests();
            Assert.False(view.IsMusicVideoChromeShown);       // window inactive: at once

            win.MouseMove(new Point(710, 400));
            Pump();
            view.PointerLeftForTests();
            Assert.False(view.IsMusicVideoChromeShown);       // pointer left the page: at once
        }
        finally { win.Close(); }
    }

    [AvaloniaFact]
    public void Switch_StaysWhileItHasKeyboardFocus_AndTabBringsItBack()
    {
        var (win, view, player) = Mount();
        try
        {
            var now = 0L;
            view.ChromeNowMs = () => now;
            Stream(view, player);
            now += 3_100;
            view.FireChromeTimerForTests();
            Assert.False(view.IsMusicVideoChromeShown);

            var audio = view.FindControl<Border>("MusicVideoSwitch")!.GetVisualDescendants().OfType<Button>().First();
            audio.Focus(NavigationMethod.Tab);
            Pump();
            Assert.True(view.IsMusicVideoChromeShown);

            now += 10_000;
            view.FireChromeTimerForTests();
            Assert.True(view.IsMusicVideoChromeShown);       // focused: stays
            view.PointerLeftForTests();
            Assert.True(view.IsMusicVideoChromeShown);       // keyboard user: leaving does not hide it
        }
        finally { win.Close(); }
    }

    /// <summary>Lead, 12-01: the faded switch still took clicks; a tap or the first click on an
    /// inactive window (no move first) switched Audio / Video on a control nobody could see.</summary>
    [AvaloniaFact]
    public void HiddenSwitch_TakesNoPointer_ButTabStillReachesIt()
    {
        var (win, view, player) = Mount();
        try
        {
            var now = 0L;
            view.ChromeNowMs = () => now;
            Stream(view, player);
            var video = view.FindControl<Border>("MusicVideoSwitch")!.GetVisualDescendants().OfType<Button>().ElementAt(1);
            var centre = video.TranslatePoint(new Point(video.Bounds.Width / 2, video.Bounds.Height / 2), view)!.Value;
            Assert.Same(video, Hit(view, centre));

            now += 3_100;
            view.FireChromeTimerForTests();
            Assert.False(view.IsMusicVideoChromeShown);
            Assert.NotSame(video, Hit(view, centre));
            Assert.Null(Hit(view, view.FindControl<Button>("WrongMusicVideoButton")!.TranslatePoint(new Point(5, 5), view)!.Value) as Button);

            video.Focus(NavigationMethod.Tab);
            Pump();
            Assert.True(view.IsMusicVideoChromeShown);
            Assert.Same(video, Hit(view, centre));
        }
        finally { win.Close(); }
    }

    /// <summary>12-01 b: a mouse click on Audio or Video leaves that segment focused, and the
    /// focus held the switch on screen for good (no fade on rest, none on leaving the page), so
    /// after the first switch to Video it never hid again. Only keyboard focus holds it.</summary>
    [AvaloniaTheory]
    [InlineData(0)]
    [InlineData(1)]
    public void ClickedSegment_DoesNotHoldTheSwitch_OnceThePointerRests(int segment)
    {
        var (win, view, player) = Mount();
        try
        {
            var now = 0L;
            view.ChromeNowMs = () => now;
            Stream(view, player);
            var button = view.FindControl<Border>("MusicVideoSwitch")!.GetVisualDescendants().OfType<Button>().ElementAt(segment);
            var centre = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), win)!.Value;
            win.MouseMove(centre);
            win.MouseDown(centre, MouseButton.Left);
            win.MouseUp(centre, MouseButton.Left);
            Pump();
            Assert.Equal(segment == 1, player.IsWatchingMusicVideo);
            Assert.True(view.FindControl<Grid>("MusicVideoChrome")!.IsKeyboardFocusWithin); // the click focused it

            // The pointer goes to the middle of the page and rests there.
            win.MouseMove(new Point(700, 500));
            Pump();
            now += 3_100;
            view.FireChromeTimerForTests();
            Assert.False(view.IsMusicVideoChromeShown);

            // And leaving the page hides it at once, as without the click.
            win.MouseMove(new Point(700, 500));
            Pump();
            Assert.True(view.IsMusicVideoChromeShown);
            view.PointerLeftForTests();
            Assert.False(view.IsMusicVideoChromeShown);
        }
        finally { win.Close(); }
    }

    /// <summary>12-01 b: with Noctis inactive (another app in front, the lyrics full screen on a
    /// second monitor) each song with a video brought the switch back for 3 s over the lyrics.
    /// It appears hidden then, and the first pointer movement over the page shows it.</summary>
    [AvaloniaFact]
    public void NextSongsVideo_InAnInactiveWindow_StaysHidden_UntilThePointerMoves()
    {
        var (win, view, player) = Mount();
        try
        {
            var now = 0L;
            var active = true;
            view.ChromeNowMs = () => now;
            view.ChromeWindowIsActive = () => active;
            Stream(view, player);
            Assert.True(view.IsMusicVideoChromeShown);

            active = false;  // another window takes the focus
            view.DeactivateWindowForTests();
            Assert.False(view.IsMusicVideoChromeShown);

            // Next song: no video, then one.
            player.IsStreamingMusicVideo = false;
            player.CurrentMusicVideoPath = null;
            Pump();
            Stream(view, player);
            Assert.False(view.IsMusicVideoChromeShown);
            Assert.False(view.IsChromeTimerRunning);

            win.MouseMove(new Point(700, 400));
            Pump();
            Assert.True(view.IsMusicVideoChromeShown);
        }
        finally { win.Close(); }
    }

    /// <summary>12-01 b: in the narrow layout (a page under 900 px: a small window, or 200 %
    /// Interface Size on a 1080p screen) the header row sits at the page's top and the switch
    /// with its round buttons was drawn over the song's title. The header now starts below the
    /// switch while the song has a video, and goes back up without one.</summary>
    [AvaloniaTheory]
    [InlineData(700)]
    [InlineData(860)]
    public void NarrowLayout_TheHeaderStartsBelowTheSwitch(double width)
    {
        var (win, view, player) = Mount(width);
        try
        {
            var title = view.FindControl<Control>("TitleMarquee")!;
            var cover = view.FindControl<Border>("AlbumArtBorder")!;
            var before = cover.TranslatePoint(default, view)!.Value.Y;
            Stream(view, player);
            var pill = view.FindControl<Border>("MusicVideoSwitch")!;
            var pillBottom = pill.TranslatePoint(new Point(0, pill.Bounds.Height), view)!.Value.Y;
            Assert.True(pillBottom > 0);
            Assert.True(title.TranslatePoint(default, view)!.Value.Y >= pillBottom,
                $"title top {title.TranslatePoint(default, view)} above the switch's bottom {pillBottom}");
            Assert.True(cover.TranslatePoint(default, view)!.Value.Y >= pillBottom);

            player.IsStreamingMusicVideo = false;
            player.CurrentMusicVideoPath = null;
            Pump();
            Assert.Equal(before, cover.TranslatePoint(default, view)!.Value.Y, 0.5);
        }
        finally { win.Close(); }
    }

    /// <summary>12-13: the wide layout in a short window (960 x 560): the cover stack is taller
    /// than the page, so it began at the panel's 42 px top padding, 6 px under the switch's
    /// bottom (48). The cover now starts below the switch while the song has a video, and goes
    /// back without one.</summary>
    [AvaloniaTheory]
    [InlineData(960, 560)]
    [InlineData(1100, 600)]
    [InlineData(1400, 850)]
    public void WideShortWindow_TheCoverStartsBelowTheSwitch(double width, double height)
    {
        var (win, view, player) = Mount(width, height);
        try
        {
            var cover = view.FindControl<Border>("AlbumArtBorder")!;
            var before = cover.TranslatePoint(default, view)!.Value.Y;
            Stream(view, player);
            var pill = view.FindControl<Border>("MusicVideoSwitch")!;
            var pillBottom = pill.TranslatePoint(new Point(0, pill.Bounds.Height), view)!.Value.Y;
            var coverTop = cover.TranslatePoint(default, view)!.Value.Y;
            File.AppendAllText(Path.Combine(Path.GetTempPath(), "ui13_measure.txt"),
                $"lyrics {width}x{height}: switch bottom {pillBottom}, cover top {coverTop} (no video {before})\n");
            Assert.True(pillBottom > 0);
            Assert.True(coverTop >= pillBottom, $"cover top {coverTop} above the switch's bottom {pillBottom}");

            player.IsStreamingMusicVideo = false;
            player.CurrentMusicVideoPath = null;
            Pump();
            Assert.Equal(before, cover.TranslatePoint(default, view)!.Value.Y, 0.5);
        }
        finally { win.Close(); }
    }

    private static Button? Hit(LyricsView view, Point at) =>
        (view.InputHitTest(at) as Visual)?.FindAncestorOfType<Button>(includeSelf: true);

    [AvaloniaFact]
    public void NoMusicVideo_NoTimer()
    {
        var (win, view, player) = Mount();
        try
        {
            win.MouseMove(new Point(700, 400));
            Pump();
            Assert.False(view.IsChromeTimerRunning);
            Stream(view, player);
            Assert.True(view.IsChromeTimerRunning);
            player.IsStreamingMusicVideo = false;
            player.CurrentMusicVideoPath = null;
            Pump();
            Assert.False(view.IsChromeTimerRunning);
        }
        finally { win.Close(); }
    }

    /// <summary>Real-rendering PNGs of the switch with and without the round button, at 100 %
    /// and 200 % (Interface Size), for looking at (NOCTIS_TEST_SKIA=1, NOCTIS_SHOTS_DIR).</summary>
    [AvaloniaFact]
    public void Shots_SwitchAndWrongVideo()
    {
        if (!HeadlessTestApp.RealRendering) Assert.Skip("needs real Skia rendering (NOCTIS_TEST_SKIA=1)");
        var dir = Environment.GetEnvironmentVariable("NOCTIS_SHOTS_DIR") is { Length: > 0 } d ? d : Path.Combine(Path.GetTempPath(), "noctis-mvchrome-shots");
        Directory.CreateDirectory(dir);
        var app = Application.Current!;
        if (!app.Resources.TryGetResource("PageLineQuestion", null, out _))
        {
            app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
            app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/IconsPages.axaml") });
        }
        foreach (var language in new[] { "en", "ja" })
        foreach (var scale in new[] { 1.0, 2.0 })
        {
            Loc.Instance.SetCulture(language);
            var (win, view, player) = Mount(1000);
            try
            {
                var host = (Control)win.Content!;
                win.Content = null;
                var root = new LayoutTransformControl { LayoutTransform = new ScaleTransform(scale, scale), Child = host };
                win.Width = 1000 * scale; win.Height = 850 * scale;
                win.Background = Brushes.DimGray;
                win.Content = root;
                Pump();
                player.CurrentMusicVideoPath = @"C:\Music\song.mp4";
                Pump();
                Picture(view, "MusicVideo");
                win.CaptureRenderedFrame()!.Save(Path.Combine(dir, $"{language}-{scale * 100:0}-local.png"));
                Stream(view, player);
                win.CaptureRenderedFrame()!.Save(Path.Combine(dir, $"{language}-{scale * 100:0}-stream.png"));
            }
            finally
            {
                win.Close();
                Loc.Instance.SetCulture("en");
            }
        }
    }

    /// <summary>The round button sits beside the switch, as tall as it, outside it, and the
    /// switch does not move when the button comes or goes, in every language.</summary>
    [AvaloniaTheory]
    [InlineData("en")]
    [InlineData("de")]
    [InlineData("es")]
    [InlineData("fr")]
    [InlineData("ja")]
    [InlineData("ko")]
    [InlineData("ru")]
    [InlineData("tr")]
    [InlineData("zh-Hans")]
    [InlineData("zh-Hant")]
    [InlineData("ar")]
    [InlineData("nl")]
    public void WrongVideo_IsARoundButtonBesideTheSwitch_InEveryLanguage(string language)
    {
        Loc.Instance.SetCulture(language);
        var (win, view, player) = Mount(1000);
        try
        {
            var pill = view.FindControl<Border>("MusicVideoSwitch")!;
            var wrong = view.FindControl<Button>("WrongMusicVideoButton")!;
            Assert.DoesNotContain(wrong, pill.GetVisualDescendants()); // not a third segment

            // A local clip: the switch alone.
            player.CurrentMusicVideoPath = @"C:\Music\song.mp4";
            Pump();
            Picture(view, "MusicVideo");
            Assert.False(wrong.IsVisible);
            var alone = pill.TranslatePoint(default, view)!.Value;
            var size = pill.Bounds.Size;
            Assert.Equal(view.Bounds.Width / 2, alone.X + size.Width / 2, 0.5); // centred

            // A stream: the button appears; the switch stays exactly where it was.
            Stream(view, player);
            Assert.True(wrong.IsVisible);
            Assert.Equal(alone, pill.TranslatePoint(default, view)!.Value);
            Assert.Equal(size, pill.Bounds.Size);
            Assert.Equal(size.Height, wrong.Bounds.Height, 0.5);
            Assert.Equal(wrong.Bounds.Height, wrong.Bounds.Width, 0.5);  // round
            Assert.True(wrong.Bounds.Width < size.Width / 2);             // smaller than either segment pair half
            var at = wrong.TranslatePoint(default, view)!.Value;
            Assert.Equal(alone.X + size.Width + 6, at.X, 0.5);            // just right of the switch
            Assert.Equal(alone.Y, at.Y, 0.5);
            Assert.True(at.X + wrong.Bounds.Width <= view.Bounds.Width);
            Assert.Equal(Loc.T("Lyrics.WrongVideo"), Avalonia.Automation.AutomationProperties.GetName(wrong));
            Assert.Equal(Loc.T("Lyrics.WrongVideoTip"), ToolTip.GetTip(wrong));
        }
        finally
        {
            win.Close();
            Loc.Instance.SetCulture("en");
        }
    }
}
