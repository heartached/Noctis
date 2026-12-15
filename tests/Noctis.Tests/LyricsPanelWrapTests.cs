using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Lead 12-08 (live): after the lyrics panel was hidden and shown again (queue drawer, lyrics page)
/// line-timed rows wrapped at widths no single wrap can give ("L14 every window / glows / a little
/// brighter"). Every visible line's rows must be a fresh wrap of its text at the column width.
/// </summary>
public class LyricsPanelWrapTests
{
    private readonly ITestOutputHelper _out;
    public LyricsPanelWrapTests(ITestOutputHelper output) => _out = output;

    private static readonly string[] Words =
        "walking through the quiet city lights tonight while every window glows a little brighter than before".Split(' ');

    /// <summary>The lead's library (mklib1208.py): a rolling window over one sentence, 4-8 words a line.</summary>
    internal static List<LyricLine> LeadLines(int count) =>
        Enumerable.Range(0, count).Select(i =>
        {
            var k = 4 + i % 5;
            var w = Enumerable.Range(0, k).Select(j => Words[(i * 3 + j) % Words.Length]).ToArray();
            w[0] = "L" + (i + 1);
            // Through the parser's SoftWrap, as every loaded line is (LrcParser.Parse).
            return new LyricLine { Timestamp = TimeSpan.FromSeconds(3 + i * 3.2), Text = LrcParser.SoftWrap(string.Join(' ', w)) };
        }).ToList();

    private static LyricsViewModel MakeViewModel()
    {
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        return new LyricsViewModel(player, new LyricsPanelWidthAndPlainTestsStubs.Lrc(), new LyricsPanelWidthAndPlainTestsStubs.NetEase(),
            new LyricsPanelWidthAndPlainTestsStubs.Metadata(), new TestPersistenceService(), new FakeLibraryService());
    }

