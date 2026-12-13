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

    public LongPathPlaybackTests()
    {
        var dir = _root;
        while (dir.Length < 240) dir = Path.Combine(dir, "A Folder Name Long Enough " + dir.Length);
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "Some Artist - Some Song Title (2011 Remaster).mp3");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string MakeSong()
    {
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        File.Copy(Mp3OpenShapesTests.MakeTone(ffmpeg!, _root, "tone.mp3", seconds: 3), _path);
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
}
