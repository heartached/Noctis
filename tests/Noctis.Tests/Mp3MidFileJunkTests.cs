using System.Diagnostics;
using NAudio.Wave;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// A megabyte of junk in the middle of a song-length MP3 (12-14). The real player runs with no
/// device behind it (NOCTIS_AOUT=dummy), every sample the engine renders is captured, and the
/// output is checked against the steady tone the file holds: the longest run of silence after
/// the sound began, how much of it is not the tone (silence or decoded junk), the wall time
/// from Play to the end and the position the player reports.
/// </summary>
public class Mp3MidFileJunkTests
{
    private readonly ITestOutputHelper _o;
    public Mp3MidFileJunkTests(ITestOutputHelper o) => _o = o;

    public static TheoryData<string, int> Shapes => new()
    {
        { "cbr", -1 }, { "cbr", 0 }, { "cbr", 1 }, { "cbr", 2 },
        { "noxing", 0 }, { "noxing", 1 }, { "noxing", 2 },
        { "vbr", 0 }, { "vbr", 1 }, { "vbr", 2 },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void JunkInTheMiddle_IsSkippedWithoutSilence(string encode, int headers)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3midjunk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = MakeJunkInTheMiddle(ffmpeg!, dir, encode, seconds: 12, junkAtS: 5, headers);
            var r = PlayToTheEnd(path, _o);
            _o.WriteLine($"{encode}/{headers}: {r}");
            Assert.Null(r.Error);
            Assert.True(r.Ended, "never ended");
            Assert.InRange(r.LongestSilenceMs, 0, 300);
            Assert.InRange(r.NotToneMs, 0, 300);
            Assert.InRange(r.WallMs, 11000, 14000);
            Assert.InRange(r.LastHeardMs, 10000, 13000);
            Assert.InRange(r.DurationMs, 11500, 12500);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// A file larger than the walk at open (<see cref="VlcAudioPlayer.JunkInsideAudioScanMaxBytes"/>)
    /// is walked while it plays. "tag": a 20 s tone (no Xing frame) behind a 25 MB ID3 tag, 1 MB of junk 12 s in
    /// (60 %), played from the start: the input open on the whole file ends just before the junk
    /// and reopens past it without it. "long": a 26-minute tone, 1 MB of junk at 60 % (15:36),
    /// with a Xing frame, seeked to 6 s before it right after Play (the walk may or may not be done by then).
    /// Measured from the start (tag) or from where the seek lands (long) to 6 s past the junk.
    /// </summary>
    [Theory]
    [InlineData("tag")]
    [InlineData("long")]
    public void LargeFile_JunkInTheMiddle_IsSkippedWithoutSilence(string shape)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3midjunk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var seconds = shape == "tag" ? 20 : 26 * 60;
            var junkAtS = seconds * 0.6;
            var path = MakeJunkInTheMiddle(ffmpeg!, dir, shape == "tag" ? "noxing" : "cbr", seconds, junkAtS, headers: 0);
            if (shape == "tag")
            {
                // The same song behind an ID3v2.4 tag of 25 MB (padding).
                var song = File.ReadAllBytes(path);
                var oldTag = (int)Mp3GaplessInfo.Id3v2TotalSize(song);
                const int Body = 25 << 20;
                byte[] header = [(byte)'I', (byte)'D', (byte)'3', 4, 0, 0,
                    (byte)((Body >> 21) & 0x7F), (byte)((Body >> 14) & 0x7F), (byte)((Body >> 7) & 0x7F), (byte)(Body & 0x7F)];
                using var f = File.Create(path);
                f.Write(header);
                f.Write(new byte[Body]);
                f.Write(song, oldTag, song.Length - oldTag);
            }
            Assert.True(new FileInfo(path).Length > VlcAudioPlayer.JunkInsideAudioScanMaxBytes);
            var junkMs = (long)(junkAtS * 1000);
            var r = shape == "tag"
                ? PlayToTheEnd(path, _o, untilMs: junkMs + 6000)
                : PlayToTheEnd(path, _o, seekToMs: junkMs - 6000, untilMs: junkMs + 6000);
            _o.WriteLine($"{shape}: {r}");
            Assert.Null(r.Error);
            Assert.InRange(r.LongestSilenceMs, 0, 300);
            Assert.InRange(r.NotToneMs, 0, 300);
            Assert.InRange(r.MaxBackStepMs, 0, 0);
            Assert.InRange(r.MaxJumpMs, 0, 600);
            Assert.InRange(r.LastHeardMs, junkMs + 5900, junkMs + 7000);
            // The wall time it took matches the audio it played (no stall).
            Assert.InRange(r.WallMs, shape == "tag" ? 17000 : 12000, shape == "tag" ? 19500 : 16500);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// The known bug left by the walk while it plays (12-21 list): a file larger than the walk at
    /// open whose junk the decoder reaches before the walk has found it (the walk held back 2 s,
    /// as on a cold hard disk). "start": 1 MB of junk
    /// 0.3 s into a 26-minute tone, played from the start. "seek": the junk at 60 %, seeked to
    /// 0.3 s before it as soon as the song sounds. Measured to 6 s past the junk.
    /// </summary>
    [Theory]
    [InlineData("start", "cbr")]
    [InlineData("start", "noxing")]
    [InlineData("seek", "cbr")]
    [InlineData("seek", "noxing")]
    public void LargeFile_JunkReachedBeforeTheWalkEnds_IsSkippedWithoutSilence(string shape, string encode)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3midjunk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            const int Seconds = 26 * 60;
            var junkAtS = shape == "start" ? 0.3 : Seconds * 0.6;
            var path = MakeJunkInTheMiddle(ffmpeg!, dir, encode, Seconds, junkAtS, headers: 0);
            Assert.True(new FileInfo(path).Length > VlcAudioPlayer.JunkInsideAudioScanMaxBytes);
            var junkMs = (long)(junkAtS * 1000);
            // A cold file on a hard disk: the walk is still reading when the decoder gets there.
            VlcAudioPlayer.ScanMp3DamageDelayMsForTests = 2000;
            var r = shape != "seek"
                ? PlayToTheEnd(path, _o, untilMs: junkMs + 6000)
                : PlayToTheEnd(path, _o, seekToMs: junkMs - 300, untilMs: junkMs + 6000);
            _o.WriteLine($"{shape}/{encode}: {r}");
            Assert.Null(r.Error);
            // Silent at most until the walk finds the junk (held back 2 s from Play; the decoder
            // gets there 0.3-0.7 s in). Before: FFmpeg's decoder chewed the whole megabyte, 3.9 s.
            Assert.InRange(r.LongestSilenceMs, 0, 1900);
            Assert.InRange(r.NotToneMs, 0, 1950);
            Assert.InRange(r.LastHeardMs, junkMs + 5900, junkMs + 7000);
        }
        finally
        {
            VlcAudioPlayer.ScanMp3DamageDelayMsForTests = 0;
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void JunkRunAtWriteEnd_OnlyForAnInputStalledAtTheRun()
    {
        Mp3FrameScan.Damage[] runs = [new(287, 314), new(935_993, 936_020)];
        // The harness timelines: mpg123 stopped at 313, the FFmpeg reopen chewing (idle 1.7 s);
        // the seek's reopen at 935 987 that never wrote a block.
        Assert.Equal(runs[0], VlcAudioPlayer.JunkRunAtWriteEnd(313, 1700, runs));
        Assert.Equal(runs[1], VlcAudioPlayer.JunkRunAtWriteEnd(935_987, -1, runs));
        // FFmpeg's priming block written past the run (339), an in-place seek's wedge just past it.
        Assert.Equal(runs[0], VlcAudioPlayer.JunkRunAtWriteEnd(339, 1750, runs));
        Assert.Equal(runs[1], VlcAudioPlayer.JunkRunAtWriteEnd(936_039, -1, runs));
        // Still writing near it: the block check cuts it there.
        Assert.Null(VlcAudioPlayer.JunkRunAtWriteEnd(935_987, 30, runs));
        // Before the lead, or past the run.
        Assert.Null(VlcAudioPlayer.JunkRunAtWriteEnd(935_800, -1, runs));
        Assert.Null(VlcAudioPlayer.JunkRunAtWriteEnd(936_200, -1, runs));
    }

    /// <summary>
    /// The position at the end of a clean song (12-14): it stepped back about 1.2 s for one tick
    /// and then jumped to the length, on every song played on the engine (MP3 and FLAC alike):
    /// the tick that armed the end read LibVLC's time once the played-out segment had left
    /// the sink. It now only goes forward, in steps no longer than a tick and the last frame.
    /// </summary>
    [Theory]
    [InlineData("mp3")]
    [InlineData("flac")]
    public void CleanSong_PositionOnlyMovesForward_ToTheEnd(string format)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3midjunk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "clean." + format);
            var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
                         "sine=frequency=440:duration=8:sample_rate=44100", "-ac", "2", path })
                psi.ArgumentList.Add(a);
            using (var p = Process.Start(psi)!)
            {
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                Assert.True(p.ExitCode == 0 && File.Exists(path), err);
            }
            var r = PlayToTheEnd(path, _o);
            _o.WriteLine($"{format}: {r}");
            Assert.Null(r.Error);
            Assert.True(r.Ended, "never ended");
            Assert.Equal(0, r.MaxBackStepMs);
            Assert.InRange(r.MaxJumpMs, 0, 300);
            Assert.InRange(r.LastHeardMs, 7900, 8200);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>Seeks in a song served without its junk land where the timeline says, past the
    /// junk and before it, and the song still ends.</summary>
    [Theory]
    [InlineData("noxing")]
    [InlineData("vbr")]
    public void JunkInTheMiddle_SeeksLandOnTheTimeline(string encode)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3midjunk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = MakeJunkInTheMiddle(ffmpeg!, dir, encode, seconds: 12, junkAtS: 5, headers: 0);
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
            foreach (var target in new[] { 8000L, 3000L, 6000L })
            {
                player.Seek(TimeSpan.FromMilliseconds(target));
                Thread.Sleep(1000);
                var at = Interlocked.Read(ref heard);
                _o.WriteLine($"{encode}: seek to {target} ms, 1 s later at {at} ms");
                Assert.InRange(at, target + 500, target + 1500);
            }
            sw.Restart();
            while (Volatile.Read(ref ended) == 0 && sw.ElapsedMilliseconds < 15000) Thread.Sleep(20);
            Assert.Equal(1, Volatile.Read(ref ended));
            Assert.Null(error);
            player.Stop();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>What the walk at open costs: a 10 MB song of 320 kbps frames (about 4:20) with
    /// 1 MB of junk, read from the file cache (a cold disk read is not measured here).</summary>
    [Fact]
    public void Mp3Head_OfATenMegabyteSong_IsQuick()
    {
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3midjunk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "long song.mp3");
            using (var f = File.Create(path))
            {
                var frame = new byte[1044]; // MPEG-1 Layer III, 320 kbps, 44.1 kHz
                frame[0] = 0xFF; frame[1] = 0xFB; frame[2] = 0xE0; frame[3] = 0x64;
                for (var i = 0; i < 9000; i++)
                {
                    f.Write(frame);
                    if (i == 4000)
                    {
                        var junk = new byte[1 << 20];
                        new Random(1).NextBytes(junk);
                        f.Write(junk);
                    }
                }
            }
            VlcAudioPlayer.Mp3HeadOf(path); // the file into the cache
            var times = new List<double>();
            for (var i = 0; i < 5; i++)
            {
                var sw = Stopwatch.StartNew();
                var head = VlcAudioPlayer.Mp3HeadOf(path);
                times.Add(sw.Elapsed.TotalMilliseconds);
                Assert.Equal(1 << 20, Assert.Single(head.Cuts!).Length);
            }
            _o.WriteLine($"{new FileInfo(path).Length} bytes: {string.Join(", ", times.Select(t => $"{t:0.0}"))} ms");
            Assert.True(times.Min() < 100, $"{times.Min()} ms");
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ServedParts_LeaveTheCutsOut()
    {
        Assert.Equal([(0L, 0L, 1000L)], LongPathInput.PartsOf(1000, 0, []));
        Assert.Equal([(0L, 100L, 900L)], LongPathInput.PartsOf(1000, 100, []));
        Assert.Equal([(0L, 100L, 200L), (200L, 500L, 300L), (500L, 900L, 100L)],
            LongPathInput.PartsOf(1000, 100, [new(300, 500), new(800, 900)]));
        // A cut that reaches the end of the file, or past the end of a file that shrank.
        Assert.Equal([(0L, 0L, 300L)], LongPathInput.PartsOf(1000, 0, [new(300, 1000)]));
        Assert.Equal([(0L, 0L, 300L)], LongPathInput.PartsOf(400, 0, [new(300, 1000)]));
        Assert.Empty(LongPathInput.PartsOf(0, 0, []));
    }

    /// <summary>The open finds the junk and only it; healthy MP3s (CBR with an Info frame, VBR with a
    /// Xing frame, no Xing frame, a big picture in the tag, MPEG-2 at 22 kHz) are opened as they are.</summary>
    [Fact]
    public void Mp3Head_CutsTheJunkInsideTheAudio_AndLeavesHealthyFilesAlone()
    {
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3midjunk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var encode in new[] { "cbr", "noxing", "vbr" })
            {
                var path = MakeJunkInTheMiddle(ffmpeg!, dir, encode, seconds: 12, junkAtS: 5, headers: 0);
                var plain = File.ReadAllBytes(Path.Combine(dir, "plain.mp3"));
                var head = VlcAudioPlayer.Mp3HeadOf(path);
                var cut = Assert.Single(head.Cuts!);
                Assert.Equal(1 << 20, cut.Length);
                Assert.Equal(0, head.ServeFrom);
                Assert.Equal((44100, 2), (head.Rate, head.Channels));
                // What is left is the healthy file, byte for byte.
                var all = File.ReadAllBytes(path);
                Assert.Equal(plain, (byte[])[.. all.AsSpan(0, (int)cut.Start), .. all.AsSpan((int)cut.End)]);
                Assert.Equal(default, VlcAudioPlayer.Mp3HeadOf(Path.Combine(dir, "plain.mp3")));
            }
            var mpeg2 = Mp3DamageCrunchHarnessTests.MakeDamagedMp3(ffmpeg!, dir, seconds: 30, damageAtS: 15, out _);
            Assert.Equal(default, VlcAudioPlayer.Mp3HeadOf(Path.Combine(dir, "clean.mp3")));
            // Tangent's kind of damage (a few hundred bytes) is left to the decoders.
            Assert.Equal(default, VlcAudioPlayer.Mp3HeadOf(mpeg2));

            // A noise picture of ~480 KB in the ID3 tag.
            var tone = Mp3OpenShapesTests.MakeTone(ffmpeg!, dir, "tone.mp3", seconds: 5);
            var withPicture = Path.Combine(dir, "with picture.mp3");
            var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-i", tone, "-f", "lavfi", "-i",
                         "nullsrc=s=400x400,geq=random(1)*255:random(2)*255:random(3)*255", "-frames:v", "1", "-map", "0:a", "-map", "1",
                         "-c:a", "copy", "-c:v", "png", "-id3v2_version", "3", "-disposition:v", "attached_pic", withPicture })
                psi.ArgumentList.Add(a);
            using (var p = Process.Start(psi)!)
            {
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                Assert.True(p.ExitCode == 0 && File.Exists(withPicture), err);
            }
            Assert.True(new FileInfo(withPicture).Length > 300_000);
            Assert.Equal(default, VlcAudioPlayer.Mp3HeadOf(withPicture));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>A 44.1 kHz stereo tone (<paramref name="encode"/>: "cbr" 128 kbps with a Xing
    /// frame, "noxing" the same without, "vbr" LAME V4 with a Xing frame) with 1 MB of random
    /// bytes put between two of its frames <paramref name="junkAtS"/> seconds in.
    /// <paramref name="headers"/> 1: the junk also holds an MPEG-1 Layer III 128 kbps header
    /// every 4 KB, 2: it opens with a 320 kbps one; -1: no junk at all (the control).</summary>
    internal static string MakeJunkInTheMiddle(string ffmpeg, string dir, string encode, int seconds, double junkAtS, int headers)
    {
        var plain = Path.Combine(dir, "plain.mp3");
        var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
                     $"sine=frequency=440:duration={seconds}:sample_rate=44100", "-ac", "2", "-c:a", "libmp3lame" })
            psi.ArgumentList.Add(a);
        foreach (var a in encode == "vbr" ? new[] { "-q:a", "4" } : ["-b:a", "128k"])
            psi.ArgumentList.Add(a);
        foreach (var a in new[] { "-write_xing", encode == "noxing" ? "0" : "1", "-metadata", "title=Tone", plain })
            psi.ArgumentList.Add(a);
        using (var p = Process.Start(psi)!)
        {
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            Assert.True(p.ExitCode == 0 && File.Exists(plain), err);
        }
        var tone = File.ReadAllBytes(plain);
        var at = (int)Mp3GaplessInfo.Id3v2TotalSize(tone);
        static int FrameLength(byte[] b, int i)
        {
            if (i + 4 > b.Length || b[i] != 0xFF || (b[i + 1] & 0xE0) != 0xE0) return 0;
            int[] kbps = [0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320];
            return 144000 * kbps[(b[i + 2] >> 4) & 0xF] / 44100 + ((b[i + 2] >> 1) & 1);
        }
        while (FrameLength(tone, at) == 0) at++;
        // The Xing frame (if any), then the audio frames up to the splice.
        for (var n = 0; n <= (int)(junkAtS * 44100 / 1152); n++) at += FrameLength(tone, at);
        var junk = new byte[1 << 20];
        new Random(42).NextBytes(junk);
        if (headers == 1)
            for (var j = 0; j + 4 <= junk.Length; j += 4096)
                new byte[] { 0xFF, 0xFB, 0x90, 0x64 }.CopyTo(junk, j);
        if (headers == 2)
            new byte[] { 0xFF, 0xFB, 0xE0, 0x64 }.CopyTo(junk, 0);
        var path = Path.Combine(dir, "junk in the middle.mp3");
        File.WriteAllBytes(path, headers < 0 ? tone : [.. tone.AsSpan(0, at), .. junk, .. tone.AsSpan(at)]);
        return path;
    }

    internal readonly record struct PlayResult(double LongestSilenceMs, double SilenceAtMs, double NotToneMs, long LastHeardMs,
        long MaxJumpMs, long JumpFromMs, long WallMs, bool Ended, string? Error, double DurationMs, long MaxBackStepMs = 0);

    /// <summary>Plays the file from the start to its end, capturing the engine's output.</summary>
    /// <remarks>With <paramref name="seekToMs"/>: seeks there once the song sounds (after the
    /// log shows <paramref name="seekAfterLine"/>, when given) and measures from where it lands;
    /// with <paramref name="untilMs"/>: stops when the position gets there.</remarks>
    internal static PlayResult PlayToTheEnd(string path, ITestOutputHelper? o = null, long seekToMs = -1, long untilMs = -1,
        string? seekAfterLine = null)
    {
        var capture = new List<float>(48000 * 2 * 30);
        var channels = 2;
        var rate = 48000;
        var capturing = seekToMs < 0;
        NullWavePlayer.Tap = (buf, n, fmt) =>
        {
            if (fmt.Encoding != WaveFormatEncoding.IeeeFloat || !Volatile.Read(ref capturing)) return;
            channels = fmt.Channels;
            rate = fmt.SampleRate;
            lock (capture)
                for (var i = 0; i + 3 < n; i += 4)
                    capture.Add(BitConverter.ToSingle(buf, i));
        };
        var lines = new List<string>();
        var sw = Stopwatch.StartNew();
        void OnEntry(DebugLogger.LogEntry en)
        {
            if (en.Category != DebugLogger.Category.Playback) return;
            lock (lines) lines.Add($"{sw.ElapsedMilliseconds,6} {en.Action} | {en.Metadata}");
        }
        DebugLogger.IsEnabled = true;
        DebugLogger.EntryAdded += OnEntry;
        try
        {
            using var player = new VlcAudioPlayer();
            long heard = 0, maxJump = 0, jumpFrom = 0, maxBack = 0;
            string? error = null;
            var ended = 0;
            player.PositionChanged += (_, p) =>
            {
                var ms = (long)p.TotalMilliseconds;
                var prev = Interlocked.Exchange(ref heard, ms);
                if (!Volatile.Read(ref capturing)) return;
                if (Math.Abs(ms - prev) > 400)
                    lock (lines) lines.Add($"{sw.ElapsedMilliseconds,6} (test) position {prev} -> {ms}");
                if (prev - ms > Interlocked.Read(ref maxBack)) Interlocked.Exchange(ref maxBack, prev - ms);
                if (ms - prev > Interlocked.Read(ref maxJump))
                {
                    Interlocked.Exchange(ref maxJump, ms - prev);
                    Interlocked.Exchange(ref jumpFrom, prev);
                }
            };
            player.PlaybackError += (_, e) => error = e;
            player.TrackEnded += (_, _) => Interlocked.Increment(ref ended);
            sw.Restart();
            player.Play(path);
            if (seekToMs >= 0)
            {
                bool Logged() { lock (lines) return seekAfterLine == null || lines.Any(l => l.Contains(seekAfterLine, StringComparison.Ordinal)); }
                while ((Interlocked.Read(ref heard) < 300 || !Logged()) && error == null && sw.ElapsedMilliseconds < 20000) Thread.Sleep(10);
                lock (lines) lines.Add($"{sw.ElapsedMilliseconds,6} (test) seek to {seekToMs}");
                player.Seek(TimeSpan.FromMilliseconds(seekToMs));
                var landed = Stopwatch.StartNew();
                while ((Interlocked.Read(ref heard) < seekToMs || Interlocked.Read(ref heard) > seekToMs + 2000) &&
                       error == null && landed.ElapsedMilliseconds < 10000) Thread.Sleep(5);
                Volatile.Write(ref capturing, true);
            }
            while (Volatile.Read(ref ended) == 0 && error == null && sw.ElapsedMilliseconds < 45000 &&
                   (untilMs < 0 || Interlocked.Read(ref heard) < untilMs)) Thread.Sleep(20);
            var wall = sw.ElapsedMilliseconds;
            var duration = player.Duration.TotalMilliseconds;
            player.Stop();

            float[] s;
            lock (capture) s = capture.ToArray();
            var frames = s.Length / channels;
            int silentRun = 0, longest = 0, longestEnd = 0, firstSound = -1, lastSound = 0;
            // Only runs the sound came back after count: the one at the end is the tail after the song.
            for (var f = 0; f < frames; f++)
            {
                if (Math.Abs(s[f * channels]) < 1e-5f) { if (firstSound >= 0) silentRun++; continue; }
                if (silentRun > longest) { longest = silentRun; longestEnd = f; }
                if (firstSound < 0) firstSound = f;
                lastSound = f;
                silentRun = 0;
            }
            // 10 ms windows between the first and last sound whose level is not the tone's
            // (the median window's): silence, a dip or decoded junk.
            var win = rate / 100;
            var levels = new List<double>();
            for (var w = Math.Max(0, firstSound); w + win <= lastSound; w += win)
            {
                double sum = 0;
                for (var f = w; f < w + win; f++) sum += s[f * channels] * (double)s[f * channels];
                levels.Add(Math.Sqrt(sum / win));
            }
            var median = levels.Count > 0 ? levels.Order().ElementAt(levels.Count / 2) : 0;
            // The first and last windows are the fades in and out.
            var notTone = levels.Skip(5).SkipLast(5).Count(l => l < median * 0.5 || l > median * 1.5) * 10.0;
            lock (lines)
                foreach (var l in lines.Where(l => !l.Contains("PositionTimer", StringComparison.Ordinal) &&
                                                   !l.Contains("SessionVolume", StringComparison.Ordinal) &&
                                                   !l.Contains("LibVlc.", StringComparison.Ordinal)).Take(80))
                    o?.WriteLine("  " + l);
            return new PlayResult(longest * 1000.0 / rate, (longestEnd - longest) * 1000.0 / rate, notTone,
                Interlocked.Read(ref heard), Interlocked.Read(ref maxJump), Interlocked.Read(ref jumpFrom), wall,
                Volatile.Read(ref ended) > 0, error, duration, Interlocked.Read(ref maxBack));
        }
        finally
        {
            NullWavePlayer.Tap = null;
            DebugLogger.EntryAdded -= OnEntry;
        }
    }
}
