using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-18: Settings › Library, the fold under Group Untagged Albums stuttered while every
/// other fold glides. The view's fold is the same as theirs (the frames below, the Song Transitions
/// block beside it); the difference was the switch's own work: it regrouped the library while the
/// fold moved, and that rebuild's allocations paused the process for GC inside the glide (the
/// opt-in real-library probe at the end). The regroup now starts once the fold has played.
/// Frame by frame: a forced render tick, the UI thread's work timed, a real wait for the clock.
/// </summary>
public class SettingsGroupingFold1218Tests
{
    private readonly ITestOutputHelper _o;
    public SettingsGroupingFold1218Tests(ITestOutputHelper o) => _o = o;

    private static void Set(SettingsViewModel vm, string property, bool value) =>
        typeof(SettingsViewModel).GetProperty(property)!.SetValue(vm, value);

    private sealed record Run(List<double> FrameMs, List<double> Reveal, List<int> LibraryCalls, FakeLibraryService Library);

    private async Task<Run> Fold(string tab, string property, string? foldName, bool from, Func<SettingsView, CollapsibleContent>? find = null)
    {
        AddToPlaylistDialogTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        var vm = new SettingsViewModel(new TestPersistenceService(), lib, new FakeHistoryLog());
        Set(vm, property, from);
        vm.SelectedSettingsTab = tab;
        var view = new SettingsView { DataContext = vm };
        var window = new Window { Width = 920, Height = 900, Content = view };
        window.Show();
        try
        {
            for (var i = 0; i < 20; i++)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                await Task.Delay(16);
            }
            // Whatever the setup's own flip started is over before the measured one.
            await Task.Delay(SettingsViewModel.AlbumGroupingFoldWait(opening: true));
            Dispatcher.UIThread.RunJobs();
            lib.AlbumGroupingCalls.Clear();

            var fold = find?.Invoke(view) ?? view.FindControl<CollapsibleContent>(foldName!)!;
            var frames = new List<double>();
            var reveal = new List<double>();
            var calls = new List<int>();
            var sw = Stopwatch.StartNew();
            Set(vm, property, !from);
            Dispatcher.UIThread.RunJobs();
            frames.Add(sw.Elapsed.TotalMilliseconds);
            reveal.Add(fold.Reveal);
            calls.Add(lib.AlbumGroupingCalls.Count);
            for (var i = 0; i < 30; i++)
            {
                await Task.Delay(16);
                sw.Restart();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                frames.Add(sw.Elapsed.TotalMilliseconds);
                reveal.Add(fold.Reveal);
                calls.Add(lib.AlbumGroupingCalls.Count);
            }
            await Task.Delay(SettingsViewModel.AlbumGroupingFoldWait(opening: true));
            Dispatcher.UIThread.RunJobs();
            _o.WriteLine($"{property} {(from ? "on→off" : "off→on")}: frames ms [{string.Join(" ", frames.Select(f => f.ToString("0.0")))}]");
            _o.WriteLine($"   reveal [{string.Join(" ", reveal.Select(r => r.ToString("0.00")))}]");
            return new Run(frames, reveal, calls, lib);
        }
        finally { window.Close(); }
    }

    private static CollapsibleContent SongTransitionsBlock(SettingsView view) =>
        view.GetLogicalDescendants().OfType<RadioButton>().First(r => r.GroupName == "TransitionStyle")
            .GetLogicalAncestors().OfType<CollapsibleContent>().First();

    /// <summary>The fold plays as Song Transitions' does, and the library is asked to regroup only
    /// once it has settled: never while the reveal is between shut and open; once, after.</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Flip_TheFoldGlidesLikeSongTransitions_TheRegroupWaitsForIt(bool from)
    {
        var reference = await Fold(SettingsViewModel.TabAudio, nameof(SettingsViewModel.SongTransitionsEnabled), null, from, SongTransitionsBlock);
        var run = await Fold(SettingsViewModel.TabLibrary, nameof(SettingsViewModel.AlbumGroupingEnabled), "AlbumGroupingWriteTagsFold", from);

        // It moves (no snap) and lands where Song Transitions' does.
        Assert.Contains(run.Reveal, r => r is > 0.05 and < 0.95);
        Assert.Equal(reference.Reveal[^1], run.Reveal[^1], 3);
        for (var i = 0; i < run.Reveal.Count; i++)
            if (run.Reveal[i] is > 0.001 and < 0.999)
                Assert.True(run.LibraryCalls[i] == 0, $"the library regrouped while the fold was at {run.Reveal[i]:0.00} (frame {i})");
        Assert.Equal(new[] { !from }, run.Library.AlbumGroupingCalls);
    }

    /// <summary>Flipped and flipped back before the fold is over: one regroup, for the last value.</summary>
    [AvaloniaFact]
    public async Task FlipAndBack_InsideTheFold_RegroupsOnceForTheLastValue()
    {
        var lib = new FakeLibraryService();
        var vm = new SettingsViewModel(new TestPersistenceService(), lib, new FakeHistoryLog());
        Assert.True(vm.AlbumGroupingEnabled);
        vm.AlbumGroupingEnabled = false;
        await Task.Delay(60);
        Dispatcher.UIThread.RunJobs();
        vm.AlbumGroupingEnabled = true;
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(SettingsViewModel.AlbumGroupingFoldWait(opening: true) / 2);
            Dispatcher.UIThread.RunJobs();
        }
        Assert.Equal(new[] { true }, lib.AlbumGroupingCalls);
    }

    // ── Opt-in probe with the real library (NOCTIS_GROUPING_FOLD_PROBE=1; NOCTIS_GROUPING_FOLD_SONGS,
    //    NOCTIS_GROUPING_FOLD_LOOSE=0 for a library the grouping moves nothing in, as the owner's) ──

    /// <summary>A library.json of <paramref name="count"/> songs; with <paramref name="loose"/> a
    /// tenth of them untagged albums (no album-artist tag, one artist per song) the grouping re-keys.</summary>
    private static List<Noctis.Models.Track> ProbeSongs(string dir, int count, bool loose) =>
        Enumerable.Range(0, count).Select(i =>
        {
            var isLoose = loose && (i % 10 == 0 || i < count / 10);
            var album = isLoose ? $"Loose {i % (count / 100 + 1)}" : $"Album {i / 12}";
            var artist = isLoose ? $"Artist {i}" : $"Artist {i / 120}";
            return new Noctis.Models.Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i}", Artist = artist, AlbumArtist = artist, Album = album,
                AlbumArtistFromTag = !isLoose,
                AlbumId = Noctis.Models.Track.ComputeAlbumId(artist, album),
                FilePath = Path.Combine(dir, "music", isLoose ? $"loose{i % (count / 100 + 1)}" : $"a{i / 12}", $"{i}.mp3"),
                Duration = TimeSpan.FromSeconds(200), TrackNumber = i % 12 + 1,
            };
        }).ToList();

    /// <summary>Records whether each index write ran on the UI thread; the rest passes through.</summary>
    private sealed class ThreadRecordingIndex(Noctis.Services.ISqliteLibraryIndexService inner) : Noctis.Services.ISqliteLibraryIndexService
    {
        public List<bool> UpsertsOnUiThread { get; } = new();
        public Task UpsertTracksAsync(IEnumerable<Noctis.Models.Track> tracks, CancellationToken ct = default)
        {
            lock (UpsertsOnUiThread) UpsertsOnUiThread.Add(Dispatcher.UIThread.CheckAccess());
            return inner.UpsertTracksAsync(tracks, ct);
        }
        public Task InitializeAsync(CancellationToken ct = default) => inner.InitializeAsync(ct);
        public Task MigrateFromJsonIfEmptyAsync(IEnumerable<Noctis.Models.Track> tracks, CancellationToken ct = default) => inner.MigrateFromJsonIfEmptyAsync(tracks, ct);
        public Task DeleteTracksAsync(IEnumerable<Guid> trackIds, CancellationToken ct = default) => inner.DeleteTracksAsync(trackIds, ct);
        public Task ClearAsync(CancellationToken ct = default) => inner.ClearAsync(ct);
        public Task ReplaceAllAsync(IEnumerable<Noctis.Models.Track> tracks, CancellationToken ct = default) => inner.ReplaceAllAsync(tracks, ct);
        public Task<int> CountAsync(CancellationToken ct = default) => inner.CountAsync(ct);
        public Task UpsertUserStateAsync(IEnumerable<Noctis.Models.Track> tracks, CancellationToken ct = default) => inner.UpsertUserStateAsync(tracks, ct);
        public Task<Dictionary<Guid, Noctis.Services.TrackUserState>> LoadUserStateAsync(CancellationToken ct = default) => inner.LoadUserStateAsync(ct);
        public Task SeedUserStateIfEmptyAsync(IEnumerable<Noctis.Models.Track> tracks, CancellationToken ct = default) => inner.SeedUserStateIfEmptyAsync(tracks, ct);
        public Task ClearUserStateAsync(CancellationToken ct = default) => inner.ClearUserStateAsync(ct);
    }

    /// <summary>
    /// 12-18: right after the fold, the regroup wrote the songs it re-keyed into the SQLite index on
    /// the UI thread (Microsoft.Data.Sqlite's async calls run synchronously): 39-52 ms for the 1,520
    /// songs of an 8,000-song probe library. The write runs on the pool now; the pages still hear
    /// LibraryUpdated on the UI thread, after it.
    /// </summary>
    [AvaloniaFact]
    public async Task Regroup_WritesTheIndexOffTheUiThread_AndTellsThePagesOnIt()
    {
        var dir = Path.Combine(Path.GetTempPath(), "noctis-groupfold-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var persistence = new Noctis.Services.PersistenceService(Path.Combine(dir, "data"));
            await persistence.SaveSettingsAsync(new Noctis.Models.AppSettings { AlbumGroupingOriginalsRead = true });
            await persistence.SaveLibraryAsync(ProbeSongs(dir, 600, loose: true));
            var index = new ThreadRecordingIndex(new Noctis.Services.SqliteLibraryIndexService(persistence));
            var library = new Noctis.Services.LibraryService(new Noctis.Services.MetadataService(), persistence,
                index, new NoctisAccountLibraryTests.NoOpAudit());
            await library.LoadAsync();
            await library.SetAlbumGroupingAsync(true);
            var updatedOnUiThread = new List<bool>();
            library.LibraryUpdated += (_, _) => updatedOnUiThread.Add(Dispatcher.UIThread.CheckAccess());
            lock (index.UpsertsOnUiThread) index.UpsertsOnUiThread.Clear();

            Assert.True(Dispatcher.UIThread.CheckAccess());
            var moved = await library.SetAlbumGroupingAsync(false);

            Assert.True(moved > 0);
            lock (index.UpsertsOnUiThread)
            {
                Assert.NotEmpty(index.UpsertsOnUiThread);
                Assert.DoesNotContain(true, index.UpsertsOnUiThread);
            }
            Assert.NotEmpty(updatedOnUiThread);
            Assert.DoesNotContain(false, updatedOnUiThread);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    /// <summary>Flips <paramref name="flip"/> and watches <paramref name="fold"/> for 60 frames:
    /// the UI thread's work per frame, the wall gap between frames, and what the whole process
    /// allocated and paused for GC while the glide was moving.</summary>
    private async Task<(double WorstUi, double GcPauseMs, double AllocMb)> Watch(string label, CollapsibleContent fold, Action flip)
    {
        var frames = new List<double>();
        var reveal = new List<double>();
        var stamps = new List<double>();
        var pause0 = GC.GetTotalPauseDuration();
        var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
        var gcAtGlideEnd = (Pause: TimeSpan.Zero, Alloc: 0L);
        var clock = Stopwatch.StartNew();
        var sw = Stopwatch.StartNew();
        flip();
        Dispatcher.UIThread.RunJobs();
        frames.Add(sw.Elapsed.TotalMilliseconds);
        reveal.Add(fold.Reveal);
        stamps.Add(clock.Elapsed.TotalMilliseconds);
        var settled = false;
        for (var i = 0; i < 60; i++)
        {
            await Task.Delay(16);
            sw.Restart();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            frames.Add(sw.Elapsed.TotalMilliseconds);
            reveal.Add(fold.Reveal);
            stamps.Add(clock.Elapsed.TotalMilliseconds);
            if (!settled && fold.Reveal is < 0.001 or > 0.999)
            {
                settled = true;
                gcAtGlideEnd = (GC.GetTotalPauseDuration() - pause0, GC.GetTotalAllocatedBytes(precise: true) - alloc0);
            }
        }
        var glide = reveal.FindIndex(1, r => r is < 0.001 or > 0.999);
        var gaps = stamps.Zip(stamps.Skip(1), (a, b) => b - a).Take(glide).ToList();
        var worst = frames.Take(glide + 1).Max();
        // After the glide the regroup's continuations can also run while the loop awaits its 16 ms
        // (the test's dispatcher runs them then), so the gap between frames is the measure there.
        var gapsAfter = stamps.Zip(stamps.Skip(1), (a, b) => b - a).Skip(glide).ToList();
        _o.WriteLine($"{label}: glide {stamps[glide]:0} ms; in it worst UI frame {worst:0.0} ms, worst gap {gaps.DefaultIfEmpty(0).Max():0} ms, " +
                     $"GC pause {gcAtGlideEnd.Pause.TotalMilliseconds:0.0} ms, allocated {gcAtGlideEnd.Alloc / 1048576.0:0.0} MB; " +
                     $"after it worst UI frame {frames.Skip(glide + 1).DefaultIfEmpty(0).Max():0.0} ms, worst gap {gapsAfter.DefaultIfEmpty(0).Max():0} ms");
        _o.WriteLine($"   UI ms [{string.Join(" ", frames.Select(f => f.ToString("0")))}]");
        _o.WriteLine($"   at ms [{string.Join(" ", stamps.Select(f => f.ToString("0")))}]");
        _o.WriteLine($"   reveal [{string.Join(" ", reveal.Select(r => r.ToString("0.00")))}]");
        return (worst, gcAtGlideEnd.Pause.TotalMilliseconds, gcAtGlideEnd.Alloc / 1048576.0);
    }

    [AvaloniaFact]
    public async Task Probe_GroupingFold_RealLibrary()
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_GROUPING_FOLD_PROBE") != "1") return;
        var count = int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_GROUPING_FOLD_SONGS"), out var n) ? n : 8000;
        var loose = Environment.GetEnvironmentVariable("NOCTIS_GROUPING_FOLD_LOOSE") != "0";
        var dir = Path.Combine(Path.GetTempPath(), "noctis-groupfold-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        // The other pages' warm-up runs its slices in the same frames (one step 15-48 ms on a cold
        // process); off, the frames hold the flip's and the regroup's work alone.
        var keepWarmUp = SettingsView.WarmUpEnabled;
        SettingsView.WarmUpEnabled = Environment.GetEnvironmentVariable("NOCTIS_GROUPING_FOLD_WARMUP") == "1";
        try
        {
            AddToPlaylistDialogTests.EnsureAppStyles();
            var persistence = new Noctis.Services.PersistenceService(Path.Combine(dir, "data"));
            await persistence.SaveSettingsAsync(new Noctis.Models.AppSettings { AlbumGroupingOriginalsRead = true });
            await persistence.SaveLibraryAsync(ProbeSongs(dir, count, loose));
            var library = new Noctis.Services.LibraryService(new Noctis.Services.MetadataService(), persistence,
                new Noctis.Services.SqliteLibraryIndexService(persistence), new NoctisAccountLibraryTests.NoOpAudit());
            await library.LoadAsync();
            await library.SetAlbumGroupingAsync(true);

            var vmPersistence = new TestPersistenceService();
            var vm = new SettingsViewModel(vmPersistence, library, new FakeHistoryLog());
            // The pages the app keeps listening to the library.
            var player = new PlayerViewModel(new FakeAudioPlayer(), library, vmPersistence, new FakeAnimatedCoverService());
            var sidebar = new SidebarViewModel(vmPersistence, library);
            var pages = new object[]
            {
                new LibraryAlbumsViewModel(library, player, sidebar, vm),
                new LibrarySongsViewModel(library, player, sidebar, vmPersistence, vm),
                new LibraryArtistsViewModel(library, player, sidebar),
            };
            vm.SelectedSettingsTab = SettingsViewModel.TabLibrary;
            var view = new SettingsView { DataContext = vm };
            var window = new Window { Width = 920, Height = 900, Content = view };
            window.Show();
            try
            {
                for (var i = 0; i < 30; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    await Task.Delay(16);
                }
                var grouping = view.FindControl<CollapsibleContent>("AlbumGroupingWriteTagsFold")!;
                var smallToggle = view.GetVisualDescendants().OfType<LottieToggle>()
                    .Single(t => Avalonia.Automation.AutomationProperties.GetName(t) == Noctis.Localization.Loc.T("Settings.HideSmallArtists"));
                var small = smallToggle.GetVisualAncestors().OfType<Border>().First(b => b.Classes.Contains("setting-row"))
                    .GetLogicalDescendants().OfType<CollapsibleContent>().First();
                _o.WriteLine($"── {count} songs, {(loose ? "a tenth untagged albums" : "every album tagged (nothing to move)")} ──");
                for (var round = 0; round < 2; round++)
                {
                    await Watch("Hide Small Artists on ", small, () => vm.HideSmallArtists = true);
                    await Watch("Hide Small Artists off", small, () => vm.HideSmallArtists = false);
                    await Watch("Group Untagged Albums off", grouping, () => vm.AlbumGroupingEnabled = false);
                    await Watch("Group Untagged Albums on ", grouping, () => vm.AlbumGroupingEnabled = true);
                }
                GC.KeepAlive(pages);
            }
            finally { window.Close(); }
        }
        finally
        {
            SettingsView.WarmUpEnabled = keepWarmUp;
            try { Directory.Delete(dir, true); } catch { }
        }
    }
}
