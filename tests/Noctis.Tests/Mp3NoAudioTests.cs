using System.Diagnostics;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// An .mp3 with no audio in it played seconds of silence and then ended like a song, with no
/// error, so the queue moved on without the "can't play" notice. Each shape here must fail
/// fast through PlaybackError (the view model's skip-and-notice path), never end as a song.
/// Real engine, silent output (NOCTIS_AOUT=dummy); ffmpeg makes the tags.
/// </summary>
public sealed class Mp3NoAudioTests : IDisposable
{
    private readonly ITestOutputHelper _o;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-mp3noaudio-" + Guid.NewGuid().ToString("N"));

    public Mp3NoAudioTests(ITestOutputHelper o)
    {
        _o = o;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private string Shape(string ffmpeg, string shape)
    {
        var tone = File.ReadAllBytes(Mp3OpenShapesTests.MakeTone(ffmpeg, _dir, "tone.mp3", seconds: 2));
        var tag = (int)Mp3GaplessInfo.Id3v2TotalSize(tone);
        byte[] bytes = shape switch
        {
            "tag only" => tone.AsSpan(0, tag).ToArray(),
            "tag and zeros" => [.. tone.AsSpan(0, tag), .. new byte[128 * 1024]],
            "zeros" => new byte[128 * 1024],
            _ => throw new ArgumentException(shape),
        };
        var path = Path.Combine(_dir, shape + ".mp3");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Theory]
    [InlineData("tag only")]
    [InlineData("tag and zeros")]
    [InlineData("zeros")]
    public void NoAudio_FailsFast_ThroughPlaybackError(string shape)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var path = Shape(ffmpeg!, shape);

        using var player = new VlcAudioPlayer();
        string? error = null;
        var ended = 0;
        long heard = 0;
        player.PlaybackError += (_, e) => error = e;
        player.TrackEnded += (_, _) => Interlocked.Increment(ref ended);
        player.PositionChanged += (_, p) => Interlocked.Exchange(ref heard, Math.Max(Interlocked.Read(ref heard), (long)p.TotalMilliseconds));
        var sw = Stopwatch.StartNew();
        player.Play(path);
        while (error == null && Volatile.Read(ref ended) == 0 && sw.ElapsedMilliseconds < 20000) Thread.Sleep(10);
        var took = sw.ElapsedMilliseconds;
        Thread.Sleep(500);
        player.Stop();
        _o.WriteLine($"{shape}: error={error ?? "none"}, ended={ended}, position reached {Interlocked.Read(ref heard)} ms, after {took} ms");

        Assert.NotNull(error);
        Assert.Equal(0, Volatile.Read(ref ended));
        Assert.True(took < 3000, $"took {took} ms");
    }

    /// <summary>A real song still ends as a song (the no-audio check never fires on it).</summary>
    [Fact]
    public void RealSong_StillEnds_WithNoError()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var ffmpeg = Mp3DamageCrunchHarnessTests.FindFfmpeg();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on PATH");
        var path = Mp3OpenShapesTests.MakeTone(ffmpeg!, _dir, "song.mp3", seconds: 2);
        using var player = new VlcAudioPlayer();
        string? error = null;
        var ended = 0;
        player.PlaybackError += (_, e) => error = e;
        player.TrackEnded += (_, _) => Interlocked.Increment(ref ended);
        player.Play(path);
        var sw = Stopwatch.StartNew();
        while (error == null && Volatile.Read(ref ended) == 0 && sw.ElapsedMilliseconds < 15000) Thread.Sleep(10);
        player.Stop();
        Assert.Null(error);
        Assert.Equal(1, Volatile.Read(ref ended));
    }
}
