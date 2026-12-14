using System.Diagnostics;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using Noctis.Controls;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Opt-in probe (12-13): how long an animated cover stands still where its loop restarts. Runs
/// only with NOCTIS_COVER_LOOP_PROBE set to an output file and NOCTIS_COVER_LOOP_CLIPS to a
/// semicolon list of short .mp4 clips. Each clip plays muted through LibVLC exactly as
/// AnimatedCoverFeed opens it (same media options, RV32 frame callbacks, software decoding) for
/// <see cref="Run"/>; the display callback's timestamps give the gaps between frames, and the
/// largest ones sit where the loop restarts. No picture is shown. Attribution switches:
/// NOCTIS_COVER_LOOP_THREADS (decoder threads) and NOCTIS_COVER_LOOP_MODE=seek:&lt;ms&gt; (no
/// input-repeat, a seek to 0 that long before the end). 12-13, a 6 s 2160 px fragmented HEVC clip:
/// 160-186 ms at the restart whatever the thread count (1, 2, 4, 8); seeking instead fired only
/// 250 ms ahead (LibVLC's time is coarse), cut those frames and still stood 249 ms.
/// 12-14: NOCTIS_COVER_LOOP_MODE=plain plays the file with input-repeat (the default plays what
/// the feed plays: the endless stream, CoverLoopInput; =list a libavformat concat list, tried first);
/// NOCTIS_COVER_LOOP_LOG=1 prints LibVLC's own lines around the largest gap; NOCTIS_COVER_LOOP_RUN
/// sets the seconds per clip; NOCTIS_COVER_LOOP_EXTRA adds media options. Each clip also reports
/// whether every pass shows the pictures of the pass before in order, and the private bytes.
/// Real 2160 px Apple cover cut to 6 s: input-repeat 164-184 ms at each restart and 2 of 145
/// pictures lost a pass; the list 44 ms largest step, every picture, the same private bytes.
/// The whole cached cover (165 pictures starting 10.04 s into its timeline): input-repeat
/// 163-209 ms at each restart and 3 pictures lost a pass; the list with each pass's real length
/// 75 ms largest step and every picture (another run under full CPU from other builds dropped
/// pictures at 11-13 s, away from the wraps); 561 / 567 MB peak private bytes.
/// The endless stream (what the feed plays since): no step over 2x a picture at any wrap in
/// four runs of 30-62 s (largest 73-80 ms), the same peak private bytes (575-582 MB); with the
/// PC at 100% CPU from other builds LibVLC dropped a few late pictures at heavy keyframes,
/// mostly away from the wraps. NOCTIS_COVER_LOOP_DUMP wrote three passes out; ffmpeg decoded
/// every picture of every pass identical to the file, timestamps one picture apart throughout.
/// NOCTIS_COVER_LOOP_RATE plays slower (attribution); the LibVLC log lines say when pictures
/// came too late.
/// </summary>
public class CoverLoopGapProbe
{
    private static readonly TimeSpan Run = TimeSpan.FromSeconds(
        int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_RUN"), out var s) ? s : 11);
    private const int Size = 600;

    [Fact]
    public void Probe()
    {
        // NOCTIS_COVER_LOOP_DUMP=file: the endless stream's first three passes of the first clip
        // written out, for ffmpeg to decode frame by frame (no clock, no busy computer).
        if (Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_DUMP") is { Length: > 0 } dump
            && Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_CLIPS") is { Length: > 0 } dumpClips)
        {
            using var input = CoverLoopInput.TryCreate(dumpClips.Split(';')[0])!;
            using var output = File.Create(dump);
            for (long at = 0; ; )
            {
                var chunk = input.ReadServed(at, 1 << 20);
                output.Write(chunk);
                at += chunk.Length;
                if (chunk.Length == 0 || at > 3 * new FileInfo(dumpClips.Split(';')[0]).Length + (1 << 20)) break;
            }
            return;
        }
        var outFile = Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_PROBE");
        var clips = Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_CLIPS");
        if (string.IsNullOrEmpty(outFile) || string.IsNullOrEmpty(clips)) return;
        var report = new List<string> { $"── animated cover loop gaps, {Run.TotalSeconds:F0} s per clip ──" };
        // NOCTIS_COVER_LOOP_MODE=seek:<ms>: no input-repeat; the loop is a seek to 0 that many ms
        // before the end (attribution of the alternatives, not what the app does).
        var mode = Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_MODE") ?? "";
        var seekLead = mode.StartsWith("seek:") ? int.Parse(mode[5..]) : -1;
        var useInput = mode == "";
        var useList = mode == "list";
        string[] Adjust(string[] options)
        {
            if (seekLead >= 0) options = options.Where(o => !o.StartsWith(":input-repeat")).ToArray();
            // NOCTIS_COVER_LOOP_THREADS=n: the decoder's thread count instead of the feed's (attribution).
            if (Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_THREADS") is { Length: > 0 } threads)
                options = options.Select(o => o.StartsWith(":avcodec-threads=") ? ":avcodec-threads=" + threads : o).ToArray();
            // NOCTIS_COVER_LOOP_EXTRA=opt|opt: media options added (attribution of candidate fixes).
            if (Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_EXTRA") is { Length: > 0 } extra)
                options = options.Concat(extra.Split('|', StringSplitOptions.RemoveEmptyEntries)).ToArray();
            return options;
        }
        foreach (var clip in clips.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            // The clip's own folder stands in for Noctis's data folder.
            var list = useList ? WriteList(clip) : null;
            using var input = useInput ? CoverLoopInput.TryCreate(clip) : null;
            try
            {
                report.AddRange(list != null
                    ? Measure(list, lib => new Media(lib, list, FromType.FromPath, Adjust(ListOptions)), seekLead)
                    : input != null
                        ? Measure(clip + " (endless stream)", lib => new Media(lib, input, Adjust(AnimatedCoverFeed.MediaOptions())), seekLead)
                        : Measure(clip, lib => new Media(lib, clip, FromType.FromPath, Adjust(AnimatedCoverFeed.MediaOptions())), seekLead));
            }
            finally { if (list != null) File.Delete(list); }
        }
        File.AppendAllLines(outFile, report);
    }

    // The concat list tried first (12-14): the clip named over and over beside it, each pass its
    // pictures' length (Apple's covers start 10 s into their timeline). Kept for comparison.
    private static readonly string[] ListOptions =
        [":no-audio", ":input-repeat=65535", ":avcodec-threads=4", ":demux=avformat", ":avformat-format=concat"];

    private static string WriteList(string clip)
    {
        var input = CoverLoopInput.TryCreate(clip);
        var duration = input is { WasFragmented: true } ? $"duration {input.PassSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture)}\n" : "";
        input?.Dispose();
        var list = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(clip))!, ".probe-" + Guid.NewGuid().ToString("N") + ".ffconcat");
        File.WriteAllText(list, "ffconcat version 1.0\n" + string.Concat(Enumerable.Repeat($"file {Path.GetFileName(clip)}\n{duration}", 1000)));
        return list;
    }

    private static IEnumerable<string> Measure(string clip, Func<LibVLC, Media> open, int seekLead)
    {
        var pixels = GC.AllocateUninitializedArray<byte>(Size * Size * 4, pinned: true);
        var address = Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0);
        var stamps = new List<long>(1024);
        var gate = new object();
        MediaPlayer.LibVLCVideoLockCb lockCb = (_, planes) => { Marshal.WriteIntPtr(planes, address); return address; };
        // A sampled hash of each frame shown: the loop's second pass must show the first pass's
        // pictures in the same order (none lost, none twice) where it wraps.
        var hashes = new List<ulong>(1024);
        MediaPlayer.LibVLCVideoDisplayCb displayCb = (_, _) =>
        {
            var hash = 14695981039346656037UL;
            for (var i = 0; i < pixels.Length; i += 509) hash = (hash ^ pixels[i]) * 1099511628211UL;
            lock (gate)
            {
                stamps.Add(Stopwatch.GetTimestamp());
                hashes.Add(hash);
            }
        };
        var ends = 0;
        var errors = 0;
        // NOCTIS_COVER_LOOP_LOG=1: a private, verbose LibVLC whose messages are time-stamped, so
        // the lines around the restart say where its time goes.
        var log = new List<(long At, string Line)>();
        LibVLC? own = Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_LOG") == "1"
            ? new LibVLC("--verbose=2", "--no-video-title-show", "--aout=none") : null;
        if (own != null)
            own.Log += (_, e) => { lock (gate) log.Add((Stopwatch.GetTimestamp(), $"{e.Module}: {e.Message}")); };
        var libVlc = own ?? SharedLibVlc.Instance;
        using var process = Process.GetCurrentProcess();
        process.Refresh();
        var bytesBefore = process.PrivateMemorySize64;
        long bytesPeak = 0;
        using var player = new MediaPlayer(libVlc) { EnableHardwareDecoding = false, Mute = true };
        player.SetVideoFormat("RV32", Size, Size, Size * 4);
        player.SetVideoCallbacks(lockCb, null, displayCb);
        player.EndReached += (_, _) => Interlocked.Increment(ref ends);
        player.EncounteredError += (_, _) => Interlocked.Increment(ref errors);
        var seeks = 0;
        var armed = true;
        using var stop = new CancellationTokenSource();
        if (seekLead >= 0)
            new Thread(() =>
            {
                while (!stop.IsCancellationRequested)
                {
                    Thread.Sleep(5);
                    var len = player.Length;
                    var time = player.Time;
                    if (len <= 0) continue;
                    if (armed && time >= len - seekLead)
                    {
                        armed = false;
                        seeks++;
                        player.Time = 0;
                    }
                    else if (time >= 0 && time < len / 2) armed = true;
                }
            }) { IsBackground = true }.Start();
        using (var media = open(libVlc))
            player.Play(media);
        // NOCTIS_COVER_LOOP_RATE=0.5: played slower, so the decoder has room to spare: pictures
        // still lost then are lost by the stream, not by a busy computer (attribution).
        if (float.TryParse(Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_RATE"), System.Globalization.CultureInfo.InvariantCulture, out var rate))
            player.SetRate(rate);
        for (var waited = TimeSpan.Zero; waited < Run; waited += TimeSpan.FromMilliseconds(250))
        {
            Thread.Sleep(250);
            process.Refresh();
            bytesPeak = Math.Max(bytesPeak, process.PrivateMemorySize64);
        }
        stop.Cancel();
        Thread.Sleep(20);
        var length = player.Length;
        player.Stop();
        own?.Dispose();
        GC.KeepAlive(lockCb);
        GC.KeepAlive(displayCb);

        long[] t;
        lock (gate) t = stamps.ToArray();
        var lines = new List<string> { $"{Path.GetFileName(clip)} (length {length} ms, errors {errors}):" };
        if (t.Length < 3)
        {
            lines.Add($"  {t.Length} frames only");
            lock (gate) lines.AddRange(log.Where(l => !l.Line.StartsWith("lua") && !l.Line.StartsWith("main")).Take(80).Select(l => "    " + l.Line));
            return lines;
        }
        // Skip the first second (start-up).
        var startAt = t[0] + Stopwatch.Frequency;
        var gaps = new List<(double At, double Ms)>();
        for (var i = 1; i < t.Length; i++)
            if (t[i - 1] >= startAt)
                gaps.Add(((t[i] - t[0]) * 1000.0 / Stopwatch.Frequency, (t[i] - t[i - 1]) * 1000.0 / Stopwatch.Frequency));
        var sorted = gaps.Select(g => g.Ms).OrderBy(x => x).ToList();
        var median = sorted[sorted.Count / 2];
        var big = gaps.Where(g => g.Ms > median * 2).ToList();
        lines.Add($"  {t.Length} frames, median gap {median:F1} ms, largest {sorted[^1]:F1} ms; EndReached {ends}, seeks {seeks}");
        lines.Add($"  gaps over 2x the median: {big.Count}: {string.Join(", ", big.Select(g => $"{g.Ms:F0} ms at {g.At / 1000:F2} s"))}");
        lines.Add($"  largest six: {string.Join(", ", gaps.OrderByDescending(g => g.Ms).Take(6).Select(g => $"{g.Ms:F0} ms at {g.At / 1000:F2} s"))}");
        ulong[] h;
        lock (gate) h = hashes.ToArray();
        // The loop's length in frames: the first offset where the opening frames come back.
        // Measured from the second second on (the first pictures shown can differ: start-up).
        const int from = 24;
        var period = h.Length < from + 16 ? 0
            : Enumerable.Range(10, h.Length - from - 16).FirstOrDefault(p => Enumerable.Range(from, 6).All(k => h[p + k] == h[k]));
        if (period > 0)
        {
            var wrong = Enumerable.Range(from + period, h.Length - from - period).Count(i => h[i] != h[i - period]);
            lines.Add($"  loop of {period} frames; frames after the first pass that differ from the pass before: {wrong} of {h.Length - from - period}");
        }
        else lines.Add("  the opening frames never came back");
        lines.Add($"  private bytes: {bytesBefore / 1048576} MB before, peak {bytesPeak / 1048576} MB while playing");
        if (own != null)
            lock (gate)
            {
                lines.Add($"  LibVLC: {log.Count(l => l.Line.Contains("too late"))} pictures too late, {log.Count(l => l.Line.Contains("discontinuity", StringComparison.OrdinalIgnoreCase))} discontinuity lines");
                lines.Add($"  too late at: {string.Join(", ", log.Where(l => l.Line.Contains("too late")).Select(l => $"{(l.At - t[0]) * 1.0 / Stopwatch.Frequency:F2} s"))}");
            }
        if (own != null)
        {
            // The VLC lines from 400 ms before the largest gap's last frame to its next frame.
            var at = gaps.OrderByDescending(g => g.Ms).First();
            var end = t[0] + (long)(at.At / 1000 * Stopwatch.Frequency);
            var begin = end - (long)((at.Ms + 400) / 1000 * Stopwatch.Frequency);
            (long At, string Line)[] around;
            lock (gate) around = log.Where(l => l.At >= begin && l.At <= end).ToArray();
            var frames = t.Where(x => x >= begin && x <= end).Select(x => (At: x, Line: "── frame shown"));
            foreach (var (stamp, line) in around.Concat(frames).OrderBy(l => l.At))
                lines.Add($"    {(stamp - end) * 1000.0 / Stopwatch.Frequency,8:F1} ms  {line}");
        }
        return lines;
    }
}