    private static async Task Pump(int ms)
    {
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(8);
        }
    }

    private static List<string> Rows(TextBlock tb) =>
        tb.TextLayout.TextLines.Select(l => tb.Text!.Substring(l.FirstTextSourceIndex, Math.Min(l.Length, tb.Text!.Length - l.FirstTextSourceIndex)).Trim()).ToList();

    /// <summary>The lyric line's words, without the soft-wrap breaks the parser put in for the
    /// lyrics page (LrcParser.SoftWrap).</summary>
    private static string Words_(TextBlock tb) => ((LyricLine)tb.DataContext!).Text.Replace('\n', ' ');

    /// <summary>The rows a fresh text block of the same font wraps the line's words into at <paramref name="width"/>.</summary>
    private static List<string> FreshRows(TextBlock tb, double width)
    {
        var fresh = new TextBlock
        {
            Text = Words_(tb), FontSize = tb.FontSize, FontWeight = tb.FontWeight, FontFamily = tb.FontFamily,
            FontStyle = tb.FontStyle, TextWrapping = TextWrapping.Wrap, LetterSpacing = tb.LetterSpacing,
        };
        fresh.Measure(new Size(width, double.PositiveInfinity));
        return Rows(fresh);
    }

    /// <summary>Every visible line's rows against a fresh wrap at the column width; the mismatches.</summary>
    internal static List<string> WrapMismatches(Control root, double column, Action<string>? log = null)
    {
        var bad = new List<string>();
        foreach (var tb in root.GetVisualDescendants().OfType<LyricTextBlock>()
                     .Where(t => t.IsEffectivelyVisible && t.Classes.Contains("panel-lyric-line") && !string.IsNullOrEmpty(t.Text)))
        {
            var rows = Rows(tb);
            var fresh = FreshRows(tb, column);
            var line = $"'{Words_(tb)}' layoutMax={tb.TextLayout.MaxWidth:F1} bounds={tb.Bounds.Width:F1} rows=[{string.Join(" / ", rows)}] fresh=[{string.Join(" / ", fresh)}]";
            log?.Invoke(line);
            if (!rows.SequenceEqual(fresh)) bad.Add(line);
        }
        return bad;
    }

    [AvaloniaFact]
    public async Task HideAndShow_KeepsEveryRowAFreshWrap()
    {
        var vm = MakeViewModel();
        vm.LyricLines.ReplaceAll(LeadLines(30));
        var view = new LyricsPanelView { DataContext = vm };
        var wrapper = new Border { Child = view };
        var win = new Window { Width = 340, Height = 720, Content = wrapper };
        win.Show();
        view.FollowPanelWidth();
        vm.ActiveLineIndex = 3;
        await Pump(1500);
        try
        {
            var before = WrapMismatches(view, view.LineColumnWidth, _out.WriteLine);
            Assert.Empty(before);

            for (var round = 0; round < 3; round++)
            {
                wrapper.IsVisible = false;
                view.SetShown(false);
                vm.ActiveLineIndex = 6 + round * 4; // the song goes on while it is hidden
                await Pump(300);
                wrapper.IsVisible = true;
                view.SetShown(true);
                await Pump(1500);
                _out.WriteLine($"-- round {round}");
                var after = WrapMismatches(view, view.LineColumnWidth, _out.WriteLine);
                Assert.True(after.Count == 0, "rows that no single wrap gives:\n" + string.Join("\n", after));
            }
        }
        finally
        {
            win.Close();
        }
    }

    /// <summary>The lead's live sequence in the real window: setting on, panel shown, queue drawer
    /// opened and closed from the island, lyrics page there and back.</summary>
    [AvaloniaFact]
    public void Docked_QueueAndLyricsPageRoundTrips_KeepEveryRowAFreshWrap()
    {
        var dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "wrap-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var lrc = string.Join('\n', LeadLines(40).Select(l => $"[{(int)l.Timestamp!.Value.TotalMinutes:00}:{l.Timestamp.Value.Seconds:00}.{l.Timestamp.Value.Milliseconds / 10:00}]{l.Text.Replace('\n', ' ')}"));
        for (var t = 0; t < 8; t++) File.WriteAllText(Path.Combine(dir, $"song{t}.lrc"), lrc);
        var store = new LyricsPanelDockTests.MemorySettingsPersistence();
        using var b = LyricsPanelDockTests.Start(store, 1366, 768, null, dir);
        b.Window.Width = 1366;
        b.Window.Height = 768;
        b.Vm.Player.ReplaceQueueAndPlay(b.Provider.GetRequiredService<Noctis.Services.ILibraryService>().Tracks.ToList(), 0);
        b.Vm.Settings.LyricsPanelDocked = true;
        ArtistAboutSheetTests.PumpUntil(() => b.Vm.Lyrics.LyricLines.Count > 0, 4000);
        b.Vm.Player.PlayPauseCommand.Execute(null);
        ArtistAboutSheetTests.PumpFor(200);
        b.Vm.Player.Position = TimeSpan.FromSeconds(23);
        ArtistAboutSheetTests.PumpFor(1500);
        var view = b.Window.GetVisualDescendants().OfType<LyricsPanelView>().Single();

        void Check(string when)
        {
            _out.WriteLine("-- " + when);
            var bad = WrapMismatches(view, view.LineColumnWidth, _out.WriteLine);
            Assert.True(bad.Count == 0, when + ": rows that no single wrap gives: " + string.Join(" | ", bad));
        }

        Check("first shown");
        b.Vm.Player.IsQueuePopupOpen = true;
        ArtistAboutSheetTests.PumpFor(600);
        b.Vm.Player.Position = TimeSpan.FromSeconds(30);
        b.Vm.Player.IsQueuePopupOpen = false;
        ArtistAboutSheetTests.PumpFor(1500);
        Check("after the queue");
        b.Vm.ShowLyricsPage();
        ArtistAboutSheetTests.PumpFor(800);
        b.Vm.ToggleLyricsCommand.Execute(null);
        ArtistAboutSheetTests.PumpFor(1500);
        Check("after the lyrics page");

        // A wider panel gives the lines the room (the soft-wrap break made for the lyrics page kept a
        // line on two rows at any width): fewer rows, and with real text the line fits on one.
        LyricTextBlock L7() => view.GetVisualDescendants().OfType<LyricTextBlock>()
            .Single(t => t.Classes.Contains("panel-lyric-line") && Words_(t) == "L7 quiet city lights tonight");
        var rowsAt340 = L7().TextLayout.TextLines.Count;
        b.Vm.CommitLyricsPanelWidth(560);
        ArtistAboutSheetTests.PumpFor(800);
        Check("560 wide");
        Assert.True(L7().TextLayout.TextLines.Count < rowsAt340, $"still {rowsAt340} rows at 560");
        if (HeadlessTestApp.RealRendering) Assert.Single(L7().TextLayout.TextLines);
    }
}

internal static class LyricsPanelWidthAndPlainTestsStubs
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
