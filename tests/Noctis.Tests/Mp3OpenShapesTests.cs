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

    /// <summary>An ID3v2 header whose size claims <paramref name="extra"/> more bytes than the
    /// whole file has (syncsafe), written over the first ten bytes.</summary>
    private static void ClaimPastTheEnd(byte[] bytes, int extra = 100)
    {
        var size = bytes.Length + extra - 10;
        bytes[6] = (byte)((size >> 21) & 0x7F);
        bytes[7] = (byte)((size >> 14) & 0x7F);
        bytes[8] = (byte)((size >> 7) & 0x7F);
        bytes[9] = (byte)(size & 0x7F);
    }

    /// <summary>
    /// An ID3 tag that claims more bytes than the file has, with no audio frames after it at all:
    /// refused at once (no hang, one error), with one session-log line that says why.
    /// </summary>
    [Fact]
    public void TagPastTheEnd_NoFrames_IsRefusedAtOnce_AndTheLogSaysWhy()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var bytes = File.ReadAllBytes(MakeTone(ffmpeg!, dir, "plain.mp3", seconds: 6));
            var tag = (int)Mp3GaplessInfo.Id3v2TotalSize(bytes);
            Array.Clear(bytes, tag, bytes.Length - tag); // no audio left
            ClaimPastTheEnd(bytes);
            var path = Path.Combine(dir, "tag past end.mp3");
            File.WriteAllBytes(path, bytes);

            using var player = new VlcAudioPlayer();
            var errors = new List<string>();
            player.PlaybackError += (_, e) => { lock (errors) errors.Add(e); };
            player.Play(path);
            var sw = Stopwatch.StartNew();
            while (errors.Count == 0 && sw.ElapsedMilliseconds < 5000) Thread.Sleep(10);
            var errorMs = sw.ElapsedMilliseconds;
            Thread.Sleep(300);
            _o.WriteLine($"error after {errorMs} ms: {string.Join(" / ", errors)}");
            Assert.Single(errors);
            Assert.StartsWith("Could not parse", errors[0]);
            Assert.True(errorMs < 2000, $"refused after {errorMs} ms");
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

    /// <summary>
    /// An ID3 tag that claims more bytes than the file has, its audio intact behind it: every
    /// demuxer skipped the whole file as tag and it played on none ("Could not parse", 12-13). It
    /// plays from its first run of audio frames now (a lone pair of frame headers inside the tag,
    /// as a picture can hold, is not taken for it): its length is the tone's, a seek lands, and
    /// its natural end ends it.
    /// </summary>
    [Fact]
    public void TagPastTheEnd_PlaysFromItsFirstFrames_Seeks_AndEnds()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var plain = File.ReadAllBytes(MakeTone(ffmpeg!, dir, "plain.mp3", seconds: 6));
            var tag = (int)Mp3GaplessInfo.Id3v2TotalSize(plain);
            var bytes = (byte[])[.. plain.AsSpan(0, tag), .. TagJunkWithAFramePair(), .. plain.AsSpan(tag)];
            ClaimPastTheEnd(bytes);
            var path = Path.Combine(dir, "tag past end.mp3");
            File.WriteAllBytes(path, bytes);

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
            _o.WriteLine($"heard {heard} ms after {sw.ElapsedMilliseconds} ms, error={error}, length {player.Duration}");
            Assert.Null(error);
            Assert.True(Interlocked.Read(ref heard) >= 1000, $"never played ({heard} ms)");
            Assert.InRange(player.Duration.TotalMilliseconds, 5800, 6400);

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
    /// The fuzz shape that held a song silent (12-13, item "a corrupt MP3 hung playback for 8 s"):
    /// a megabyte of junk between the ID3 tag and the audio, opening with a frame header (MPEG-1
    /// Layer III, 320 kbps). FFmpeg's MP3 demuxer, which the player forces, chews such junk at about
    /// 250 KB a second before the first sound: 4.0 s for this file (1.5 s for 512 KB, 8.6 s for
    /// 2 MB; VLC's own MP3 demuxer takes 43 ms). The song is served from its first run of frames
    /// instead: it sounds within a second, at its own length, and ends.
    /// </summary>
    [Fact]
    public void JunkBetweenTheTagAndTheAudio_DoesNotHoldTheSongSilent()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var tone = File.ReadAllBytes(MakeTone(ffmpeg!, dir, "plain.mp3", seconds: 3));
            var tag = (int)Mp3GaplessInfo.Id3v2TotalSize(tone);
            var junk = new byte[1 << 20];
            new Random(42).NextBytes(junk);
            byte[] header = [0xFF, 0xFB, 0xE0, 0x64];
            header.CopyTo(junk, 0);
            var path = Path.Combine(dir, "junk after tag.mp3");
            File.WriteAllBytes(path, [.. tone.AsSpan(0, tag), .. junk, .. tone.AsSpan(tag)]);

            using var player = new VlcAudioPlayer();
            long heard = 0;
            string? error = null;
            var ended = 0;
            player.PositionChanged += (_, p) => Interlocked.Exchange(ref heard, (long)p.TotalMilliseconds);
            player.PlaybackError += (_, e) => error = e;
            player.TrackEnded += (_, _) => Interlocked.Increment(ref ended);
            var sw = Stopwatch.StartNew();
            player.Play(path);
            while (Interlocked.Read(ref heard) <= 0 && error == null && sw.ElapsedMilliseconds < 10000) Thread.Sleep(5);
            var firstSoundMs = sw.ElapsedMilliseconds;
            _o.WriteLine($"first sound after {firstSoundMs} ms, error={error}, length {player.Duration}");
            Assert.Null(error);
            Assert.True(firstSoundMs < 1000, $"silent for {firstSoundMs} ms");
            Assert.InRange(player.Duration.TotalMilliseconds, 2800, 3400);
            sw.Restart();
            while (Volatile.Read(ref ended) == 0 && sw.ElapsedMilliseconds < 10000) Thread.Sleep(20);
            Assert.Equal(1, Volatile.Read(ref ended));
            Assert.Null(error);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>1000 bytes of tag junk holding one pair of back-to-back MPEG-1 Layer III headers
    /// (128 kbps, 44.1 kHz: 417 bytes each) and nothing after them.</summary>
    private static byte[] TagJunkWithAFramePair()
    {
        var junk = new byte[1000];
        new Random(7).NextBytes(junk);
        for (var i = 0; i < junk.Length; i++) if (junk[i] == 0xFF) junk[i] = 0x7F; // no other sync
        byte[] header = [0xFF, 0xFB, 0x90, 0x64];
        header.CopyTo(junk, 10);
        header.CopyTo(junk, 10 + 417);
        return junk;
    }

    [Fact]
    public void FrameChain_SkipsALonePair_AndFindsTheAudio()
    {
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var plain = File.ReadAllBytes(MakeTone(ffmpeg!, dir, "plain.mp3", seconds: 2, xing: false));
            var tag = (int)Mp3GaplessInfo.Id3v2TotalSize(plain);
            var junk = TagJunkWithAFramePair();
            var bytes = (byte[])[.. plain.AsSpan(0, tag), .. junk, .. plain.AsSpan(tag)];
            var at = Mp3FrameScan.FindFrameChain(new MemoryStream(bytes), 10, 4, out var rate, out var channels);
            Assert.Equal(tag + junk.Length, at);
            Assert.Equal(44100, rate);
            Assert.Equal(2, channels);
            Assert.Equal(-1, Mp3FrameScan.FindFrameChain(new MemoryStream(junk), 0, 4, out _, out _));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// "Skipping track bug" (Discord, 12-05), the class measured on 12-06: under the forced
    /// avformat demuxer FFmpeg guesses the format from the 2261 bytes after the ID3 tag, and a
    /// LAME MP3 whose first frames hold an H.263 picture start code scores 25 for H.263 and 25
    /// for MP3 there: a tie, so no format ("couldn't guess format"), the pre-parse fails in
    /// ~20 ms and the song was skipped with "Could not parse" although TagLib reads its tags
    /// and length (22 of 6720 real-music openings did this). It plays on VLC's own demuxers.
    /// </summary>
    [Fact]
    public void H263LookalikeFirstFrames_PlayOnVlcsOwnDemuxers_AndTheLogSaysSo()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // No Info frame: the play stays on avformat (a LAME-tagged one opens on VLC's own MP3
            // demuxer from the start, see LameTaggedH263Lookalike_FromTheStart_ParsesOnItsOwnDemuxer).
            var path = Path.Combine(dir, "h263 lookalike.mp3");
            File.WriteAllBytes(path, WithH263StartCode(File.ReadAllBytes(MakeTone(ffmpeg!, dir, "plain.mp3", seconds: 6, xing: false))));

            var (error, firstSecondMs, length) = PlayFirstSecond(path, twice: true);
            Assert.Null(error);
            Assert.True(firstSecondMs >= 0, "never played");
            Assert.InRange(length.TotalMilliseconds, 5800, 6400);
            var lines = DebugLog.Snapshot().Split('\n').Where(l => l.Contains("could not open h263 lookalike.mp3", StringComparison.Ordinal)).ToList();
            foreach (var l in lines) _o.WriteLine(l);
            // Once: the second play goes straight to VLC's own demuxers.
            var line = Assert.Single(lines);
            Assert.Contains("parse=Failed", line);
            Assert.Contains("plays on avformat told it is MP3", line);
            Assert.DoesNotContain(dir, line, StringComparison.OrdinalIgnoreCase);
            // VLC's own account follows, from a separate verbose open (a pre-parse logs nothing).
            string? said = null;
            var sw = Stopwatch.StartNew();
            while (said == null && sw.ElapsedMilliseconds < 10000)
            {
                said = DebugLog.Snapshot().Split('\n').FirstOrDefault(l => l.Contains("avformat on h263 lookalike.mp3:", StringComparison.Ordinal));
                if (said == null) Thread.Sleep(50);
            }
            _o.WriteLine(said ?? "(no avformat line)");
            Assert.NotNull(said);
            Assert.Contains("couldn't guess format", said);
            Assert.DoesNotContain("noctis-mp3open-", said, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// The same tie in a LAME-tagged MP3 played from its start: that play opens on VLC's own MP3
    /// demuxer (ApplyMp3Demux), and the pre-parse now checks that demuxer instead of avformat's
    /// guess, so it opens at once, with no second open and no "could not open" line.
    /// </summary>
    [Fact]
    public void LameTaggedH263Lookalike_FromTheStart_ParsesOnItsOwnDemuxer()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "lame lookalike.mp3");
            File.WriteAllBytes(path, WithH263StartCode(File.ReadAllBytes(MakeTone(ffmpeg!, dir, "plain.mp3", seconds: 6))));
            Assert.True(Mp3GaplessInfo.TryRead(path, out _));

            var (error, firstSecondMs, length) = PlayFirstSecond(path, twice: false);
            Assert.Null(error);
            Assert.True(firstSecondMs >= 0, "never played");
            Assert.InRange(length.TotalMilliseconds, 5800, 6400);
            Assert.DoesNotContain(DebugLog.Snapshot().Split('\n'), l => l.Contains("could not open lame lookalike.mp3", StringComparison.Ordinal));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// An ID3 tag whose size a tagger wrote as a plain number instead of the syncsafe form:
    /// TagLib reads the tag and the length; VLC skips too few bytes and lands on the last 256
    /// bytes of the tag's zero padding, which FFmpeg's probe takes for a Tiertex SEQ file
    /// (its only signature is 256 zero bytes) over a short MP3 window, and that open fails:
    /// "Could not parse" in ~20 ms. VLC's own MP3 demuxer finds the first frame after it.
    /// </summary>
    [Fact]
    public void TagSizeNotSyncsafe_Plays()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var bytes = File.ReadAllBytes(MakeTone(ffmpeg!, dir, "plain.mp3", seconds: 6, xing: false));
            var tag = (int)Mp3GaplessInfo.Id3v2TotalSize(bytes);
            // The tag body grown to 573 bytes (0x23D), its size written as 00 00 02 3D: read as
            // syncsafe that is 317, so VLC lands 256 bytes inside the tag.
            var body = bytes.AsSpan(10, tag - 10).ToArray().Concat(new byte[573 - (tag - 10)]).ToArray();
            var path = Path.Combine(dir, "plain size.mp3");
            File.WriteAllBytes(path, [.. "ID3"u8, 3, 0, 0, 0, 0, 0x02, 0x3D, .. body, .. bytes.AsSpan(tag)]);

            var (error, firstSecondMs, length) = PlayFirstSecond(path, twice: false);
            Assert.Null(error);
            Assert.True(firstSecondMs >= 0, "never played");
            Assert.InRange(length.TotalMilliseconds, 5800, 6400);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// A VBR MP3 without a Xing table that needs the second open (here: its ID3 size written as a
    /// plain number, so FFmpeg's guess lands inside the tag). Opened on VLC's own MP3 demuxer, its
    /// seeks landed by an estimate (12-13, measured on a 4-minute file: 142 to 1090 ms off the
    /// target while the timeline showed the target, its length read 1:18). The second open now
    /// tries avformat told it is MP3 first: every seek lands where the timeline says, within 150 ms
    /// (the audio the engine renders, found in a reference decode of the file).
    /// </summary>
    [Fact]
    public void VbrNeedingTheSecondOpen_SeeksLandWhereTheTimelineSays()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        Assert.SkipUnless(VlcAudioPlayer.IsGaplessEnginePlatform(OperatingSystem.IsWindows(), OperatingSystem.IsLinux()), "reads the engine's rendered audio (NullWavePlayer.Tap): macOS has no engine");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            // Quiet low noise (low bitrate) around loud white noise (high bitrate): VBR, no Xing.
            var vbr = Path.Combine(dir, "vbr.mp3");
            Ffmpeg(ffmpeg!, "-f", "lavfi", "-i", "anoisesrc=d=40:c=brown:r=48000:a=0.5:seed=1",
                "-f", "lavfi", "-i", "anoisesrc=d=80:c=white:r=48000:a=0.3:seed=2",
                "-f", "lavfi", "-i", "anoisesrc=d=60:c=brown:r=48000:a=0.5:seed=3",
                "-filter_complex", "[0][1][2]concat=n=3:v=0:a=1,aformat=channel_layouts=stereo",
                "-c:a", "libmp3lame", "-q:a", "4", "-write_xing", "0", "-metadata", "title=Noise", vbr);
            var refRaw = Path.Combine(dir, "ref.raw");
            Ffmpeg(ffmpeg!, "-i", vbr, "-ac", "1", "-ar", "48000", "-f", "s16le", refRaw);
            var rb = File.ReadAllBytes(refRaw);
            var reference = new float[rb.Length / 2];
            for (var i = 0; i < reference.Length; i++) reference[i] = BitConverter.ToInt16(rb, i * 2) / 32768f;
            // The tag size written as a plain number (see TagSizeNotSyncsafe_Plays).
            var bytes = File.ReadAllBytes(vbr);
            var tag = (int)Mp3GaplessInfo.Id3v2TotalSize(bytes);
            var body = bytes.AsSpan(10, tag - 10).ToArray().Concat(new byte[573 - (tag - 10)]).ToArray();
            var path = Path.Combine(dir, "vbr second open.mp3");
            File.WriteAllBytes(path, [.. "ID3"u8, 3, 0, 0, 0, 0, 0x02, 0x3D, .. body, .. bytes.AsSpan(tag)]);

            var clock = Stopwatch.StartNew();
            var render = new List<(long Ms, float[] L)>();
            NullWavePlayer.Tap = (buffer, count, format) =>
            {
                var now = clock.ElapsedMilliseconds;
                var ch = format.Channels;
                var isFloat = format.Encoding == NAudio.Wave.WaveFormatEncoding.IeeeFloat;
                var l = new float[count / (isFloat ? 4 : 2) / ch];
                for (var i = 0; i < l.Length; i++)
                    l[i] = isFloat ? BitConverter.ToSingle(buffer, i * 4 * ch) : BitConverter.ToInt16(buffer, i * 2 * ch) / 32768f;
                lock (render) render.Add((now, l));
            };
            var positions = new List<(long Wall, long Ms)>();
            var targets = new long[] { 150000, 60000, 110000 };
            var seekWalls = new List<long>();
            string? error = null;
            try
            {
                using var player = new VlcAudioPlayer();
                player.Volume = 100;
                player.PositionChanged += (_, p) => { lock (positions) positions.Add((clock.ElapsedMilliseconds, (long)p.TotalMilliseconds)); };
                player.PlaybackError += (_, e) => error = e;
                player.Play(path);
                var sw = Stopwatch.StartNew();
                while (sw.ElapsedMilliseconds < 10000 && error == null) { lock (positions) if (positions.Count > 0 && positions[^1].Ms > 1000) break; Thread.Sleep(10); }
                Assert.Null(error);
                foreach (var t in targets)
                {
                    seekWalls.Add(clock.ElapsedMilliseconds);
                    player.Seek(TimeSpan.FromMilliseconds(t));
                    Thread.Sleep(1500);
                }
                player.Stop();
            }
            finally
            {
                NullWavePlayer.Tap = null;
            }
            Assert.Null(error);
            var line = DebugLog.Snapshot().Split('\n').LastOrDefault(l => l.Contains("could not open vbr second open.mp3", StringComparison.Ordinal));
            _o.WriteLine(line ?? "(no line)");
            Assert.NotNull(line);

            // 800 ms after each seek: where the rendered audio is in the file, against the position shown then.
            var offs = new List<double>();
            for (var s = 0; s < targets.Length; s++)
            {
                (long Ms, float[] L) block;
                var window = new List<float>();
                lock (render)
                {
                    var bi = render.FindIndex(b => b.Ms >= seekWalls[s] + 800);
                    block = render[bi];
                    for (var k = bi; k < render.Count && window.Count < 2048; k++) window.AddRange(render[k].L);
                }
                var w = window.Take(2048).ToArray();
                (long Wall, long Ms) pos;
                lock (positions) pos = positions.Last(p => p.Wall <= block.Ms);
                var shown = pos.Ms + (block.Ms - pos.Wall);
                var center = (int)(shown * 48);
                double best = double.MinValue; var at = -1;
                for (var p = Math.Max(0, center - 48 * 3000); p < Math.Min(reference.Length - w.Length, center + 48 * 3000); p++)
                {
                    double acc = 0, e = 0;
                    for (var i = 0; i < w.Length; i++) { var r = reference[p + i]; acc += w[i] * r; e += r * r; }
                    var score = acc / Math.Sqrt(e + 1e-9);
                    if (score > best) { best = score; at = p; }
                }
                var off = at / 48.0 - shown;
                offs.Add(off);
                _o.WriteLine($"seek {targets[s]} ms: shown {shown} ms, audio from the file at {at / 48.0:F0} ms, off by {off:F0} ms");
            }
            Assert.All(offs, off => Assert.InRange(off, -150, 150));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    private static void Ffmpeg(string ffmpeg, params string[] args)
    {
        var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y" }.Concat(args)) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, err);
    }

    /// <summary>
    /// The gapless prepare takes the same second rung: the next song that ties in avformat's
    /// guess is staged on VLC's own demuxers and the handoff needs no cold open.
    /// </summary>
    [Fact]
    public void H263LookalikeNextSong_PreparesGapless()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var first = MakeTone(ffmpeg!, dir, "first.mp3", seconds: 3);
            var next = Path.Combine(dir, "next lookalike.mp3");
            File.WriteAllBytes(next, WithH263StartCode(File.ReadAllBytes(MakeTone(ffmpeg!, dir, "plain.mp3", seconds: 4, xing: false))));

            var log = new List<string>();
            DebugLogger.IsEnabled = true;
            Action<DebugLogger.LogEntry> onEntry = en =>
            {
                if (en.Action.StartsWith("Gapless.", StringComparison.Ordinal) || en.Action.StartsWith("AutoMix.Dual", StringComparison.Ordinal))
                    lock (log) log.Add($"{en.Action} | {en.Metadata}");
            };
            DebugLogger.EntryAdded += onEntry;
            try
            {
                using var player = new VlcAudioPlayer();
                player.SetGapless(true);
                long heard = 0;
                var ends = 0;
                string? error = null;
                player.PositionChanged += (_, p) => Interlocked.Exchange(ref heard, (long)p.TotalMilliseconds);
                player.PlaybackError += (_, e) => error = e;
                player.TrackEnded += (_, _) =>
                {
                    if (Interlocked.Increment(ref ends) == 1) ThreadPool.QueueUserWorkItem(_ => player.Play(next));
                };
                player.Play(first);
                var sw = Stopwatch.StartNew();
                while (Interlocked.Read(ref heard) < 500 && sw.ElapsedMilliseconds < 10000) Thread.Sleep(20);
                player.PrepareNext(next);
                while (Volatile.Read(ref ends) < 2 && error == null && sw.ElapsedMilliseconds < 20000) Thread.Sleep(50);
                player.Stop();
                lock (log) foreach (var l in log) _o.WriteLine(l);
                _o.WriteLine($"ends={ends} error={error} after {sw.ElapsedMilliseconds} ms");
                Assert.Null(error);
                Assert.Equal(2, Volatile.Read(ref ends));
                lock (log)
                {
                    Assert.Contains(log, l => l.StartsWith("AutoMix.DualPrepareReopened", StringComparison.Ordinal) && l.Contains("secondOpen=Done", StringComparison.Ordinal));
                    Assert.Contains(log, l => l.StartsWith("AutoMix.DualPrepared", StringComparison.Ordinal));
                    Assert.DoesNotContain(log, l => l.StartsWith("Gapless.ColdFallback", StringComparison.Ordinal));
                }
            }
            finally
            {
                DebugLogger.EntryAdded -= onEntry;
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>Writes an H.263 picture start code (bytes seen in a real song that tied) into the
    /// audio frames 1000 bytes after the ID3 tag of a 128 kbps tone, past the zero runs before
    /// its frame headers (which H.263's probe reads as group starts), where it counts as the one
    /// valid picture start in the probe window: H.263 25, MP3 25 (ffprobe -v trace).</summary>
    internal static byte[] WithH263StartCode(byte[] mp3)
    {
        var tag = (int)Mp3GaplessInfo.Id3v2TotalSize(mp3);
        Convert.FromHexString("000081122F02").CopyTo(mp3, tag + 1000);
        return mp3;
    }

    private static (string? Error, long FirstSecondMs, TimeSpan Length) PlayFirstSecond(string path, bool twice)
    {
        using var player = new VlcAudioPlayer();
        long heard = 0;
        string? error = null;
        player.PositionChanged += (_, p) => Interlocked.Exchange(ref heard, (long)p.TotalMilliseconds);
        player.PlaybackError += (_, e) => error = e;
        long firstSecondMs = -1;
        TimeSpan length = default;
        for (var i = 0; i < (twice ? 2 : 1) && error == null; i++)
        {
            Interlocked.Exchange(ref heard, 0);
            player.Play(path);
            var sw = Stopwatch.StartNew();
            while (Interlocked.Read(ref heard) < 1000 && error == null && sw.ElapsedMilliseconds < 10000) Thread.Sleep(20);
            if (Interlocked.Read(ref heard) >= 1000 && i == 0) firstSecondMs = sw.ElapsedMilliseconds;
            length = player.Duration;
            player.Stop();
            Thread.Sleep(200);
        }
        return (error, firstSecondMs, length);
    }

    /// <summary>
    /// A file another program holds open without sharing it fails the same fast way (VLC opens
    /// with read and write sharing only): measured 9 ms. The error names the cause (12-13: it
    /// was "Could not parse", and the notice said only "it can't be played"), and the log line
    /// says so (a sharing violation, 0x80070020) instead of describing the head it could not read.
    /// </summary>
    [Fact]
    public void FileHeldWithoutSharing_IsRefused_AndTheLogSaysSharingViolation()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows share modes");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = MakeTone(ffmpeg!, dir, "held.mp3", seconds: 3);
            string? error;
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
                (error, _, _) = PlayFirstSecond(path, twice: false);
            Assert.StartsWith(VlcAudioPlayer.FileInUseError, error);
            var line = DebugLog.Snapshot().Split('\n').LastOrDefault(l => l.Contains("could not open held.mp3", StringComparison.Ordinal));
            _o.WriteLine(line ?? "(no line)");
            Assert.NotNull(line);
            Assert.Contains("unreadable (IOException 0x80070020)", line);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Theory]
    [InlineData("0B77FE95144043E1", "ac3")]   // bsid 8
    [InlineData("0B77017F3487C000", "eac3")]  // bsid 16
    [InlineData("7FFE8001FC3C75B0", "dts")]   // 16-bit big-endian core
    [InlineData("FE7F01803CFCB075", "dts")]   // 16-bit little-endian core
    [InlineData("1FFFE80007F00000", "dts")]   // 14-bit
    [InlineData("FFFB906400000000", null)]    // an MPEG audio frame
    [InlineData("0000000000000000", null)]
    [InlineData("0B77", null)]                // too short to say
    public void RawSurroundStream_IsToldByItsFirstBytes(string hex, string? format)
    {
        Assert.Equal(format, VlcAudioPlayer.RawSurroundFormat(Convert.FromHexString(hex)));
    }

    /// <summary>
    /// A raw AC-3, E-AC-3 or DTS stream in a file named .mp3 (12-13). Under the forced avformat
    /// demuxer FFmpeg guesses AC-3 and E-AC-3 as nothing and DTS as MP3 (the .mp3 name wins
    /// over the 2261 bytes it looks at), and VLC's own demuxers take the name too: AC-3 went to
    /// the MP3 decoder ("No audio in"), E-AC-3 ended after 32 ms, DTS played as damaged MP3
    /// with a 2:12 length for 6 s. The bundled LibVLC decodes all three when avformat is told
    /// the format: each plays with sound, has its own length, seeks and ends.
    /// </summary>
    [Theory]
    [InlineData("ac3")]
    [InlineData("eac3")]
    [InlineData("dts")]
    public void RawSurroundStreamNamedMp3_Plays_Seeks_AndEnds(string format)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        Assert.SkipUnless(VlcAudioPlayer.IsGaplessEnginePlatform(OperatingSystem.IsWindows(), OperatingSystem.IsLinux()), "reads the engine's rendered audio (NullWavePlayer.Tap): macOS has no engine");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mp3open-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, format + " named.mp3");
            var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
                         "sine=frequency=440:duration=6:sample_rate=48000", "-ac", "2",
                         "-c:a", format == "dts" ? "dca" : format, "-strict", "-2", "-f", format, path })
                psi.ArgumentList.Add(a);
            using (var p = Process.Start(psi)!)
            {
                var err = p.StandardError.ReadToEnd();
                p.WaitForExit();
                Assert.True(p.ExitCode == 0 && File.Exists(path), err);
            }

            // The loudest sample the engine rendered: sound, not silence.
            float loudest = 0;
            NullWavePlayer.Tap = (buffer, count, format) =>
            {
                var peak = 0f;
                if (format.Encoding == NAudio.Wave.WaveFormatEncoding.IeeeFloat)
                    for (var i = 0; i + 4 <= count; i += 4) peak = Math.Max(peak, Math.Abs(BitConverter.ToSingle(buffer, i)));
                else
                    for (var i = 0; i + 2 <= count; i += 2) peak = Math.Max(peak, Math.Abs(BitConverter.ToInt16(buffer, i) / 32768f));
                lock (dir) loudest = Math.Max(loudest, peak);
            };
            try
            {
                using var player = new VlcAudioPlayer();
                long heard = 0;
                string? error = null;
                var ended = 0;
                player.PositionChanged += (_, p) => Interlocked.Exchange(ref heard, (long)p.TotalMilliseconds);
                player.PlaybackError += (_, e) => error = e;
                player.TrackEnded += (_, _) => Interlocked.Increment(ref ended);
                player.Play(path);
                var sw = Stopwatch.StartNew();
                while (Interlocked.Read(ref heard) < 1000 && error == null && Volatile.Read(ref ended) == 0 && sw.ElapsedMilliseconds < 10000) Thread.Sleep(20);
                _o.WriteLine($"{format}: heard {heard} ms after {sw.ElapsedMilliseconds} ms, error={error}, ended={ended}, length {player.Duration}");
                Assert.Null(error);
                Assert.Equal(0, Volatile.Read(ref ended));
                Assert.True(Interlocked.Read(ref heard) >= 1000, $"never played ({heard} ms)");
                Assert.InRange(player.Duration.TotalMilliseconds, 5800, 6300);
                lock (dir) Assert.True(loudest > 0.05f, $"silent (peak {loudest})");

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
                NullWavePlayer.Tap = null;
            }
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    internal static string MakeTone(string ffmpeg, string dir, string name, int seconds, bool xing = true)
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
                     "-b:a", "128k", "-write_xing", xing ? "1" : "0", "-metadata", "title=Tone", path })
            psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0 && File.Exists(path), err);
        return path;
    }
}
