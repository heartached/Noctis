using System.Diagnostics;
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
/// GitHub #281, 12-06 audit: what the Statistics Formats rows and the format lists cost on a big
/// library (the owner's condition: "not hard on the app"). Synthetic libraries of 50,000 and
/// 200,000 songs (no files), the codec strings the scan stores. Each figure is printed; the
/// asserts hold the UI thread to the batch's budget at 50,000 songs.
/// </summary>
public class FormatListCostTests
{
    private readonly ITestOutputHelper _output;
    public FormatListCostTests(ITestOutputHelper output) => _output = output;

    /// <summary>40 % MP3, 30 % FLAC, 12 % AAC, 6 % ALAC, 6 % Opus, 4 % WAV, 2 % Vorbis.</summary>
    internal static List<Track> Library(int count)
    {
        var tracks = new List<Track>(count);
        for (var i = 0; i < count; i++)
        {
            var (ext, codec, bitrate) = (i % 50) switch
            {
                < 20 => (".mp3", "MPEG Version 1 Audio, Layer 3", 128 + i % 193),
                < 35 => (".flac", "Flac Audio", 900 + i % 400),
                < 41 => (".m4a", "MPEG-4 Audio (mp4a)", 96 + i % 161),
                < 44 => (".m4a", "MPEG-4 Audio (alac)", 1000),
                < 47 => (".opus", "Opus Version 1 Audio", 96 + i % 65),
                < 49 => (".wav", "PCM Audio", 1411),
                _ => (".ogg", "Vorbis Version 0 Audio", 112 + i % 100),
            };
            tracks.Add(new Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i}", Artist = $"Artist {i % 900}", AlbumArtist = $"Artist {i % 900}",
                Album = $"Album {i % 4000}", FilePath = $"D:/Music/{i % 900}/{i % 4000}/{i}{ext}", Codec = codec,
                Bitrate = bitrate, SampleRate = 44100, BitsPerSample = codec.Contains("PCM") || codec.Contains("Flac") ? 16 : 0,
                Duration = TimeSpan.FromSeconds(120 + i % 240), DateAdded = new DateTime(2020, 1, 1).AddMinutes(i),
            });
        }
        return tracks;
    }

    /// <summary>The garbage collector's share of the last <see cref="Drive"/> (pauses stop the UI thread too).</summary>
    private static string LastGc = "";

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);

    /// <summary>CPU time this (the UI) thread has used, in ms: unlike wall time it does not count
    /// the moments the thread waited for a core (other builds share the machine).</summary>
    private static double UiCpuMs()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user);
        return (kernel + user) / 10_000.0;
    }

    private static long Allocated() => GC.GetTotalAllocatedBytes(precise: true);

    /// <summary>Runs the dispatcher until <paramref name="done"/>; returns the longest single
    /// pass (UI thread busy in one go) and the total wall time.</summary>
    /// <summary>The longest single pass in UI-thread CPU time, of the last <see cref="Drive"/>.</summary>
    private static double LastCpuMs;

    private static async Task<(long LongestMs, long TotalMs)> Drive(Func<bool> done, Action start, int budgetMs = 60000)
    {
        var cpuLongest = 0.0;
        var gcPause = GC.GetTotalPauseDuration();
        var gen2 = GC.CollectionCount(2);
        var total = Stopwatch.StartNew();
        var first = Stopwatch.StartNew();
        var cpu0 = UiCpuMs();
        start();
        var longest = first.ElapsedMilliseconds;
        cpuLongest = UiCpuMs() - cpu0;
        var deadline = Environment.TickCount64 + budgetMs;
        while (!done() && Environment.TickCount64 < deadline)
        {
            var pass = Stopwatch.StartNew();
            var cpu = UiCpuMs();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            longest = Math.Max(longest, pass.ElapsedMilliseconds);
            cpuLongest = Math.Max(cpuLongest, UiCpuMs() - cpu);
            await Task.Delay(2);
        }
        for (var i = 0; i < 4; i++)
        {
            var pass = Stopwatch.StartNew();
            var cpu = UiCpuMs();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            longest = Math.Max(longest, pass.ElapsedMilliseconds);
            cpuLongest = Math.Max(cpuLongest, UiCpuMs() - cpu);
        }
        LastCpuMs = cpuLongest;
        Assert.True(done(), "did not finish");
        LastGc = $"GC pauses {(GC.GetTotalPauseDuration() - gcPause).TotalMilliseconds:0} ms, gen2 {GC.CollectionCount(2) - gen2}";
        return (longest, total.ElapsedMilliseconds);
    }

    [AvaloniaTheory]
    [InlineData(50_000)]
    [InlineData(200_000)]
    public async Task StatisticsRows_AndFormatLists_OnABigLibrary(int count)
    {
        StatisticsFormatListsTests.EnsureAppStyles();
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(Library(count));
        // Warm the code paths once on a small library (JIT), so the figures are the work itself.
        {
            var warm = new FakeLibraryService();
            warm.TrackList.AddRange(Library(2_000));
            var w = new StatisticsViewModel(warm, new StatisticsNumbersTests.History(Array.Empty<PlayHistoryEvent>()));
            await w.RefreshAsync();
            StatisticsViewModel.Compute(warm.TrackList, Array.Empty<Album>(), Array.Empty<Artist>(), Array.Empty<PlayHistoryEvent>(), ListeningPeriod.AllTime, DateTime.Now, null);
        }

        // 1. The Statistics page's Formats rows: Compute runs off the UI thread; the UI thread
        //    takes the library snapshot and writes the results.
        var stats = new StatisticsViewModel(lib, new StatisticsNumbersTests.History(Array.Empty<PlayHistoryEvent>()));
        var computeSw = Stopwatch.StartNew();
        var a0 = Allocated();
        var computed = StatisticsViewModel.Compute(lib.TrackList, Array.Empty<Album>(), Array.Empty<Artist>(), Array.Empty<PlayHistoryEvent>(), ListeningPeriod.AllTime, DateTime.Now, null);
        var computeMs = computeSw.ElapsedMilliseconds;
        var computeBytes = Allocated() - a0;
        Task? refresh = null;
        var statsUi = await Drive(() => refresh is { IsCompleted: true } && stats.FormatBreakdown.Count > 0, () => refresh = stats.RefreshAsync());
        Assert.Equal(computed.FormatBreakdown.Count, stats.FormatBreakdown.Count);
        _output.WriteLine($"{count:N0} songs, Statistics refresh: Compute (background) {computeMs} ms, {computeBytes / 1024 / 1024.0:0.0} MB allocated; UI thread longest pass {statsUi.LongestMs} ms ({LastCpuMs:0} ms CPU), total {statsUi.TotalMs} ms; {stats.FormatBreakdown.Count} rows");
        // The rows are counted off the UI thread: the UI thread only snapshots and writes them.
        if (count == 50_000) Assert.True(statsUi.LongestMs < 50, $"Statistics refresh: UI thread {statsUi.LongestMs} ms");

        // 2. A format list (MP3: 40 % of the songs) and the Lossy songs list (60 %), each shown
        //    in its view, as the shell shows them.
        foreach (var scope in new[] { FormatSongsScope.ForFormat("MP3"), FormatSongsScope.Lossy })
        {
            var expected = lib.TrackList.Count(scope.Contains);
            var persistence = new TestPersistenceService();
            var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
            var vm = new FormatSongsViewModel(scope, lib, player, new SidebarViewModel(persistence, lib), persistence, expected);
            var view = new LibrarySongsView { DataContext = vm };
            var window = new Window { Width = 1400, Height = 900, Content = view };
            // The empty page first (its template, header, column layout), then the songs.
            var build = Stopwatch.StartNew();
            window.Show();
            for (var i = 0; i < 4; i++) { Dispatcher.UIThread.RunJobs(); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); }
            var buildMs = build.ElapsedMilliseconds;
            var a1 = Allocated();
            var open = await Drive(() => vm.FilteredTracks.Count == expected, () => vm.IsActive = true);
            var openBytes = Allocated() - a1;
            var name = scope.IsLossy ? "Lossy songs" : "MP3 list";
            _output.WriteLine($"{count:N0} songs, {name} ({expected:N0}): empty page {buildMs} ms, then the songs {open.TotalMs} ms, UI thread longest pass {open.LongestMs} ms ({LastCpuMs:0} ms CPU), {openBytes / 1024 / 1024.0:0.0} MB allocated, {LastGc}, rows made {view.GetVisualDescendants().OfType<ListBoxItem>().Count()}");
            // Filter and sort run off the UI thread and the rows are virtualized: what is left on the
            // UI thread is laying out the ~16 rows on screen, the Songs page's own cost (it does not
            // grow with the library; headless figures vary with GC and first-use, hence the margin).
            Assert.InRange(view.GetVisualDescendants().OfType<ListBoxItem>().Count(), 1, 200);
            Assert.True(open.LongestMs < 1500, $"{name} open: UI thread {open.LongestMs} ms");

            foreach (var column in new[] { "Format", "Bitrate" })
            {
                var changed = 0;
                void OnChanged(object? s, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => changed++;
                vm.FilteredTracks.CollectionChanged += OnChanged;
                var a2 = Allocated();
                var sort = await Drive(() => changed > 0, () => vm.SortCommand.Execute(column));
                var sortBytes = Allocated() - a2;
                vm.FilteredTracks.CollectionChanged -= OnChanged;
                _output.WriteLine($"{count:N0} songs, {name}: sort by {column} {sort.TotalMs} ms, UI thread longest pass {sort.LongestMs} ms ({LastCpuMs:0} ms CPU), {sortBytes / 1024 / 1024.0:0.0} MB allocated, {LastGc}");
                Assert.True(sort.LongestMs < 1500, $"{name} sort by {column}: UI thread {sort.LongestMs} ms");
            }
            window.Close();
            vm.Dispose();
        }
    }

    /// <summary>Nothing of #281 runs while nobody looks: library updates (a scan raises one every
    /// ~1.5 s) rebuild neither the Statistics rows nor a format list left in Back history.</summary>
    [AvaloniaFact]
    public async Task LibraryUpdates_WhileNotShown_RebuildNothing()
    {
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(Library(5_000));
        var stats = new StatisticsViewModel(lib, new StatisticsNumbersTests.History(Array.Empty<PlayHistoryEvent>()));
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var list = new FormatSongsViewModel(FormatSongsScope.Lossy, lib, player, new SidebarViewModel(persistence, lib), persistence);
        list.IsActive = true;
        await Drive(() => list.FilteredTracks.Count > 0, () => { });
        list.IsActive = false; // left: Back to Statistics, then elsewhere
        var rebuilds = 0;
        list.FilteredTracks.CollectionChanged += (_, _) => rebuilds++;
        var statsWrites = 0;
        stats.PropertyChanged += (_, _) => statsWrites++;
        stats.FormatBreakdown.CollectionChanged += (_, _) => statsWrites++;

        for (var i = 0; i < 5; i++)
        {
            lib.TrackList.Add(new Track { Id = Guid.NewGuid(), Title = $"New {i}", FilePath = $"D:/n/{i}.mp3", Codec = "MPEG Version 1 Audio, Layer 3" });
            lib.RaiseLibraryUpdated();
            for (var p = 0; p < 10; p++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(5); }
        }
        Assert.Equal(0, rebuilds);
        Assert.Equal(0, statsWrites);
        Assert.Equal(0, stats.FormatBreakdown.Count); // never opened: never computed

        // Shown again: one catch-up, with the new songs.
        var expected = lib.TrackList.Count(FormatSongsScope.Lossy.Contains);
        await Drive(() => list.FilteredTracks.Count == expected, () => list.IsActive = true);
        Assert.Equal(expected, list.FilteredTracks.Count);
        list.Dispose();
    }
}
