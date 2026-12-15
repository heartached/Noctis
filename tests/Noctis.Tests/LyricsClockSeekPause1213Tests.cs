using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-13: three moments the lyrics clock lit the wrong line. Pause then Play at a line's start
/// stepped back to the line above (the clock restarts the output latency behind the paused
/// position); a forward seek under the clock's 0.4 s snap was closed at its 8% slew, so the
/// clicked line lit seconds late; and a timeline drag's release took the latency off the target
/// until the player's Seeked arrived after the seek debounce.
/// </summary>
public class LyricsClockSeekPause1213Tests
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

    /// <summary>Word-timed lyrics: <paramref name="lines"/> lines of five words, one every 3 s from 1 s.</summary>
    private static string WordTimed(int lines)
    {
        string Stamp(TimeSpan s) => $"{(int)s.TotalMinutes:00}:{s.Seconds:00}.{s.Milliseconds / 10:00}";
        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < lines; i++)
        {
            var t = TimeSpan.FromSeconds(1 + i * 3);
            sb.Append($"[{Stamp(t)}]");
            for (var w = 0; w < 5; w++)
                sb.Append($"<{Stamp(t + TimeSpan.FromMilliseconds(w * 500))}>w{i}_{w} ");
            sb.Append($"<{Stamp(t + TimeSpan.FromMilliseconds(2700))}>").AppendLine();
        }
        return sb.ToString();
    }

    private static string NoSuchFile() =>
        Path.Combine(Path.GetTempPath(), $"noctis-audit1207-{Guid.NewGuid():N}.mp3");

    private static (LyricsViewModel Vm, PlayerViewModel Player, FakeAudioPlayer Engine) Create(
        TestPersistenceService? persistence = null, FakeLibraryService? library = null)
    {
        var engine = new FakeAudioPlayer();
        var player = new PlayerViewModel(
            engine, new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LyricsViewModel(
            player, new StubLrcLib(), new StubNetEase(), new StubMetadata(),
            persistence ?? new TestPersistenceService(), library ?? new FakeLibraryService());
        return (vm, player, engine);
    }

    private static async Task PumpUntil(Func<bool> done, int budgetMs = 5000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !done())
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task Pump(int ms)
    {
        var deadline = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>A word-timed song loaded, its lyrics page open.</summary>
    private static async Task<(LyricsViewModel Vm, PlayerViewModel Player, FakeAudioPlayer Engine)> MountWordTimed()
    {
        var (vm, player, engine) = Create();
        player.Duration = TimeSpan.FromSeconds(40);
        player.CurrentTrack = new Track
        {
            Title = "Audit", Artist = "Test", FilePath = NoSuchFile(), SyncedLyrics = WordTimed(12),
        };
        vm.EnsureLyricsForCurrentTrack();
        await PumpUntil(() => vm.IsSynced);
        Assert.True(vm.IsSynced, "harness failed to load synced lyrics");
        vm.SetLyricsSurfaceVisible(true);
        return (vm, player, engine);
    }

    private static int IndexStartingAt(LyricsViewModel vm, TimeSpan at)
    {
        for (var i = 0; i < vm.LyricLines.Count; i++)
            if (vm.LyricLines[i].Timestamp == at) return i;
        throw new InvalidOperationException($"no line at {at}");
    }

    private static async Task<List<int>> Ticks(LyricsViewModel vm, int count, bool runJobs = true)
    {
        var seen = new List<int>();
        for (var i = 0; i < count; i++)
        {
            vm.SyncTickForTests(vm.PlaybackPositionForTests);
            seen.Add(vm.ActiveLineIndex);
            await Task.Delay(20);
            if (runJobs) Dispatcher.UIThread.RunJobs();
        }
        return seen;
    }

    private static async Task PlayingAt(LyricsViewModel vm, PlayerViewModel player, FakeAudioPlayer engine, double seconds)
    {
        engine.OutputLatency = TimeSpan.FromMilliseconds(200);
        player.Position = TimeSpan.FromSeconds(2);
        player.State = PlaybackState.Playing;
        await Ticks(vm, 3);
        player.Position = TimeSpan.FromSeconds(seconds);
        await Ticks(vm, 3);
    }

    [AvaloniaFact]
    public async Task PauseThenPlay_AtALineStart_NeverStepsBackToTheLineAbove()
    {
        var (vm, player, engine) = await MountWordTimed();
        await PlayingAt(vm, player, engine, 12.9);
        player.State = PlaybackState.Paused;
        player.Position = TimeSpan.FromSeconds(13.05); // where the player stopped: the line just started
        Dispatcher.UIThread.RunJobs();
        var target = IndexStartingAt(vm, TimeSpan.FromSeconds(13));
        Assert.Equal(target, vm.ActiveLineIndex);

        player.State = PlaybackState.Playing;
        var seen = await Ticks(vm, 12);
        Assert.All(seen, index => Assert.Equal(target, index));
    }

    [AvaloniaFact]
    public async Task AShortForwardSeek_LightsTheClickedLineAtOnce()
    {
        var (vm, player, engine) = await MountWordTimed();
        await PlayingAt(vm, player, engine, 12.75);
        var target = IndexStartingAt(vm, TimeSpan.FromSeconds(13));
        Assert.True(TimeSpan.FromSeconds(13) - player.Position < TimeSpan.FromMilliseconds(400));

        vm.SeekToLineCommand.Execute(vm.LyricLines[target]);
        var seen = await Ticks(vm, 15);

        Assert.All(seen, index => Assert.Equal(target, index));
    }

    [AvaloniaFact]
    public async Task ReleasingATimelineDrag_NeverFlashesTheLineAbove()
    {
        var (vm, player, engine) = await MountWordTimed();
        await PlayingAt(vm, player, engine, 3);
        var target = IndexStartingAt(vm, TimeSpan.FromSeconds(13));

        player.BeginSeek();
        player.PositionFraction = 13.0 / player.Duration.TotalSeconds;
        await Ticks(vm, 2, runJobs: false);
        player.EndSeek();

        // The frames before the player's Seeked (posted after the 60 ms debounce) and after it.
        var before = await Ticks(vm, 3, runJobs: false);
        var after = await Ticks(vm, 10);
        Assert.All(before, index => Assert.Equal(target, index));
        Assert.All(after, index => Assert.Equal(target, index));
    }
}
