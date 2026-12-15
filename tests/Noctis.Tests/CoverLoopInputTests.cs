using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LibVLCSharp.Shared;
using Noctis.Controls;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-14: a heavy animated cover stood still ~0.17 s at every loop. LibVLC's input-repeat waits
/// for the last picture, seeks back, flushes the decoder and decodes the first pictures again
/// (a 2160 px Apple cover: ~150 ms to its first picture, and 2-3 pictures of each pass lost).
/// The feed now serves LibVLC the cover as one endless fragmented MP4 (CoverLoopInput): each
/// pass's fragments again with later decode times, so one pass runs into the next in one
/// stream (CoverLoopGapProbe: 75 ms largest step at 24 fps against 163-209 ms, every picture).
/// It reads the file through .NET wherever it is (beside the music, any name or script), writes
/// nothing, and leaves the file free to be deleted, replaced or moved while it plays.
/// </summary>
public class CoverLoopInputTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "noctis-loopinput-" + Guid.NewGuid().ToString("N"));

    public CoverLoopInputTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    internal const int ClipFrames = 36; // 1.5 s at 24 fps

    /// <summary>A small loop whose every picture differs (a running counter), made by ffmpeg with
    /// B-frames (pictures shown in another order than decoded, as Apple's are);
    /// <paramref name="appleShaped"/>: fragmented, its pictures 10 s into the timeline, as
    /// Apple's covers are (every cached one measured 12-14 starts at 10.03-10.04 s).</summary>
    internal static string MakeLoop(string path, bool appleShaped = true, int frames = ClipFrames, string size = "320x320", bool withAudio = false)
    {
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-v", "error", "-y", "-f", "lavfi", "-i", $"testsrc2=size={size}:rate=24" })
            psi.ArgumentList.Add(a);
        if (withAudio)
            foreach (var a in new[] { "-f", "lavfi", "-i", "sine=frequency=440:sample_rate=48000", "-c:a", "aac", "-shortest" })
                psi.ArgumentList.Add(a);
        foreach (var a in new[] { "-frames:v", frames.ToString(), "-c:v", "libx264", "-preset", "veryfast", "-g", "12", "-pix_fmt", "yuv420p" })
            psi.ArgumentList.Add(a);
        if (appleShaped)
            foreach (var a in new[] { "-movflags", "frag_keyframe+empty_moov+default_base_moof" })
                psi.ArgumentList.Add(a);
        psi.ArgumentList.Add(path);
        using var p = Process.Start(psi)!;
        var err = p.StandardError.ReadToEnd();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0 && File.Exists(path), err);
        if (appleShaped) StartFragmentsLater(path, seconds: 10);
        return path;
    }

    // Every fragment's decode time (tfdt) moved later: ffmpeg's muxer always starts at 0.
    internal static void StartFragmentsLater(string path, int seconds)
    {
        var d = File.ReadAllBytes(path);
        var mdhd = IndexOf(d, "mdhd", 0);
        var timescale = BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(mdhd + 4 + (d[mdhd + 4] == 1 ? 20 : 12)));
        var shifted = 0;
        for (var i = IndexOf(d, "tfdt", 0); i >= 0; i = IndexOf(d, "tfdt", i + 4), shifted++)
        {
            if (d[i + 4] == 1)
                BinaryPrimitives.WriteUInt64BigEndian(d.AsSpan(i + 8), BinaryPrimitives.ReadUInt64BigEndian(d.AsSpan(i + 8)) + (ulong)(seconds * timescale));
            else
                BinaryPrimitives.WriteUInt32BigEndian(d.AsSpan(i + 8), BinaryPrimitives.ReadUInt32BigEndian(d.AsSpan(i + 8)) + (uint)(seconds * timescale));
        }
        Assert.True(shifted > 1);
        File.WriteAllBytes(path, d);
    }

    private static int IndexOf(byte[] data, string type, int from) =>
        data.AsSpan(from).IndexOf(System.Text.Encoding.ASCII.GetBytes(type)) is var i and >= 0 ? from + i : -1;

    // ── The layout ────────────────────────────────────────────────────────────────────

    [Fact]
    public void AnAppleShapedLoop_PassesAreItsPicturesLong_NotItsTimelineLong()
    {
        // libavformat calls this file 11.5 s long (0 to its end); its pictures last 1.5 s.
        using var input = CoverLoopInput.TryCreate(MakeLoop(Path.Combine(_root, "a.mp4")));

        Assert.NotNull(input);
        Assert.True(input!.WasFragmented);
        Assert.Equal(ClipFrames, input.PassSamples);
        Assert.Equal(ClipFrames / 24.0, input.PassSeconds, 6);
    }

    [Fact]
    public void ALoopThatIsNotFragmented_GetsFragmentsMadeFromItsSampleTables()
    {
        using var input = CoverLoopInput.TryCreate(MakeLoop(Path.Combine(_root, "b.mp4"), appleShaped: false));

        Assert.NotNull(input);
        Assert.False(input!.WasFragmented);
        Assert.Equal(ClipFrames, input.PassSamples);
        Assert.Equal(ClipFrames / 24.0, input.PassSeconds, 6);
        var served = input.ReadServed(0, 64);
        Assert.Equal("ftyp", System.Text.Encoding.ASCII.GetString(served, 4, 4));
    }

    [Fact]
    public void AFileThatIsNotAnMp4Loop_IsLeftToInputRepeat()
    {
        var garbage = Path.Combine(_root, "c.mp4");
        File.WriteAllBytes(garbage, [0, 0, 0, 1, 2, 3, 4, 5, 6, 7]);

        Assert.Null(CoverLoopInput.TryCreate(garbage));
        Assert.Null(CoverLoopInput.TryCreate(Path.Combine(_root, "missing.mp4")));
    }

    [Fact]
    public void TheStream_EndsAfterMaxSamplesPictures_ForInputRepeatToStartAgain()
    {
        using var input = CoverLoopInput.TryCreate(MakeLoop(Path.Combine(_root, "d.mp4")))!;
        Assert.True(input.Open(out var size));
        input.Close();

        var passes = CoverLoopInput.MaxSamples / ClipFrames;
        Assert.True(size > (ulong)passes * 1000 && size < ulong.MaxValue);
        Assert.Equal(16, input.ReadServed((long)size - 16, 16).Length);
        Assert.Empty(input.ReadServed((long)size, 16));
    }

    // ── Real LibVLC (muted, frames into memory, nothing on screen) ───────────────────

    private sealed class Playback : IDisposable
    {
        private const int Size = 96;
        private readonly byte[] _pixels = GC.AllocateUninitializedArray<byte>(Size * Size * 4, pinned: true);
        private readonly MediaPlayer.LibVLCVideoLockCb _lock;
        private readonly MediaPlayer.LibVLCVideoDisplayCb _display;
        private readonly List<ulong> _hashes = new();
        private readonly LibVLC? _own;
        public readonly List<string> Log = new();
        public readonly MediaPlayer Player;
        public int Ends, Errors;

        public Playback(bool ownLog = false)
        {
            var address = Marshal.UnsafeAddrOfPinnedArrayElement(_pixels, 0);
            _lock = (_, planes) => { Marshal.WriteIntPtr(planes, address); return address; };
            _display = (_, _) =>
            {
                var hash = 14695981039346656037UL;
                foreach (var b in _pixels) hash = (hash ^ b) * 1099511628211UL;
                lock (_hashes) _hashes.Add(hash);
            };
            if (ownLog)
            {
                _own = new LibVLC("--verbose=2", "--no-video-title-show", "--aout=none");
                _own.Log += (_, e) => { lock (Log) Log.Add($"{e.Module}: {e.Message}"); };
            }
            Player = new MediaPlayer(Lib) { EnableHardwareDecoding = false, Mute = true };
            Player.SetVideoFormat("RV32", Size, Size, Size * 4);
            Player.SetVideoCallbacks(_lock, null, _display);
            Player.EndReached += (_, _) => Interlocked.Increment(ref Ends);
            Player.EncounteredError += (_, _) => Interlocked.Increment(ref Errors);
        }

        public LibVLC Lib => _own ?? SharedLibVlc.Instance;

        public void Play(Media media)
        {
            using (media) Player.Play(media);
        }

        public ulong[] Hashes { get { lock (_hashes) return _hashes.ToArray(); } }

        public bool WaitFor(int frames, double seconds = 20)
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < TimeSpan.FromSeconds(seconds))
            {
                if (Hashes.Length >= frames) return true;
                Thread.Sleep(20);
            }
            return false;
        }

        public void Dispose()
        {
            Player.Stop();
            Player.Dispose();
            _own?.Dispose();
            GC.KeepAlive(_lock);
            GC.KeepAlive(_display);
        }
    }

    // Played in real time, LibVLC drops a picture that comes too late on a busy computer (the
    // test run's other classes), so this checks what a clock can't spoil: the passes go on, every
    // picture shows, and the opening pictures come back. The served stream itself is checked
    // picture by picture, without a clock, by TheServedStream_DecodesToTheLoop_PassAfterPass.
    private static void AssertThePassesGoOn(ulong[] h, int passes)
    {
        Assert.True(h.Length >= ClipFrames * passes, $"{h.Length} pictures");
        Assert.Equal(ClipFrames, h.Distinct().Count());
        Assert.Contains(h[2], h.Skip(ClipFrames * (passes - 1)));
    }

    private static string[] FrameHashes(string ffmpeg, string file, out long[] pts)
    {
        var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in new[] { "-v", "error", "-i", file, "-f", "framemd5", "-" }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var errors = p.StandardError.ReadToEndAsync();
        var lines = p.StandardOutput.ReadToEnd().Split('\n').Where(l => l.Length > 0 && l[0] != '#').Select(l => l.Split(',')).ToArray();
        p.WaitForExit();
        Assert.True(p.ExitCode == 0, errors.Result);
        pts = lines.Select(l => long.Parse(l[2].Trim())).ToArray();
        return lines.Select(l => l[^1].Trim()).ToArray();
    }

    /// <summary>Three passes of the served stream, decoded by ffmpeg: every picture of the file,
    /// in its order, pass after pass, each picture one picture's time after the one before.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheServedStream_DecodesToTheLoop_PassAfterPass(bool appleShaped)
    {
        var loop = MakeLoop(Path.Combine(_root, "s.mp4"), appleShaped);
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg()!;
        using var input = CoverLoopInput.TryCreate(loop)!;
        var served = Path.Combine(_root, "served.mp4");
        using (var file = File.Create(served))
            for (long at = 0, end = input.HeaderBytes + 3 * input.PassBytes; at < end;)
            {
                var chunk = input.ReadServed(at, (int)Math.Min(1 << 20, end - at));
                file.Write(chunk);
                at += chunk.Length;
            }

        var once = FrameHashes(ffmpeg, loop, out _);
        var thrice = FrameHashes(ffmpeg, served, out var pts);

        Assert.Equal(ClipFrames, once.Length);
        Assert.Equal(once.Concat(once).Concat(once), thrice);
        var steps = pts.Zip(pts.Skip(1), (a, b) => b - a).Distinct().ToArray();
        Assert.Single(steps);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheEndlessStream_PlaysEveryPictureOfEachPassInOrder_WithoutEnding(bool appleShaped)
    {
        using var input = CoverLoopInput.TryCreate(MakeLoop(Path.Combine(_root, "e.mp4"), appleShaped))!;
        ulong[] h;
        int ends, errors;
        using (var playback = new Playback())
        {
            playback.Play(new Media(playback.Lib, input, AnimatedCoverFeed.MediaOptions()));
            playback.WaitFor(ClipFrames * 3 + 6, seconds: 30);
            h = playback.Hashes;
            ends = playback.Ends;
            errors = playback.Errors;
        }
        Assert.Equal(0, errors);
        Assert.Equal(0, ends);
        AssertThePassesGoOn(h, 3);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("replace")]
    [InlineData("move")]
    public void TheLoopFile_CanBeDeletedReplacedOrMoved_WhileItPlays(string change)
    {
        // input-repeat's own reader let a playing loop be deleted or moved; a concat list held it.
        // Moving another file over it Windows refuses while anything has it open, as it did with
        // LibVLC's reader ("access denied"; ImportAsync waits that out); once let go it goes.
        var loop = MakeLoop(Path.Combine(_root, change, "f.mp4"));
        var other = MakeLoop(Path.Combine(_root, change + "-new.mp4"), frames: 48);
        var moved = Path.Combine(_root, change + "-moved.mp4");
        var input = CoverLoopInput.TryCreate(loop)!;
        using (var playback = new Playback())
        {
            playback.Play(new Media(playback.Lib, input, AnimatedCoverFeed.MediaOptions()));
            Assert.True(playback.WaitFor(20));

            switch (change)
            {
                case "delete": File.Delete(loop); break;
                case "replace":
                    if (OperatingSystem.IsWindows())
                        Assert.Throws<UnauthorizedAccessException>(() => File.Move(other, loop, overwrite: true));
                    else File.Move(other, loop, overwrite: true);
                    break;
                default: File.Move(loop, moved); break;
            }

            // It plays on (the passes it had), with no error and no end.
            var before = playback.Hashes.Length;
            Assert.True(playback.WaitFor(before + ClipFrames * 2));
            Assert.Equal(0, playback.Errors);
            Assert.Equal(0, playback.Ends);
        }
        input.Dispose();

        // Let go of once the player is gone: nothing holds the file.
        if (change == "replace" && File.Exists(other)) File.Move(other, loop, overwrite: true);
        var left = change switch { "delete" => null, "replace" => loop, _ => moved };
        if (left != null)
            using (new FileStream(left, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        else Assert.False(File.Exists(loop));
    }

    [Fact]
    public void ALoopInAFolderAndUnderANameInAnyScript_Plays()
    {
        // A Windows user name with accents puts them in every data path; music folders hold anything.
        var loop = MakeLoop(Path.Combine(_root, "nöctis-тест-データ", "My Music", "cover art é'ü.mp4"));
        using var input = CoverLoopInput.TryCreate(loop)!;
        ulong[] h;
        using (var playback = new Playback())
        {
            playback.Play(new Media(playback.Lib, input, AnimatedCoverFeed.MediaOptions()));
            playback.WaitFor(ClipFrames * 2 + 6);
            h = playback.Hashes;
            Assert.Equal(0, playback.Errors);
        }
        AssertThePassesGoOn(h, 2);
    }

    [Fact]
    public void ACoverWithAnAudioTrack_StaysSilent()
    {
        var loop = MakeLoop(Path.Combine(_root, "g.mp4"), withAudio: true);
        int Decoders(string[] options)
        {
            using var input = CoverLoopInput.TryCreate(loop)!;
            using var playback = new Playback(ownLog: true);
            playback.Play(new Media(playback.Lib, input, options));
            Assert.True(playback.WaitFor(ClipFrames + 6));
            lock (playback.Log) return playback.Log.Count(l => l.Contains("audio decoder", StringComparison.OrdinalIgnoreCase));
        }

        Assert.Equal(0, Decoders(AnimatedCoverFeed.MediaOptions()));
        // The check can see one: the same stream without :no-audio gets an audio decoder.
        Assert.True(Decoders(AnimatedCoverFeed.MediaOptions().Where(o => o != ":no-audio").ToArray()) > 0);
    }

    // ── The feed ─────────────────────────────────────────────────────────────────────

    private static object? SessionOf(string source)
    {
        var feeds = (System.Collections.IDictionary)typeof(AnimatedCoverFeed)
            .GetField("s_feeds", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var feed = feeds[source];
        return feed?.GetType().GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(feed);
    }

    private static T Field<T>(object session, string name) =>
        (T)session.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;

    private static bool Pump(Func<bool> done, double seconds = 20)
    {
        var waited = Stopwatch.StartNew();
        while (!done() && waited.Elapsed < TimeSpan.FromSeconds(seconds))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(20);
        }
        return done();
    }

    [AvaloniaFact]
    public void TheFeed_PlaysTheEndlessStream_AndLetsGoOfTheFileWhenItCloses()
    {
        var loop = MakeLoop(Path.Combine(_root, "feed", "h.mp4"));
        var cover = new AnimatedCoverImage { Source = loop, IsActive = true };
        var window = new Window { Content = cover };
        try
        {
            window.Show();
            Assert.True(Pump(() => cover.HasFrame));
            var session = SessionOf(loop)!;
            Assert.NotNull(Field<CoverLoopInput?>(session, "_input"));
            Assert.Equal(0, Field<int>(session, "_inputFailed"));
        }
        finally
        {
            window.Close();
        }
        // After the linger and the worker's stop, the file is free.
        Assert.True(Pump(() =>
        {
            try { using (new FileStream(loop, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return true; }
            catch (IOException) { return false; }
        }, seconds: 10));
    }

    /// <summary>A loop written over in place while it plays (same name, new bytes): the boxes
    /// held no longer match, so at the next pass the stream gives up and the feed opens the file
    /// itself, which shows the new loop; no error loop, no picture frozen for good.</summary>
    [AvaloniaFact]
    public void ALoopWrittenOverInPlace_GoesBackToTheFileItself_AndPlaysOn()
    {
        var loop = MakeLoop(Path.Combine(_root, "rewrite", "j.mp4"));
        var other = File.ReadAllBytes(MakeLoop(Path.Combine(_root, "rewrite-new.mp4"), appleShaped: false, frames: 48));
        var cover = new AnimatedCoverImage { Source = loop, IsActive = true };
        var window = new Window { Content = cover };
        try
        {
            window.Show();
            Assert.True(Pump(() => cover.HasFrame));
            var feeds = (System.Collections.IDictionary)typeof(AnimatedCoverFeed)
                .GetField("s_feeds", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var feed = feeds[loop]!;
            int Seen() => (int)feed.GetType().GetField("_framesSeen", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(feed)!;

            File.WriteAllBytes(loop, other);

            var session = SessionOf(loop)!;
            Assert.True(Pump(() => Field<int>(session, "_inputFailed") == 1, seconds: 10));
            var seen = Seen();
            Assert.True(Pump(() => Seen() > seen + 24, seconds: 10)); // pictures again, from the file
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void AStreamLibVlcCannotOpen_PlaysTheFileWithInputRepeat()
    {
        var loop = MakeLoop(Path.Combine(_root, "fallback", "i.mp4"));
        CoverLoopInput.FailForTests = p => string.Equals(p, loop, StringComparison.OrdinalIgnoreCase);
        var cover = new AnimatedCoverImage { Source = loop, IsActive = true };
        var window = new Window { Content = cover };
        try
        {
            window.Show();
            Assert.True(Pump(() => cover.HasFrame));
            Assert.Equal(1, Field<int>(SessionOf(loop)!, "_inputFailed"));
        }
        finally
        {
            window.Close();
            CoverLoopInput.FailForTests = null;
        }
    }
}
