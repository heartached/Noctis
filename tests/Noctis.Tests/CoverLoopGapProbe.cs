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
/// </summary>
public class CoverLoopGapProbe
{
    private static readonly TimeSpan Run = TimeSpan.FromSeconds(11);
    private const int Size = 600;

    [Fact]
    public void Probe()
    {
        var outFile = Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_PROBE");
        var clips = Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_CLIPS");
        if (string.IsNullOrEmpty(outFile) || string.IsNullOrEmpty(clips)) return;
        var report = new List<string> { $"── animated cover loop gaps, {Run.TotalSeconds:F0} s per clip ──" };
        var options = (string[])typeof(AnimatedCoverImage).Assembly.GetType("Noctis.Controls.AnimatedCoverFeed")!
            .GetMethod("MediaOptions", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(null, null)!;
        // NOCTIS_COVER_LOOP_MODE=seek:<ms>: no input-repeat; the loop is a seek to 0 that many ms
        // before the end (attribution of the alternatives, not what the app does).
        var mode = Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_MODE") ?? "";
        var seekLead = mode.StartsWith("seek:") ? int.Parse(mode[5..]) : -1;
        if (seekLead >= 0) options = options.Where(o => !o.StartsWith(":input-repeat")).ToArray();
        // NOCTIS_COVER_LOOP_THREADS=n: the decoder's thread count instead of the feed's (attribution).
        if (Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_THREADS") is { Length: > 0 } threads)
            options = options.Select(o => o.StartsWith(":avcodec-threads=") ? ":avcodec-threads=" + threads : o).ToArray();
        foreach (var clip in clips.Split(';', StringSplitOptions.RemoveEmptyEntries))
            report.AddRange(Measure(clip, options, seekLead));
        File.AppendAllLines(outFile, report);
    }

    private static IEnumerable<string> Measure(string clip, string[] options, int seekLead)
    {
        var pixels = GC.AllocateUninitializedArray<byte>(Size * Size * 4, pinned: true);
        var address = Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0);
        var stamps = new List<long>(1024);
        var gate = new object();
        MediaPlayer.LibVLCVideoLockCb lockCb = (_, planes) => { Marshal.WriteIntPtr(planes, address); return address; };
        MediaPlayer.LibVLCVideoDisplayCb displayCb = (_, _) => { lock (gate) stamps.Add(Stopwatch.GetTimestamp()); };
        var ends = 0;
        using var player = new MediaPlayer(SharedLibVlc.Instance) { EnableHardwareDecoding = false, Mute = true };
        player.SetVideoFormat("RV32", Size, Size, Size * 4);
        player.SetVideoCallbacks(lockCb, null, displayCb);
        player.EndReached += (_, _) => Interlocked.Increment(ref ends);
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
        using (var media = new Media(SharedLibVlc.Instance, clip, FromType.FromPath, options))
            player.Play(media);
        Thread.Sleep(Run);
        stop.Cancel();
        Thread.Sleep(20);
        var length = player.Length;
        player.Stop();
        GC.KeepAlive(lockCb);
        GC.KeepAlive(displayCb);

        long[] t;
        lock (gate) t = stamps.ToArray();
        var lines = new List<string> { $"{Path.GetFileName(clip)} (length {length} ms, options {string.Join(" ", options)}):" };
        if (t.Length < 3)
        {
            lines.Add($"  {t.Length} frames only");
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
        return lines;
    }
}
