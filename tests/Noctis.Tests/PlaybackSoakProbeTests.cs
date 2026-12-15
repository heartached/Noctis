using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Reflection;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Microsoft.Extensions.DependencyInjection;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using SkiaSharp;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #270 soak: the whole app (App.Initialize, the real DI graph, MainWindow shown) playing a
/// library of 60 short silent FLACs, each with its own 1000x1000 cover (embedded and in the artwork
/// folder) and an .lrc, on the REAL engine with no device behind it (NOCTIS_AOUT=dummy). Three
/// passes over the library (180 song changes, each song played to its end); after each pass a full
/// compacting collection and a sample: managed heap, GC committed and fragmented bytes, private
/// bytes, working set, the part of private bytes outside the GC heap, live cover bitmaps and the
/// artwork cache's bytes, plus every GC pause seen while music played (runtime events) and the
/// engine's RenderStall lines.
/// Explicit only: NOCTIS_SOAK_PROBE=1 and NOCTIS_AOUT=dummy (NOCTIS_TEST_SKIA=1 for real bitmaps).
///   NOCTIS_SOAK_PAGE=lyrics|home (default lyrics), NOCTIS_SOAK_SECONDS (song length, default 3),
///   NOCTIS_SOAK_PASSES (default 3), NOCTIS_SOAK_COVER (cover px, default 1000),
///   NOCTIS_SOAK_PRESSURE=1 (covers register GC memory pressure, as before 12-14), NOCTIS_MEMORY_OUT (append the lines to a file),
///   NOCTIS_MEMORY_DUMPDIR (a gcdump after each pass), NOCTIS_SOAK_TRIM=1 (item: a background
///   gen2 every 10 s while playing, its pauses measured).
/// </summary>
public class PlaybackSoakProbeTests
{
    private readonly ITestOutputHelper _o;
    public PlaybackSoakProbeTests(ITestOutputHelper o) => _o = o;

    private static bool Enabled => Environment.GetEnvironmentVariable("NOCTIS_SOAK_PROBE") == "1";

