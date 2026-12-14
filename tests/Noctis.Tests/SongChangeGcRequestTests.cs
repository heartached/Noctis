using System.Diagnostics.Tracing;
using System.Runtime;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-14 (GitHub #270): the app's log showed background gen2 collections at song changes with the
/// lyrics page open, and "GaplessEngine.RenderStall | gcPauseMs=" lines. Nothing in the app asks for
/// a collection on a song change (MemoryTrim never collects while music plays; GC.Collect is called
/// only by MemoryTrim, the plugin installer and the memory probe driver). What does start gen2s on
/// its own is <see cref="GC.AddMemoryPressure"/> (System.GC.MemoryPressure.Add: a non-blocking gen2,
/// GCStart reason 7, once the pressure added since the last gen2 reaches the larger of its budget
/// and a third of the heap). ArtworkCache called it for every decoded cover: per song change the
/// player's 512 px decode (1,048,576 bytes) and the lyrics page's exact-size one (739,600 here), the
/// whole-app soak measured (PlaybackSoakProbeTests, IncreaseMemoryPressure events). The cache disposes
/// every bitmap it owns itself, so a collection it started could never free a cover. Off now; Avalonia
/// still registers its own WriteableBitmaps (the 128 px blurred backdrop, 65,536 bytes a song).
/// </summary>
public class SongChangeGcRequestTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-gcreq-" + Guid.NewGuid().ToString("N"));
    private readonly bool _pressure = ArtworkCache.UseMemoryPressure;

    public SongChangeGcRequestTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        ArtworkCache.UseMemoryPressure = _pressure;
        ArtworkCache.ClearForTests();
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>The runtime's GC start events: generation, reason and kind of every collection.</summary>
    internal sealed class GcStarts : EventListener
    {
        private readonly List<(int Depth, int Reason, int Type)> _starts = new();
        public volatile bool On;

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, EventLevel.Informational, (EventKeywords)0x1);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (!On || e.EventName is null || !e.EventName.StartsWith("GCStart", StringComparison.Ordinal)) return;
            int Get(string name) => e.PayloadNames!.IndexOf(name) is var i and >= 0 ? Convert.ToInt32(e.Payload![i]) : -1;
            lock (_starts) _starts.Add((Get("Depth"), Get("Reason"), Get("Type")));
        }

        public List<(int Depth, int Reason, int Type)> Snapshot()
        {
            lock (_starts) return _starts.ToList();
        }
    }

    // GCStart reasons (ClrEtwAll.man): 1 = Induced (GC.Collect, or the runtime on GC.AddMemoryPressure),
    // 7 = InducedNotForced. Types: 0 = blocking, 1 = background.
    internal static bool IsInduced(int reason) => reason is 1 or 7 or 9 or 10;

    internal sealed record SongChanges(int Changes, int Gen2, int InducedGen2, int BackgroundInducedGen2,
        int TrimRequests, string Reasons)
    {
        public double InducedPerChange => InducedGen2 / (double)Changes;
        public override string ToString() =>
            $"{Changes} song changes: gen2 collections {Gen2}, induced {InducedGen2} ({InducedPerChange:F2} a song change, " +
            $"{BackgroundInducedGen2} of them background), MemoryTrim requests {TrimRequests}; GC starts by (gen, reason, type): {Reasons}";
    }

    private string Cover(int i)
    {
        var path = Path.Combine(_dir, $"cover{i}.jpg");
        if (!File.Exists(path)) HiDpiGridScrollCostTests.WriteCover(path, 3000, 100 + i, SKEncodedImageFormat.Jpeg);
        return path;
    }

    private static void Frame()
    {
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// <paramref name="changes"/> song changes on the lyrics page as playback makes them (the player
    /// view model's own path: its cover, the page's cover at its exact size), each with a distinct
    /// 3000 px cover, in SustainedLowLatency as while music plays; each change then given 700 ms for
    /// its decodes. Counts the gen2 collections and why they started.
    /// </summary>
    internal async Task<SongChanges> ChangeSongs(int changes, int offset = 0)
    {
        var covers = Enumerable.Range(offset, changes + 1).Select(Cover).ToList();
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(),
            new TestPersistenceService(), new FakeAnimatedCoverService());
        var vm = LongLyricsKit.MakeViewModel(player);
        var view = new LyricsView { DataContext = vm };
        var window = new Window { Width = 1400, Height = 900, Content = view };
        window.Show();
        var tracks = covers.Select((c, i) => new Track
        {
            Title = $"Song {i}", Artist = "Artist", Album = $"Album {i}", AlbumArtworkPath = c,
            FilePath = Path.Combine(_dir, $"song{i}.flac"), Duration = TimeSpan.FromMinutes(3),
        }).ToList();
        var mode = GCSettings.LatencyMode;
        using var listener = new GcStarts();
        try
        {
            GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;
            async Task Change(int i)
            {
                player.ReplaceQueueAndPlay(tracks, i);
                var end = Environment.TickCount64 + 700;
                while (Environment.TickCount64 < end)
                {
                    Frame();
                    await Task.Delay(15);
                }
            }
            await Change(0);   // the first song: the page's first layout, caches warming
            var gen2 = GC.CollectionCount(2);
            var trims = MemoryTrim.RequestedCollections;
            listener.On = true;
            for (var i = 1; i <= changes; i++) await Change(i);
            await Task.Delay(300);   // the runtime's events arrive on their own thread
            listener.On = false;
            var starts = listener.Snapshot().Where(s => s.Depth == 2).ToList();
            var reasons = string.Join(", ", starts.GroupBy(s => (s.Depth, s.Reason, s.Type))
                .Select(g => $"({g.Key.Depth},{g.Key.Reason},{g.Key.Type}) x{g.Count()}"));
            return new SongChanges(changes, GC.CollectionCount(2) - gen2, starts.Count(s => IsInduced(s.Reason)),
                starts.Count(s => IsInduced(s.Reason) && s.Type == 1), MemoryTrim.RequestedCollections - trims, reasons);
        }
        finally
        {
            GCSettings.LatencyMode = mode;
            window.Close();
        }
    }

    /// <summary>Song changes on the lyrics page ask for no collection: no trim request, and at most
    /// one induced gen2 for every song change.</summary>
    [AvaloniaFact]
    public async Task SongChanges_InduceAtMostOneCollectionEach()
    {
        var pressure = ArtworkCache.PressureBytes;
        var run = await ChangeSongs(8);
        Assert.Equal(0, run.TrimRequests);
        // The covers decoded for the songs registered no memory pressure (the default since 12-14).
        Assert.Equal(pressure, ArtworkCache.PressureBytes);
        Assert.True(run.InducedGen2 <= run.Changes, run.ToString());
    }

    /// <summary>Opt-in (NOCTIS_GCREQ_PROBE = output file): the same with the cache's memory pressure
    /// on and off, for the record.</summary>
    [AvaloniaFact]
    public async Task Probe()
    {
        var outFile = Environment.GetEnvironmentVariable("NOCTIS_GCREQ_PROBE");
        if (string.IsNullOrEmpty(outFile)) return;
        ArtworkCache.UseMemoryPressure = true;
        var on = await ChangeSongs(12);
        ArtworkCache.ClearForTests();
        ArtworkCache.UseMemoryPressure = false;
        var off = await ChangeSongs(12, offset: 20);
        File.AppendAllLines(outFile, [$"── song changes on the lyrics page ({DateTime.Now:HH:mm:ss})",
            "cover memory pressure on: " + on, "cover memory pressure off: " + off]);
    }
}
