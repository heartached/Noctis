using System.Diagnostics;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// "Skipping track bug" (Discord, 12-05): MP3s the player refused and skipped. The file shapes
/// were measured on LibVLC 3.0.24 (Mp3ParseShapesHarnessTests): a LAME-tagged MP3 with more
/// than ~8 KB of padding after its ID3 tag was forced onto VLC's own MP3 demuxer, which gives
/// up looking for the first frame after 8096 bytes ("VLC encountered a playback error"),
/// although avformat plays it; and an ID3 tag that claims more bytes than the file has fails
/// the pre-parse ("Could not parse") and plays on no demuxer. The real-player tests run with
/// no device behind them (NOCTIS_AOUT=dummy) and make their files with ffmpeg.
/// </summary>
public class Mp3OpenShapesTests
{
    private readonly ITestOutputHelper _o;
    public Mp3OpenShapesTests(ITestOutputHelper o) => _o = o;

    [Fact]
    public void FileHead_TagPastTheEnd_IsSaidPlainly()
    {
        var line = VlcAudioPlayer.DescribeFileHead(ReadOnlySpan<byte>.Empty, 11_000_000, 268_435_455, ".MP3");
        Assert.Equal("size=11000000 B, ext=.mp3, id3v2=268435455 B (past the end of the file)", line);
    }

    [Fact]
    public void FileHead_FindsTheFirstFrameAfterPadding()
    {
        var after = new byte[20000];
        new byte[] { 0xFF, 0xFB, 0x90, 0x64 }.CopyTo(after, 16384);
        var line = VlcAudioPlayer.DescribeFileHead(after, 120_000, 1024, ".mp3");
        Assert.Equal("size=120000 B, ext=.mp3, id3v2=1024 B, head=00000000, mpegSync=+16384", line);
    }

    [Fact]
    public void FileHead_NoFrameAndNoTag()
    {
        var after = "fLaC\0\0\0\0"u8.ToArray();
        var line = VlcAudioPlayer.DescribeFileHead(after, 8, 0, ".mp3");
        Assert.Equal("size=8 B, ext=.mp3, id3v2=none, head=664C6143, mpegSync=none in 8 B", line);
    }

    /// <summary>
    /// A LAME-tagged MP3 with 16 KB of zeros after its ID3 tag plays from the start: no error,
    /// its length is the tone's, a seek to the middle lands there, and its natural end ends it.
    /// </summary>
    [Fact]
    public void ZeroPaddingAfterTheTag_Plays_Seeks_AndEnds()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var plain = MakeTone(ffmpeg!, dir, "plain.mp3", seconds: 6);
            var bytes = File.ReadAllBytes(plain);
            var tag = (int)Mp3GaplessInfo.Id3v2TotalSize(bytes);
            var path = Path.Combine(dir, "padded.mp3");
            File.WriteAllBytes(path, [.. bytes.AsSpan(0, tag), .. new byte[16384], .. bytes.AsSpan(tag)]);
            Assert.True(Mp3GaplessInfo.TryRead(path, out var info));
            Assert.Equal(16384, info.FrameOffset);

            using var player = new VlcAudioPlayer();
            long heard = 0;
            string? error = null;
            var ended = 0;
            player.PositionChanged += (_, p) => Interlocked.Exchange(ref heard, (long)p.TotalMilliseconds);
            player.PlaybackError += (_, e) => error = e;
            player.TrackEnded += (_, _) => Interlocked.Increment(ref ended);
            player.Play(path);
            var sw = Stopwatch.StartNew();
            while (Interlocked.Read(ref heard) < 1000 && error == null && sw.ElapsedMilliseconds < 10000) Thread.Sleep(20);
            Assert.Null(error);
            Assert.True(Interlocked.Read(ref heard) >= 1000, $"never played ({heard} ms)");
            _o.WriteLine($"first second after {sw.ElapsedMilliseconds} ms, length {player.Duration}");
            Assert.InRange(player.Duration.TotalMilliseconds, 5800, 6300);

            player.Seek(TimeSpan.FromMilliseconds(3000));
            sw.Restart();
            while (Interlocked.Read(ref heard) < 3200 && sw.ElapsedMilliseconds < 5000) Thread.Sleep(20);
            Assert.InRange(Interlocked.Read(ref heard), 3000, 4500);

            sw.Restart();
            while (Volatile.Read(ref ended) == 0 && sw.ElapsedMilliseconds < 10000) Thread.Sleep(20);
            Assert.Equal(1, Volatile.Read(ref ended));
            Assert.Null(error);
            player.Stop();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// An ID3 tag that claims more bytes than the file has: refused at once (no hang, one
    /// error), with one session-log line that says why.
    /// </summary>
    [Fact]
    public void TagPastTheEnd_IsRefusedAtOnce_AndTheLogSaysWhy()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var bytes = File.ReadAllBytes(MakeTone(ffmpeg!, dir, "plain.mp3", seconds: 6));
            var size = bytes.Length + 100 - 10;
            bytes[6] = (byte)((size >> 21) & 0x7F);
            bytes[7] = (byte)((size >> 14) & 0x7F);
            bytes[8] = (byte)((size >> 7) & 0x7F);
            bytes[9] = (byte)(size & 0x7F);
            var path = Path.Combine(dir, "tag past end.mp3");
            File.WriteAllBytes(path, bytes);

            using var player = new VlcAudioPlayer();
            var errors = new List<string>();
            player.PlaybackError += (_, e) => { lock (errors) errors.Add(e); };
            player.Play(path);
            var sw = Stopwatch.StartNew();
            while (errors.Count == 0 && sw.ElapsedMilliseconds < 5000) Thread.Sleep(10);
            Thread.Sleep(300);
            _o.WriteLine($"error after {sw.ElapsedMilliseconds} ms: {string.Join(" / ", errors)}");
            Assert.Single(errors);
            Assert.StartsWith("Could not parse", errors[0]);
            var line = DebugLog.Snapshot().Split('\n').LastOrDefault(l => l.Contains("could not open tag past end.mp3", StringComparison.Ordinal));
            _o.WriteLine(line ?? "(no line)");
            Assert.NotNull(line);
            Assert.Contains("parse=Failed", line);
            Assert.Contains("(past the end of the file)", line);
            Assert.DoesNotContain(dir, line, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static string MakeTone(string ffmpeg, string dir, string name, int seconds)
    {
        var path = Path.Combine(dir, name);
        var psi = new ProcessStartInfo(ffmpeg)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
        };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
                     $"sine=frequency=440:duration={seconds}:sample_rate=44100", "-ac", "2", "-c:a", "libmp3lame",
                     "-b:a", "128k", "-metadata", "title=Tone", path })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0 && File.Exists(path), err);
        return path;
    }
}
