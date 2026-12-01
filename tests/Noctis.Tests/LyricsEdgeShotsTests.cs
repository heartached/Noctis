using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 11-29 (Halil, "Lyrics CutOff"): the lyrics page's top and bottom edge with a song's
/// synced lines scrolled under them, wide and narrow, saved as PNGs with the page's geometry.
/// Explicit only: NOCTIS_TEST_SKIA=1 and NOCTIS_LYRICS_EDGE_SHOTS = output folder.
/// </summary>
public class LyricsEdgeShotsTests
{
    private readonly ITestOutputHelper _o;
    public LyricsEdgeShotsTests(ITestOutputHelper o) => _o = o;

    internal static readonly string[] Words =
    {
        "Yeah, I go dumber (Beep, beep)", "Bih', the check just hit (Bee, bee), it gone, yeah (Beep, beep)",
        "Fuck, at the same time, same time (Fuck)", "Two freaky hoes, k-kissin' at the same time (Yeah, yeah)",
        "I got three damn lines (Bee)", "But I won't answer my line (I won't answer my lines)",
        "Oh, you think you know my life?", "Running through the city lights tonight",
        "Every word I never said out loud", "Hold the line, hold the line",
    };

    internal static string MakeLrc(int lines, double step)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < lines; i++)
        {
            var t = TimeSpan.FromSeconds(2 + i * step);
            sb.Append(CultureInfo.InvariantCulture, $"[{(int)t.TotalMinutes:00}:{t.Seconds:00}.{t.Milliseconds / 10:00}]{Words[i % Words.Length]}\n");
        }
        return sb.ToString();
    }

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
    public void Shots_TopAndBottomEdge()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_LYRICS_EDGE_SHOTS");
        if (!HeadlessTestApp.RealRendering || string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        ArtistOverviewShotsTests.EnsureAppStyles();
        var log = new StringBuilder();
        // (name, width, height, song second): the wide page, a short wide window (Halil's), the
        // narrow layout.
        foreach (var (name, w, h, at, video) in new[]
                 {
                     ("wide", 1400, 900, 40.0, false), ("wide-short", 1100, 640, 40.0, false), ("narrow", 760, 900, 40.0, false),
                     ("wide-later", 1400, 900, 41.3, false), ("wide-video", 1400, 900, 41.3, true),
                 })
        {
            var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
                new TestPersistenceService(), new FakeAnimatedCoverService());
            var vm = new LyricsViewModel(player, new AppleFlowShotsTestsStubs.Lrc(), new AppleFlowShotsTestsStubs.NetEase(),
                new AppleFlowShotsTestsStubs.Metadata(), new TestPersistenceService(), new FakeLibraryService());
            vm.LyricLines.ReplaceAll(LyricsViewModel.ParseLrcContent(MakeLrc(40, 2.6)));
            // A song with a music video shows the Audio / Video pill at the page's top centre.
            if (video) player.CurrentMusicVideoPath = Path.Combine(Path.GetTempPath(), "noctis-no-such-clip.mp4");
            var view = new LyricsView { DataContext = vm };
            var win = new Window
            {
                Width = w, Height = h, Background = new SolidColorBrush(Color.Parse("#22303C")),
                FontFamily = new FontFamily("fonts:Inter#Inter"),
            };
            try
            {
                win.Show();
                win.Content = view;
                PumpFor(300);
                var update = typeof(LyricsViewModel).GetMethod("UpdateActiveLine",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                void At(double s) => update.Invoke(vm, new object[] { TimeSpan.FromSeconds(s) });
                for (var s = at - 6; s < at; s += 1 / 30.0) At(s);
                At(at);
                PumpFor(1500);
                using var bmp = win.CaptureRenderedFrame()!;
                bmp.Save(Path.Combine(dir, $"lyrics-{name}.png"));
                var sv = view.FindControl<ScrollViewer>("LyricsScrollViewer")!;
                var host = view.FindControl<Border>("LyricsContentHost")!;
                var right = view.FindControl<Grid>("RightPanel")!;
                var svTop = sv.TranslatePoint(default, win)!.Value;
                var svBottom = sv.TranslatePoint(new Point(0, sv.Bounds.Height), win)!.Value;
                var hostTop = host.TranslatePoint(default, win)!.Value;
                var hostBottom = host.TranslatePoint(new Point(0, host.Bounds.Height), win)!.Value;
                log.AppendLine($"{name} {w}x{h}: rightPanel rt={right.RenderTransform?.Value} hostTop={hostTop} hostBottom={hostBottom} svTop={svTop} svBottom={svBottom} offset={sv.Offset.Y:0.0} viewport={sv.Viewport.Height:0.0} active={vm.ActiveLineIndex}");
                foreach (var btn in view.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("lyric-line-btn")))
                {
                    var top = btn.TranslatePoint(default, win)!.Value.Y;
                    var bottom = btn.TranslatePoint(new Point(0, btn.Bounds.Height), win)!.Value.Y;
                    if (bottom < svTop.Y - 5 || top > svBottom.Y + 5) continue;
                    if (top < svTop.Y + 40 || bottom > svBottom.Y - 40)
                        log.AppendLine($"   edge line {top:0.0}..{bottom:0.0} (opacity {btn.Opacity:0.00})");
                }
            }
            finally
            {
                win.Close();
            }
        }
        // The side panel (LyricsPanelView) carries the same mask.
        foreach (var at in new[] { 40.0, 41.3, 42.6 })
        {
            var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
                new TestPersistenceService(), new FakeAnimatedCoverService());
            var vm = new LyricsViewModel(player, new AppleFlowShotsTestsStubs.Lrc(), new AppleFlowShotsTestsStubs.NetEase(),
                new AppleFlowShotsTestsStubs.Metadata(), new TestPersistenceService(), new FakeLibraryService());
            vm.LyricLines.ReplaceAll(LyricsViewModel.ParseLrcContent(MakeLrc(40, 2.6)));
            var panel = new LyricsPanelView { DataContext = vm };
            var win = new Window { Width = 420, Height = 760, Content = panel, Background = new SolidColorBrush(Color.Parse("#22303C")) };
            try
            {
                win.Show();
                PumpFor(300);
                var update = typeof(LyricsViewModel).GetMethod("UpdateActiveLine",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                for (var s = at - 6; s < at; s += 1 / 30.0) update.Invoke(vm, new object[] { TimeSpan.FromSeconds(s) });
                update.Invoke(vm, new object[] { TimeSpan.FromSeconds(at) });
                PumpFor(1500);
                using var bmp = win.CaptureRenderedFrame()!;
                bmp.Save(Path.Combine(dir, $"panel-{at:0.0}.png"));
                var sv = panel.FindControl<ScrollViewer>("PanelScrollViewer")!;
                log.AppendLine($"panel @{at}: svTop={sv.TranslatePoint(default, win)} svBottom={sv.TranslatePoint(new Point(0, sv.Bounds.Height), win)}");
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

/// <summary>Network-free stand-ins for the lyrics view model's services.</summary>
internal static class AppleFlowShotsTestsStubs
{
    internal sealed class Lrc : ILrcLibService
    {
        public Task<LrcLibResult?> GetLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
        public Task<List<LrcLibResult>> SearchLyricsAsync(string artist, string trackName, CancellationToken ct = default)
            => Task.FromResult(new List<LrcLibResult>());
    }

    internal sealed class NetEase : INetEaseService
    {
        public Task<LrcLibResult?> SearchLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
    }

    internal sealed class Metadata : IMetadataService
    {
        public Track? ReadTrackMetadata(string filePath) => null;
        public Track? ReadTrackMetadata(string filePath, out byte[]? embeddedArt) { embeddedArt = null; return null; }
        public byte[]? ExtractAlbumArt(string filePath) => null;
        public bool WriteTrackMetadata(Track track) => false;
        public bool WriteTrackMetadata(Track track, string targetFilePath, string? titleOverride = null) => false;
        public bool WriteAlbumArt(string filePath, byte[]? imageData) => false;
        public bool WriteRating(string filePath, int rating, bool isDisliked) => false;
        bool IMetadataService.WriteAdvancedFields(string filePath, AdvancedTagIO.AdvancedFields fields,
            AdvancedTagIO.AdvancedFields original) => false;
        public AudioFileInfo? ReadFileInfo(string filePath) => null;
    }
}
