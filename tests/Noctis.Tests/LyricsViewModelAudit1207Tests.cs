using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-07 audit of the lyrics view model: the Synced/Plain switch and the sync timer, Remove
/// Lyrics finishing after the next song loaded, a clicked line lighting the line above it
/// (the output latency taken off right after a seek), the change-detection baselines written
/// by a superseded load, and the "sources off" search message clearing a newer song.
/// </summary>
public class LyricsViewModelAudit1207Tests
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

    /// <summary>Settings answer only when the test says so.</summary>
    private sealed class GatedSettingsPersistence : TestPersistenceService
    {
        public readonly TaskCompletionSource<AppSettings> Settings = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Task<AppSettings> LoadSettingsAsync() => Settings.Task;
    }

    /// <summary>Parks the lyrics writer lane; disposing releases it (as in LyricsSearchEndToEndTests).</summary>
    private sealed class ParkedWriterLane : IDisposable
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task _blocker;

        public ParkedWriterLane() =>
            _blocker = LyricsViewModel.EnqueueLyricsFileWork(() => _release.Task.Wait());

        public void Dispose()
        {
            _release.TrySetResult();
            try { _blocker.Wait(1000); } catch { }
        }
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

    // ── T1: the Synced/Plain switch starts and stops the sync timer ──

    [AvaloniaFact]
    public async Task Synced_PickedAfterPlainAndAPauseResume_StartsTheTimerAndTheWordClock()
    {
        var (vm, player, _) = await MountWordTimed();
        player.State = PlaybackState.Playing;
        vm.SyncTickForTests(TimeSpan.FromSeconds(1.2));
        Assert.True(vm.WantsWordClockForTests);

        vm.SelectPlainLyricsCommand.Execute(null);
        player.State = PlaybackState.Paused;
        player.State = PlaybackState.Playing; // Plain shows: the State handler leaves the timer off
        vm.SelectSyncedLyricsCommand.Execute(null);

        Assert.True(vm.WantsWordClockForTests, "Synced is back but the sync timer stayed off");
    }

    [AvaloniaFact]
    public async Task Plain_PickedWhilePlaying_StopsTheTimerAndTheWordClock()
    {
        var (vm, player, _) = await MountWordTimed();
        player.State = PlaybackState.Playing;
        vm.SyncTickForTests(TimeSpan.FromSeconds(1.2));
        Assert.True(vm.WantsWordClockForTests);

        vm.SelectPlainLyricsCommand.Execute(null);
        Assert.False(vm.WantsWordClockForTests, "Plain shows but the per-frame word clock still runs");

        // A lyrics surface opening while Plain shows does not start it either.
        vm.SetLyricsSurfaceVisible(false);
        vm.SetLyricsSurfaceVisible(true);
        Assert.False(vm.WantsWordClockForTests, "a surface opening on Plain started the sync timer");
    }

    // ── T2: Remove Lyrics finishing after the next song loaded ──

    [AvaloniaFact]
    public async Task RemoveLyrics_FinishingAfterTheNextSongLoaded_LeavesItsLyrics()
    {
        var (vm, player, _) = Create();
        var a = new Track { Title = "A", Artist = "Test", FilePath = NoSuchFile(), SyncedLyrics = "[00:01.00]a line" };
        var bPath = NoSuchFile();
        var bLrc = Path.ChangeExtension(bPath, ".lrc");
        File.WriteAllText(bLrc, "[00:01.00]b line\n[00:04.00]b second line");
        try
        {
            player.Duration = TimeSpan.FromSeconds(200);
            player.CurrentTrack = a;
            vm.EnsureLyricsForCurrentTrack();
            await PumpUntil(() => vm.LyricLines.Any(l => l.Text == "a line"));
            Assert.Contains(vm.LyricLines, l => l.Text == "a line");

            Task removing;
            using (new ParkedWriterLane())
            {
                removing = vm.RemoveLyricsCommand.ExecuteAsync(null);
                // Next: song B loads its own lyrics while A's removal waits on the lane.
                var b = new Track { Title = "B", Artist = "Test", FilePath = bPath };
                player.CurrentTrack = b;
                vm.EnsureLyricsForCurrentTrack();
                await PumpUntil(() => vm.LyricLines.Any(l => l.Text == "b line"));
                Assert.Contains(vm.LyricLines, l => l.Text == "b line");
            }
            await removing;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(string.Empty, a.SyncedLyrics); // A's own lyrics are gone
            Assert.Contains(vm.LyricLines, l => l.Text == "b line");
            Assert.False(vm.ShowSearchButton, "B has lyrics but shows Search Lyrics");
            Assert.True(vm.IsSynced);
        }
        finally
        {
            try { File.Delete(bLrc); } catch { }
        }
    }

    // ── T3: a clicked line lights at once, never the line above it first ──

    private static int IndexStartingAt(LyricsViewModel vm, TimeSpan at)
    {
        for (var i = 0; i < vm.LyricLines.Count; i++)
            if (vm.LyricLines[i].Timestamp == at) return i;
        throw new InvalidOperationException($"no line at {at}");
    }

    [AvaloniaFact]
    public async Task ClickedLine_WhilePlaying_IsLitOnTheFirstTick_AndNeverTheLineAbove()
    {
        var (vm, player, engine) = await MountWordTimed();
        engine.OutputLatency = TimeSpan.FromMilliseconds(200); // Linux; Windows is 100
        player.Position = TimeSpan.FromSeconds(2);
        player.State = PlaybackState.Playing;
        for (var i = 0; i < 3; i++)
        {
            vm.SyncTickForTests(vm.PlaybackPositionForTests);
            await Task.Delay(20);
        }

        var target = IndexStartingAt(vm, TimeSpan.FromSeconds(13));
        vm.SeekToLineCommand.Execute(vm.LyricLines[target]);

        var seen = new List<int>();
        for (var i = 0; i < 12; i++)
        {
            vm.SyncTickForTests(vm.PlaybackPositionForTests);
            seen.Add(vm.ActiveLineIndex);
            await Task.Delay(20);
        }
        Assert.All(seen, index => Assert.Equal(target, index));

        // The hold lasts at most the latency: the clock runs on past the target.
        await Task.Delay(300);
        Assert.True(vm.PlaybackPositionForTests > TimeSpan.FromSeconds(13), "the clock stayed held at the seek target");

        // The song starting over (Repeat One, no seek): nothing holds it at the old target.
        player.Position = TimeSpan.Zero;
        Assert.True(vm.PlaybackPositionForTests < TimeSpan.FromSeconds(1), "the old seek target held the restarted song");
    }

    [AvaloniaFact]
    public async Task ClickedLine_WhilePaused_StaysLitWhenPlayStarts()
    {
        var (vm, player, engine) = await MountWordTimed();
        engine.OutputLatency = TimeSpan.FromMilliseconds(200);
        player.State = PlaybackState.Paused;

        var target = IndexStartingAt(vm, TimeSpan.FromSeconds(13));
        vm.SeekToLineCommand.Execute(vm.LyricLines[target]);
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(target, vm.ActiveLineIndex);

        player.State = PlaybackState.Playing;
        var seen = new List<int>();
        for (var i = 0; i < 12; i++)
        {
            vm.SyncTickForTests(vm.PlaybackPositionForTests);
            seen.Add(vm.ActiveLineIndex);
            await Task.Delay(20);
        }
        Assert.All(seen, index => Assert.Equal(target, index));
    }

    // ── T4: a superseded load does not write the change-detection baselines ──

    private static string Field(LyricsViewModel vm, string name) =>
        (string)typeof(LyricsViewModel).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(vm)!;

    [AvaloniaFact]
    public async Task ASlowLoadOvertaken_DoesNotLeaveItsBaselines_AndNoReloadFollows()
    {
        var library = new FakeLibraryService();
        var (vm, player, _) = Create(library: library);
        var storeDir = Path.Combine(Path.GetTempPath(), $"noctis-audit1207-store-{Guid.NewGuid():N}");
        Directory.CreateDirectory(storeDir);
        var store = new LyricsStore(storeDir);
        // A's lyrics live in the store: its read waits on the store's lock, held here.
        var a = new Track { Title = "A", Artist = "Test", FilePath = NoSuchFile(), LegacyLyricsFromJson = "a plain words" };
        a.MigrateLegacyLyricsToStore(store);
        var b = new Track { Title = "B", Artist = "Test", FilePath = NoSuchFile(), Lyrics = "b plain words" };
        var gate = typeof(LyricsStore).GetField("_gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(store)!;
        var locked = false;
        try
        {
            Monitor.Enter(gate, ref locked);
            player.CurrentTrack = a;
            vm.EnsureLyricsForCurrentTrack();
            player.CurrentTrack = b;
            vm.EnsureLyricsForCurrentTrack();
            await PumpUntil(() => vm.UnsyncedLines.Any(l => l.Text.Contains("b plain")));
            Assert.Contains(vm.UnsyncedLines, l => l.Text.Contains("b plain"));

            // A's read finishes last.
            Monitor.Exit(gate);
            locked = false;
            await Pump(300);

            Assert.Equal("b plain words", Field(vm, "_loadedLyrics"));
            var swaps = 0;
            vm.LyricsSwapped += (_, _) => swaps++;
            library.RaiseLibraryUpdated();
            await Pump(500);
            Assert.Equal(0, swaps);
        }
        finally
        {
            if (locked) Monitor.Exit(gate);
            try { Directory.Delete(storeDir, true); } catch { }
        }
    }

    // ── S-a: the "sources off" message only for the song it searched ──

    [AvaloniaFact]
    public async Task SourcesOffAnswer_ArrivingAfterTheNextSongLoaded_LeavesItsLyrics()
    {
        var persistence = new GatedSettingsPersistence();
        var (vm, player, _) = Create(persistence);
        vm.ExtraLyricsSources = Array.Empty<Noctis.Services.Lyrics.OnlineLyricsSource>();
        var bPath = NoSuchFile();
        var bLrc = Path.ChangeExtension(bPath, ".lrc");
        File.WriteAllText(bLrc, "[00:01.00]b line\n[00:04.00]b second line");
        try
        {
            player.Duration = TimeSpan.FromSeconds(200);
            player.CurrentTrack = new Track { Title = "A", Artist = "Test", FilePath = NoSuchFile() };
            vm.EnsureLyricsForCurrentTrack();
            await PumpUntil(() => vm.ShowSearchButton);
            Assert.True(vm.ShowSearchButton);

            var search = vm.SearchLyricsCommand.ExecuteAsync(null); // waits for the settings
            player.CurrentTrack = new Track { Title = "B", Artist = "Test", FilePath = bPath };
            vm.EnsureLyricsForCurrentTrack();
            await PumpUntil(() => vm.LyricLines.Any(l => l.Text == "b line"));
            Assert.Contains(vm.LyricLines, l => l.Text == "b line");

            persistence.Settings.SetResult(new AppSettings { LrcLibEnabled = false, NetEaseEnabled = false });
            await search;
            Dispatcher.UIThread.RunJobs();

            Assert.Contains(vm.LyricLines, l => l.Text == "b line");
            Assert.False(vm.ShowSearchButton, "B has lyrics but shows Search Lyrics");
        }
        finally
        {
            try { File.Delete(bLrc); } catch { }
        }
    }

    // ── S-b: Repeat One keeps the lyrics on the page ──

    [AvaloniaFact]
    public async Task RepeatOne_StartingTheSongOver_KeepsItsLyrics_NoFadeAndTheSourceStays()
    {
        var library = new FakeLibraryService();
        var engine = new FakeAudioPlayer();
        var player = new PlayerViewModel(engine, library, new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LyricsViewModel(
            player, new StubLrcLib(), new StubNetEase(), new StubMetadata(), new TestPersistenceService(), library);
        var song = new Track
        {
            Title = "Loop", Artist = "Test", FilePath = NoSuchFile(), Duration = TimeSpan.FromSeconds(40),
            SyncedLyrics = WordTimed(12),
        };
        library.TrackList.Add(song);
        player.RepeatMode = RepeatMode.One;
        player.ReplaceQueueAndPlay(new List<Track> { song }, 0);
        await PumpUntil(() => vm.IsSynced);
        Assert.True(vm.IsSynced, "harness failed to load synced lyrics");
        vm.SetLyricsSurfaceVisible(true);
        vm.LyricsSourceName = "LRCLIB"; // as an online search found them
        var lines = vm.LyricLines.ToList();

        // Played to the end: the last line is lit.
        player.Position = TimeSpan.FromSeconds(36);
        vm.SyncTickForTests(TimeSpan.FromSeconds(36));
        Assert.True(vm.ActiveLineIndex > 5);

        var swaps = 0;
        vm.LyricsSwapPending += (_, _) => swaps++;
        vm.LyricsSwapped += (_, _) => swaps++;
        engine.RaisePositionChanged(TimeSpan.FromSeconds(36));
        Dispatcher.UIThread.RunJobs();
        engine.RaiseTrackEnded();
        await Pump(500);

        Assert.Same(song, player.CurrentTrack);
        Assert.Equal(0, swaps);
        Assert.Equal(lines, vm.LyricLines.ToList());
        Assert.Equal("LRCLIB", vm.LyricsSourceName);
        // Back at the top of the song.
        player.Position = TimeSpan.Zero;
        vm.SyncTickForTests(TimeSpan.FromMilliseconds(1200));
        Assert.True(vm.ActiveLineIndex <= 1, $"active line {vm.ActiveLineIndex} after the restart");
    }

    // ── The scroll target of a line that starts while the one before is still sung ──

    /// <summary>A line starting while the line before it is still being sung (a duet, an
    /// overlap) keeps the list on the earlier line until that one is done. The new line
    /// becoming active first set the scroll target to itself and then back in the same tick:
    /// the views started a glide to the new line and pulled the list back a millisecond later
    /// (test build log 12-07: "scroll→8 glide", then "scroll→7 chase", 1 ms apart).</summary>
    [AvaloniaFact]
    public async Task ALineStartingOverTheOneStillSung_NeverPointsTheScrollAtItselfFirst()
    {
        var (vm, player, _) = Create();
        player.Duration = TimeSpan.FromSeconds(40);
        player.CurrentTrack = new Track
        {
            Title = "Overlap", Artist = "Test", FilePath = NoSuchFile(),
            SyncedLyrics =
                "[00:01.00]<00:01.00>one <00:02.00>two <00:03.00>three <00:04.50>\n" +
                "[00:03.50]<00:03.50>four <00:05.00>five <00:06.00>six <00:07.00>\n" +
                "[00:10.00]<00:10.00>seven <00:11.00>eight <00:12.00>\n",
        };
        vm.EnsureLyricsForCurrentTrack();
        await PumpUntil(() => vm.IsSynced);
        vm.SetLyricsSurfaceVisible(true);
        player.State = PlaybackState.Playing;
        var first = IndexStartingAt(vm, TimeSpan.FromSeconds(1));
        var second = IndexStartingAt(vm, TimeSpan.FromSeconds(3.5));
        vm.SyncTickForTests(TimeSpan.FromSeconds(1.2));
        Assert.Equal(first, vm.ScrollLineIndex);

        var targets = new List<int>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(LyricsViewModel.ScrollLineIndex)) targets.Add(vm.ScrollLineIndex);
        };
        vm.SyncTickForTests(TimeSpan.FromSeconds(3.6));

        Assert.Equal(second, vm.ActiveLineIndex);
        Assert.Equal(first, vm.ScrollLineIndex);
        Assert.Empty(targets);

        // The earlier line is done: now the list moves on.
        vm.SyncTickForTests(TimeSpan.FromSeconds(4.6));
        Assert.Equal(new[] { second }, targets);
    }
}
