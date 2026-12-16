using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Lead 12-16 on the lyrics page: the save status line ("Couldn't save the lyrics", "Kept the
/// old file") pushed the page up when it showed.
/// </summary>
[Collection("MetadataServiceStatics")]
public class LyricsPage1216Tests
{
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

    private sealed class StubMetadata : IMetadataService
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

    private const string WordSynced =
        "[00:01.00]<00:01.00>Hello <00:01.50>world<00:02.00>\n" +
        "[00:03.00]<00:03.00>Second <00:03.40>line <00:03.80>here<00:04.20>\n" +
        "[00:05.00]<00:05.00>Third <00:05.40>one<00:06.00>\n";

    private static (Window Win, LyricsView View, LyricsViewModel Vm) Mount()
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var library = new FakeLibraryService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), library, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LyricsViewModel(player, new StubLrcLib(), new StubNetEase(), new StubMetadata(), new TestPersistenceService(), library);
        vm.LyricLines.ReplaceAll(LyricsViewModel.ParseLrcContent(WordSynced));
        var view = new LyricsView { DataContext = vm };
        var win = new Window { Width = 1280, Height = 800, Content = view };
        win.Show();
        PumpFor(150);
        return (win, view, vm);
    }

    private static void PumpFor(int ms)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        do
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(4);
        } while (sw.ElapsedMilliseconds < ms);
        Dispatcher.UIThread.RunJobs();
    }

    [AvaloniaFact]
    public void SaveStatusLine_MovesNothing_AndShowsUnderThePlayer()
    {
        var (win, view, vm) = Mount();
        try
        {
            var bar = view.FindControl<PlaybackBarView>("LyricsPlaybackBar")!;
            var line = view.FindControl<TextBlock>("SaveStatusLine")!;
            var stack = view.FindControl<StackPanel>("LeftContentStack")!;
            var before = bar.TranslatePoint(default, view)!.Value;
            var stackBefore = stack.Bounds;
            Assert.False(line.IsVisible);

            vm.SaveStatusText = "Couldn't save the lyrics.";
            PumpFor(60);

            Assert.True(line.IsVisible);
            Assert.Equal(before, bar.TranslatePoint(default, view)!.Value);
            Assert.Equal(stackBefore, stack.Bounds);
            // Under the player, on screen, its whole height drawn.
            var top = line.TranslatePoint(default, view)!.Value;
            Assert.True(top.Y > before.Y + bar.Bounds.Height, $"status at {top.Y}, player ends at {before.Y + bar.Bounds.Height}");
            Assert.True(top.Y + line.Bounds.Height <= view.Bounds.Height);
            Assert.True(line.Bounds.Height >= 14);
            Assert.True(line.Bounds.Width > 50);

            vm.SaveStatusText = string.Empty;
            PumpFor(30);
            Assert.Equal(before, bar.TranslatePoint(default, view)!.Value);
        }
        finally { win.Close(); }
    }
}
