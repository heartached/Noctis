using System.Diagnostics;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// A song whose full path is 260 characters or longer (Windows) did not play: LibVLC opens the
/// path itself, unprefixed, and failed ("cannot open file"), while the scan, the tag read and the
/// artwork (all .NET) found it. Its 8.3 short name now goes to LibVLC. Real long paths under
/// %TEMP%; the test process has no long-path manifest, as on a machine with long paths off.
/// </summary>
public sealed class LongPathPlaybackTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "noctis-longpath-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _path;
    private readonly ITestOutputHelper _o;

    public LongPathPlaybackTests(ITestOutputHelper o)
    {
        _o = o;
        var dir = _root;
        while (dir.Length < 240) dir = Path.Combine(dir, "A Folder Name Long Enough " + dir.Length);
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "Some Artist - Some Song Title (2011 Remaster).mp3");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string MakeSong(int seconds = 3)
    {
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        File.Copy(Mp3OpenShapesTests.MakeTone(ffmpeg!, _root, "tone.mp3", seconds: seconds), _path);
        Assert.True(_path.Length > 260, $"path is {_path.Length} chars");
        return _path;
    }

    [Fact]
    public void ShortName_OnlyForAPathTooLongToOpen()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths");
        var path = MakeSong();
        var shortPath = NativeFilePath.For(path);
        Assert.SkipWhen(shortPath == path, "8.3 names are off on the temp volume");
        Assert.True(shortPath.Length <= NativeFilePath.MaxUnprefixedLength, shortPath);
        Assert.Equal(new FileInfo(path).Length, new FileInfo(shortPath).Length);
        var tone = Path.Combine(_root, "tone.mp3");
        Assert.Equal(tone, NativeFilePath.For(tone)); // a normal path is left as it is
    }

    [Fact]
    public void Scan_TagRead_AndArtwork_HandleTheLongPath()
    {
        var path = MakeSong();
        var found = new LocalFileSystemSource().EnumerateAudioFiles(_root, Array.Empty<string>(),
            new HashSet<string>(), _ => { }).Select(e => e.Path).ToList();
        Assert.Contains(path, found);

        var metadata = new MetadataService();
        var track = metadata.ReadTrackMetadata(path);
        Assert.NotNull(track);
        Assert.Equal("Tone", track!.Title);
        Assert.InRange(track.Duration.TotalSeconds, 2.5, 3.5);

        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        Assert.True(metadata.WriteAlbumArt(path, png));
        Assert.Equal(png, metadata.ExtractAlbumArt(path));
    }

    [Fact]
    public void Plays_WithNoError()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var path = MakeSong();
        using var player = new VlcAudioPlayer();
        string? error = null;
        var ended = 0;
        long heard = 0;
        player.PlaybackError += (_, e) => error = e;
        player.TrackEnded += (_, _) => Interlocked.Increment(ref ended);
        player.PositionChanged += (_, p) => Interlocked.Exchange(ref heard, Math.Max(Interlocked.Read(ref heard), (long)p.TotalMilliseconds));
        player.Play(path);
        var sw = Stopwatch.StartNew();
        while (error == null && Interlocked.Read(ref heard) < 1000 && sw.ElapsedMilliseconds < 10000) Thread.Sleep(10);
        Assert.Null(error);
        Assert.True(Interlocked.Read(ref heard) >= 1000, $"never played ({heard} ms)");
        Assert.InRange(player.Duration.TotalSeconds, 2.5, 3.5);
        player.Stop();
    }

    /// <summary>
    /// 12-13: a long path on a volume with 8.3 short names turned off still did not play (nothing
    /// shorter exists there, so LibVLC got the long path and could not open it). It is read through
    /// a .NET stream now: it plays, seeks, ends normally, and the file is let go afterwards (it can
    /// be opened alone and deleted). The volume's 8.3 setting is not touched: the test hook makes
    /// every path report no short name. Every other path still goes to LibVLC as a path.
    /// </summary>
    /// <summary>
    /// 12-13: media read through the stream is never pre-parsed, so nothing told the player the
    /// song's format: Exclusive Mode opened the device at 44.1 kHz stereo for a 96 kHz mono song
    /// (LibVLC then converted it), and the engine did not know a stereo song was stereo. The
    /// stream media carries the format TagLib reads from the file now.
    /// </summary>
    [Fact]
    public void NoShortName_TheStreamMediaKnowsTheSongsFormat()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var path = Path.ChangeExtension(_path, ".flac");
        var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-f", "lavfi", "-i",
                     "sine=frequency=440:duration=2:sample_rate=96000", "-ac", "1", "-c:a", "flac", path })
            psi.ArgumentList.Add(a);
        using (var p = Process.Start(psi)!) { var err = p.StandardError.ReadToEnd(); p.WaitForExit(); Assert.True(File.Exists(path), err); }
        NativeFilePath.NoShortNamesForTests = true;
        try
        {
            Assert.True(NativeFilePath.NeedsStream(path, NativeFilePath.For(path)));
            using var lib = new LibVLCSharp.Shared.LibVLC("--no-video", "--aout=dummy");
            using var media = LongPathInput.CreateMedia(lib, path);
            Assert.True(LongPathInput.IsLongPathMedia(media));
            Assert.Equal(96000, VlcAudioPlayer.SourceRateOf(media));
            Assert.Equal(1, VlcAudioPlayer.SourceChannelsOf(media));
            Assert.Equal((96000, 1), VlcAudioPlayer.ExclusiveSourceFormat(media));
        }
        finally
        {
            NativeFilePath.NoShortNamesForTests = false;
        }
    }

    /// <summary>
    /// Gapless into and out of a song read through the stream (12-13): three songs, each a level
    /// of its own, the middle one at a long path with no short name. Both handoffs are prepared and
    /// spliced (no cold open), and the engine renders the three back to back: not one frame of
    /// silence or anything else between them, none lost.
    /// </summary>
    [Fact]
    public void NoShortName_GaplessIntoAndOutOfTheStreamSong()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths");
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        const int Rate = 48000;
        string Level(string name, short level)
        {
            var p = Path.Combine(_root, name + ".wav");
            using var w = new NAudio.Wave.WaveFileWriter(p, new NAudio.Wave.WaveFormat(Rate, 16, 2));
            var b = new byte[3 * Rate * 4];
            for (var i = 0; i < b.Length; i += 2) BitConverter.TryWriteBytes(b.AsSpan(i), level);
            w.Write(b, 0, b.Length);
            return p;
        }
        var first = Level("first", 3000);
        var middle = Path.ChangeExtension(_path, ".flac");
        var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var a in new[] { "-hide_banner", "-loglevel", "error", "-y", "-i", Level("middle", 6000), "-c:a", "flac", middle })
            psi.ArgumentList.Add(a);
        using (var p = Process.Start(psi)!) { var err = p.StandardError.ReadToEnd(); p.WaitForExit(); Assert.True(File.Exists(middle), err); }
        var last = Level("last", 9000);

        var log = new List<string>();
        Action<DebugLogger.LogEntry> onEntry = en =>
        {
            if (en.Action.StartsWith("Gapless.", StringComparison.Ordinal) || en.Action.StartsWith("AutoMix.DualPrepared", StringComparison.Ordinal) ||
                en.Action.StartsWith("GaplessEngine.Spliced", StringComparison.Ordinal) || en.Action.StartsWith("LongPath.", StringComparison.Ordinal))
                lock (log) log.Add($"{en.Action} | {en.Metadata}");
        };
        var rendered = new List<short>();
        NullWavePlayer.Tap = (buffer, count, format) =>
        {
            var step = (format.Encoding == NAudio.Wave.WaveFormatEncoding.IeeeFloat ? 4 : 2) * format.Channels;
            lock (rendered)
                for (var i = 0; i + step <= count; i += step)
                    rendered.Add(format.Encoding == NAudio.Wave.WaveFormatEncoding.IeeeFloat
                        ? (short)Math.Round(BitConverter.ToSingle(buffer, i) * 32768f) : BitConverter.ToInt16(buffer, i));
        };
        DebugLogger.IsEnabled = true;
        DebugLogger.EntryAdded += onEntry;
        NativeFilePath.NoShortNamesForTests = true;
        try
        {
            using var player = new VlcAudioPlayer();
            player.Volume = 100;
            player.SetGapless(true);
            var order = new[] { first, middle, last };
            var ends = 0;
            long heard = 0;
            string? error = null;
            player.PlaybackError += (_, e) => error = e;
            player.PositionChanged += (_, p) => Interlocked.Exchange(ref heard, (long)p.TotalMilliseconds);
            player.TrackEnded += (_, _) =>
            {
                var n = Interlocked.Increment(ref ends);
                if (n < 3) ThreadPool.QueueUserWorkItem(_ => player.Play(order[n]));
            };
            player.Play(first);
            var sw = Stopwatch.StartNew();
            var prepared = 0;
            while (Volatile.Read(ref ends) < 3 && error == null && sw.ElapsedMilliseconds < 30000)
            {
                var e = Volatile.Read(ref ends);
                if (e == prepared && e < 2 && Interlocked.Read(ref heard) > 500)
                {
                    player.PrepareNext(order[e + 1]);
                    prepared = e + 1;
                }
                Thread.Sleep(20);
            }
            player.Stop();
            lock (log) foreach (var l in log) _o.WriteLine(l);
            Assert.Null(error);
            Assert.Equal(3, Volatile.Read(ref ends));
            lock (log)
            {
                Assert.Equal(2, log.Count(l => l.StartsWith("GaplessEngine.Spliced", StringComparison.Ordinal)));
                Assert.Contains(log, l => l.StartsWith("LongPath.StreamOpen", StringComparison.Ordinal));
                Assert.DoesNotContain(log, l => l.StartsWith("Gapless.ColdFallback", StringComparison.Ordinal));
            }
        }
        finally
        {
            NativeFilePath.NoShortNamesForTests = false;
            NullWavePlayer.Tap = null;
            DebugLogger.EntryAdded -= onEntry;
        }

        // The three levels in order, back to back, each whole (the first one's start fades in).
        short[] r;
        lock (rendered) r = rendered.ToArray();
        var runs = new List<(short Level, int Count)>();
        foreach (var v in r)
        {
            if (runs.Count > 0 && runs[^1].Level == v) runs[^1] = (v, runs[^1].Count + 1);
            else runs.Add((v, 1));
        }
        var levels = runs.Where(x => x.Level is 3000 or 6000 or 9000 && x.Count > 1000).ToList();
        _o.WriteLine(string.Join(" ", runs.Where(x => x.Count > 50).Select(x => $"{x.Level}x{x.Count}")));
        Assert.Equal(new short[] { 3000, 6000, 9000 }, levels.Select(x => x.Level));
        var i3 = runs.IndexOf(levels[0]);
        Assert.Equal(levels[1], runs[i3 + 1]); // nothing between the first and the middle song
        Assert.Equal(levels[2], runs[i3 + 2]); // nor between the middle and the last
        Assert.Equal(3 * Rate, levels[1].Count);
        Assert.InRange(levels[0].Count, 3 * Rate - Rate / 10, 3 * Rate);
        Assert.InRange(levels[2].Count, 3 * Rate - 1, 3 * Rate + 1);
    }

    [Fact]
    public void NoShortName_PlaysThroughAStream_Seeks_Ends_AndLetsTheFileGo()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows paths");
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var path = MakeSong(seconds: 8);
        var tone = Path.Combine(_root, "tone.mp3");
        Assert.False(NativeFilePath.NeedsStream(tone, NativeFilePath.For(tone))); // a normal path: as before
        NativeFilePath.NoShortNamesForTests = true;
        try
        {
            Assert.Equal(path, NativeFilePath.For(path));
            Assert.True(NativeFilePath.NeedsStream(path, NativeFilePath.For(path)));
            Assert.False(NativeFilePath.NeedsStream(tone, NativeFilePath.For(tone)));

            string? error = null;
            var ended = 0;
            long heard = 0;
            var openWhilePlaying = 0;
            using (var player = new VlcAudioPlayer())
            {
                player.PlaybackError += (_, e) => error = e;
                player.TrackEnded += (_, _) => Interlocked.Increment(ref ended);
                player.PositionChanged += (_, p) => Interlocked.Exchange(ref heard, Math.Max(Interlocked.Read(ref heard), (long)p.TotalMilliseconds));
                player.Play(path);
                var sw = Stopwatch.StartNew();
                while (error == null && Interlocked.Read(ref heard) < 800 && sw.ElapsedMilliseconds < 10000) Thread.Sleep(10);
                Assert.Null(error);
                Assert.True(Interlocked.Read(ref heard) >= 800, $"never played ({heard} ms)");
                openWhilePlaying = LongPathInput.OpenFiles;

                // Seek near the end: the position follows and the song ends on its own.
                player.Seek(TimeSpan.FromSeconds(6));
                sw.Restart();
                while (error == null && Interlocked.Read(ref heard) < 6200 && sw.ElapsedMilliseconds < 10000) Thread.Sleep(10);
                Assert.True(Interlocked.Read(ref heard) >= 6200, $"the seek did not land ({heard} ms)");
                sw.Restart();
                while (error == null && Volatile.Read(ref ended) == 0 && sw.ElapsedMilliseconds < 15000) Thread.Sleep(10);
                Assert.Null(error);
                Assert.Equal(1, Volatile.Read(ref ended));
                Assert.InRange(player.Duration.TotalSeconds, 7.5, 8.5);
                player.Stop();
            }
            Assert.True(openWhilePlaying >= 1, "the song was not read through the stream");

            // The file is let go: it opens with no sharing at all, and deletes.
            var released = Stopwatch.StartNew();
            while (LongPathInput.OpenFiles > 0 && released.ElapsedMilliseconds < 5000) Thread.Sleep(20);
            Assert.Equal(0, LongPathInput.OpenFiles);
            using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            File.Delete(path);
            Assert.False(File.Exists(path));
        }
        finally
        {
            NativeFilePath.NoShortNamesForTests = false;
        }
    }
}
