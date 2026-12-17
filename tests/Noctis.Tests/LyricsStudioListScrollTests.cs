using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services.Lyrics;
using Noctis.Services.LyricsStudio;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Owner 12-17: "it's laggy / stutters when I scroll Songs to time, Choose songs (step 1) and the
/// Save list (step 3)". The sidebar page in the owner's window size, each of the three lists filled
/// with songs that have covers, glided through in 40 px steps (down and back up, twice; the second
/// pass, covers decoded, is the one counted) the way GenresScrollCostTests measures the Songs and
/// Genres pages: UI-thread ms and bytes a step, controls loaded a step, and how many row templates
/// were built for how many containers. NOCTIS_STUDIO_ROWS sets the row count (default 200).
/// </summary>
public class LyricsStudioListScrollTests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"noctis-studioscroll-{Guid.NewGuid():N}");

    public LyricsStudioListScrollTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static int RowCount => int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_STUDIO_ROWS"), out var n) && n > 0 ? n : 200;

    private static void Pump(int n = 3)
    {
        for (var i = 0; i < n; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private sealed record Mounted(Window Window, LyricsStudioView View, LyricsStudioPageViewModel Page, LyricsStudioViewModel Studio);

    private Mounted Mount(int rows)
    {
        GenresScrollCostTests.EnsureAppStyles();
        var covers = new List<string>();
        for (var i = 0; i < 24; i++)
        {
            var p = Path.Combine(_dir, $"cover{i}.jpg");
            HiDpiGridScrollCostTests.WriteCover(p, 600, i + 1, SKEncodedImageFormat.Jpeg);
            covers.Add(p);
        }
        var tracks = Enumerable.Range(0, rows).Select(i => new Track
        {
            Title = $"Song {i:0000} {(i % 5 == 0 ? "(feat. Someone With A Long Name)" : "")}".Trim(),
            Artist = $"Artist {i % 37}", Album = $"Album {i / 12}", IsExplicit = i % 3 == 0,
            FilePath = Path.Combine(_dir, "m", $"{i:0000}.mp3"), Duration = TimeSpan.FromMinutes(3),
            AlbumArtworkPath = covers[(i / 12) % covers.Count],
        }).ToList();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());
        var studio = new LyricsStudioViewModel(tracks, new IdleEngine(_dir), new LyricsWriter(null!, null), new FakeLibraryService(), player,
            () => new AppSettings { LyricsStudioWordTimings = true }, _ => { });
        studio.Confirm = _ => Task.FromResult(true);
        var page = new LyricsStudioPageViewModel(new FakeLibraryService(), () => true, _ => studio) { Studio = studio };
        // Choose songs: the same songs as picker rows, once its own (empty) suggestions are in.
        var deadline = Environment.TickCount64 + 5000;
        while (!page.Picker.SuggestionsLoad.IsCompleted && Environment.TickCount64 < deadline) Pump(1);
        Pump();
        foreach (var t in tracks)
            page.Picker.Results.Add(new LyricsStudioPickRow
            {
                IsAlbum = false, Title = t.Title, Subtitle = $"{t.Artist} · {t.Album}", ArtworkPath = t.AlbumArtworkPath,
                IsExplicit = t.IsExplicit, Tracks = new[] { t }, StateText = "LRC",
            });
        var view = new LyricsStudioView { DataContext = page };
        // The owner's window: 2560 px wide at 125 %, about 1,100 logical px tall.
        var window = new Window { Width = 2048, Height = 1094, Content = view, RequestedThemeVariant = ThemeVariant.Dark };
        window.Show();
        Pump(6);
        return new Mounted(window, view, page, studio);
    }

    internal sealed record Cost(string List, int Rows, int RowControls, int Steps, double MsPerStep, double WorstMs,
        double KbPerStep, double LoadedPerStep, int Containers, int TemplateRoots, int Realized)
    {
        public override string ToString() =>
            $"{List,-14} rows {Rows,5} | row controls {RowControls,3} | {Steps,5} steps | {MsPerStep,6:0.00} ms/step (worst {WorstMs,6:0.0}) | " +
            $"{KbPerStep,7:0.0} KB/step | built {LoadedPerStep,5:0.0}/step | containers {Containers}, template roots {TemplateRoots}, realized in view {Realized}";
    }

    private static Control? RootOf(Control container) => container switch
    {
        ListBoxItem item => item.Presenter?.Child,
        ContentPresenter presenter => presenter.Child,
        _ => null,
    };

    private static IEnumerable<Control> Containers(ItemsControl list) =>
        list.ItemsPanelRoot?.Children.OfType<Control>() ?? Enumerable.Empty<Control>();

    /// <summary>A wheel glide (40 px a step) down the whole list and back up, twice; the second pass is reported.</summary>
    private static Cost Glide(string name, ItemsControl list, int rows)
    {
        var sv = list is ListBox box ? box.FindDescendantOfType<ScrollViewer>()! : list.FindAncestorOfType<ScrollViewer>()!;
        var max = sv.Extent.Height - sv.Viewport.Height;
        Assert.True(max > 200, $"{name}: nothing to scroll (extent {sv.Extent.Height:0}, viewport {sv.Viewport.Height:0})");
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
            double ms = 0, worst = 0;
            long bytes = 0;
            var loaded0 = loaded;
            foreach (var y in offsets)
            {
                var b = GC.GetAllocatedBytesForCurrentThread();
                var sw = Stopwatch.StartNew();
                sv.Offset = new Vector(0, y);
                Pump(1);
                var step = sw.Elapsed.TotalMilliseconds;
                ms += step;
                worst = Math.Max(worst, step);
                bytes += GC.GetAllocatedBytesForCurrentThread() - b;
                foreach (var c in Containers(list))
                {
                    containers.Add(c);
                    if (RootOf(c) is { } root) roots.Add(root);
                }
            }
            var n = offsets.Count;
            var shown = Containers(list).Where(c => c.IsVisible).ToList();
            var rowControls = shown.Select(c => 1 + c.GetVisualDescendants().Count()).DefaultIfEmpty(0).Max();
            result = new Cost(name, rows, rowControls, n, ms / n, worst, bytes / 1024.0 / n,
                (loaded - loaded0) / (double)n, containers.Count, roots.Count, shown.Count);
        }
        sv.Offset = new Vector(0, 0);
        Pump();
        return result!;
    }

    private static ListBox QueueList(Control view) =>
        view.GetVisualDescendants().OfType<ListBox>().Single(l => l.Classes.Contains("queue") && l.IsEffectivelyVisible);

    private static ItemsControl PickerList(Mounted m) =>
        m.View.GetVisualDescendants().OfType<ItemsControl>().Single(c => ReferenceEquals(c.ItemsSource, m.Page.Picker.Results));

    private static ItemsControl ResultsList(Control view) =>
        view.GetVisualDescendants().OfType<ItemsControl>().Single(c => c.Name == "ResultsList");

    /// <summary>Each list keeps its rows while it scrolls (a row scrolled out is parked and re-bound,
    /// the Songs page's panel): no row template is built again for a container, almost nothing is
    /// loaded a step, and only about a screen of rows exists at all.</summary>
    [AvaloniaFact]
    public void StudioLists_ReuseTheirRows_WhileScrolling()
    {
        var rows = RowCount;
        var m = Mount(rows);
        try
        {
            var costs = new List<Cost>();
            var queue = QueueList(m.View);
            costs.Add(Glide("songs-to-time", queue, rows));
            // Design A (owner 12-17): Choose songs is step 1's "Add songs" tab.
            m.View.GetVisualDescendants().OfType<RadioButton>().Single(r => r.Name == "AddTab").IsChecked = true;
            Pump(6);
            var picker = PickerList(m);
            costs.Add(Glide("choose-songs", picker, rows));
            m.Studio.Step = StudioStep.Save;
            Pump(6);
            var results = ResultsList(m.View);
            Assert.Equal(rows, m.Studio.Results.Count);
            costs.Add(Glide("save-list", results, rows));
            foreach (var c in costs) _o.WriteLine(c.ToString());

            foreach (var (list, cost) in new (ItemsControl, Cost)[] { (queue, costs[0]), (picker, costs[1]), (results, costs[2]) })
            {
                Assert.IsType<RetainingVirtualizingStackPanel>(list.ItemsPanelRoot);
                // Virtualized: a screen of rows, not the whole list.
                Assert.InRange(cost.Realized, 1, 40);
                Assert.True(cost.Containers < 60, $"{cost.List}: {cost.Containers} containers for {rows} rows");
                // Re-bound, not rebuilt: one template per container, next to nothing loaded a step.
                Assert.Equal(cost.Containers, cost.TemplateRoots);
                Assert.True(cost.LoadedPerStep < 0.5, $"{cost.List}: {cost.LoadedPerStep:0.0} controls loaded a step");
                Assert.True(cost.KbPerStep < 200, $"{cost.List}: {cost.KbPerStep:0} KB a step");
            }
        }
        finally { m.Window.Close(); Pump(); }
    }

    private sealed class IdleEngine(string root) : ILyricsStudioEngine
    {
        public bool HasFfmpeg => true;
        public WhisperModelManager Models { get; } = StudioTestModel.Installed(root);
        public IDisposable OpenSession(WhisperModelSize model) => new Handle();
        public Task<LyricsStudioResult> ProcessAsync(Track track, LyricsStudioOptions options, IProgress<LyricsStudioProgress>? progress, CancellationToken ct) =>
            throw new NotSupportedException("never runs a song");
        private sealed class Handle : IDisposable { public void Dispose() { } }
    }
}