    private static int EnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), out var v) && v > 0 ? v : fallback;

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void PumpFor(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Pump();
            Thread.Sleep(8);
        }
    }

    private static bool PumpUntil(Func<bool> done, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (!done())
        {
            if (sw.ElapsedMilliseconds > timeoutMs) return false;
            Pump();
            Thread.Sleep(8);
        }
        return true;
    }

    private void Log(string line)
    {
        _o.WriteLine(line);
        var path = Environment.GetEnvironmentVariable("NOCTIS_MEMORY_OUT");
        if (!string.IsNullOrEmpty(path)) File.AppendAllText(path, line + Environment.NewLine);
    }

    /// <summary>Every GC pause (suspend begin to restart end) from the runtime's own events.</summary>
    private sealed class GcPauses : EventListener
    {
        private long _suspendAt;
        private readonly object _lock = new();
        public readonly List<double> Pauses = new();
        public int Gen2Blocking, Gen2Background, Gcs;
        // gen2 collections by the runtime's reason (GCStart "Reason": 0 small alloc, 1 induced,
        // 4 large alloc, 6 out of LOH space, 7 induced not forced, 8 internal, ...).
        public readonly Dictionary<int, int> Gen2Reasons = new();
        public volatile bool Counting;

        protected override void OnEventSourceCreated(EventSource source)
        {
            if (source.Name == "Microsoft-Windows-DotNETRuntime")
                EnableEvents(source, EventLevel.Verbose, (EventKeywords)0x1); // GC (Verbose: memory pressure events)
        }

        // GC.AddMemoryPressure calls by size (IncreaseMemoryPressure events), and the size of the call
        // seen last before each induced-not-forced gen2 (reason 7, what AddMemoryPressure starts).
        private long _lastPressure = -1;
        public readonly Dictionary<long, int> PressureCalls = new();
        public readonly Dictionary<long, int> Gen2AfterPressure = new();

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (!Counting || e.EventName == null) return;
            if (e.EventName.StartsWith("IncreaseMemoryPressure", StringComparison.Ordinal) && e.Payload != null)
            {
                var bytes = Convert.ToInt64(e.Payload[0]);
                Interlocked.Exchange(ref _lastPressure, bytes);
                lock (PressureCalls) PressureCalls[bytes] = PressureCalls.GetValueOrDefault(bytes) + 1;
                return;
            }
            if (e.EventName.StartsWith("GCSuspendEEBegin", StringComparison.Ordinal))
                _suspendAt = e.TimeStamp.Ticks;
            else if (e.EventName.StartsWith("GCRestartEEEnd", StringComparison.Ordinal) && _suspendAt != 0)
            {
                var ms = (e.TimeStamp.Ticks - _suspendAt) / 10_000.0;
                _suspendAt = 0;
                lock (_lock) Pauses.Add(ms);
            }
            else if (e.EventName.StartsWith("GCStart", StringComparison.Ordinal) && e.Payload != null)
            {
                var names = e.PayloadNames!;
                int I(string n) { var i = names.IndexOf(n); return i >= 0 ? Convert.ToInt32(e.Payload[i]) : -1; }
                Interlocked.Increment(ref Gcs);
                if (I("Depth") == 2)
                {
                    lock (Gen2Reasons) Gen2Reasons[I("Reason")] = Gen2Reasons.GetValueOrDefault(I("Reason")) + 1;
                    if (I("Reason") == 7)
                        lock (PressureCalls) Gen2AfterPressure[_lastPressure] = Gen2AfterPressure.GetValueOrDefault(_lastPressure) + 1;
                    // Type 1 = background GC.
                    if (I("Type") == 1) Interlocked.Increment(ref Gen2Background);
                    else Interlocked.Increment(ref Gen2Blocking);
                }
            }
        }

        public (int Count, double Max, double P99, int Over20) TakeAndReset()
        {
            lock (_lock)
            {
                var list = Pauses.OrderBy(p => p).ToList();
                Pauses.Clear();
                if (list.Count == 0) return (0, 0, 0, 0);
                return (list.Count, list[^1], list[(int)Math.Min(list.Count - 1, Math.Ceiling(list.Count * 0.99) - 1)], list.Count(p => p > 20));
            }
        }
    }

    internal readonly record struct Sample(long Managed, long Heap, long Committed, long Fragmented, long Private,
        long WorkingSet, int LiveBitmaps, long CacheBytes, int Handles, int Threads);

    private static Sample Settle()
    {
        for (var i = 0; i < 3; i++)
        {
            PumpFor(80);
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
        System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        var managed = GC.GetTotalMemory(true);
        var info = GC.GetGCMemoryInfo();
        using var p = Process.GetCurrentProcess();
        p.Refresh();
        return new Sample(managed, info.HeapSizeBytes, info.TotalCommittedBytes, info.FragmentedBytes, p.PrivateMemorySize64,
            p.WorkingSet64, ArtworkCache.LiveBitmapCount, ArtworkCache.ResidentBytes, p.HandleCount, p.Threads.Count);
    }

    private static string Mb(long b) => (b / 1048576.0).ToString("0.0");

    private void LogSample(string label, Sample s, Sample? prev, int changes)
    {
        var line = $"{label}: managed {Mb(s.Managed)} MB | heap {Mb(s.Heap)} | committed {Mb(s.Committed)} | fragmented {Mb(s.Fragmented)} " +
                   $"| private {Mb(s.Private)} | working set {Mb(s.WorkingSet)} | outside GC {Mb(s.Private - s.Committed)} " +
                   $"| live bitmaps {s.LiveBitmaps} | cache {Mb(s.CacheBytes)} MB | handles {s.Handles} | threads {s.Threads}";
        if (prev is { } p)
            line += $" || delta managed {Mb(s.Managed - p.Managed)} private {Mb(s.Private - p.Private)} outside GC {Mb(s.Private - s.Committed - (p.Private - p.Committed))} MB over {changes} changes";
        Log(line);
    }

    // ── the library ──

    private const int Songs = 60;

    /// <summary>Cover width and height (NOCTIS_SOAK_COVER, default 1000; 3000 for the owner's covers).</summary>
    private static int CoverPixels => EnvInt("NOCTIS_SOAK_COVER", 1000);

    private static string Ffmpeg =>
        Environment.GetEnvironmentVariable("NOCTIS_FFMPEG") is { Length: > 0 } f ? f : @"C:\ffmpeg\bin\ffmpeg.exe";

    private static void WriteLibrary(int seconds)
    {
        var root = Noctis.Helpers.AppPaths.DataRoot;
        var music = Path.Combine(root, "music");
        var artDir = Path.Combine(root, "artwork");
        Directory.CreateDirectory(music);
        Directory.CreateDirectory(artDir);
        var tracks = new List<Track>();
        var rnd = new Random(11);
        var silent = Path.Combine(music, "silence.flac");
        RunFfmpeg($"-f lavfi -i anullsrc=r=44100:cl=stereo -t {seconds} -c:a flac \"{silent}\"");
        for (var a = 0; a < Songs; a++)
        {
            var albumId = Guid.NewGuid();
            var art = Path.Combine(artDir, $"{albumId}.jpg");
            var px = CoverPixels;
            using (var bmp = new SKBitmap(px, px))
            using (var canvas = new SKCanvas(bmp))
            {
                canvas.Clear(new SKColor((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256)));
                using var paint = new SKPaint { Color = new SKColor((byte)rnd.Next(256), (byte)rnd.Next(256), (byte)rnd.Next(256)) };
                for (var c = 0; c < 40; c++)
                    canvas.DrawCircle(rnd.Next(px), rnd.Next(px), rnd.Next(30, 260) * px / 1000f, paint);
                using var data = bmp.Encode(SKEncodedImageFormat.Jpeg, 90);
                using var fs = File.Create(art);
                data.SaveTo(fs);
            }
            var dir = Path.Combine(music, $"album{a:00}");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "01 song.flac");
            var artist = $"Artist {a % 12}";
            RunFfmpeg($"-i \"{silent}\" -i \"{art}\" -map 0:a -map 1:v -c:a copy -c:v copy -disposition:v attached_pic " +
                      $"-metadata title=\"Song {a}\" -metadata artist=\"{artist}\" -metadata album=\"Album {a}\" \"{file}\"");
            var lrc = new System.Text.StringBuilder();
            for (var l = 0; l < 40; l++)
                lrc.Append(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"[00:{l * seconds / 40.0:00.00}]line {l} of song {a} with some words\n"));
            File.WriteAllText(Path.ChangeExtension(file, ".lrc"), lrc.ToString());
            tracks.Add(new Track
            {
                Id = Guid.NewGuid(),
                Title = $"Song {a}",
                Artist = artist,
                AlbumArtist = artist,
                Album = $"Album {a}",
                AlbumId = albumId,
                AlbumArtworkPath = art,
                Genre = $"Genre {a % 6}",
                Year = 1990 + a % 30,
                TrackNumber = 1,
                FilePath = file,
                Duration = TimeSpan.FromSeconds(seconds),
                DateAdded = DateTime.Now.AddDays(-a),
            });
        }
        File.Delete(silent);
        var persistence = new PersistenceService();
        Task.Run(() => persistence.SaveLibraryAsync(tracks)).GetAwaiter().GetResult();
    }

    private static void RunFfmpeg(string args)
    {
        using var p = Process.Start(new ProcessStartInfo(Ffmpeg, "-y -v error -nostdin " + args)
        { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true })!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException("ffmpeg: " + err);
    }

    private static void Navigate(MainWindowViewModel vm, string key)
        => typeof(MainWindowViewModel).GetMethod("Navigate", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(vm, [key]);

    // The engine's RenderStall lines (render thread gaps past its threshold), as they are logged.
    private static readonly List<string> StallLines = new();

    private static void OnLogEntry(DebugLogger.LogEntry e)
    {
        if (e.Action == "GaplessEngine.RenderStall")
            lock (StallLines) StallLines.Add(e.Metadata ?? "");
    }

    private static int RenderStalls()
    {
        lock (StallLines) return StallLines.Count;
    }

    [AvaloniaFact]
    public void Soak_ThreePasses_RealEngine()
    {
        Assert.SkipUnless(Enabled && NullWavePlayer.SilentMode, "set NOCTIS_SOAK_PROBE=1 and NOCTIS_AOUT=dummy");
        var seconds = EnvInt("NOCTIS_SOAK_SECONDS", 3);
        var passes = EnvInt("NOCTIS_SOAK_PASSES", 3);
        var page = Environment.GetEnvironmentVariable("NOCTIS_SOAK_PAGE") is { Length: > 0 } pg ? pg : "lyrics";
        var trimWhilePlaying = Environment.GetEnvironmentVariable("NOCTIS_SOAK_TRIM") == "1";
        // Experiment: decoded covers with GC.AddMemoryPressure (as before 12-14; off by default now),
        // to see which of the gen2 collections while playing it starts.
        var pressureBefore = ArtworkCache.UseMemoryPressure;
        if (Environment.GetEnvironmentVariable("NOCTIS_SOAK_PRESSURE") == "1") ArtworkCache.UseMemoryPressure = true;
        WriteLibrary(seconds);
        DebugLogger.IsEnabled = true;
        DebugLogger.EntryAdded += OnLogEntry;

        MemoryGrowthHarnessTests.LoadAppAsTheApp();
        var services = new ServiceCollection();
        var program = typeof(App).Assembly.GetType("Noctis.Program")!;
        program.GetMethod("ConfigureServices", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [services]);
        var provider = services.BuildServiceProvider();
        App.Services = provider;
        var vm = provider.GetRequiredService<MainWindowViewModel>();
        var window = new MainWindow(vm) { Width = 1280, Height = 800 };
        window.Show();
        Pump();
        var library = provider.GetRequiredService<ILibraryService>();
        Assert.True(PumpUntil(() => library.Tracks.Count == Songs, 60_000), "library did not load");
        PumpFor(1500);
        var tracks = library.Tracks.OrderBy(t => t.Title.Length).ThenBy(t => t.Title, StringComparer.Ordinal).ToList();
        using var gc = new GcPauses();
        var trimTimer = trimWhilePlaying
            ? new Timer(_ => MemoryTrim.BackgroundCollect(TimeSpan.FromSeconds(5)), null, 10_000, 10_000)
            : null;
        try
        {
            Navigate(vm, page);
            PumpFor(300);
            Log($"soak: {Songs} songs of {seconds} s, {CoverPixels} px covers, page {page}, {passes} passes, real skia {HeadlessTestApp.RealRendering}, trim while playing {trimWhilePlaying}, cover memory pressure {ArtworkCache.UseMemoryPressure}, pid {Environment.ProcessId}");

            var changes = 0;
            Track? last = null;
            // One song played to its end; Next when the engine did not move on by itself.
            void PlayOne()
            {
                var start = vm.Player.CurrentTrack;
                var moved = PumpUntil(() => !ReferenceEquals(vm.Player.CurrentTrack, start), (seconds + 4) * 1000);
                if (!moved)
                {
                    vm.Player.NextCommand.Execute(null);
                    PumpUntil(() => !ReferenceEquals(vm.Player.CurrentTrack, start), 3000);
                }
                if (!ReferenceEquals(vm.Player.CurrentTrack, last)) changes++;
                last = vm.Player.CurrentTrack;
            }

            vm.Player.PlayFromRow(tracks, 0);
            PumpUntil(() => vm.Player.IsPlaying, 10_000);
            // Warm-up: a few songs so first-use caches exist before the baseline.
            for (var i = 0; i < 5; i++) PlayOne();
            var baseline = Settle();
            LogSample("baseline (after 5 songs)", baseline, null, 0);
            var prev = baseline;
            var stalls0 = RenderStalls();
            for (var pass = 1; pass <= passes; pass++)
            {
                var before = changes;
                gc.Counting = true;
                var pausePass = GC.GetTotalPauseDuration();
                var natural = 0;
                for (var i = 0; i < Songs; i++)
                {
                    if (!vm.Player.IsPlaying || vm.Player.CurrentTrack == null)
                    {
                        // The queue ran out: start it again from the top.
                        vm.Player.PlayFromRow(tracks, 0);
                        PumpUntil(() => vm.Player.IsPlaying, 10_000);
                        continue;
                    }
                    var c0 = changes;
                    PlayOne();
                    natural += changes - c0;
                }
                gc.Counting = false;
                var (count, max, p99, over20) = gc.TakeAndReset();
                Log($"  pass {pass} while playing: {count} GC pauses, max {max:0.0} ms, p99 {p99:0.0} ms, over 20 ms {over20}, " +
                    $"gen2 blocking {gc.Gen2Blocking} / background {gc.Gen2Background} of {gc.Gcs} GCs, pause total {(GC.GetTotalPauseDuration() - pausePass).TotalMilliseconds:0} ms, " +
                    $"RenderStall lines {RenderStalls() - stalls0}, latency mode {System.Runtime.GCSettings.LatencyMode}");
                lock (gc.Gen2Reasons)
                {
                    Log("  gen2 reasons: " + string.Join(", ", gc.Gen2Reasons.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}={kv.Value}")));
                    gc.Gen2Reasons.Clear();
                }
                lock (gc.PressureCalls)
                {
                    Log("  GC.AddMemoryPressure calls (bytes x count): " + string.Join(", ", gc.PressureCalls.OrderByDescending(kv => kv.Value).Take(12).Select(kv => $"{kv.Key} x{kv.Value}")));
                    Log("  reason-7 gen2 by the last pressure call before it (bytes x gen2s): " + string.Join(", ", gc.Gen2AfterPressure.OrderByDescending(kv => kv.Value).Take(12).Select(kv => $"{kv.Key} x{kv.Value}")));
                    gc.PressureCalls.Clear();
                    gc.Gen2AfterPressure.Clear();
                }
                gc.Gen2Blocking = gc.Gen2Background = gc.Gcs = 0;
                var s = Settle();
                LogSample($"pass {pass}", s, prev, changes - before);
                GcDump($"soak-pass{pass}");
                prev = s;
            }
            LogSample("total", prev, baseline, changes);
            lock (StallLines)
                foreach (var line in StallLines.Take(20)) Log("  RenderStall " + line);
            if (Environment.GetEnvironmentVariable("NOCTIS_MEMORY_HOLD") is { Length: > 0 } hold)
            {
                Log($"  holding {hold} s, pid {Environment.ProcessId}");
                PumpFor(int.Parse(hold) * 1000);
            }
        }
        finally
        {
            trimTimer?.Dispose();
            DebugLogger.EntryAdded -= OnLogEntry;
            ArtworkCache.UseMemoryPressure = pressureBefore;
            try { vm.Player.StopPlaybackCommand.Execute(null); } catch { }
            window.Close();
            Pump();
        }
    }

    private void GcDump(string name)
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_MEMORY_DUMPDIR");
        if (string.IsNullOrEmpty(dir)) return;
        var tool = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools", "dotnet-gcdump.exe");
        if (!File.Exists(tool)) tool = "dotnet-gcdump";
        var path = Path.Combine(dir, name + ".gcdump");
        using var p = Process.Start(new ProcessStartInfo(tool, $"collect -p {Environment.ProcessId} -o \"{path}\"")
        { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true })!;
        p.WaitForExit(120_000);
        Log($"  gcdump {path}");
    }
}
