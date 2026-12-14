using System.Buffers.Binary;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using LibVLCSharp.Shared;
using Noctis.Controls;
using Noctis.Helpers;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-14: a heavy animated cover stood still ~0.17 s at every loop. LibVLC's input-repeat waits
/// for the last picture, seeks back, flushes the decoder and decodes the first pictures again
/// (a 2160 px Apple cover: ~150 ms to its first picture, and two pictures of each pass lost).
/// A cover Noctis keeps in its data folder now plays from a libavformat concat list naming the
/// file over and over, so one pass runs into the next in one stream (CoverLoopGapProbe: 44 ms
/// largest step at 24 fps, every picture, the same memory). Loops elsewhere (beside the music)
/// and a LibVLC that cannot read the list keep input-repeat.
/// </summary>
public class CoverLoopListTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "noctis-looplist-" + Guid.NewGuid().ToString("N"));

    public CoverLoopListTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string FileIn(string folder, string name)
    {
        var dir = Path.Combine(_root, folder);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, [0]);
        return path;
    }

    private static string[] Lists(string folder) =>
        Directory.GetFiles(folder, CoverLoopList.Prefix + "*" + CoverLoopList.Extension);

    [Fact]
    public void AList_NamesTheLoopOverAndOver_BesideIt()
    {
        var loop = FileIn("data/animated_covers", "6b84a03c-c212-acaf-f18d-14c0d883e731__c4e0127c-c131-6605-67ca-c9763eb8803e.mp4");

        var list = CoverLoopList.Write(loop, Path.Combine(_root, "data"));

        Assert.NotNull(list);
        Assert.Equal(Path.GetDirectoryName(loop), Path.GetDirectoryName(list));
        var lines = File.ReadAllLines(list!);
        Assert.Equal("ffconcat version 1.0", lines[0]);
        Assert.Equal(CoverLoopList.Passes, lines.Length - 1);
        Assert.All(lines.Skip(1), l => Assert.Equal("file " + Path.GetFileName(loop), l));

        Assert.True(CoverLoopList.Delete(list));
        Assert.Empty(Lists(Path.GetDirectoryName(loop)!));
    }

    [Fact]
    public void ALoopOutsideNoctisData_GetsNoList_AndNothingIsWrittenBesideIt()
    {
        var beside = FileIn("music/Artist/Album", "cover.mp4");

        Assert.Null(CoverLoopList.Write(beside, Path.Combine(_root, "data")));
        Assert.Null(CoverLoopList.Write(Path.Combine(_root, "data", "missing.mp4"), Path.Combine(_root, "data")));
        // A folder only sharing the data folder's name as a prefix is not inside it.
        Assert.Null(CoverLoopList.Write(FileIn("data2", "a.mp4"), Path.Combine(_root, "data")));
        Assert.Empty(Lists(Path.GetDirectoryName(beside)!));
    }

    [Theory]
    [InlineData("cover.mp4", true)]
    [InlineData("0b64eba2-0425-3e8f-a393-d240cc577b55.mp4", true)]
    [InlineData("a_b-c.loop.mp4", true)]
    [InlineData("my cover.mp4", false)]   // a space
    [InlineData("cover'.mp4", false)]
    [InlineData("Ünïcode.mp4", false)]
    [InlineData(".hidden.mp4", false)]
    [InlineData("", false)]
    public void OnlyNamesTheConcatReaderTakesGetAList(string name, bool plain) =>
        Assert.Equal(plain, CoverLoopList.IsPlainName(name));

    [Fact]
    public void AListACrashLeftBehind_GoesWithTheNextOne()
    {
        var loop = FileIn("data/animated_covers", "cover.mp4");
        var folder = Path.GetDirectoryName(loop)!;
        var old = Path.Combine(folder, CoverLoopList.Prefix + "old" + CoverLoopList.Extension);
        var recent = Path.Combine(folder, CoverLoopList.Prefix + "recent" + CoverLoopList.Extension);
        File.WriteAllText(old, "ffconcat version 1.0\n");
        File.WriteAllText(recent, "ffconcat version 1.0\n");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddHours(-2));

        var list = CoverLoopList.Write(loop, Path.Combine(_root, "data"));

        Assert.False(File.Exists(old));
        Assert.True(File.Exists(recent)); // may belong to a cover playing right now
        Assert.True(File.Exists(list));
    }

    [Fact]
    public void TheList_IsReadOnlyByLibavformatsConcatReader()
    {
        Assert.Equal(new[] { ":no-audio", ":input-repeat=65535", ":avcodec-threads=4", ":demux=avformat", ":avformat-format=concat" },
            AnimatedCoverFeed.ListMediaOptions());
    }

    // ── Real LibVLC (muted, frames into memory, nothing on screen) ───────────────

    private const int ClipFrames = 36; // 1.5 s at 24 fps

    /// <summary>A small loop whose every picture differs (a running counter), made by ffmpeg;
    /// <paramref name="appleShaped"/>: fragmented, its pictures 10 s into the timeline, as
    /// Apple's covers are (every cached one measured 12-14 starts at 10.03-10.04 s).</summary>
    private static string MakeLoop(string path, bool appleShaped = true)
    {
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-v", "error", "-y", "-f", "lavfi", "-i", "testsrc2=size=320x320:rate=24", "-frames:v", ClipFrames.ToString(),
                     "-c:v", "libx264", "-preset", "ultrafast", "-g", "12", "-pix_fmt", "yuv420p" })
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
    private static void StartFragmentsLater(string path, int seconds)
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

    [Fact]
    public void AnAppleShapedLoop_PassesAreItsPicturesLong_NotItsTimelineLong()
    {
        // libavformat calls this file 11.5 s long (0 to the end); its pictures last 1.5 s.
        var fragmented = MakeLoop(Path.Combine(_root, "data", "a.mp4"));
        var plain = MakeLoop(Path.Combine(_root, "data", "b.mp4"), appleShaped: false);

        using (var stream = File.OpenRead(fragmented))
            Assert.Equal(ClipFrames / 24.0, CoverLoopList.FragmentedSpan(stream)!.Value, 6);
        using (var stream = File.OpenRead(plain))
            Assert.Null(CoverLoopList.FragmentedSpan(stream)); // its own length is right
        using (var stream = new MemoryStream([0, 0, 0, 1, 2, 3]))
            Assert.Null(CoverLoopList.FragmentedSpan(stream));

        var list = CoverLoopList.Write(fragmented, Path.Combine(_root, "data"));
        Assert.Contains("file a.mp4\nduration 1.5\n", File.ReadAllText(list!));
        Assert.DoesNotContain("duration", File.ReadAllText(CoverLoopList.Write(plain, Path.Combine(_root, "data"))!));
    }

    [Fact]
    public void AList_PlaysEveryPictureOfEachPassInOrder_WithoutEnding()
    {
        var loop = MakeLoop(Path.Combine(_root, "data", "animated_covers", Guid.NewGuid() + ".mp4"));
        var list = CoverLoopList.Write(loop, Path.Combine(_root, "data"));
        Assert.NotNull(list);

        const int size = 96;
        var pixels = GC.AllocateUninitializedArray<byte>(size * size * 4, pinned: true);
        var address = Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0);
        var hashes = new List<ulong>();
        MediaPlayer.LibVLCVideoLockCb lockCb = (_, planes) => { Marshal.WriteIntPtr(planes, address); return address; };
        MediaPlayer.LibVLCVideoDisplayCb displayCb = (_, _) =>
        {
            var hash = 14695981039346656037UL;
            foreach (var b in pixels) hash = (hash ^ b) * 1099511628211UL;
            lock (hashes) hashes.Add(hash);
        };
        int ends = 0, errors = 0;
        using (var player = new MediaPlayer(SharedLibVlc.Instance) { EnableHardwareDecoding = false, Mute = true })
        {
            player.SetVideoFormat("RV32", size, size, size * 4);
            player.SetVideoCallbacks(lockCb, null, displayCb);
            player.EndReached += (_, _) => Interlocked.Increment(ref ends);
            player.EncounteredError += (_, _) => Interlocked.Increment(ref errors);
            using (var media = new Media(SharedLibVlc.Instance, list!, FromType.FromPath, AnimatedCoverFeed.ListMediaOptions()))
                player.Play(media);
            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(20))
            {
                Thread.Sleep(50);
                lock (hashes) if (hashes.Count >= ClipFrames * 3 + 6) break;
            }
            player.Stop();
        }
        GC.KeepAlive(lockCb);
        GC.KeepAlive(displayCb);
        CoverLoopList.Delete(list);

        ulong[] h;
        lock (hashes) h = hashes.ToArray();
        Assert.Equal(0, errors);
        Assert.Equal(0, ends);
        Assert.True(h.Length >= ClipFrames * 3 + 6, $"{h.Length} pictures in 20 s");
        Assert.Equal(ClipFrames, h.Distinct().Count());
        // The pass after the first starts again with the first picture, exactly one clip later,
        // and so does the one after it: no picture lost or shown twice where the loop wraps.
        for (var pass = 1; pass <= 2; pass++)
            for (var k = 0; k < 6; k++)
                Assert.Equal(h[k], h[pass * ClipFrames + k]);
    }

    // ── The feed ─────────────────────────────────────────────────────────────────

    private static object? SessionOf(string source)
    {
        var feeds = (System.Collections.IDictionary)typeof(AnimatedCoverFeed)
            .GetField("s_feeds", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var feed = feeds[source];
        return feed?.GetType().GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(feed);
    }

    private static int ListFailed(object session) =>
        (int)session.GetType().GetField("_listFailed", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;

    private static bool WaitForFrame(AnimatedCoverImage cover)
    {
        var waited = Stopwatch.StartNew();
        while (!cover.HasFrame && waited.Elapsed < TimeSpan.FromSeconds(20))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(20);
        }
        return cover.HasFrame;
    }

    [AvaloniaFact]
    public void ACoverInNoctisData_PlaysFromAList_DeletedOnceRead()
    {
        var folder = Path.Combine(AppPaths.DataRoot, "animated_covers");
        var loop = MakeLoop(Path.Combine(folder, Guid.NewGuid() + ".mp4"));
        var cover = new AnimatedCoverImage { Source = loop, IsActive = true };
        var window = new Window { Content = cover };
        try
        {
            window.Show();
            Assert.True(WaitForFrame(cover));
            var session = SessionOf(loop);
            Assert.NotNull(session);
            Assert.Equal(0, ListFailed(session!));
            Assert.Empty(Lists(folder).Where(l => File.ReadAllText(l).Contains(Path.GetFileName(loop))));
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void AListLibVlcCannotRead_PlaysTheLoopOnItsOwn()
    {
        var folder = Path.Combine(AppPaths.DataRoot, "animated_covers");
        var loop = MakeLoop(Path.Combine(folder, Guid.NewGuid() + ".mp4"));
        CoverLoopList.UnreadableForTests = p => string.Equals(p, Path.GetFullPath(loop), StringComparison.OrdinalIgnoreCase);
        var cover = new AnimatedCoverImage { Source = loop, IsActive = true };
        var window = new Window { Content = cover };
        try
        {
            window.Show();
            Assert.True(WaitForFrame(cover));
            Assert.Equal(1, ListFailed(SessionOf(loop)!));
        }
        finally
        {
            window.Close();
            CoverLoopList.UnreadableForTests = null;
        }
    }
}
