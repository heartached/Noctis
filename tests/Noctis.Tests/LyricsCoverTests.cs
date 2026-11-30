using System.Collections;
using System.Reflection;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 11-30: with the Settings sheet's still copy over the lyrics page (or panel), nothing of
/// the sweep or the line changes can be seen. While EVERY visible lyrics surface is covered the
/// word clock stops and the line engine's row updates wait; the sync timer's samples are kept and
/// replayed the moment a surface can be seen again, so the rows end exactly where they would have
/// been. Coverage is asked of the surfaces each time (a check registered with their visibility),
/// so it cannot stick.
/// </summary>
public class LyricsCoverTests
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

    /// <summary>Word-timed lines with an overlapping (duet) pair, plain lines between them, a
    /// translation under one line and a last line that ends the song.</summary>
    private static string MakeLyrics()
    {
        var lines = new List<string>();
        for (var i = 0; i < 20; i++)
        {
            var t = TimeSpan.FromSeconds(1 + i * 3);
            string Stamp(TimeSpan s) => $"{s.Minutes:00}:{s.Seconds:00}.{s.Milliseconds / 10:00}";
            if (i % 3 == 2)
            {
                lines.Add($"[{Stamp(t)}]Plain line {i}");
                continue;
            }
            var w1 = t; var w2 = t + TimeSpan.FromMilliseconds(700); var w3 = t + TimeSpan.FromMilliseconds(1500);
            var end = t + TimeSpan.FromMilliseconds(i == 7 ? 4200 : 2600); // line 7 overlaps line 8
            lines.Add($"[{Stamp(t)}]<{Stamp(w1)}>word{i}a <{Stamp(w2)}>word{i}b <{Stamp(w3)}>word{i}c <{Stamp(end)}>");
            if (i == 4) lines.Add($"[{Stamp(t)}]translation of line {i}");
        }
        return string.Join("\n", lines);
    }

    private static readonly TimeSpan SongLength = TimeSpan.FromSeconds(62);

    private static Task<(LyricsViewModel Vm, PlayerViewModel Player)> Mount() => Mount(MakeLyrics(), SongLength);

    private static async Task<(LyricsViewModel Vm, PlayerViewModel Player)> Mount(string lyrics, TimeSpan length)
    {
        var player = new PlayerViewModel(
            new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = new LyricsViewModel(
            player, new StubLrcLib(), new StubNetEase(), new StubMetadata(),
            new TestPersistenceService(), new FakeLibraryService());
        player.Duration = length;
        player.CurrentTrack = new Track
        {
            Title = "Cover", Artist = "Test",
            FilePath = Path.Combine(Path.GetTempPath(), "noctis-lyrics-cover-no-such-file.mp3"),
            SyncedLyrics = lyrics,
        };
        vm.EnsureLyricsForCurrentTrack();
        var deadline = Environment.TickCount64 + 5000;
        while (Environment.TickCount64 < deadline && !vm.IsSynced)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(5);
        }
        Assert.True(vm.IsSynced, "harness failed to load synced lyrics");
        return (vm, player);
    }

    /// <summary>Every simple property of every row and of its word layers, plus the view model's
    /// line indices: what the lyrics views draw from.</summary>
    private static List<string> Snapshot(LyricsViewModel vm)
    {
        var rows = new List<string>
        {
            $"active={vm.ActiveLineIndex} scroll={vm.ScrollLineIndex} autoFollowPaused={vm.IsAutoFollowPaused}",
        };
        for (var i = 0; i < vm.LyricLines.Count; i++)
            rows.Add($"{i}: {Describe(vm.LyricLines[i], 0)}");
        return rows;
    }

    private static string Describe(object o, int depth)
    {
        var parts = new List<string>();
        foreach (var p in o.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length > 0) continue;
            object? v;
            try { v = p.GetValue(o); } catch { continue; }
            if (v is null || v is string || v.GetType().IsPrimitive || v.GetType().IsEnum || v is TimeSpan or decimal)
                parts.Add($"{p.Name}={v}");
            else if (depth == 0 && v is IEnumerable items)
            {
                var k = 0;
                foreach (var item in items)
                    if (item is not null && !item.GetType().IsPrimitive && item is not string)
                        parts.Add($"{p.Name}[{k++}]{{{Describe(item, 1)}}}");
            }
        }
        return string.Join(" ", parts);
    }

    /// <summary>The scripted session: play from the top, seek back, play on to the end of the
    /// song, stop. <paramref name="covered"/> says, per sample, whether the surface is covered.</summary>
    private static async Task<List<List<string>>> RunScript(Func<int, bool> coveredAt, IReadOnlyList<int> checkpoints)
    {
        var (vm, player) = await Mount();
        var covered = false;
        vm.SetLyricsSurfaceVisible(true, () => covered);
        player.State = PlaybackState.Playing;
        var samples = new List<int>();
        for (var ms = 0; ms <= 40_000; ms += 100) samples.Add(ms);
        for (var ms = 18_000; ms <= 61_500; ms += 100) samples.Add(ms); // the seek back, then to the end
        var shots = new List<List<string>>();
        for (var i = 0; i < samples.Count; i++)
        {
            covered = coveredAt(i);
            vm.SyncTickForTests(TimeSpan.FromMilliseconds(samples[i]));
            Dispatcher.UIThread.RunJobs(); // the catch-up's later slices
            if (checkpoints.Contains(i)) shots.Add(Snapshot(vm));
        }
        covered = coveredAt(samples.Count);
        // The player's own position sits at the last sample when it stops (as in the app).
        player.Position = TimeSpan.FromMilliseconds(samples[^1]);
        player.State = PlaybackState.Stopped;
        player.Position = SongLength;
        Dispatcher.UIThread.RunJobs();
        shots.Add(Snapshot(vm));
        return shots;
    }

    /// <summary>Word-timed lyrics: <paramref name="lines"/> lines of five words, one every 3 s.</summary>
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

    /// <summary>Runs the dispatcher until the catch-up has replayed everything it kept.</summary>
    private static void DrainCatchUp(LyricsViewModel vm)
    {
        var deadline = Environment.TickCount64 + 20_000;
        while (vm.HeldPositionCount > 0 && Environment.TickCount64 < deadline) Dispatcher.UIThread.RunJobs();
        Assert.Equal(0, vm.HeldPositionCount);
    }

    /// <summary>The catch-up after <paramref name="positions"/> samples were kept (10 a second), with
    /// the lyrics page mounted (its rows bound to the lines): the longest UI-thread slice, the
    /// whole catch-up, and the layout and render pass after it.</summary>
    private static async Task<(double Replay, double Layout)> CatchUp(int lines, int positions, bool covered = true)
    {
        var (vm, player) = await Mount(WordTimed(lines), TimeSpan.FromSeconds(lines * 3 + 5));
        var view = new Noctis.Views.LyricsView { DataContext = vm };
        var host = new Avalonia.Controls.Panel { Children = { view } };
        var win = new Avalonia.Controls.Window { Width = 1280, Height = 800, Content = host };
        try
        {
            win.Show();
            player.State = PlaybackState.Playing;
            vm.SyncTickForTests(TimeSpan.Zero);
            Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (!covered)
            {
                // Reference: the same ticks on the page never covered; the last one alone timed.
                for (var i = 0; i < positions - 1; i++) vm.SyncTickForTests(TimeSpan.FromMilliseconds(i * 100));
                Dispatcher.UIThread.RunJobs();
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var tick = System.Diagnostics.Stopwatch.StartNew();
                vm.SyncTickForTests(TimeSpan.FromMilliseconds((positions - 1) * 100));
                var tickMs = tick.Elapsed.TotalMilliseconds;
                tick.Restart();
                Dispatcher.UIThread.RunJobs();
                Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                return (tickMs, tick.Elapsed.TotalMilliseconds);
            }
            Noctis.Helpers.SheetCover.Set(host, true);
            for (var i = 0; i < positions; i++) vm.SyncTickForTests(TimeSpan.FromMilliseconds(i * 100));
            Assert.Equal(positions % LyricsViewModel.HeldChunk, vm.HeldPositionCount);
            player.Position = TimeSpan.FromMilliseconds(positions * 100);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Noctis.Helpers.SheetCover.Set(host, false);
            var replay = sw.Elapsed.TotalMilliseconds;
            Assert.Equal(0, vm.HeldPositionCount);
            sw.Restart();
            Dispatcher.UIThread.RunJobs();
            Avalonia.Headless.AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            return (replay, sw.Elapsed.TotalMilliseconds);
        }
        finally { win.Close(); }
    }

    /// <summary>Measurement (Debug, headless): writes %TEMP%/noctis-lyrics-catchup.txt.</summary>
    [AvaloniaFact]
    public async Task TheCatchUp_Cost()
    {
        await CatchUp(60, 600); // JIT warm-up
        var rows = new List<string>();
        foreach (var (lines, positions, covered) in new[] { (60, 600, false), (60, 600, true), (60, 1800, true),
                     (400, 600, false), (400, 600, true), (400, 6000, true), (400, 12_000, true) })
        {
            var best = (Replay: double.MaxValue, Layout: double.MaxValue);
            for (var run = 0; run < 3; run++)
            {
                var r = await CatchUp(lines, positions, covered);
                if (r.Replay + r.Layout < best.Replay + best.Layout) best = r;
            }
            rows.Add(covered
                ? $"lines={lines} covered_positions={positions} catchup_ms={best.Replay:0.00} layout_render_after_ms={best.Layout:0.00}"
                : $"lines={lines} never_covered one_tick_at={positions * 100}ms tick_ms={best.Replay:0.00} layout_render_after_ms={best.Layout:0.00}");
        }
        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "noctis-lyrics-catchup.txt"), rows);
    }

    [AvaloniaFact]
    public async Task CoveredThenShown_EndsExactlyWhereNeverCoveredDoes()
    {
        // Samples 150 (15 s) .. 520 (after the seek back, 30 s): covered. Checkpoints from the
        // first sample shown again on.
        var checkpoints = new[] { 521, 522, 600, 700, 834 };
        var never = await RunScript(_ => false, checkpoints);
        var once = await RunScript(i => i is >= 150 and < 521, checkpoints);
        Assert.Equal(never.Count, once.Count);
        for (var c = 0; c < never.Count; c++)
            Assert.Equal(never[c], once[c]);
    }

    [AvaloniaFact]
    public async Task CoveredUntilTheEnd_TheLastLineIsRightOnceItStops()
    {
        // Covered from 15 s to the end of the song: the stop replays what was held.
        var never = await RunScript(_ => false, Array.Empty<int>());
        var toTheEnd = await RunScript(i => i >= 150, Array.Empty<int>());
        Assert.Equal(never[^1], toTheEnd[^1]);
    }

    [AvaloniaFact]
    public async Task WhileCovered_NoRowChanges_TheWordClockIsOff_AndSamplesAreKept()
    {
        var (vm, player) = await Mount();
        var covered = false;
        vm.SetLyricsSurfaceVisible(true, () => covered);
        player.State = PlaybackState.Playing;
        vm.SyncTickForTests(TimeSpan.FromSeconds(1.2));
        Assert.True(vm.WantsWordClockForTests);
        var before = Snapshot(vm);

        covered = true;
        Assert.False(vm.WantsWordClockForTests);
        // Two minutes covered: the engine runs on what was kept every 30 s, but no row says so.
        var announced = 0;
        void Count(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => announced++;
        foreach (var line in vm.LyricLines)
        {
            line.PropertyChanged += Count;
            foreach (var w in line.Words ?? []) w.PropertyChanged += Count;
        }
        for (var ms = 1300; ms <= 121_200; ms += 100) vm.SyncTickForTests(TimeSpan.FromMilliseconds(ms));
        Assert.Equal(0, announced);
        Assert.InRange(vm.HeldPositionCount, 0, LyricsViewModel.HeldChunk - 1);

        // Shown again: the very next tick (or a cover change) catches up; nothing to remember.
        covered = false;
        player.Position = TimeSpan.FromSeconds(121.2);
        vm.RefreshSurfaceCover();
        DrainCatchUp(vm);
        Assert.True(announced > 0, "the catch-up announced nothing");
        Assert.NotEqual(before, Snapshot(vm));
        Assert.True(vm.WantsWordClockForTests);
    }

    /// <summary>The catch-up's own line changes are flagged (the views skip them) and the list is
    /// told once, at the end, where it belongs: one glide, not one per line that passed.</summary>
    [AvaloniaFact]
    public async Task TheCatchUp_IsFlagged_AndEndsWithOneScrollNotice()
    {
        var (vm, player) = await Mount();
        var covered = true;
        vm.SetLyricsSurfaceVisible(true, () => covered);
        player.State = PlaybackState.Playing;
        int during = 0, after = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(LyricsViewModel.ScrollLineIndex)) return;
            if (vm.IsCatchingUpFromCover) during++; else after++;
        };
        for (var ms = 0; ms <= 45_000; ms += 100) vm.SyncTickForTests(TimeSpan.FromMilliseconds(ms));
        Assert.Equal(0, after); // while covered nothing un-flagged reaches the views

        covered = false;
        player.Position = TimeSpan.FromSeconds(45);
        vm.RefreshSurfaceCover();
        DrainCatchUp(vm);
        Assert.True(during > 3, $"the replay passed {during} line changes");
        Assert.Equal(1, after); // the closing notice
    }

    [AvaloniaFact]
    public async Task ASurfaceThatCannotBeCovered_KeepsEverythingRunning()
    {
        // The mini player registers no check: with it open, the sheet over the main window
        // pauses nothing.
        var (vm, player) = await Mount();
        vm.SetLyricsSurfaceVisible(true, () => true); // the lyrics page, covered
        vm.SetLyricsSurfaceVisible(true);              // the mini player
        player.State = PlaybackState.Playing;
        Assert.False(vm.AllLyricsSurfacesCovered);
        var before = Snapshot(vm);
        vm.SyncTickForTests(TimeSpan.FromSeconds(1.2));
        Assert.Equal(0, vm.HeldPositionCount);
        Assert.NotEqual(before, Snapshot(vm));
        Assert.True(vm.WantsWordClockForTests);

        // The mini player closes: now every visible surface is covered.
        vm.SetLyricsSurfaceVisible(false);
        Assert.True(vm.AllLyricsSurfacesCovered);
    }

    [AvaloniaFact]
    public async Task ASurfaceGoingAway_IsNoLongerAskedAndCannotHoldTheLyrics()
    {
        var (vm, player) = await Mount();
        Func<bool> page = () => true;
        vm.SetLyricsSurfaceVisible(true, page);
        player.State = PlaybackState.Playing;
        Assert.True(vm.AllLyricsSurfacesCovered);
        vm.SyncTickForTests(TimeSpan.FromSeconds(5));
        Assert.Equal(1, vm.HeldPositionCount);

        // The page is detached while covered (navigated away, PageDeck): no surface left.
        vm.SetLyricsSurfaceVisible(false, page);
        Assert.False(vm.AllLyricsSurfacesCovered);
        // A new surface (the page attached again, not covered) catches up at once.
        vm.SetLyricsSurfaceVisible(true, () => false);
        DrainCatchUp(vm);
        Assert.True(vm.WantsWordClockForTests);
    }

    [AvaloniaFact]
    public async Task ATrackChangeWhileCovered_StartsTheNewLinesFromThePlayer()
    {
        var (vm, player) = await Mount();
        var covered = true;
        vm.SetLyricsSurfaceVisible(true, () => covered);
        player.State = PlaybackState.Playing;
        for (var ms = 0; ms <= 10_000; ms += 100) vm.SyncTickForTests(TimeSpan.FromMilliseconds(ms));
        Assert.True(vm.HeldPositionCount > 0);

        // New lyrics under the sheet: what was held belonged to the old lines.
        vm.LyricLines.Clear();
        Assert.Equal(0, vm.HeldPositionCount);
    }
}
