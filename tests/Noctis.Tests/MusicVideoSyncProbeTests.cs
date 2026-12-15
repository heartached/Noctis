using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Noctis.Controls;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-01 (Halil, "choppy playback ... especially at the start or when going back and
/// forth"): how closely a synced music video follows the song, measured on the real LibVLC
/// path. Off by default. NOCTIS_MV_TC_SOURCES = "label=source;…" (a file path or an http URL):
/// clips whose upper half carries the frame number as 14 black/white bars (bit b = bar b,
/// 25 fps), made with ffmpeg geq. The song's clock runs on a stopwatch and jumps forward and
/// back like the user's seeks; every presented frame is read back, so the numbers are what was
/// on screen: first frame, error against the song, late frames, frames that jumped, seeks.
/// NOCTIS_MV_TC_RATE overrides the clock's update period (ms, default 250 like the player);
/// NOCTIS_MV_TC_SIDE the decode cap (default 960). A source "relay:&lt;url&gt;" goes through the
/// app's loopback relay (StreamRangeProxy). NOCTIS_TEST_SKIA=1 is needed for real pixels
/// (without it every frame reads as 0). 12-08: NOCTIS_MV_TC_PRELOAD=1 plays with Preload Video
/// Into Memory on (slow-disk runs: G:/NoctisWT/scripts-1208-video/syncprobe.ps1).
/// </summary>
public class MusicVideoSyncProbeTests
{
    private readonly ITestOutputHelper _out;
    public MusicVideoSyncProbeTests(ITestOutputHelper output) => _out = output;

    private const double FrameMs = 40;

    internal static int ReadFrameIndex(WriteableBitmap bmp)
    {
        using var fb = bmp.Lock();
        var w = fb.Size.Width;
        var h = fb.Size.Height;
        var y = h / 8;
        var row = new byte[fb.RowBytes];
        System.Runtime.InteropServices.Marshal.Copy(fb.Address + y * fb.RowBytes, row, 0, row.Length);
        var idx = 0;
        for (var b = 0; b < 14; b++)
        {
            var x = (int)((b + 0.5) * w / 14.0) * 4;
            var lum = (row[x] + row[x + 1] + row[x + 2]) / 3;
            if (lum > 128) idx |= 1 << b;
        }
        return idx;
    }

    private sealed record Sample(double WallMs, double SongMs, double VideoMs, double GapMs);

    [AvaloniaFact]
    public void Sync_FollowsTheSong_AcrossStartSeeksAndSteadyPlay()
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_MV_TC_SOURCES") is not { Length: > 0 } spec) return;
        var tick = int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_MV_TC_RATE"), out var t) ? t : 250;
        Noctis.Services.DebugLogger.IsEnabled = true;
        // LibVLC's first start in a process loads its plugins: not part of any source's numbers.
        var first = spec.Split(';')[0].Split('=', 2)[1];
        var warm = new VideoBackdrop { LogName = "Warm" };
        var warmWin = new Window { Width = 320, Height = 180, Content = warm };
        warmWin.Show();
        warm.Source = first;
        Pump(4000);
        warmWin.Close();
        Pump(1000);

        foreach (var entry in spec.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var label = entry.Split('=', 2)[0];
            var source = entry.Split('=', 2)[1];
            // "relay:<url>": through the app's loopback relay (StreamRangeProxy).
            if (source.StartsWith("relay:", StringComparison.Ordinal))
                source = Noctis.Services.YouTube.StreamRangeProxy.Shared.Register(source[6..]);
            // Phases: start at 0 for 12 s, seek forward to 90 s, back to 40 s, then steady play.
            var phases = new (string Name, double JumpToMs, double Seconds)[]
            {
                ("start", 0, 12), ("seek fwd", 90000, 8), ("seek back", 40000, 8), ("steady", -1, 20),
            };
            var side = int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_MV_TC_SIDE"), out var sd) ? sd : VideoBackdrop.MaxLongSide;
            // NOCTIS_MV_TC_PRELOAD=1: Settings › Preload Video Into Memory on (12-08, slow disks).
            var preload = Environment.GetEnvironmentVariable("NOCTIS_MV_TC_PRELOAD") == "1";
            var video = new VideoBackdrop { LogName = "Probe", SyncPosition = TimeSpan.Zero, MaxDecodeSide = side, Preload = preload };
            var win = new Window { Width = 960, Height = 540, Content = video };
            win.Show();
            var seeks0 = VideoBackdrop.SyncSeeksForTests;
            var proc = Process.GetCurrentProcess();
            proc.Refresh();
            var cpu0 = proc.TotalProcessorTime;
            var wall = Stopwatch.StartNew();
            var songBase = 0.0;
            var songSince = 0.0;
            double Song() => songBase + (wall.Elapsed.TotalMilliseconds - songSince);
            video.Source = source;
            double? firstFrameMs = null;
            foreach (var (name, jump, seconds) in phases)
            {
                if (jump >= 0 && name != "start")
                {
                    songBase = jump;
                    songSince = wall.Elapsed.TotalMilliseconds;
                    video.SyncPosition = TimeSpan.FromMilliseconds(Song());
                }
                var phaseSeeks = VideoBackdrop.SyncSeeksForTests;
                proc.Refresh();
                var phaseCpu = proc.TotalProcessorTime;
                var samples = new List<Sample>();
                var phaseStart = wall.Elapsed.TotalMilliseconds;
                var lastPresented = video.FramesPresented;
                var lastFrameAt = -1.0;
                var nextTick = phaseStart;
                while (wall.Elapsed.TotalMilliseconds - phaseStart < seconds * 1000)
                {
                    Dispatcher.UIThread.RunJobs();
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    var now = wall.Elapsed.TotalMilliseconds;
                    if (now >= nextTick)
                    {
                        video.SyncPosition = TimeSpan.FromMilliseconds(Song());
                        nextTick += tick;
                    }
                    if (video.FramesPresented != lastPresented && video.CurrentFrameForTests is { } bmp)
                    {
                        lastPresented = video.FramesPresented;
                        firstFrameMs ??= now;
                        var gap = lastFrameAt < 0 ? 0 : now - lastFrameAt;
                        lastFrameAt = now;
                        samples.Add(new Sample(now - phaseStart, Song(), ReadFrameIndex(bmp) * FrameMs, gap));
                        if (Environment.GetEnvironmentVariable("NOCTIS_MV_TC_CLOCK") == "1" && samples.Count % 5 == 0)
                            _out.WriteLine($"    clock {label}/{name} t={now - phaseStart:0} shown={samples[^1].VideoMs:0} vlcTime={video.DecoderTimeForTests}");
                        if (samples.Count == 30 && Environment.GetEnvironmentVariable("NOCTIS_MV_TC_DUMP") == "1")
                            bmp.Save(System.IO.Path.Combine("D:/NoctisWT/scripts-1201-mvstream", $"mvtc-{label}-{name.Replace(' ', '_')}.png"));
                    }
                    Thread.Sleep(2);
                }
                proc.Refresh();
                Report(label, name, samples, VideoBackdrop.SyncSeeksForTests - phaseSeeks,
                    (proc.TotalProcessorTime - phaseCpu).TotalMilliseconds / (seconds * 10), proc.PrivateMemorySize64 / 1048576.0);
            }
            proc.Refresh();
            var cpu = (proc.TotalProcessorTime - cpu0).TotalMilliseconds / wall.Elapsed.TotalMilliseconds * 100;
            _out.WriteLine($"{label}: first frame {firstFrameMs:0} ms, seeks {VideoBackdrop.SyncSeeksForTests - seeks0}, process CPU {cpu:0}% of one core");
            win.Close();
            Pump(1500);
            foreach (var e in Noctis.Services.DebugLogger.GetEntries().Where(e => e.Action.StartsWith("Probe.") || e.Action.Contains("StreamFailed")))
                _out.WriteLine($"  log: {e.Action} | {e.Metadata}");
            Noctis.Services.DebugLogger.Clear();
        }
    }

    private void Report(string label, string phase, List<Sample> s, int seeks, double cpuPct = double.NaN, double privateMb = double.NaN)
    {
        if (s.Count == 0) { _out.WriteLine($"{label} / {phase}: no frame"); return; }
        if (Environment.GetEnvironmentVariable("NOCTIS_MV_TC_DUMP") == "1")
            foreach (var x in s.Where((_, i) => i % 25 == 0).Take(12))
                _out.WriteLine($"    t={x.WallMs:0} song={x.SongMs:0} video={x.VideoMs:0} gap={x.GapMs:0}");
        // Error once the clip should have caught up: frames after the phase's first second.
        var settled = s.Where(x => x.WallMs >= 1000).Select(x => Math.Abs(x.VideoMs - x.SongMs)).OrderBy(x => x).ToList();
        double P(List<double> l, double q) => l.Count == 0 ? double.NaN : l[(int)Math.Min(l.Count - 1, q * l.Count)];
        var late = s.Skip(1).Count(x => x.GapMs > 1.5 * FrameMs);
        var longest = s.Skip(1).Select(x => x.GapMs).DefaultIfEmpty(0).Max();
        var jumps = 0;
        for (var i = 1; i < s.Count; i++)
        {
            var step = s[i].VideoMs - s[i - 1].VideoMs;
            if (step < 0 || step > 2.5 * FrameMs) jumps++;
        }
        // When the picture first lands within 300 ms of the song in this phase.
        var inStep = s.FirstOrDefault(x => Math.Abs(x.VideoMs - x.SongMs) <= 300);
        _out.WriteLine($"{label} / {phase}: {s.Count} frames ({s.Count / (s.Last().WallMs / 1000):0.0} fps), first in step at {(inStep is null ? "never" : $"{inStep.WallMs:0} ms")}, " +
                       $"|error| after 1 s median {P(settled, 0.5):0} ms p95 {P(settled, 0.95):0} ms, late {late}, longest gap {longest:0} ms, picture jumps {jumps}, seeks {seeks}, CPU {cpuPct:0}% private {privateMb:0} MB");
    }

    private static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        }
    }

    /// <summary>
    /// Discord 12-08 ("the lyrics background video seeking pausing playing stopping in sync with
    /// the audio"): what a clip in step does on each playback event, read back from the pictures
    /// shown. NOCTIS_MV_TC_BEHAVIOUR = "clipA|clipB": two frame-numbered clips of 20 s (B is the
    /// next song's); needs NOCTIS_TEST_SKIA=1. The song's clock is a stopwatch fed to the control
    /// every 250 ms, paused, sought and sped up the way PlayerViewModel's position does.
    /// </summary>
    [AvaloniaFact]
    public void InStep_PlayPauseSeekSpeedRepeatAndNextSong()
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_MV_TC_BEHAVIOUR") is not { Length: > 0 } spec) return;
        var (a, b) = (spec.Split('|')[0], spec.Split('|')[1]);
        var warm = new VideoBackdrop { LogName = "Warm" };
        var warmWin = new Window { Width = 320, Height = 180, Content = warm };
        warmWin.Show();
        warm.Source = a;
        Pump(3000);
        warmWin.Close();
        Pump(1000);

        var video = new VideoBackdrop { LogName = "Probe", SyncPosition = TimeSpan.Zero };
        var win = new Window { Width = 640, Height = 360, Content = video };
        win.Show();
        var wall = Stopwatch.StartNew();
        double songBase = 0, songSince = 0, rate = 1;
        var playing = true;
        double Song() => playing ? songBase + (wall.Elapsed.TotalMilliseconds - songSince) * rate : songBase;
        void SetSong(double ms) { songBase = ms; songSince = wall.Elapsed.TotalMilliseconds; video.SyncPosition = TimeSpan.FromMilliseconds(ms); }

        void Step(string name, double seconds)
        {
            var start = wall.Elapsed.TotalMilliseconds;
            var presented0 = video.FramesPresented;
            var last = video.FramesPresented;
            var nextTick = start;
            double? inStepAt = null;
            var errors = new List<double>();
            double shown = double.NaN;
            while (wall.Elapsed.TotalMilliseconds - start < seconds * 1000)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var now = wall.Elapsed.TotalMilliseconds;
                if (now >= nextTick)
                {
                    video.SyncPosition = TimeSpan.FromMilliseconds(Song());
                    nextTick += 250;
                }
                if (video.FramesPresented != last && video.CurrentFrameForTests is { } bmp)
                {
                    last = video.FramesPresented;
                    shown = ReadFrameIndex(bmp) * FrameMs;
                    var err = Math.Abs(shown - Song());
                    if (err <= 300) inStepAt ??= now - start;
                    if (now - start >= seconds * 500) errors.Add(err);
                }
                Thread.Sleep(2);
            }
            errors.Sort();
            var median = errors.Count == 0 ? double.NaN : errors[errors.Count / 2];
            _out.WriteLine($"{name}: pictures {video.FramesPresented - presented0}, last picture at {shown / 1000:0.00} s, song at {Song() / 1000:0.00} s, " +
                           $"first in step {(inStepAt is { } t ? $"{t:0} ms" : "never")}, |error| median (2nd half) {median:0} ms");
        }

        video.Source = a;
        Step("play from 0", 4);
        songBase = Song(); playing = false; video.IsPaused = true;
        Step("pause", 2);
        SetSong(12000);
        Step("seek to 12 s while paused", 1.5);
        playing = true; songSince = wall.Elapsed.TotalMilliseconds; video.IsPaused = false;
        Step("resume", 3);
        SetSong(3000);
        Step("seek back to 3 s", 3);
        SetSong(Song()); rate = 1.5; video.Rate = 1.5;
        Step("speed 1.5x", 4);
        SetSong(Song()); rate = 1; video.Rate = 1;
        SetSong(17000);
        Step("seek to 17 s, play past the clip's end (20 s)", 5);
        SetSong(0);
        Step("Repeat One: the song starts again", 3);
        video.Source = b;
        SetSong(0);
        Step("next song with its own clip (gapless)", 3);
        songBase = 0; playing = false; video.IsPaused = true; video.SyncPosition = TimeSpan.Zero;
        Step("stop at the queue's end (paused, position 0)", 1.5);
        // Which part of that: the pause and the seek together, or a seek to 0 while paused?
        playing = true; songSince = wall.Elapsed.TotalMilliseconds; video.IsPaused = false;
        SetSong(4000);
        Step("play again from 4 s", 2);
        songBase = 9000; playing = false; video.IsPaused = true; video.SyncPosition = TimeSpan.FromMilliseconds(9000);
        Step("pause and seek to 9 s at once", 1.5);
        SetSong(0);
        Step("then seek to 0 while paused", 1.5);
        SetSong(5000);
        Step("then seek to 5 s while paused", 1.5);
        win.Close();
        Pump(1000);
    }

    /// <summary>
    /// Review 12-01 (a quality change left the page without a video for 3-10 s): the same video
    /// swapped for another address of it mid-song (NOCTIS_MV_TC_SWAP = "from|to", frame-numbered
    /// clips): the longest time without a new frame around the swap and whether the picture stays
    /// in step, with the crossover on and off (off = the old hard switch).
    /// </summary>
    [AvaloniaFact]
    public void Swap_ToAnotherAddressOfTheSameVideo()
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_MV_TC_SWAP") is not { Length: > 0 } spec) return;
        var (from, to) = (spec.Split('|')[0], spec.Split('|')[1]);
        foreach (var crossover in new[] { false, true, false, true })
        {
            VideoBackdrop.CrossoverEnabled = crossover;
            var video = new VideoBackdrop { LogName = "Probe", SyncPosition = TimeSpan.Zero };
            var win = new Window { Width = 960, Height = 540, Content = video };
            win.Show();
            var wall = Stopwatch.StartNew();
            video.Source = from;
            double lastFrame = -1, longest = 0, swapAt = -1, worstError = 0;
            var lastPresented = video.FramesPresented;
            var nextTick = 0.0;
            while (wall.Elapsed.TotalMilliseconds < 20000)
            {
                Dispatcher.UIThread.RunJobs();
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                var now = wall.Elapsed.TotalMilliseconds;
                if (now >= nextTick) { video.SyncPosition = TimeSpan.FromMilliseconds(now); nextTick += 250; }
                if (swapAt < 0 && now > 10000) { swapAt = now; video.Source = to; }
                if (video.FramesPresented != lastPresented && video.CurrentFrameForTests is { } bmp)
                {
                    lastPresented = video.FramesPresented;
                    if (swapAt > 0 && now > swapAt - 1000)
                    {
                        if (lastFrame > 0) longest = Math.Max(longest, now - lastFrame);
                        worstError = Math.Max(worstError, Math.Abs(ReadFrameIndex(bmp) * FrameMs - now));
                    }
                    lastFrame = now;
                }
                Thread.Sleep(2);
            }
            _out.WriteLine($"crossover {(crossover ? "on " : "off")}: longest time without a new frame around the swap {longest:0} ms, worst |error| after it {worstError:0} ms");
            win.Close();
            Pump(1500);
        }
        VideoBackdrop.CrossoverEnabled = true;
    }
}
