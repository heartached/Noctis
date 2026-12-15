using System.Diagnostics;
using System.Runtime.InteropServices;
using LibVLCSharp.Shared;
using NAudio.Wave;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Exclusive Mode seeks on FLAC and ALAC landed up to a block late (owner's note, 12-13; MP3, AAC
/// and Opus within 20 ms). The lateness is LibVLC's, upstream of the device: Exclusive Mode reads
/// the decoded audio through the same audio callbacks as the engine (amem at the source rate),
/// and after a seek LibVLC dropped the block holding the target as "buffer too late", so the
/// audio resumed at the next one. The engine had the cure since 11-29 (the input's dates
/// delayed, the block kept and cut to the target); Exclusive Mode had neither, and its players
/// kept the instance's speex resampler at the source rate, which shifted the stream 128 frames
/// off the codec's blocks. No device is opened here: a player is set up the way Exclusive Mode
/// sets up its own (the app's LibVLC options, amem at the source rate, the resampler, the delay
/// option and the cut it uses), and the first frame after each seek must be the target's.
/// Every frame of the test file names its own index (L = n mod 30000, R = n / 30000).
/// </summary>
public class ExclusiveSeekLandingTests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-exclseek-" + Guid.NewGuid().ToString("N"));

    public ExclusiveSeekLandingTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp folder */ }
    }

    [Theory]
    [InlineData("flac", 44100)]
    [InlineData("flac", 96000)]
    [InlineData("alac", 44100)]
    public void FixedBlockSeeks_LandOnTheTarget(string codec, int rate)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        const int Seconds = 40;
        var wav = Path.Combine(_dir, "counter.wav");
        using (var w = new WaveFileWriter(wav, new WaveFormat(rate, 16, 2)))
        {
            var frames = Seconds * rate;
            var buf = new byte[frames * 4];
            for (var i = 0; i < frames; i++)
            {
                BitConverter.TryWriteBytes(buf.AsSpan(i * 4), (short)(i % 30000 - 15000));
                BitConverter.TryWriteBytes(buf.AsSpan(i * 4 + 2), (short)(i / 30000 % 30000 - 15000));
            }
            w.Write(buf, 0, buf.Length);
        }
        var file = Path.Combine(_dir, codec == "alac" ? "counter.m4a" : "counter.flac");
        var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-i", wav }
                     .Concat(codec == "alac" ? new[] { "-c:a", "alac" } : new[] { "-c:a", "flac", "-frame_size", "4608" }).Append(file))
            psi.ArgumentList.Add(a);
        using (var p = Process.Start(psi)!) { var err = p.StandardError.ReadToEnd(); p.WaitForExit(); Assert.True(File.Exists(file), err); }
        int block;
        using (var fs = File.OpenRead(file))
            block = codec == "alac" ? VlcAudioPlayer.Mp4AlacFrameLength(fs) : VlcAudioPlayer.FlacFixedBlockFrames(fs);
        Assert.True(block > 0, "no fixed block size");

        // The app's LibVLC options (VlcAudioPlayer's constructor in silent mode).
        using var lib = new LibVLC("--no-video", "--no-osd", "--no-spu", "--input-repeat=0", "--no-audio-time-stretch",
            "--file-caching=1000", "--disc-caching=1000", "--live-caching=1000", "--network-caching=1000",
            "--demux=avformat", "--audio-resampler=speex", "--speex-resampler-quality=10", "--aout=dummy");
        using var media = new Media(lib, file, FromType.FromPath);
        if (VlcAudioPlayer.FlacSeekDesyncOption(block) is { } desync) media.AddOption(desync);
        Assert.Equal(MediaParsedStatus.Done, media.Parse(MediaParseOptions.ParseLocal).Result);
        using var player = new MediaPlayer(lib);
        Assert.True(VlcObjectVars.TrySetString(player.NativeReference, "audio-resampler", VlcAudioPlayer.ExclusiveResampler(rate, rate)));
        var trim = new ExclusiveSeekTrim();
        trim.Open(block, rateConverted: false, startMs: 0);

        var gate = new object();
        var delivered = new List<(long Tick, long FirstIndex)>();
        var clock = Stopwatch.StartNew();
        MediaPlayer.LibVLCAudioPlayCb play = (_, samples, count, _) =>
        {
            var cut = trim.CutFrames(rate, count);
            var first = new short[2];
            Marshal.Copy(samples + cut * 4, first, 0, 2);
            lock (gate) delivered.Add((clock.ElapsedTicks, (long)(first[1] + 15000) * 30000 + (first[0] + 15000)));
            Thread.Sleep((int)(count * 1000L / rate)); // drained in real time, as a device would
        };
        MediaPlayer.LibVLCAudioPauseCb pause = (_, _) => { };
        MediaPlayer.LibVLCAudioResumeCb resume = (_, _) => { };
        MediaPlayer.LibVLCAudioFlushCb flush = (_, _) => trim.Flushed();
        MediaPlayer.LibVLCAudioDrainCb drain = _ => { };
        player.SetAudioCallbacks(play, pause, resume, flush, drain);
        player.SetAudioFormat("S16N", (uint)rate, 2);
        player.Play(media);
        Thread.Sleep(1500);

        var offs = new List<double>();
        foreach (var target in new long[] { 10000, 20000, 15000, 30000, 25000, 33371, 12345 })
        {
            var at = clock.ElapsedTicks;
            trim.Seeking(target);
            player.Time = target;
            Thread.Sleep(1200);
            (long Tick, long FirstIndex) landed;
            lock (gate) landed = delivered.FirstOrDefault(d => d.Tick > at && Math.Abs(d.FirstIndex - target * rate / 1000) < rate);
            Assert.True(landed.Tick > 0, $"no audio near {target} ms after the seek");
            var off = (landed.FirstIndex - target * rate / 1000.0) * 1000.0 / rate;
            offs.Add(off);
            _o.WriteLine($"{codec} {rate} Hz, block {block}: seek to {target} ms, audio resumed at {landed.FirstIndex * 1000.0 / rate:F1} ms ({off:+0.0;-0.0} ms)");
        }
        player.Stop();
        GC.KeepAlive(play); GC.KeepAlive(pause); GC.KeepAlive(resume); GC.KeepAlive(flush); GC.KeepAlive(drain);
        // Within a frame of the target.
        Assert.All(offs, off => Assert.InRange(off, -1000.0 / rate, 1000.0 / rate));
    }

    [Fact]
    public void Resampler_PassesThroughAtTheSourceRate_ConvertsOtherwise()
    {
        Assert.Equal("ugly_resampler", VlcAudioPlayer.ExclusiveResampler(44100, 44100));
        Assert.Equal("speex_resampler", VlcAudioPlayer.ExclusiveResampler(352800, 176400));
        Assert.Equal("speex_resampler", VlcAudioPlayer.ExclusiveResampler(44100, 48000));
    }

    [Fact]
    public void Trim_OnlyTheFirstBlockAfterTheSeeksFlush()
    {
        var trim = new ExclusiveSeekTrim();
        trim.Open(4608, rateConverted: false, startMs: 0);
        Assert.Equal(0, trim.CutFrames(44100, 4608));          // a fresh open from the start
        trim.Seeking(10000);
        Assert.Equal(0, trim.CutFrames(44100, 4608));          // a block before the seek's flush
        trim.Flushed();
        Assert.Equal(3240, trim.CutFrames(44100, 4608));       // 441000 mod 4608
        Assert.Equal(0, trim.CutFrames(44100, 4608));          // the next one plays whole
        trim.Flushed();                                        // a flush no seek asked for
        Assert.Equal(0, trim.CutFrames(44100, 4608));
        trim.Open(4608, rateConverted: false, startMs: 20000); // an open at a position
        Assert.Equal(1536, trim.CutFrames(48000, 4608));
        trim.Open(4608, rateConverted: true, startMs: 20000);  // LibVLC converts: no cut
        Assert.Equal(0, trim.CutFrames(48000, 4608));
    }
}
