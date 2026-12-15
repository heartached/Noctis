using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-08 ("having a toggle if you want some part of the video also preloaded in ram like
/// the songs bcz on old hard drives there is a bit of delay and that causes the videos to desync"):
/// Settings › Lyrics › Lyrics Background Video › Preload Video Into Memory. What gets read and in
/// which order, the cap, the bytes LibVLC gets back, the memory let go with the player (song
/// change, page closed), and the setting off = the clip opens by path exactly as before.
/// </summary>
public class VideoPreloadTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "preload-" + Guid.NewGuid().ToString("N"));
    private const int Mb = PreloadedVideoInput.ChunkBytes;

    public VideoPreloadTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ── What is read, in which order, up to the cap ──

    [Fact]
    public void LoadOrder_FromWhereTheClipStarts_ToTheEnd_ThenTheBeginning()
    {
        var length = 5L * Mb + 300; // 6 chunks, the last one short
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5 }, PreloadedVideoInput.LoadOrder(length, 0, PreloadedVideoInput.CapBytes));
        Assert.Equal(new[] { 3, 4, 5, 0, 1, 2 }, PreloadedVideoInput.LoadOrder(length, 3L * Mb + 10, PreloadedVideoInput.CapBytes));
    }

    [Fact]
    public void LoadOrder_NeverMoreThanTheCap()
    {
        var huge = 2048L * Mb; // a 2 GB video
        var order = PreloadedVideoInput.LoadOrder(huge, 1000L * Mb, PreloadedVideoInput.CapBytes);
        Assert.Equal(256, order.Count);
        Assert.Equal(1000, order[0]);
        Assert.Equal(1255, order[^1]);
        Assert.Equal(256L * Mb, PreloadedVideoInput.CapBytes);
        Assert.Equal(new[] { 4, 5 }, PreloadedVideoInput.LoadOrder(6L * Mb, 4L * Mb, 2L * Mb));
        Assert.Empty(PreloadedVideoInput.LoadOrder(0, 0, PreloadedVideoInput.CapBytes));
    }

    [Fact]
    public void StartByte_FollowsWhereTheSongIs()
    {
        Assert.Equal(50L * Mb, PreloadedVideoInput.StartByte(100L * Mb, 105_000, 210_000));
        Assert.Equal(0, PreloadedVideoInput.StartByte(100L * Mb, 0, 210_000));
        Assert.Equal(0, PreloadedVideoInput.StartByte(100L * Mb, 5_000, 0));          // length unknown
        Assert.Equal(100L * Mb, PreloadedVideoInput.StartByte(100L * Mb, 999_000, 210_000)); // past the end
    }

    // ── Only a local clip that follows the song, only with the setting on ──

    [Fact]
    public void SettingOff_TheClipOpensByPath_WithTheSameOptions()
    {
        Assert.False(VideoBackdrop.PreloadsClip(preload: false, synced: true, remote: false)); // the default
        Assert.False(VideoBackdrop.PreloadsClip(true, synced: false, remote: false));         // a loop: no
        Assert.False(VideoBackdrop.PreloadsClip(true, synced: true, remote: true));           // a stream: no
        Assert.True(VideoBackdrop.PreloadsClip(true, synced: true, remote: false));
        Assert.False(new VideoBackdrop().Preload);
        Assert.False(new AppSettings().LyricsBackgroundPreloadsVideo);
        // The media options are the setting's business no more than before.
        Assert.Equal(new[] { ":no-audio", ":start-time=42.25" }, VideoBackdrop.MediaOptions(true, false, 0, 42_250, @"C:\v.mp4"));
    }

    // ── The bytes LibVLC reads: the file's, held or not, and let go on Dispose ──

    [Fact]
    public async Task Input_ServesTheFilesBytes_HoldsAtMostTheCap_AndLetsGoOnDispose()
    {
        var bytes = new byte[5 * Mb + 12345];
        new Random(3).NextBytes(bytes);
        var path = Path.Combine(_dir, "clip.mp4");
        File.WriteAllBytes(path, bytes);
        var liveBefore = PreloadedVideoInput.LiveBytes;

        var input = PreloadedVideoInput.Start(path, startMs: 0, lengthMs: 0, capBytes: 3L * Mb)!;
        Assert.NotNull(input);
        // Nothing is read before the clip's first picture asks for it.
        await Task.Delay(200);
        Assert.Equal(0, input.LoadedBytes);
        Assert.False(input.Loading.IsCompleted);
        input.BeginLoading();
        input.BeginLoading(); // once
        await input.Loading.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3L * Mb, input.LoadedBytes); // the cap, not the 5 MB file
        Assert.Equal(liveBefore + 3L * Mb, PreloadedVideoInput.LiveBytes);

        // Read it all back the way LibVLC does: from memory (chunks 0-2) and from the file (3-5).
        Assert.True(input.Open(out var size));
        Assert.Equal((ulong)bytes.Length, size);
        Assert.Equal(bytes, ReadAll(input, 64 * 1024));
        // A seek into the middle of a chunk that is held, and one that is not.
        foreach (var at in new long[] { Mb + 77, 4L * Mb + 5, 0 })
        {
            Assert.True(input.Seek((ulong)at));
            Assert.Equal(bytes.AsSpan((int)at, 1000).ToArray(), ReadSome(input, 1000));
        }
        input.Close();
        // Reopened (the sync restarts an ended clip): still there.
        Assert.True(input.Open(out _));
        Assert.Equal(bytes.AsSpan(0, 1000).ToArray(), ReadSome(input, 1000));

        input.Dispose();
        Assert.Equal(0, input.LoadedBytes);
        Assert.Equal(liveBefore, PreloadedVideoInput.LiveBytes);
        Assert.False(input.Open(out _));
    }

    [Fact]
    public async Task Input_OpeningReads_AreNotHeld_ThenTheLoaderHoldsUpToTheCap()
    {
        var bytes = new byte[4 * Mb];
        new Random(5).NextBytes(bytes);
        var path = Path.Combine(_dir, "first.mp4");
        File.WriteAllBytes(path, bytes);
        using var input = PreloadedVideoInput.Start(path, 0, 0, capBytes: 2L * Mb)!;
        Assert.True(input.Open(out _));
        // While the clip opens, LibVLC's reads come from the file and nothing is held yet.
        Assert.Equal(bytes.AsSpan(10, 500).ToArray(), Skip(input, 10, 500));
        Assert.Equal(bytes.AsSpan(3 * Mb + 7, 500).ToArray(), Skip(input, 3 * Mb + 7, 500));
        Assert.Equal(0, input.LoadedBytes);
        input.BeginLoading();
        await input.Loading.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(2L * Mb, input.LoadedBytes);
        Assert.Equal(bytes, Skip(input, 0, bytes.Length));
        Assert.Equal(2L * Mb, input.LoadedBytes); // past the cap stays on the disk
    }

    private static byte[] Skip(PreloadedVideoInput input, long at, int count)
    {
        Assert.True(input.Seek((ulong)at));
        return ReadSome(input, count);
    }

    [Fact]
    public void Input_MissingFile_IsNull_SoTheClipOpensByPath()
    {
        Assert.Null(PreloadedVideoInput.Start(Path.Combine(_dir, "gone.mp4"), 0, 0));
    }

    private static byte[] ReadAll(PreloadedVideoInput input, uint block)
    {
        var result = new List<byte>();
        var native = Marshal.AllocHGlobal((int)block);
        try
        {
            while (true)
            {
                var n = input.Read(native, block);
                if (n <= 0) break;
                var part = new byte[n];
                Marshal.Copy(native, part, 0, n);
                result.AddRange(part);
            }
        }
        finally { Marshal.FreeHGlobal(native); }
        return result.ToArray();
    }

    private static byte[] ReadSome(PreloadedVideoInput input, int count)
    {
        var result = new List<byte>();
        var native = Marshal.AllocHGlobal(count);
        try
        {
            while (result.Count < count)
            {
                var n = input.Read(native, (uint)(count - result.Count));
                Assert.True(n > 0);
                var part = new byte[n];
                Marshal.Copy(native, part, 0, n);
                result.AddRange(part);
            }
        }
        finally { Marshal.FreeHGlobal(native); }
        return result.ToArray();
    }

    // ── The real player: plays from memory, lets go on a song change and when the page closes ──

    [AvaloniaFact]
    public void RealClip_PlaysFromMemory_AndTheMemoryGoesWithTheSongAndThePage()
    {
        var ffmpeg = new AudioConverterService(() => string.Empty, new MetadataService()).GetFfmpegPath();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on this machine");
        var a = MakeClip(ffmpeg!, "a.mp4");
        var b = MakeClip(ffmpeg!, "b.mp4");
        var skip = VideoBackdrop.SkipDecoderForTests;
        VideoBackdrop.SkipDecoderForTests = false;
        var live = PreloadedVideoInput.LiveCount;
        try
        {
            // Setting off (the default): the clip plays by path, nothing is held.
            var off = new VideoBackdrop { SyncPosition = TimeSpan.FromSeconds(1) };
            var offWin = new Window { Width = 320, Height = 180, Content = off };
            offWin.Show();
            off.Source = a;
            Assert.True(PumpUntil(() => off.HasFrame, 15000), "no picture with the setting off");
            Assert.Equal(live, PreloadedVideoInput.LiveCount);
            offWin.Close();
            PumpUntil(() => VideoBackdrop.LiveSessionCount == 0, 5000);

            // On: the clip is read into memory and plays from there.
            var video = new VideoBackdrop { SyncPosition = TimeSpan.FromSeconds(1), Preload = true };
            var win = new Window { Width = 320, Height = 180, Content = video };
            win.Show();
            video.Source = a;
            Assert.True(PumpUntil(() => video.HasFrame, 15000), "no picture from memory");
            Assert.Equal(live + 1, PreloadedVideoInput.LiveCount);
            // The song plays on (its position every 250 ms, like the player's): once the clip is in
            // step, it is read into memory.
            var song = Stopwatch.StartNew();
            var songFrom = 1000.0;
            var tick = 0L;
            void Song()
            {
                if (song.ElapsedMilliseconds < tick) return;
                tick = song.ElapsedMilliseconds + 250;
                video.SyncPosition = TimeSpan.FromMilliseconds(songFrom + song.ElapsedMilliseconds);
            }
            Assert.False(video.PlaysFromMemoryForTests); // it opened by path
            Assert.True(PumpUntil(() => PreloadedVideoInput.LiveBytes >= new FileInfo(a).Length, 8000, Song),
                $"held {PreloadedVideoInput.LiveBytes} of {new FileInfo(a).Length}");
            // Then a player reading it from memory takes over (one input, not a second copy).
            Assert.True(PumpUntil(() => video.PlaysFromMemoryForTests, 5000, Song), "no crossover to memory");
            Assert.True(PumpUntil(() => VideoBackdrop.LiveSessionCount == 1, 5000, Song));
            Assert.Equal(live + 1, PreloadedVideoInput.LiveCount);
            // It follows the song from memory too: a seek lands.
            songFrom = 6000 - song.ElapsedMilliseconds;
            tick = 0;
            Assert.True(PumpUntil(() => video.DecoderTimeForTests is > 5500 and < 9000, 5000, Song), $"decoder at {video.DecoderTimeForTests}");

            // The next song's clip: the first one's memory goes with its player.
            video.Source = b;
            songFrom = -song.ElapsedMilliseconds;
            tick = 0;
            Assert.True(PumpUntil(() => video.HasFrame && PreloadedVideoInput.LiveCount == live + 1
                                        && PreloadedVideoInput.LiveBytes == new FileInfo(b).Length, 15000, Song),
                $"live {PreloadedVideoInput.LiveCount}, bytes {PreloadedVideoInput.LiveBytes}");

            // The page closes: nothing is held any more.
            win.Close();
            Assert.True(PumpUntil(() => PreloadedVideoInput.LiveCount == live, 5000), $"live {PreloadedVideoInput.LiveCount}");
        }
        finally
        {
            VideoBackdrop.SkipDecoderForTests = skip;
        }
    }

    private string MakeClip(string ffmpeg, string name)
    {
        var path = Path.Combine(_dir, name);
        var psi = new ProcessStartInfo(ffmpeg, $"-v error -y -f lavfi -i testsrc2=size=320x180:rate=25 -t 12 -an -c:v libx264 -g 50 -pix_fmt yuv420p \"{path}\"")
        { UseShellExecute = false, CreateNoWindow = true };
        using (var p = Process.Start(psi)!) p.WaitForExit(60_000);
        Assert.True(File.Exists(path), name);
        return path;
    }

    private static bool PumpUntil(Func<bool> done, int ms, Action? each = null)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            each?.Invoke();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (done()) return true;
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        return done();
    }
}
