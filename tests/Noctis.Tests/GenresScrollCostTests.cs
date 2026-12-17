using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-16 owner: "the genres page is very unstable. When I scroll down it lags the app and it
/// feels like 10 fps in comparison to other sections of the app." The Genres page (one row per
/// genre) measured against the Artists list view and Songs in the same headless window: what a
/// row is made of, what a 40 px wheel step costs on the UI thread (its own CPU cycles, not wall
/// time: other builds share the PC), allocations and controls built per step, and what a
/// library update that changes nothing does to the list.
/// </summary>
public class GenresScrollCostTests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"noctis-genrescroll-{Guid.NewGuid():N}");

    public GenresScrollCostTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")] private static extern bool QueryThreadCycleTime(IntPtr thread, out ulong cycles);

    /// <summary>UI-thread CPU cycles so far, in millions (Windows; 0 elsewhere).</summary>
    private static double Mcycles()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        QueryThreadCycleTime(GetCurrentThread(), out var c);
        return c / 1e6;
    }

    internal static void EnsureAppStyles()
    {
        var app = Application.Current!;
        if (app.Resources.TryGetResource("HeartFillIcon", null, out _)) return;
        app.Resources["InterSemiBold"] = FontFamily.Default;
        app.Resources.MergedDictionaries.Add(new ResourceInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Icons.axaml") });
        app.Styles.Add(new StyleInclude(new Uri("avares://Noctis/")) { Source = new Uri("avares://Noctis.UI/Assets/Styles.axaml") });
    }

    private static void Pump(int n = 3)
    {
        for (var i = 0; i < n; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static async Task PumpUntil(Func<bool> condition, int budgetMs = 10000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !condition())
        {
            Pump(1);
            await Task.Delay(5);
        }
        Pump();
    }

    /// <summary>The owner's window: 2560 px wide at 125 %, about 1,100 logical px tall.</summary>
    private const int WindowWidth = 2048, WindowHeight = 1094;

    private List<string> Covers(int count)
    {
        var paths = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var p = Path.Combine(_dir, $"cover{i}.jpg");
            if (!File.Exists(p)) HiDpiGridScrollCostTests.WriteCover(p, 600, i + 1, SKEncodedImageFormat.Jpeg);
            paths.Add(p);
        }
        return paths;
    }

    /// <summary>A library like the owner's in shape: <paramref name="genres"/> genres over
    /// 1,340 albums of about six songs, each album with a cover.</summary>
    private FakeLibraryService GenreLibrary(int genres, List<string> covers)
    {
        var lib = new FakeLibraryService();
        var rnd = new Random(7);
        for (var a = 0; a < 1340; a++)
        {
            // Skewed: a few genres hold most albums, every genre holds at least one.
            var g = a < genres ? a : (int)(Math.Pow(rnd.NextDouble(), 2.5) * genres);
            var album = new Album
            {
                Id = Guid.NewGuid(), Name = $"Album {a:0000}", Artist = $"Artist {a % 300}", Year = 2000 + a % 25,
                ArtworkPath = covers[a % covers.Count],
            };
            for (var t = 0; t < 6; t++)
            {
                var track = new Track
                {
                    Id = Guid.NewGuid(), Title = $"Song {a}-{t}", Artist = album.Artist, AlbumArtist = album.Artist,
                    Album = album.Name, AlbumId = album.Id, Genre = $"Genre {g:000} {(char)('A' + g % 26)}wave",
                    FilePath = Path.Combine(_dir, "m", $"{a}-{t}.flac"), Duration = TimeSpan.FromSeconds(150 + rnd.Next(200)),
                    TrackNumber = t + 1,
                };
                album.Tracks.Add(track);
                lib.TrackList.Add(track);
            }
            ((List<Album>)lib.Albums).Add(album);
        }
        return lib;
    }

    private static PlayerViewModel Player(FakeLibraryService lib) =>
        new(new FakeAudioPlayer(), lib, new TestPersistenceService(), new FakeAnimatedCoverService());

    private sealed record Mounted(string Page, ListBox List, Window Window, int Rows);

    private async Task<Mounted> MountGenres(int genres, Action<GenresViewModel>? keep = null)
    {
        EnsureAppStyles();
        var lib = GenreLibrary(genres, Covers(24));
        var vm = new GenresViewModel(lib, Player(lib));
        // The list look; the colour wall (the default since 12-16) has its own tests (GenreWallTests).
        vm.ViewMode = "list";
        keep?.Invoke(vm);
        var view = new GenresView { DataContext = vm };
        var window = new Window { Width = WindowWidth, Height = WindowHeight, Content = view };
        window.Show();
        vm.IsActive = true;
        await PumpUntil(() => vm.Rows.Count == genres);
        Assert.Equal(genres, vm.Rows.Count);
        return new Mounted("genres", view.FindControl<ListBox>("GenreList")!, window, genres);
    }

    private async Task<Mounted> MountArtistsList(int count)
    {
        EnsureAppStyles();
        var covers = Covers(24);
        var lib = new FakeLibraryService();
        for (var i = 0; i < count; i++)
        {
            var name = $"Artist {i:000} {(char)('A' + i % 26)}wave";
            lib.TrackList.Add(new Track { Id = Guid.NewGuid(), Title = $"Song {i}", Artist = name, AlbumArtist = name, Album = $"Album {i}",
                FilePath = Path.Combine(_dir, "a", $"{i}.flac"), Duration = TimeSpan.FromMinutes(3), Genre = "Rock" });
            lib.ArtistList.Add(new Artist { Id = Guid.NewGuid(), Name = name, TrackCount = 1, AlbumCount = 1, ImagePath = covers[i % covers.Count] });
        }
        var vm = new LibraryArtistsViewModel(lib);
        var view = new LibraryArtistsView { DataContext = vm };
        var window = new Window { Width = WindowWidth, Height = WindowHeight, Content = view };
        window.Show();
        vm.Refresh();
        if (!vm.IsListView) vm.ToggleViewModeCommand.Execute(null);
        await PumpUntil(() => vm.ListRows.Count == count);
        Assert.Equal(count, vm.ListRows.Count);
        return new Mounted("artists-list", view.FindControl<ListBox>("ArtistTable")!, window, count);
    }

    private async Task<Mounted> MountSongs(int count)
    {
        EnsureAppStyles();
        var covers = Covers(24);
        var lib = new FakeLibraryService();
        for (var i = 0; i < count; i++)
            lib.TrackList.Add(new Track
            {
                Id = Guid.NewGuid(), Title = $"Song {i:0000}", Artist = $"Artist {i % 37}", Album = $"Album {i / 12}",
                FilePath = Path.Combine(_dir, "s", $"{i:0000}.mp3"), Duration = TimeSpan.FromMinutes(3),
                TrackNumber = i % 12 + 1, Year = 1970 + i % 50, AlbumArtworkPath = covers[(i / 12) % covers.Count],
            });
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var vm = new LibrarySongsViewModel(lib, player, new SidebarViewModel(persistence, lib), persistence);
        var view = new LibrarySongsView { DataContext = vm };
        var window = new Window { Width = WindowWidth, Height = WindowHeight, Content = view };
        window.Show();
        vm.IsActive = true;
        await PumpUntil(() => vm.FilteredTracks.Count == count);
        return new Mounted("songs", view.TrackList, window, count);
    }

    private static ScrollViewer Scroller(ListBox list) => list.FindDescendantOfType<ScrollViewer>()!;

    internal sealed record Cost(string Page, int Rows, int RowControls, int Frames, double ViewportPx,
        double McPerFrame, double MsPerFrame, double KbPerFrame, double LoadedPerFrame, int Containers, int TemplateRoots)
    {
        /// <summary>40 px steps per screen of rows.</summary>
        public double FramesPerScreen => ViewportPx / 40.0;
        public double McPerScreen => McPerFrame * FramesPerScreen;
        public double KbPerScreen => KbPerFrame * FramesPerScreen;
        public double LoadedPerScreen => LoadedPerFrame * FramesPerScreen;
        public override string ToString() =>
            $"{Page,-13} rows {Rows,4} | row controls {RowControls,3} | {Frames,4} steps | {McPerFrame,6:0.00} Mcyc/step {MsPerFrame,6:0.00} ms/step | " +
            $"{KbPerFrame,7:0.0} KB/step | built {LoadedPerFrame,5:0.0}/step | per screen: {McPerScreen,6:0.0} Mcyc {KbPerScreen,7:0} KB {LoadedPerScreen,6:0} built | " +
            $"containers {Containers}, template roots {TemplateRoots}";
    }

    /// <summary>Controls in one realized row (the ListBoxItem and everything under it).</summary>
    internal static int RowControls(ListBox list) =>
        list.GetVisualDescendants().OfType<ListBoxItem>().Where(i => i.IsVisible)
            .Select(i => 1 + i.GetVisualDescendants().Count()).DefaultIfEmpty(0).Max();

    /// <summary>A wheel glide (40 px a step) down the whole list and back up, twice; the second
    /// pass (covers decoded, rows warm) is the one reported.</summary>
    internal static Cost Glide(string page, ListBox list, int rows)
    {
        var sv = Scroller(list);
        var max = sv.Extent.Height - sv.Viewport.Height;
        Assert.True(max > 200, $"{page}: nothing to scroll (extent {sv.Extent.Height:0}, viewport {sv.Viewport.Height:0})");
        var offsets = new List<double>();
        for (var y = 0.0; y <= max; y += 40) offsets.Add(y);
        for (var y = max; y >= 0; y -= 40) offsets.Add(y);

        var loaded = 0;
        using var counter = Control.LoadedEvent.AddClassHandler(typeof(Control), (_, _) => loaded++, handledEventsToo: true);
        Cost? result = null;
        for (var pass = 0; pass < 2; pass++)
        {
            sv.Offset = new Vector(0, 0);
            Pump();
            var containers = new HashSet<Control>(ReferenceEqualityComparer.Instance);
            var roots = new HashSet<Control>(ReferenceEqualityComparer.Instance);
            double mc = 0, ms = 0;
            long bytes = 0;
            var loaded0 = loaded;
            foreach (var y in offsets)
            {
                var b = GC.GetAllocatedBytesForCurrentThread();
                var c = Mcycles();
                var sw = Stopwatch.StartNew();
                sv.Offset = new Vector(0, y);
                Pump(1);
                ms += sw.Elapsed.TotalMilliseconds;
                mc += Mcycles() - c;
                bytes += GC.GetAllocatedBytesForCurrentThread() - b;
                foreach (var row in list.GetVisualDescendants().OfType<ListBoxItem>())
                {
                    containers.Add(row);
                    if (row.Presenter?.Child is { } child) roots.Add(child);
                }
            }
            var n = offsets.Count;
            result = new Cost(page, rows, RowControls(list), n, sv.Viewport.Height, mc / n, ms / n, bytes / 1024.0 / n,
                (loaded - loaded0) / (double)n, containers.Count, roots.Count);
        }
        sv.Offset = new Vector(0, 0);
        Pump();
        return result!;
    }

    // ── Kept so (always run) ──

    /// <summary>Before: Avalonia's panel built every row scrolled in from its template (182
    /// template roots for 20 containers in one glide, ~21 controls built and ~420 KB a 40 px
    /// step, ~6x the Artists list's UI-thread cycles). Now rows are parked and re-bound.</summary>
    [AvaloniaFact]
    public async Task GenresList_ReusesItsRows_WhileScrolling_AndARowStaysSmall()
    {
        var g = await MountGenres(100);
        try
        {
            Assert.IsType<RetainingVirtualizingStackPanel>(g.List.ItemsPanelRoot);
            var cost = Glide(g.Page, g.List, g.Rows);
            _o.WriteLine(cost.ToString());
            Assert.Equal(cost.Containers, cost.TemplateRoots);
            Assert.True(cost.LoadedPerFrame < 0.5, $"{cost.LoadedPerFrame:0.0} controls built a step");
            Assert.True(cost.KbPerFrame < 200, $"{cost.KbPerFrame:0} KB a step");
            // A row: cover, name, three counts, Play + Shuffle (32 controls on 12-16).
            Assert.InRange(cost.RowControls, 1, 32);

            // Every realized row shows its own genre after the glide.
            foreach (var row in g.List.GetRealizedContainers()!)
            {
                var index = g.List.IndexFromContainer(row);
                Assert.Same(((System.Collections.IList)g.List.ItemsSource!)[index], ((ListBoxItem)row).Content);
            }
        }
        finally { g.Window.Close(); Pump(); }
    }

    private static FakeLibraryService LibraryOf(GenresViewModel vm) =>
        (FakeLibraryService)typeof(GenresViewModel).GetField("_library", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(vm)!;

    /// <summary>Before: every LibraryUpdated (a scan raises one every ~1.5 s; plays, covers and
    /// tag passes raise more) handed the list fresh rows by a Reset, rebuilding every shown row.</summary>
    [AvaloniaFact]
    public async Task UnchangedLibraryUpdate_LeavesTheList_RowsSelectionAndScrollAlone()
    {
        GenresViewModel? vm = null;
        var g = await MountGenres(100, v => vm = v);
        try
        {
            var sv = Scroller(g.List);
            sv.Offset = new Vector(0, 1000);
            Pump();
            g.List.SelectedIndex = 22;
            Pump();
            var selected = g.List.SelectedItem;
            var shown = vm!.Rows.ToList();
            var roots = g.List.GetVisualDescendants().OfType<ListBoxItem>().Where(i => i.IsVisible).Select(i => i.Presenter?.Child).ToList();
            var events = 0;
            vm.Rows.CollectionChanged += (_, _) => events++;

            for (var i = 0; i < 3; i++)
            {
                LibraryOf(vm).RaiseLibraryUpdated();
                var until = Environment.TickCount64 + 400;
                while (Environment.TickCount64 < until) { Pump(1); await Task.Delay(5); }
            }

            Assert.Equal(0, events);
            Assert.Equal(shown, vm.Rows.ToList());
            Assert.Same(selected, g.List.SelectedItem);
            Assert.Equal(1000, sv.Offset.Y);
            var after = g.List.GetVisualDescendants().OfType<ListBoxItem>().Where(i => i.IsVisible).Select(i => i.Presenter?.Child).ToList();
            Assert.Equal(roots, after);
        }
        finally { g.Window.Close(); Pump(); }
    }

    /// <summary>A song added to one genre: only that genre's row is handed a new item; the
    /// others stay the same objects and the scroll position stays.</summary>
    [AvaloniaFact]
    public async Task ChangedGenre_UpdatesOnlyItsRow_AndKeepsTheScroll()
    {
        GenresViewModel? vm = null;
        var g = await MountGenres(100, v => vm = v);
        try
        {
            var sv = Scroller(g.List);
            sv.Offset = new Vector(0, 1000);
            Pump();
            var before = vm!.Rows.ToList();
            var changes = new List<NotifyCollectionChangedEventArgs>();
            vm.Rows.CollectionChanged += (_, e) => changes.Add(e);

            var lib = LibraryOf(vm);
            var target = before[25];
            var album = lib.Albums.First(a => a.Tracks.Any(t => GenresViewModel.TrackHasGenre(t, target.Name)));
            var song = new Track
            {
                Id = Guid.NewGuid(), Title = "Extra", Artist = album.Artist, AlbumArtist = album.Artist, Album = album.Name,
                AlbumId = album.Id, Genre = target.Name, FilePath = Path.Combine(_dir, "extra.flac"), Duration = TimeSpan.FromMinutes(4),
            };
            album.Tracks.Add(song);
            lib.TrackList.Add(song);
            lib.RaiseLibraryUpdated();
            await PumpUntil(() => changes.Count > 0, 5000);
            var until = Environment.TickCount64 + 300;
            while (Environment.TickCount64 < until) { Pump(1); await Task.Delay(5); }

            var change = Assert.Single(changes);
            Assert.Equal(NotifyCollectionChangedAction.Replace, change.Action);
            Assert.Equal(25, change.NewStartingIndex);
            Assert.Equal(target.SongCount + 1, vm.Rows[25].SongCount);
            for (var i = 0; i < before.Count; i++)
                if (i != 25) Assert.Same(before[i], vm.Rows[i]);
            Assert.Equal(1000, sv.Offset.Y);
            var shownRow = g.List.GetRealizedContainers()!.OfType<ListBoxItem>().Single(r => g.List.IndexFromContainer(r) == 25);
            Assert.Same(vm.Rows[25], shownRow.Content);
        }
        finally { g.Window.Close(); Pump(); }
    }

    [Theory]
    [InlineData("abcde", "abcde")]
    [InlineData("abcde", "abXde")]   // a new key in place of c
    [InlineData("abcde", "acde")]    // b gone
    [InlineData("abcde", "abzcde")]  // z added
    [InlineData("abcde", "edcba")]   // reversed
    [InlineData("abcde", "")]
    [InlineData("", "abc")]
    [InlineData("abc", "abcdef")]
    [InlineData("abcdef", "fab")]
    public void SyncTo_EndsWithTheWantedItems_KeepingTheHeldOnes(string held, string wanted)
    {
        var objects = new Dictionary<char, object>();
        object Of(char c) => objects.TryGetValue(c, out var o) ? o : objects[c] = new string(c, 1);
        var list = new Noctis.Helpers.BulkObservableCollection<object>();
        list.ReplaceAll(held.Select(Of));
        var target = wanted.Select(Of).ToList();
        var resets = 0;
        list.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) resets++; };

        list.SyncTo(target, o => (string)o);

        Assert.Equal(target, list.ToList());
        for (var i = 0; i < target.Count; i++) Assert.Same(target[i], list[i]);
        if (held.Length > 0) Assert.Equal(0, resets);
    }

    [Fact]
    public void SyncTo_SameKeyNewObject_IsOneReplace()
    {
        var list = new Noctis.Helpers.BulkObservableCollection<GenreRow>();
        var rows = new[] { "Ambient", "Jazz", "Rock" }.Select(n => new GenreRow { Name = n, SongCount = 1 }).ToList();
        list.ReplaceAll(rows);
        var changes = new List<NotifyCollectionChangedEventArgs>();
        list.CollectionChanged += (_, e) => changes.Add(e);
        var jazz = new GenreRow { Name = "jazz", SongCount = 2 };

        list.SyncTo(new[] { rows[0], jazz, rows[2] }, r => r.Name, StringComparer.OrdinalIgnoreCase);

        var change = Assert.Single(changes);
        Assert.Equal(NotifyCollectionChangedAction.Replace, change.Action);
        Assert.Same(jazz, list[1]);
    }

    [Fact]
    public void KeepUnchangedRows_KeepsTheHeldObject_OnlyWhenNothingShownChanged()
    {
        var held = new List<GenreRow>
        {
            new() { Name = "Jazz", AlbumCount = 1, SongCount = 2, TotalDuration = TimeSpan.FromMinutes(5), ArtworkPath = "a.jpg" },
            new() { Name = "Rock", AlbumCount = 1, SongCount = 2, TotalDuration = TimeSpan.FromMinutes(5), ArtworkPath = "a.jpg" },
            new() { Name = "Pop", AlbumCount = 1, SongCount = 2, TotalDuration = TimeSpan.FromMinutes(5), ArtworkPath = "a.jpg" },
        };
        var rebuilt = new List<GenreRow>
        {
            new() { Name = "Jazz", AlbumCount = 1, SongCount = 2, TotalDuration = TimeSpan.FromMinutes(5), ArtworkPath = "a.jpg" },
            new() { Name = "Rock", AlbumCount = 1, SongCount = 3, TotalDuration = TimeSpan.FromMinutes(5), ArtworkPath = "a.jpg" },
            new() { Name = "pop", AlbumCount = 1, SongCount = 2, TotalDuration = TimeSpan.FromMinutes(5), ArtworkPath = "a.jpg" },
        };
        var fresh = rebuilt.ToList();

        var merged = GenresViewModel.KeepUnchangedRows(held, rebuilt);

        Assert.Same(held[0], merged[0]);  // unchanged
        Assert.Same(fresh[1], merged[1]); // a song more
        Assert.Same(fresh[2], merged[2]); // spelled otherwise: the shown name changes
    }

    /// <summary>
    /// Opt-in comparison (NOCTIS_GENRES_BENCH=1): the three pages' rows and glide costs in one
    /// run, for the before/after table. NOCTIS_GENRES_BENCH_ROWS sets the row count (default 100).
    ///   dotnet test ... --filter "FullyQualifiedName~GenresScrollCostTests.Bench"
    /// </summary>
    [AvaloniaFact]
    public async Task Bench_Genres_AgainstArtistsListAndSongs()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("NOCTIS_GENRES_BENCH") == "1", "set NOCTIS_GENRES_BENCH=1");
        var rows = int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_GENRES_BENCH_ROWS"), out var r) && r > 0 ? r : 100;
        var lines = new List<string>();
        for (var round = 0; round < 3; round++)
        {
            foreach (var mount in new Func<Task<Mounted>>[] { () => MountGenres(rows), () => MountArtistsList(rows), () => MountSongs(rows) })
            {
                var m = await mount();
                try
                {
                    var cost = Glide(m.Page, m.List, m.Rows);
                    lines.Add($"round {round} " + cost);
                }
                finally { m.Window.Close(); Pump(); }
            }
        }

        // What a library update that changes nothing costs the page.
        GenresViewModel? vm = null;
        var g = await MountGenres(rows, v => vm = v);
        try
        {
            var resets = 0;
            vm!.Rows.CollectionChanged += (_, e) => { if (e.Action == NotifyCollectionChangedAction.Reset) resets++; };
            var sv = Scroller(g.List);
            sv.Offset = new Vector(0, 1000);
            Pump();
            var rootsBefore = g.List.GetVisualDescendants().OfType<ListBoxItem>().Select(i => i.Presenter?.Child).ToList();
            var lib = (FakeLibraryService)typeof(GenresViewModel).GetField("_library", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(vm)!;
            var c = Mcycles();
            for (var i = 0; i < 10; i++)
            {
                lib.RaiseLibraryUpdated();
                await PumpUntil(() => false, 150);
            }
            var mc = Mcycles() - c;
            var rootsAfter = g.List.GetVisualDescendants().OfType<ListBoxItem>().Select(i => i.Presenter?.Child).ToList();
            var kept = rootsAfter.Count(x => rootsBefore.Contains(x));
            lines.Add($"unchanged update x10: {resets} resets, offset {sv.Offset.Y:0} (was 1000), {mc:0.0} Mcyc incl. idle pumping, template roots kept {kept}/{rootsAfter.Count}");
        }
        finally { g.Window.Close(); Pump(); }

        foreach (var line in lines) _o.WriteLine(line);
        WriteBenchLines(lines);
    }

    private static void WriteBenchLines(List<string> lines)
    {
        var outPath = Environment.GetEnvironmentVariable("NOCTIS_GENRES_BENCH_OUT");
        if (!string.IsNullOrEmpty(outPath))
            File.AppendAllLines(outPath, lines.Select(l => (Environment.GetEnvironmentVariable("NOCTIS_GENRES_BENCH_TAG") ?? "?") + "\t" + l));
    }

    /// <summary>
    /// Opt-in pictures (NOCTIS_TEST_SKIA=1, NOCTIS_GENRES_SHOTS=folder): the page at the top,
    /// scrolled, scrolled back (rows reused), a hovered row, a selected row and a search, to
    /// compare two builds pixel for pixel.
    /// </summary>
    [AvaloniaFact]
    public async Task Shots_GenresPage()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_GENRES_SHOTS");
        Assert.SkipUnless(HeadlessTestApp.RealRendering && !string.IsNullOrEmpty(dir), "set NOCTIS_TEST_SKIA=1 and NOCTIS_GENRES_SHOTS");
        Directory.CreateDirectory(dir!);
        GenresViewModel? vm = null;
        var g = await MountGenres(100, v => vm = v);
        try
        {
            var sv = Scroller(g.List);
            async Task Shot(string name)
            {
                await PumpUntil(() => g.List.GetVisualDescendants().OfType<CachedImage>()
                    .Where(i => i.IsEffectivelyVisible).All(i => i.Source != null), 5000);
                Pump(4);
                g.Window.CaptureRenderedFrame()!.Save(Path.Combine(dir!, name + ".png"));
            }
            await Shot("1-top");
            sv.Offset = new Vector(0, 2000);
            Pump();
            await Shot("2-scrolled");
            for (var y = 2000.0; y >= 0; y -= 40) { sv.Offset = new Vector(0, y); Pump(1); }
            await Shot("3-back-at-top");
            g.Window.MouseMove(new Point(600, 200));
            Pump();
            await Shot("4-hover");
            g.Window.MouseMove(new Point(5, WindowHeight - 5));
            g.List.SelectedIndex = 4;
            Pump();
            await Shot("5-selected");
            vm!.ApplyFilter("wave");
            Pump();
            await Shot("6-search");
        }
        finally { g.Window.Close(); Pump(); }
    }
}
