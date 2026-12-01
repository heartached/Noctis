using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The lyrics page's Audio / Video switch with its round Wrong video? and Save buttons over a
/// song's lines, at several page widths and Interface Sizes, in the centred no-lyrics layout and
/// full size, saved as PNGs with the controls' geometry. Explicit only: NOCTIS_TEST_SKIA=1 and
/// NOCTIS_MVCHROME_LAYOUT_SHOTS = output folder.
/// </summary>
public class MusicVideoChromeLayoutShotsTests
{
    private const string StreamUrl = "https://rr1---sn-x.googlevideo.com/videoplayback?expire=1795679982&itag=137";
    private readonly ITestOutputHelper _o;
    public MusicVideoChromeLayoutShotsTests(ITestOutputHelper o) => _o = o;

    private static void PumpFor(int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(2);
        } while (sw.ElapsedMilliseconds < ms);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void Shots_SwitchAndRoundButtons_AcrossSizes()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_MVCHROME_LAYOUT_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        var app = Application.Current!;
        if (!app.Resources.TryGetResource("PageLineQuestion", null, out _))
        {
            app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
            app.Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/IconsPages.axaml") });
        }
        var log = new StringBuilder();
        // (name, page width, page height, interface size, lyrics, full size, keyboard focus on Save)
        foreach (var (name, w, h, scale, lyrics, full, focus) in new[]
                 {
                     ("wide-100", 1400.0, 900.0, 1.0, true, false, false),
                     ("page900-100", 900.0, 700.0, 1.0, true, false, false),
                     ("page660-100", 660.0, 700.0, 1.0, true, false, false),
                     ("wide-200", 1400.0, 900.0, 2.0, true, false, false),
                     ("page1650at200", 825.0, 500.0, 2.0, true, false, false),
                     ("wide-short", 1100.0, 640.0, 1.0, true, false, false),
                     ("wide-tiny", 960.0, 560.0, 1.0, true, false, false),
                     ("wide-60", 1400.0, 900.0, 0.6, true, false, false),
                     ("nolyrics-100", 1400.0, 900.0, 1.0, false, false, false),
                     ("full-100", 1400.0, 900.0, 1.0, true, true, false),
                     ("focus-200", 1400.0, 900.0, 2.0, true, false, true),
                 })
        {
            var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
                new TestPersistenceService(), new FakeAnimatedCoverService())
            {
                MusicVideosEnabled = true,
                LyricsCenterWhenNoLyrics = true,
            };
            player.CurrentTrack = new Noctis.Models.Track { Title = "Probe title that is fairly long", Artist = "Test Artist", Album = "Test" };
            var vm = new LyricsViewModel(player, new AppleFlowShotsTestsStubs.Lrc(), new AppleFlowShotsTestsStubs.NetEase(),
                new AppleFlowShotsTestsStubs.Metadata(), new TestPersistenceService(), new FakeLibraryService());
            var view = new LyricsView { DataContext = vm };
            var win = new Window
            {
                Width = w * scale, Height = h * scale, Background = new SolidColorBrush(Color.Parse("#22303C")),
                FontFamily = new FontFamily("fonts:Inter#Inter"),
            };
            try
            {
                win.Show();
                win.Content = new LayoutTransformControl { LayoutTransform = new ScaleTransform(scale, scale), Child = view };
                PumpFor(300);
                if (lyrics) vm.LyricLines.ReplaceAll(LyricsViewModel.ParseLrcContent(LyricsEdgeShotsTests.MakeLrc(40, 2.6)));
                PumpFor(100);
                player.CurrentMusicVideoPath = StreamUrl;
                player.IsStreamingMusicVideo = true;
                PumpFor(50);
                // The switch comes with the video's first picture (12-01 b).
                view.FindControl<Noctis.Controls.VideoBackdrop>("MusicVideoBackdrop")!.PresentForTests(
                    new Avalonia.Media.Imaging.WriteableBitmap(new PixelSize(16, 9), new Vector(96, 96),
                        Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul));
                if (full) player.IsWatchingMusicVideo = true;
                if (lyrics)
                {
                    var update = typeof(LyricsViewModel).GetMethod("UpdateActiveLine",
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                    for (var s = 34.0; s < 40; s += 1 / 30.0) update.Invoke(vm, new object[] { TimeSpan.FromSeconds(s) });
                }
                if (focus) view.FindControl<Button>("SaveMusicVideoButton")!.Focus(NavigationMethod.Tab);
                PumpFor(1200);
                using var bmp = win.CaptureRenderedFrame()!;
                bmp.Save(Path.Combine(dir, $"{name}.png"));
                var pill = view.FindControl<Border>("MusicVideoSwitch")!;
                var wrong = view.FindControl<Button>("WrongMusicVideoButton")!;
                var save = view.FindControl<Button>("SaveMusicVideoButton")!;
                string R(Control c) => c.IsEffectivelyVisible
                    ? $"{c.TranslatePoint(default, win)} {c.Bounds.Size} (x{scale})"
                    : "hidden";
                log.AppendLine($"{name}: page {w}x{h} @{scale * 100}%: pill {R(pill)} wrong {R(wrong)} save {R(save)} chrome shown={view.IsMusicVideoChromeShown}");
                foreach (var b in pill.GetVisualDescendants().OfType<Button>())
                    log.AppendLine($"   segment '{b.Content}' {R(b)}");
            }
            finally
            {
                win.Close();
            }
        }
        File.WriteAllText(Path.Combine(dir, "geometry.txt"), log.ToString());
        _o.WriteLine(log.ToString());
    }
}
