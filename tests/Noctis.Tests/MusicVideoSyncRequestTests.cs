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

    /// <summary>
    /// The queue's end (or Stop) pauses and moves the song to 0 at once. The pictures the decoder
    /// still showed before the pause took effect used up the two a paused clip may show, so the
    /// picture at 0 was dropped and the clip kept the old one (2 of 4 probe runs). A clip black for
    /// its first second and white after: paused and sought to 0.3 s from 2 s, it must show black.
    /// Needs real pixels (NOCTIS_TEST_SKIA=1).
    /// </summary>
    [AvaloniaTheory]
    // 12-13: the pause reaching the player after the second seek (SeekAgainWhilePaused, 400 ms
    // later; a busy thread pool can hold the queued pause that long): the clip played on from the
    // seek until the pause landed, past the black first second here, and kept that picture
    // (the "old picture" seen about 1 in 38 runs). Now the pause seeks once more after it.
    [InlineData(1300)]
    [InlineData(300)]
    [InlineData(40)]
    [InlineData(0)]
    public void PauseAndSeekAtOnce_ShowsThePictureAtTheNewPosition(int pauseLagMs)
    {
        Assert.SkipUnless(HeadlessTestApp.RealRendering, "needs real pixels (NOCTIS_TEST_SKIA=1)");
        var ffmpeg = new AudioConverterService(() => string.Empty, new MetadataService()).GetFfmpegPath();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on this machine");
        var clip = Path.Combine(_dir, "blackwhite.mp4");
        var psi = new ProcessStartInfo(ffmpeg!, "-v error -y -f lavfi -i color=c=black:s=320x180:r=25:d=1 -f lavfi -i color=c=white:s=320x180:r=25:d=9 "
            + $"-filter_complex \"[0:v][1:v]concat=n=2:v=1[v]\" -map \"[v]\" -an -c:v libx264 -g 25 -pix_fmt yuv420p \"{clip}\"")
        { UseShellExecute = false, CreateNoWindow = true };
        using (var p = Process.Start(psi)!) p.WaitForExit(60_000);
        Assert.True(File.Exists(clip));

        var skip = VideoBackdrop.SkipDecoderForTests;
        VideoBackdrop.SkipDecoderForTests = false;
        var video = new VideoBackdrop { SyncPosition = TimeSpan.FromSeconds(2) };
        var win = new Window { Width = 320, Height = 180, Content = video };
        try
        {
            win.Show();
            video.Source = clip;
            var song = Stopwatch.StartNew();
            Assert.True(PumpUntil(() =>
            {
                video.SyncPosition = TimeSpan.FromMilliseconds(2000 + song.ElapsedMilliseconds);
                return video.HasFrame && Luma(video) > 200;
            }, 15000), "no white picture while playing");
            Pump(500);

            VideoBackdrop.SetPauseDelayForTests = pauseLagMs;
            video.IsPaused = true;
            video.SyncPosition = TimeSpan.FromMilliseconds(300);
            Assert.True(PumpUntil(() => Luma(video) < 50, 3000), $"the paused clip kept the old picture (luma {Luma(video)})");
            // And it stays there once the pause has landed (12-13: it could play on past it first).
            Pump(pauseLagMs + 1500);
            Assert.True(Luma(video) < 50, $"the paused clip moved on from the sought picture (luma {Luma(video)}, decoder at {video.DecoderTimeForTests} ms)");
        }
        finally
        {
            VideoBackdrop.SetPauseDelayForTests = 0;
            win.Close();
            Pump(500);
            VideoBackdrop.SkipDecoderForTests = skip;
        }
    }

    private static int Luma(VideoBackdrop video)
    {
        if (video.CurrentFrameForTests is not { } bmp) return -1;
        using var fb = bmp.Lock();
        var row = new byte[fb.RowBytes];
        System.Runtime.InteropServices.Marshal.Copy(fb.Address + fb.Size.Height / 2 * fb.RowBytes, row, 0, row.Length);
        var x = fb.Size.Width / 2 * 4;
        return (row[x] + row[x + 1] + row[x + 2]) / 3;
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
