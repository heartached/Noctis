using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-08 (found measuring the in-step behaviour for Discord's "seeking pausing playing stopping in
/// sync with the audio"): a position handed to a local clip that follows the song while its
/// previous sync check was still running was dropped. Playing, the next position tick (250 ms)
/// made up for it; paused (a seek while paused, the queue's end going back to 0) no tick follows
/// and the clip kept the old picture (2 of 5 probe runs, MusicVideoSyncProbeTests.InStep_...).
/// Real LibVLC on a generated clip; skipped without ffmpeg.
/// </summary>
public class MusicVideoSyncRequestTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "syncreq-" + Guid.NewGuid().ToString("N"));

    public MusicVideoSyncRequestTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    [AvaloniaFact]
    public void ASeekWhilePaused_ThatArrivesDuringACheck_IsNotLost()
    {
        var ffmpeg = new AudioConverterService(() => string.Empty, new MetadataService()).GetFfmpegPath();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on this machine");
        var clip = Path.Combine(_dir, "clip.mp4");
        var psi = new ProcessStartInfo(ffmpeg!, $"-v error -y -f lavfi -i testsrc2=size=320x180:rate=25 -t 15 -an -c:v libx264 -g 25 -pix_fmt yuv420p \"{clip}\"")
        { UseShellExecute = false, CreateNoWindow = true };
        using (var p = Process.Start(psi)!) p.WaitForExit(60_000);
        Assert.True(File.Exists(clip));

        var skip = VideoBackdrop.SkipDecoderForTests;
        VideoBackdrop.SkipDecoderForTests = false;
        var video = new VideoBackdrop { SyncPosition = TimeSpan.FromSeconds(1) };
        var win = new Window { Width = 320, Height = 180, Content = video };
        try
        {
            win.Show();
            video.Source = clip;
            Assert.True(PumpUntil(() => video.HasFrame, 15000), "no picture");
            Pump(1000);

            // A check that takes a while (a busy decoder), and the song paused and sought meanwhile.
            VideoBackdrop.SyncCheckDelayForTests = 300;
            video.SyncPosition = TimeSpan.FromSeconds(2);
            video.IsPaused = true;
            video.SyncPosition = TimeSpan.FromSeconds(9);
            // Paused: no further position arrives.
            Assert.True(PumpUntil(() => video.DecoderTimeForTests is > 8500 and < 9500, 4000),
                $"the paused clip stayed at {video.DecoderTimeForTests} ms instead of 9000");
        }
        finally
        {
            VideoBackdrop.SyncCheckDelayForTests = 0;
            win.Close();
            Pump(500);
            VideoBackdrop.SkipDecoderForTests = skip;
        }
    }

    private static void Pump(int ms) => PumpUntil(() => false, ms);

    private static bool PumpUntil(Func<bool> done, int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (done()) return true;
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        return done();
    }
}
