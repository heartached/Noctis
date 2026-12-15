using System.Diagnostics;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using Noctis.Controls;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Opt-in probe (12-14): whether an animated cover's endless stream (CoverLoopInput) costs more
/// memory as its passes go by. Runs only with NOCTIS_COVER_LOOP_MEMORY set to an output file;
/// NOCTIS_COVER_LOOP_MEMORY_CLIP names the loop (else a generated 1 s 1080 px clip) and
/// NOCTIS_COVER_LOOP_MEMORY_PASSES how many passes to watch (default 100). Plays muted through the
/// shared LibVLC with the feed's options and frame callbacks, nothing on screen; prints the
/// process's private bytes at pass 1, 2, 5, 10, 25, 50, ... .
/// </summary>
public class CoverLoopMemoryProbe
{
    [Fact]
    public void Probe()
    {
        var outFile = Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_MEMORY");
        if (string.IsNullOrEmpty(outFile)) return;
        var root = Path.Combine(Path.GetTempPath(), "noctis-loopmemory-" + Guid.NewGuid().ToString("N"));
        try
        {
            var clip = Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_MEMORY_CLIP") is { Length: > 0 } given
                ? given
                : CoverLoopInputTests.MakeLoop(Path.Combine(root, "m.mp4"), frames: 24, size: "1080x1080");
            var passes = int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_COVER_LOOP_MEMORY_PASSES"), out var p) ? p : 100;
            using var input = CoverLoopInput.TryCreate(clip)!;
            var perPass = input.PassSamples;

            var pixels = GC.AllocateUninitializedArray<byte>(600 * 600 * 4, pinned: true);
            var address = Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0);
            var frames = 0;
            MediaPlayer.LibVLCVideoLockCb lockCb = (_, planes) => { Marshal.WriteIntPtr(planes, address); return address; };
            MediaPlayer.LibVLCVideoDisplayCb displayCb = (_, _) => Interlocked.Increment(ref frames);
            int errors = 0, ends = 0;
            var samples = new List<string>();
            using var process = Process.GetCurrentProcess();
            using (var player = new MediaPlayer(SharedLibVlc.Instance) { EnableHardwareDecoding = false, Mute = true })
            {
                player.SetVideoFormat("RV32", 600, 600, 600 * 4);
                player.SetVideoCallbacks(lockCb, null, displayCb);
                player.EncounteredError += (_, _) => Interlocked.Increment(ref errors);
                player.EndReached += (_, _) => Interlocked.Increment(ref ends);
                using (var media = new Media(SharedLibVlc.Instance, input, AnimatedCoverFeed.MediaOptions()))
                    player.Play(media);
                var watch = Stopwatch.StartNew();
                foreach (var pass in new[] { 1, 2, 5, 10, 25, 50, 75, 100, 150, 200, 300, 500 }.Where(x => x <= passes))
                {
                    while (Volatile.Read(ref frames) < pass * perPass && watch.Elapsed < TimeSpan.FromMinutes(30)) Thread.Sleep(20);
                    GC.Collect();
                    process.Refresh();
                    samples.Add($"pass {Volatile.Read(ref frames) / perPass}: {process.PrivateMemorySize64 / 1048576.0:F1} MB");
                }
                player.Stop();
            }
            GC.KeepAlive(lockCb);
            GC.KeepAlive(displayCb);
            File.AppendAllLines(outFile, [$"{Path.GetFileName(clip)} ({perPass} pictures, {input.PassSeconds:F2} s a pass, fragmented {input.WasFragmented}): " +
                                          $"{string.Join(", ", samples)}; errors {errors}, ends {ends}"]);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
