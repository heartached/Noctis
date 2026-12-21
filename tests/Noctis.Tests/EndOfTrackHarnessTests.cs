using System.Diagnostics;
using System.Reflection;
using LibVLCSharp.Shared;
using NAudio.Wave;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// End-of-track harness (audio cut-off hunt, 11-29): plays generated files through the real
/// player and splice engine with no device behind it (NOCTIS_AOUT=dummy) and reads back what
/// the engine rendered. Each file is a constant level (DC) of its own, so every rendered frame
/// can be attributed to the file it came from: a tail cut is a frame deficit, a seam gap is a
/// run of zero frames between two files, a double advance is a TrackEnded too many.
/// Explicit only: skipped unless the test run sets NOCTIS_AOUT=dummy.
/// </summary>
public class EndOfTrackHarnessTests : IDisposable
{
    private const int Rate = 48000;
    private readonly FileMirror _o;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-eot-" + Guid.NewGuid().ToString("N"));
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly List<(long Ms, string Line)> _events = new();
    private readonly List<(long Ms, float[] Frames)> _render = new();
    private Action<DebugLogger.LogEntry>? _logHook;

    public EndOfTrackHarnessTests(ITestOutputHelper o)
    {
        _o = new FileMirror(o, Environment.GetEnvironmentVariable("NOCTIS_EOT_OUT"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        NullWavePlayer.Tap = null;
        if (_logHook != null) DebugLogger.EntryAdded -= _logHook;
        try { Directory.Delete(_dir, recursive: true); } catch { /* temp folder */ }
    }

    // ── helpers ──────────────────────────────────────────────────

    /// <summary>Test output, also appended to NOCTIS_EOT_OUT when set (the console logger buries it).</summary>
    private sealed class FileMirror(ITestOutputHelper o, string? path)
    {
        public void WriteLine(string line)
        {
            o.WriteLine(line);
            if (string.IsNullOrEmpty(path)) return;
            lock (typeof(FileMirror)) File.AppendAllText(path, line + Environment.NewLine);
        }
    }

    private string DcWav(string name, double seconds, short level)
    {
        var path = Path.Combine(_dir, name);
        var frames = (int)(seconds * Rate);
        using var w = new WaveFileWriter(path, new WaveFormat(Rate, 16, 2));
        var buf = new byte[frames * 4];
        for (var i = 0; i < frames; i++)
        {
            BitConverter.TryWriteBytes(buf.AsSpan(i * 4), level);
            BitConverter.TryWriteBytes(buf.AsSpan(i * 4 + 2), level);
        }
        w.Write(buf, 0, buf.Length);
        return path;
    }

    /// <summary>Every frame carries its own index: L = n mod 30000, R = n / 30000 (both offset by -15000).</summary>
    private string CounterWav(string name, double seconds)
    {
        var path = Path.Combine(_dir, name);
        var frames = (int)(seconds * Rate);
        using var w = new WaveFileWriter(path, new WaveFormat(Rate, 16, 2));
        var buf = new byte[frames * 4];
        for (var i = 0; i < frames; i++)
        {
            BitConverter.TryWriteBytes(buf.AsSpan(i * 4), (short)(i % 30000 - 15000));
            BitConverter.TryWriteBytes(buf.AsSpan(i * 4 + 2), (short)(i / 30000 % 30000 - 15000));
        }
        w.Write(buf, 0, buf.Length);
        return path;
    }

    private void Note(string line)
    {
        lock (_events) _events.Add((_clock.ElapsedMilliseconds, line));
    }

    private VlcAudioPlayer NewPlayer()
    {
        DebugLogger.IsEnabled = true;
        _logHook = en =>
        {
            if (en.Category != DebugLogger.Category.Playback) return;
            var a = en.Action;
            if (a.StartsWith("VLC.EndReached", StringComparison.Ordinal) || a.StartsWith("VLC.Error", StringComparison.Ordinal) ||
                a.StartsWith("GaplessEngine.EndWatchdog", StringComparison.Ordinal) || a.StartsWith("GaplessEngine.Drain", StringComparison.Ordinal) ||
                a.StartsWith("GaplessEngine.Spliced", StringComparison.Ordinal) || a.StartsWith("GaplessEngine.Staged", StringComparison.Ordinal) ||
                a.StartsWith("GaplessEngine.Underrun", StringComparison.Ordinal) || a.StartsWith("PositionTimer.Stall", StringComparison.Ordinal) ||
                a.StartsWith("Gapless.", StringComparison.Ordinal) || a.StartsWith("AutoMix.DualPrepared", StringComparison.Ordinal) ||
                a.StartsWith("Seek.", StringComparison.Ordinal) || a.StartsWith("VLC.Event", StringComparison.Ordinal) ||
                a.StartsWith("GaplessEngine.WriteDropped", StringComparison.Ordinal) || a.StartsWith("GaplessEngine.PtsGap", StringComparison.Ordinal) ||
                a.StartsWith("GaplessEngine.ReadAheadRaised", StringComparison.Ordinal))
                Note($"{a} | {en.Metadata}");
        };
        DebugLogger.EntryAdded += _logHook;
        NullWavePlayer.Tap = (buffer, count, format) =>
        {
            var now = _clock.ElapsedMilliseconds;
            float[] frames;
            if (format.Encoding == WaveFormatEncoding.IeeeFloat)
            {
                frames = new float[count / 4];
                Buffer.BlockCopy(buffer, 0, frames, 0, frames.Length * 4);
            }
            else
            {
                frames = new float[count / 2];
                for (var i = 0; i < frames.Length; i++) frames[i] = BitConverter.ToInt16(buffer, i * 2) / 32768f;
            }
            lock (_render) _render.Add((now, frames));
        };
        var player = new VlcAudioPlayer();
        player.Volume = 100;
        var lib = (LibVLC)typeof(VlcAudioPlayer).GetField("_libVlc", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
        lib.Log += (_, e) =>
        {
            if (e.Message.Contains("EOF reached", StringComparison.Ordinal) || e.Message.Contains("buffer too late", StringComparison.Ordinal) ||
                e.Level >= LogLevel.Error)
                Note($"vlc {e.Level} {e.Module}: {e.Message}");
        };
        return player;
    }

    /// <summary>Rendered stereo frames (L channel), with the wall time each block was pulled.</summary>
    private (float[] L, long[] BlockMs, int[] BlockStart) Rendered()
    {
        lock (_render)
        {
            var total = _render.Sum(b => b.Frames.Length / 2);
            var l = new float[total];
            var ms = new long[_render.Count];
            var start = new int[_render.Count];
            var k = 0;
            for (var b = 0; b < _render.Count; b++)
            {
                ms[b] = _render[b].Ms;
                start[b] = k;
                var f = _render[b].Frames;
                for (var i = 0; i < f.Length / 2; i++) l[k++] = f[i * 2];
            }
            return (l, ms, start);
        }
    }

    private long FrameWallMs(int frame, long[] blockMs, int[] blockStart)
    {
        var b = Array.BinarySearch(blockStart, frame);
        if (b < 0) b = ~b - 1;
        return blockMs[Math.Max(0, b)];
    }

    /// <summary>Runs of frames at each DC level, in render order: (level, firstFrame, count).</summary>
    private static List<(short Level, int First, int Count)> Runs(float[] l)
    {
        var runs = new List<(short, int, int)>();
        short cur = short.MinValue; var first = 0;
        for (var i = 0; i <= l.Length; i++)
        {
            var v = i < l.Length ? (short)Math.Round(l[i] * 32768f) : short.MinValue;
            if (v != cur)
            {
                if (i > 0) runs.Add((cur, first, i - first));
                cur = v; first = i;
            }
        }
        return runs;
    }

    private void DumpTimeline(string title)
    {
        _o.WriteLine($"== {title}");
        lock (_events) foreach (var (ms, line) in _events) _o.WriteLine($"  {ms,7} ms  {line}");
    }

    private void DumpRuns(IEnumerable<(short Level, int First, int Count)> runs, long[] blockMs, int[] blockStart, int minFrames = 48)
    {
        foreach (var r in runs)
            if (r.Count >= minFrames)
                _o.WriteLine($"  run level={r.Level,6} first={r.First,8} frames={r.Count,7} ({r.Count * 1000.0 / Rate:F1} ms) wall={FrameWallMs(r.First, blockMs, blockStart)}..{FrameWallMs(r.First + r.Count - 1, blockMs, blockStart)} ms");
    }

    private static int FramesAt(List<(short Level, int First, int Count)> runs, short level) =>
        runs.Where(r => Math.Abs(r.Level - level) <= 2).Sum(r => r.Count);

    // ── experiments ──────────────────────────────────────────────

    // Off when the run turns it off, and on macOS, where the player never uses the engine
    // (VlcAudioPlayer.IsGaplessEnginePlatform): nothing reaches NullWavePlayer.Tap there.
    private static readonly bool EngineOff = Environment.GetEnvironmentVariable("NOCTIS_GAPLESS_ENGINE") == "0"
        || !VlcAudioPlayer.IsGaplessEnginePlatform(OperatingSystem.IsWindows(), OperatingSystem.IsLinux());

    private void StartLog(VlcAudioPlayer player, Func<int> current, Action onEnded, Action<string> onError)
    {
        player.TrackEnded += (_, _) => { Note($"TrackEnded (current={current()})"); onEnded(); };
        player.PlaybackError += (_, e) => { Note("PlaybackError " + e); onError(e); };
    }

    private int LogCount(string prefix)
    {
        lock (_events) return _events.Count(e => e.Line.StartsWith(prefix, StringComparison.Ordinal));
    }

    /// <summary>
    /// One track, nothing queued after it: the end event reaches the handler for the playing
    /// player, TrackEnded fires once, and not before the last frame was rendered.
    /// NOCTIS_GAPLESS_ENGINE=0 runs the classic (non-engine) path.
    /// </summary>
    [Fact]
    public void SingleTrack_EndTimeline()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var a = DcWav("a.wav", 3, 8000);
        using var player = NewPlayer();
        var ended = 0; string? error = null; long endedAt = -1;
        StartLog(player, () => 0, () => { if (Interlocked.Increment(ref ended) == 1) endedAt = _clock.ElapsedMilliseconds; }, e => error = e);
        Note("Play a");
        player.Play(a);
        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref ended) == 0 && sw.ElapsedMilliseconds < 10000) Thread.Sleep(10);
        Thread.Sleep(2500); // a second TrackEnded would land here
        player.Stop();

        var (l, ms, bs) = Rendered();
        var runs = Runs(l);
        DumpTimeline($"single track (engine={!EngineOff})");
        DumpRuns(runs, ms, bs);
        var aFrames = FramesAt(runs, 8000);
        var lastA = runs.Where(r => Math.Abs(r.Level - 8000) <= 2).Select(r => r.First + r.Count - 1).DefaultIfEmpty(-1).Max();
        var lastAWall = lastA >= 0 ? FrameWallMs(lastA, ms, bs) : -1;
        _o.WriteLine($"a frames={aFrames} of {3 * Rate}, last a frame wall={lastAWall} ms, TrackEnded x{ended} at {endedAt} ms, error={error ?? "none"}");
        Assert.Null(error);
        Assert.Equal(1, Volatile.Read(ref ended));
        Assert.True(LogCount("VLC.EndReached |") == 1, "the end event never reached the playing player's handler");
        Assert.Equal(0, LogCount("VLC.EndReached.IgnoredInactive"));
        if (!EngineOff)
        {
            Assert.True(aFrames >= 3 * Rate - 300, $"tail cut: {aFrames} frames");
            Assert.InRange(endedAt - lastAWall, 0, 700);
        }
    }

    public enum ChainMode { Staged, Unstaged }

    /// <summary>
    /// Tracks driven the way the view model drives a gapless queue: PrepareNext once the
    /// remaining time is under 8 s, Play(next) once it is under 0.5 s and the next track is
    /// staged (TryAdvanceForGapless). Unstaged (a prepare that failed, Exclusive Mode) nothing
    /// is prepared and the queue moves on at TrackEnded, as the view model now does: no frame
    /// of any track may be lost, and every track ends exactly once.
    /// </summary>
    [Theory]
    [InlineData(ChainMode.Staged, false)]
    [InlineData(ChainMode.Staged, true)]
    [InlineData(ChainMode.Unstaged, false)]
    public void GaplessChain_VmStyleAdvance(ChainMode mode, bool shortMiddle)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        Assert.SkipWhen(EngineOff, "engine harness");
        var secs = new[] { 3.0, shortMiddle ? 0.4 : 3.0, 3.0 };
        var levels = new short[] { 8000, -8000, 4000 };
        var files = new[] { DcWav("a.wav", secs[0], levels[0]), DcWav("b.wav", secs[1], levels[1]), DcWav("c.wav", secs[2], levels[2]) };
        var stage = mode == ChainMode.Staged;
        using var player = NewPlayer();
        player.SetGapless(true);
        var ended = 0; string? error = null;
        var current = 0; var prepared = -1; var advancing = 0;
        void Advance(int to, string why)
        {
            Note($"Advance -> {to} ({why})");
            Volatile.Write(ref current, to);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                player.Play(files[to]);
                Thread.Sleep(300);
                Volatile.Write(ref advancing, 0);
            });
        }
        StartLog(player, () => Volatile.Read(ref current), () =>
        {
            Interlocked.Increment(ref ended);
            var cur = Volatile.Read(ref current);
            if (cur < files.Length - 1 && Interlocked.CompareExchange(ref advancing, 1, 0) == 0)
                Advance(cur + 1, "TrackEnded");
        }, e => error = e);
        player.PositionChanged += (_, pos) =>
        {
            var cur = Volatile.Read(ref current);
            if (cur >= files.Length - 1 || Volatile.Read(ref advancing) != 0) return;
            var dur = player.Duration;
            if (dur <= TimeSpan.Zero) return;
            var remaining = dur - pos;
            if (stage && prepared != cur + 1 && remaining <= TimeSpan.FromSeconds(8))
            {
                prepared = cur + 1;
                Note($"PrepareNext {cur + 1} (remaining {remaining.TotalMilliseconds:F0} ms)");
                player.PrepareNext(files[cur + 1]);
            }
            if (stage && remaining <= TimeSpan.FromSeconds(0.5) && player.IsNextStaged(files[cur + 1]) &&
                Interlocked.CompareExchange(ref advancing, 1, 0) == 0)
                Advance(cur + 1, $"gapless, remaining {remaining.TotalMilliseconds:F0} ms");
        };
        Note("Play a");
        player.Play(files[0]);
        var sw = Stopwatch.StartNew();
        while (!(Volatile.Read(ref current) == files.Length - 1 && Volatile.Read(ref ended) >= (stage ? 1 : files.Length)) && sw.ElapsedMilliseconds < 20000)
            Thread.Sleep(10);
        Thread.Sleep(2500);
        player.Stop();

        var (l, ms, bs) = Rendered();
        var runs = Runs(l);
        DumpTimeline($"gapless chain, mode={mode}, shortMiddle={shortMiddle}");
        DumpRuns(runs, ms, bs);
        var deficits = new double[files.Length];
        for (var i = 0; i < files.Length; i++)
        {
            var want = (int)(secs[i] * Rate);
            var got = FramesAt(runs, levels[i]);
            deficits[i] = (want - got) * 1000.0 / Rate;
            _o.WriteLine($"file {i}: frames={got} of {want} (deficit {deficits[i]:F1} ms)");
        }
        // Silence between the first frame of the first track and the last frame of the last one.
        var first = runs.First(r => r.Level != 0).First;
        var last = runs.Last(r => r.Level != 0);
        var gaps = runs.Where(r => r.Level == 0 && r.First > first && r.First < last.First).Select(r => r.Count * 1000.0 / Rate).ToList();
        _o.WriteLine($"TrackEnded x{ended}, error={error ?? "none"}, longest gap={(gaps.Count == 0 ? 0 : gaps.Max()):F1} ms");
        Assert.Null(error);
        Assert.All(deficits, d => Assert.True(d <= 6.5, $"tail or head cut: {string.Join(", ", deficits.Select(x => x.ToString("F1")))} ms"));
        Assert.Equal(stage ? 1 : files.Length, Volatile.Read(ref ended));
        if (stage) Assert.True(gaps.Count == 0 || gaps.Max() < 2, $"seam gap {(gaps.Count == 0 ? 0 : gaps.Max()):F1} ms");
        else Assert.True(gaps.Count == 0 || gaps.Max() < 800, $"gap {(gaps.Count == 0 ? 0 : gaps.Max()):F1} ms");
    }

    /// <summary>A file LibVLC cannot play: does anything surface the error, or does playback wedge?</summary>
    [Theory]
    [InlineData("garbage.flac")]
    [InlineData("garbage.mp3")]
    public void UndecodableFile_SurfacesErrorOrEnds(string name)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var path = Path.Combine(_dir, name);
        var rnd = new Random(7);
        var junk = new byte[256 * 1024];
        rnd.NextBytes(junk);
        File.WriteAllBytes(path, junk);
        using var player = NewPlayer();
        var ended = 0; string? error = null;
        StartLog(player, () => 0, () => Interlocked.Increment(ref ended), e => error = e);
        Note("Play " + name);
        player.Play(path);
        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref ended) == 0 && error == null && sw.ElapsedMilliseconds < 30000) Thread.Sleep(10);
        var vlcState = ((MediaPlayer)typeof(VlcAudioPlayer).GetField("_player", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!).State;
        Thread.Sleep(1500);
        player.Stop();
        DumpTimeline("undecodable " + name);
        _o.WriteLine($"TrackEnded x{ended}, error={error ?? "none"}, vlcState={vlcState}, after {sw.ElapsedMilliseconds} ms");
        Assert.True(Volatile.Read(ref ended) > 0 || error != null, $"wedged: no TrackEnded and no PlaybackError (VLC state {vlcState})");
        Assert.True(Volatile.Read(ref ended) + (error != null ? 1 : 0) == 1, "ended and failed more than once");
    }

    /// <summary>
    /// macOS, where every track ends on the classic path: a file LibVLC reads but plays nothing
    /// of fails through PlaybackError (the view model's "can't play" notice), never as a song
    /// ending. It ended like a song 1.4 s in before, so the queue moved on without the notice.
    /// </summary>
    [Theory]
    [InlineData("garbage.flac")]
    [InlineData("garbage.mp3")]
    public void UndecodableFile_OnMac_FailsThroughPlaybackError(string name)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS classic path");
        var path = Path.Combine(_dir, name);
        var junk = new byte[256 * 1024];
        new Random(7).NextBytes(junk);
        File.WriteAllBytes(path, junk);
        using var player = NewPlayer();
        var ended = 0; string? error = null;
        StartLog(player, () => 0, () => Interlocked.Increment(ref ended), e => error = e);
        player.Play(path);
        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref ended) == 0 && error == null && sw.ElapsedMilliseconds < 10000) Thread.Sleep(10);
        Thread.Sleep(1500); // a TrackEnded after the error would land here
        player.Stop();
        DumpTimeline("undecodable on mac " + name);
        Assert.NotNull(error);
        Assert.Equal(0, Volatile.Read(ref ended));
    }

    /// <summary>The check above never fails a real song, even one that ends inside the stale-end window.</summary>
    [Theory]
    [InlineData(0.3)]
    [InlineData(2.0)]
    public void ShortSong_OnMac_StillEndsAsASong(double seconds)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS classic path");
        var a = DcWav("short.wav", seconds, 8000);
        using var player = NewPlayer();
        var ended = 0; string? error = null;
        StartLog(player, () => 0, () => Interlocked.Increment(ref ended), e => error = e);
        player.Play(a);
        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref ended) == 0 && error == null && sw.ElapsedMilliseconds < 10000) Thread.Sleep(10);
        Thread.Sleep(1500);
        player.Stop();
        DumpTimeline($"short song on mac {seconds} s");
        Assert.Null(error);
        Assert.Equal(1, Volatile.Read(ref ended));
    }

    /// <summary>
    /// A VLC error on the playing input reaches PlaybackError (the view model skips or stops on
    /// it). Driven through the handler the playing player's EncounteredError is wired to.
    /// </summary>
    [Fact]
    public void ErrorOnPlayingInput_RaisesPlaybackErrorOnce()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var a = DcWav("a.wav", 10, 8000);
        using var player = NewPlayer();
        var errors = 0; var ended = 0;
        StartLog(player, () => 0, () => Interlocked.Increment(ref ended), _ => Interlocked.Increment(ref errors));
        long heard = 0;
        player.PositionChanged += (_, p) => Interlocked.Exchange(ref heard, (long)p.TotalMilliseconds);
        player.Play(a);
        var sw = Stopwatch.StartNew();
        while (Interlocked.Read(ref heard) < 500 && sw.ElapsedMilliseconds < 10000) Thread.Sleep(10);

        var t = typeof(VlcAudioPlayer);
        var mp = (MediaPlayer)t.GetField("_player", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
        var table = t.GetField("_playerEvents", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
        var args = new object?[] { mp, null };
        Assert.True((bool)table.GetType().GetMethod("TryGetValue")!.Invoke(table, args)!, "no handlers attached to the playing player");
        var handlers = (Tuple<EventHandler<EventArgs>, EventHandler<EventArgs>>)args[1]!;
        // Raised the way LibVLCSharp raises it: the sender is its event manager, not the player.
        handlers.Item2(new object(), EventArgs.Empty);
        Thread.Sleep(1500);
        player.Stop();
        DumpTimeline("error on playing input");
        Assert.Equal(1, Volatile.Read(ref errors));
        Assert.Equal(0, Volatile.Read(ref ended));
    }

    /// <summary>
    /// The position timer's stall detector must not read its own intentional stop (a track
    /// change, a seek) as a stall: the field log had one after nearly every track start.
    /// </summary>
    [Fact]
    public void TimerRestartAfterIntentionalStop_IsNoStall()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var a = DcWav("a.wav", 6, 8000);
        var b = DcWav("b.wav", 6, -8000);
        using var player = NewPlayer();
        long heard = 0;
        player.PositionChanged += (_, p) => Interlocked.Exchange(ref heard, (long)p.TotalMilliseconds);
        player.Play(a);
        var sw = Stopwatch.StartNew();
        while (Interlocked.Read(ref heard) < 1000 && sw.ElapsedMilliseconds < 10000) Thread.Sleep(10);
        // A slow open, as with a large FLAC on a cold disk: the timer stays stopped through it.
        var timer = (System.Timers.Timer)typeof(VlcAudioPlayer).GetField("_positionTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(player)!;
        timer.Stop();
        Thread.Sleep(700);
        player.Play(b);
        Thread.Sleep(1500);
        player.Stop();
        DumpTimeline("timer restart");
        Assert.Equal(0, LogCount("PositionTimer.Stall"));
    }

    /// <summary>
    /// Where an in-place seek lands: the counter file tells the index of every rendered frame,
    /// so the first frame after the seek junction says how far past the target audio resumed.
    /// </summary>
    [Theory]
    [InlineData("wav")]
    [InlineData("flac")]
    public void Seek_LandingAccuracy(string kind)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        Assert.SkipWhen(EngineOff, "engine harness");
        var f = CounterWav("counter.wav", 40);
        if (kind == "flac")
        {
            var ffmpeg = new AudioConverterService(() => string.Empty, new MetadataService()).GetFfmpegPath();
            Assert.SkipWhen(ffmpeg == null, "no ffmpeg on this machine");
            var flac = Path.Combine(_dir, "counter.flac");
            var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var arg in new[] { "-y", "-v", "error", "-i", f, "-c:a", "flac", flac }) psi.ArgumentList.Add(arg);
            using (var p = Process.Start(psi)!) { p.StandardError.ReadToEnd(); p.WaitForExit(); }
            Assert.True(File.Exists(flac), "ffmpeg made no flac");
            f = flac;
        }
        using var player = NewPlayer();
        long heard = 0;
        player.PositionChanged += (_, p) => Interlocked.Exchange(ref heard, (long)p.TotalMilliseconds);
        player.Play(f);
        var sw = Stopwatch.StartNew();
        while (Interlocked.Read(ref heard) < 1500 && sw.ElapsedMilliseconds < 10000) Thread.Sleep(10);
        var targets = new[] { 10000L, 20000L, 15000L, 30000L, 25000L, 33371L };
        foreach (var t in targets)
        {
            Note($"Seek {t}");
            player.Seek(TimeSpan.FromMilliseconds(t));
            Thread.Sleep(1500);
        }
        player.Stop();
        DumpTimeline("seek landing " + kind);

        // Decode each rendered frame's index from L and R (only exact, unfaded frames decode).
        List<float[]> blocks;
        lock (_render) blocks = _render.Select(b => b.Frames).ToList();
        var idx = new List<long>();
        foreach (var b in blocks)
            for (var i = 0; i + 1 < b.Length; i += 2)
            {
                var lv = Math.Round(b[i] * 32768.0) + 15000;
                var rv = Math.Round(b[i + 1] * 32768.0) + 15000;
                var silent = Math.Abs(b[i]) < 1e-6f && Math.Abs(b[i + 1]) < 1e-6f;
                idx.Add(!silent && lv is >= 0 and < 30000 && rv is >= 0 and < 30000 ? (long)rv * 30000 + (long)lv : -1);
            }
        long prev = -2; var jumps = new List<(int At, long From, long To)>();
        for (var i = 0; i < idx.Count; i++)
        {
            if (idx[i] < 0 || idx[i] >= 40L * Rate) continue;
            if (prev >= 0 && idx[i] != prev + 1) jumps.Add((i, prev, idx[i]));
            prev = idx[i];
        }
        var k = 0;
        var late = new List<double>();
        foreach (var t in targets)
        {
            var j = jumps.Skip(k).FirstOrDefault(x => Math.Abs(x.To * 1000.0 / Rate - t) < 1000);
            if (j == default) { _o.WriteLine($"target {t}: no landing found"); continue; }
            k = jumps.IndexOf(j) + 1;
            late.Add(j.To * 1000.0 / Rate - t);
            _o.WriteLine($"target {t} ms: first decoded frame {j.To * 1000.0 / Rate:F1} ms, late by {j.To * 1000.0 / Rate - t:F1} ms");
        }
        _o.WriteLine($"buffer-too-late drops: {LogCount("vlc Warning main: buffer too late")}");
        Assert.Equal(targets.Length, late.Count);
    }
    /// <summary>
    /// "A random-data MP3 hung 8 s before failing" (seen once, 11-29): many random files,
    /// time from Play to the outcome. Explicit only (NOCTIS_EOT_GARBAGE=1).
    /// </summary>
    [Fact]
    public void GarbageMp3_TimeToOutcome()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        Assert.SkipUnless(Environment.GetEnvironmentVariable("NOCTIS_EOT_GARBAGE") == "1", "set NOCTIS_EOT_GARBAGE=1");
        using var player = NewPlayer();
        var outcome = new System.Collections.Concurrent.ConcurrentQueue<string>();
        player.TrackEnded += (_, _) => outcome.Enqueue("TrackEnded");
        player.PlaybackError += (_, e) => outcome.Enqueue("PlaybackError: " + e);
        var times = new List<long>();
        for (var i = 0; i < 24; i++)
        {
            var path = Path.Combine(_dir, $"g{i}.mp3");
            var junk = new byte[(i % 4 + 1) * 128 * 1024];
            new Random(i).NextBytes(junk);
            if (i == 7) new Random(7).NextBytes(junk = new byte[256 * 1024]); // the file seen hanging once
            File.WriteAllBytes(path, junk);
            while (outcome.TryDequeue(out _)) { }
            var sw = Stopwatch.StartNew();
            player.Play(path);
            string? got = null;
            while (sw.ElapsedMilliseconds < 20000 && !outcome.TryDequeue(out got)) Thread.Sleep(5);
            times.Add(sw.ElapsedMilliseconds);
            _o.WriteLine($"g{i}.mp3 ({junk.Length / 1024} KB): {got ?? "nothing"} after {sw.ElapsedMilliseconds} ms");
            player.Stop();
            Thread.Sleep(200);
        }
        _o.WriteLine($"median {times.OrderBy(x => x).ElementAt(times.Count / 2)} ms, worst {times.Max()} ms");
    }

    /// <summary>
    /// Seek landing per format (lead tasks R2 / seek trim, 11-29). Lossless files carry a
    /// staircase (every millisecond one constant level pair, L = ms mod 20000, R = ms / 20000,
    /// offset), so the first exact frame after each seek junction names its millisecond; lossy
    /// files carry seeded noise, and the audio after the junction is located in an ffmpeg
    /// decode of the same file by correlation. Seeks: seven mid-file targets, one near the
    /// start (the Seek.Restart reopen path), one near the end, and a rapid burst of three
    /// (only the last one lands). Explicit: NOCTIS_AOUT=dummy.
    /// </summary>
    [Theory]
    [InlineData("flac", 44100, 16)]
    [InlineData("flac", 48000, 16)]
    [InlineData("flac", 96000, 24)]
    [InlineData("flac", 192000, 24)]
    [InlineData("wav", 44100, 16)]
    [InlineData("wav", 48000, 16)]
    [InlineData("alac", 44100, 16)]
    [InlineData("alac", 48000, 16)]
    [InlineData("mp3", 48000, 16)]
    [InlineData("aac", 48000, 16)]
    [InlineData("opus", 48000, 16)]
    public void Seek_Landing(string codec, int rate, int bits)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        Assert.SkipWhen(EngineOff, "engine harness");
        var ffmpeg = new AudioConverterService(() => string.Empty, new MetadataService()).GetFfmpegPath();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on this machine");
        var lossy = codec is "mp3" or "aac" or "opus";
        const int Seconds = 40;
        var frames = Seconds * rate;
        var src = new short[frames * 2];
        var noise = new Random(1234);
        for (var n = 0; n < frames; n++)
        {
            if (lossy)
            {
                var v = (short)((noise.NextDouble() * 2 - 1) * 9000);
                src[2 * n] = v; src[2 * n + 1] = v;
            }
            else
            {
                var ms = (int)((long)n * 1000 / rate);
                src[2 * n] = (short)(ms % 20000 - 10000);
                src[2 * n + 1] = (short)(ms / 20000 * 1000 - 10000);
            }
        }
        var wav = Path.Combine(_dir, $"src{codec}{rate}.wav");
        using (var w = new WaveFileWriter(wav, new WaveFormat(rate, 16, 2)))
        {
            var bytes = new byte[src.Length * 2];
            Buffer.BlockCopy(src, 0, bytes, 0, bytes.Length);
            w.Write(bytes, 0, bytes.Length);
        }
        string Ff(params string[] a)
        {
            var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var x in a) psi.ArgumentList.Add(x);
            using var p = Process.Start(psi)!;
            var err = p.StandardError.ReadToEnd();
            p.WaitForExit();
            return err;
        }
        var file = codec switch
        {
            "wav" => wav,
            "flac" => Path.Combine(_dir, $"s{rate}.flac"),
            "alac" => Path.Combine(_dir, $"s{rate}a.m4a"),
            "mp3" => Path.Combine(_dir, "s.mp3"),
            "aac" => Path.Combine(_dir, "s.m4a"),
            _ => Path.Combine(_dir, "s.opus"),
        };
        var enc = codec switch
        {
            "flac" => new[] { "-c:a", "flac", "-sample_fmt", bits == 24 ? "s32" : "s16" },
            "alac" => new[] { "-c:a", "alac" },
            "mp3" => new[] { "-c:a", "libmp3lame", "-b:a", "320k" },
            "aac" => new[] { "-c:a", "aac", "-b:a", "256k" },
            "opus" => new[] { "-c:a", "libopus", "-b:a", "256k" },
            _ => Array.Empty<string>(),
        };
        if (codec != "wav")
        {
            var err = Ff(new[] { "-y", "-v", "error", "-i", wav }.Concat(enc).Append(file).ToArray());
            Assert.True(File.Exists(file), "ffmpeg: " + err);
        }
        // Lossy reference: what a gapless-correct decoder makes of the file (priming removed).
        short[]? reference = null;
        if (lossy)
        {
            var refWav = Path.Combine(_dir, "ref.wav");
            Ff("-y", "-v", "error", "-i", file, "-ac", "2", "-ar", rate.ToString(), "-c:a", "pcm_s16le", refWav);
            using var r = new WaveFileReader(refWav);
            var b = new byte[r.Length];
            var got = r.Read(b, 0, b.Length);
            reference = new short[got / 4];
            for (var i = 0; i < reference.Length; i++) reference[i] = BitConverter.ToInt16(b, i * 4);
        }

        using var player = NewPlayer();
        long heard = 0;
        player.PositionChanged += (_, pos) => Interlocked.Exchange(ref heard, (long)pos.TotalMilliseconds);
        player.Play(file);
        var sw = Stopwatch.StartNew();
        while (Interlocked.Read(ref heard) < 1500 && sw.ElapsedMilliseconds < 10000) Thread.Sleep(10);
        var plan = new List<(long Target, bool Measure, int WaitMs)>
        {
            (10000, true, 1200), (20000, true, 1200), (15000, true, 1200), (30000, true, 1200),
            (25000, true, 1200), (33371, true, 1200), (12345, true, 1200),
            (300, true, 1500),          // near the start: Seek.Restart (reopen at :start-time)
            (Seconds * 1000 - 1600, true, 900), // near the end
            (21000, false, 50), (22000, false, 50), (23000, true, 1200), // a burst: only the last lands
        };
        var seekWall = new List<(long Wall, long Target, bool Measure)>();
        var reported = new List<(long Target, long ReportedAfter)>();
        foreach (var (target, measure, wait) in plan)
        {
            seekWall.Add((_clock.ElapsedMilliseconds, target, measure));
            Note($"Seek {target}");
            player.Seek(TimeSpan.FromMilliseconds(target));
            Thread.Sleep(wait);
            if (measure) reported.Add((target, Interlocked.Read(ref heard)));
        }
        player.Stop();
        DumpTimeline($"seek landing {codec} {rate}/{bits}");

        var (l, blockMs, blockStart) = Rendered();
        float[] r2;
        lock (_render)
        {
            var list = new List<float>();
            foreach (var b in _render) for (var i = 1; i < b.Frames.Length; i += 2) list.Add(b.Frames[i]);
            r2 = list.ToArray();
        }
        int FirstFrameAfter(long wall)
        {
            var b = Array.FindIndex(blockMs, ms => ms >= wall);
            return b < 0 ? l.Length : blockStart[b];
        }
        var results = new List<double>();
        var latencies = new List<long>();
        var outRate = 48000; // the null sink's rate; rendered frames are at it
        for (var s = 0; s < seekWall.Count; s++)
        {
            var (wall, target, measure) = seekWall[s];
            if (!measure) continue;
            var from = FirstFrameAfter(wall);
            var until = s + 1 < seekWall.Count ? FirstFrameAfter(seekWall[s + 1].Wall) : l.Length;
            double landingMs;
            int j;
            if (!lossy)
            {
                // The first frame of a step near the target names its millisecond exactly; the
                // junction is the quietest frame in the 60 ms before it (the declick dip).
                var k = -1; var m = -1;
                for (var i = Math.Max(1, from); i < until; i++)
                {
                    double lv = l[i] * 32768.0, rv = r2[i] * 32768.0;
                    var lr = Math.Round(lv); var rr = Math.Round(rv);
                    if (Math.Abs(lv - lr) > 0.3 || Math.Abs(rv - rr) > 0.3) continue;
                    var hi = (int)rr + 10000;
                    if (hi % 1000 != 0 || lr < -10000 || lr >= 10000) continue;
                    var idx = hi / 1000 * 20000 + (int)lr + 10000;
                    if (Math.Abs(idx - target) > 400) continue;
                    if (Math.Abs(l[i - 1] * 32768.0 - lr) < 0.3) continue; // not the first frame of its step
                    k = i; m = idx; break;
                }
                if (k < 0) { _o.WriteLine($"{codec} {rate}: target {target}: no step found"); continue; }
                j = k; var quietest = double.MaxValue;
                for (var i = k; i > Math.Max(from, k - outRate * 60 / 1000); i--)
                {
                    var a2 = Math.Abs(l[i]) + Math.Abs(r2[i]);
                    if (a2 < quietest) { quietest = a2; j = i + 1; }
                }
                while (j < k && l[j] == 0f && r2[j] == 0f) j++;
                landingMs = m - (k - j) * 1000.0 / outRate;
            }
            else
            {
                // The declick dip: the quietest 2 ms of the first 400 ms after the seek (noise
                // never stays that quiet), then its quietest frame; the new audio follows it.
                var w = outRate / 500;
                var bestStart = -1; var bestE = double.MaxValue;
                for (var i = from; i + w < Math.Min(until, from + outRate * 4 / 10); i += w / 2)
                {
                    double e = 0;
                    for (var q = i; q < i + w; q++) e += l[q] * l[q] + r2[q] * r2[q];
                    if (e < bestE) { bestE = e; bestStart = i; }
                }
                if (bestStart < 0) { _o.WriteLine($"{codec} {rate}: target {target}: no junction"); continue; }
                j = bestStart; var quietest = double.MaxValue;
                for (var i = bestStart; i < bestStart + w; i++)
                {
                    var a2 = Math.Abs(l[i]) + Math.Abs(r2[i]);
                    if (a2 < quietest) { quietest = a2; j = i + 1; }
                }
                while (j < until && l[j] == 0f && r2[j] == 0f) j++;
                const int Win = 2048;
                var start = j + outRate * 15 / 1000;
                if (start + Win > l.Length) { _o.WriteLine($"{codec}: target {target}: window past the end"); continue; }
                var best = double.MinValue; var bestP = -1;
                var center = (int)(target * rate / 1000);
                for (var p = Math.Max(0, center - rate * 400 / 1000); p < Math.Min(reference!.Length - Win, center + rate * 400 / 1000); p++)
                {
                    double acc = 0, e = 0;
                    for (var i = 0; i < Win; i += 2) { var rv = reference[p + i] / 32768.0; acc += l[start + i] * rv; e += rv * rv; }
                    var score = acc / Math.Sqrt(e + 1e-9);
                    if (score > best) { best = score; bestP = p; }
                }
                landingMs = (bestP - (start - j)) * 1000.0 / rate;
            }
            results.Add(landingMs - target);
            var latency = FrameWallMs(j, blockMs, blockStart) - wall;
            latencies.Add(latency);
            _o.WriteLine($"{codec} {rate}/{bits}: target {target} ms -> audio from {landingMs:F1} ms (off by {landingMs - target:F1} ms), new audio rendered {latency} ms after the seek call");
        }
        foreach (var (t, rep) in reported)
            _o.WriteLine($"{codec} {rate}/{bits}: target {t} ms -> reported position {rep} ms after the wait");
        _o.WriteLine($"{codec} {rate}/{bits}: off by min {results.DefaultIfEmpty(double.NaN).Min():F1} max {results.DefaultIfEmpty(double.NaN).Max():F1} ms over {results.Count} seeks, seek-to-audio median {latencies.OrderBy(x => x).ElementAtOrDefault(latencies.Count / 2)} max {latencies.DefaultIfEmpty(0).Max()} ms (render-block resolution 10 ms), buffer-too-late drops {LogCount("vlc Warning main: buffer too late")}, desync={Environment.GetEnvironmentVariable("NOCTIS_AUDIO_DESYNC") ?? "-"}");
        Assert.Equal(plan.Count(p => p.Measure), results.Count);
        // The reported position after each wait is the target plus about the wait (never 0:00).
        foreach (var (t, rep) in reported)
            Assert.True(rep >= t && rep < t + 2500, $"after a seek to {t} ms the position read {rep} ms");
    }

    /// <summary>
    /// Seek near the end of a FLAC track, then the gapless handoff to the next one (lead task:
    /// gapless must stay untouched by the seek trim). The tail after the seek must be exactly
    /// the rest of the track, the seam to the next track gapless, and the queue ends once.
    /// </summary>
    [Fact]
    public void FlacSeekNearEnd_ThenGaplessHandoff()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        Assert.SkipWhen(EngineOff, "engine harness");
        var ffmpeg = new AudioConverterService(() => string.Empty, new MetadataService()).GetFfmpegPath();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on this machine");
        string Flac(string name, double secs, short level)
        {
            var wav = DcWav(name + ".wav", secs, level);
            var flac = Path.Combine(_dir, name + ".flac");
            var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var a in new[] { "-y", "-v", "error", "-i", wav, "-c:a", "flac", flac }) psi.ArgumentList.Add(a);
            using (var p = Process.Start(psi)!) { p.StandardError.ReadToEnd(); p.WaitForExit(); }
            return flac;
        }
        var a = Flac("a", 6, 8000);
        var b = Flac("b", 3, -8000);
        using var player = NewPlayer();
        player.SetGapless(true);
        var ended = 0; string? error = null; var current = 0; var prepared = false; var advanced = 0; var seeked = 0;
        StartLog(player, () => Volatile.Read(ref current), () => Interlocked.Increment(ref ended), e => error = e);
        const long SeekTo = 4500; // 1.5 s before the end
        player.PositionChanged += (_, pos) =>
        {
            if (Volatile.Read(ref current) != 0) return;
            if (pos > TimeSpan.FromSeconds(1) && Interlocked.CompareExchange(ref seeked, 1, 0) == 0)
            {
                Note($"Seek {SeekTo}");
                ThreadPool.QueueUserWorkItem(_ => player.Seek(TimeSpan.FromMilliseconds(SeekTo)));
                return;
            }
            if (Volatile.Read(ref seeked) == 0 || pos < TimeSpan.FromMilliseconds(SeekTo)) return;
            var remaining = player.Duration - pos;
            if (!prepared && remaining <= TimeSpan.FromSeconds(8))
            {
                prepared = true;
                Note("PrepareNext b");
                player.PrepareNext(b);
            }
            if (remaining <= TimeSpan.FromSeconds(0.5) && player.IsNextStaged(b) && Interlocked.CompareExchange(ref advanced, 1, 0) == 0)
            {
                Note($"Advance -> b (remaining {remaining.TotalMilliseconds:F0} ms)");
                Volatile.Write(ref current, 1);
                ThreadPool.QueueUserWorkItem(_ => player.Play(b));
            }
        };
        Note("Play a");
        player.Play(a);
        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref ended) == 0 && sw.ElapsedMilliseconds < 20000) Thread.Sleep(10);
        Thread.Sleep(2000);
        player.Stop();

        var (l, ms, bs) = Rendered();
        var runs = Runs(l);
        DumpTimeline("flac seek near end, then handoff");
        DumpRuns(runs, ms, bs);
        // a's frames after the seek: the last run of a's level before b's first run.
        var bFirst = runs.FindIndex(r => Math.Abs(r.Level - (-8000)) <= 2 && r.Count > 1000);
        var aTail = bFirst > 0 ? runs.Take(bFirst).Last(r => Math.Abs(r.Level - 8000) <= 2) : default;
        var tailMs = aTail.Count * 1000.0 / Rate;
        var seamGap = bFirst > 0 ? (runs[bFirst].First - (aTail.First + aTail.Count)) * 1000.0 / Rate : double.NaN;
        var bMs = FramesAt(runs, -8000) * 1000.0 / Rate;
        _o.WriteLine($"a after the seek: {tailMs:F1} ms (want {6000 - SeekTo} ms minus the 5 ms fade-in), seam gap {seamGap:F2} ms, b {bMs:F1} ms of 3000, TrackEnded x{ended}, error={error ?? "none"}");
        Assert.Null(error);
        Assert.InRange(tailMs, 6000 - SeekTo - 7, 6000 - SeekTo + 1);
        Assert.InRange(seamGap, -0.01, 0.1);
        Assert.InRange(bMs, 2999, 3001);
        Assert.Equal(1, Volatile.Read(ref ended));
    }

    /// <summary>A FLAC of <paramref name="wav"/>; <paramref name="streamed"/>: written to a pipe, so its
    /// header never gets the length (total samples 0, as a streaming encoder leaves it).</summary>
    private string FlacOf(string wav, string name, bool streamed = false)
    {
        var ffmpeg = new AudioConverterService(() => string.Empty, new MetadataService()).GetFfmpegPath();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on this machine");
        var flac = Path.Combine(_dir, name);
        var psi = new ProcessStartInfo(ffmpeg!) { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = streamed, CreateNoWindow = true };
        foreach (var x in new[] { "-y", "-v", "error", "-i", wav, "-c:a", "flac" }.Concat(streamed ? new[] { "-f", "flac", "pipe:1" } : new[] { flac }))
            psi.ArgumentList.Add(x);
        using (var p = Process.Start(psi)!)
        {
            var err = p.StandardError.ReadToEndAsync();
            if (streamed)
                using (var f = File.Create(flac)) p.StandardOutput.BaseStream.CopyTo(f);
            p.WaitForExit();
            _ = err.Result;
        }
        Assert.True(File.Exists(flac) && new FileInfo(flac).Length > 1000, "ffmpeg made no " + name);
        return flac;
    }

    /// <summary>
    /// Field log 12-21 (official 1.8.0, "the audio cut off"): the next song was staged 137 s
    /// before the seam. Its decoder runs in real time about 2 s ahead of its own clock, so after
    /// ~18 s its 20 s ring was full; every block after that waited 2 s on the full ring, was
    /// dropped, and VLC dropped the ~1.9 s that had gone late meanwhile (WriteDropped + PtsGap +
    /// "buffer too late" every 2 s). At the seam the listener got the first 20 s of the song and
    /// then audio from much later in it. The next song is a frame counter here: every frame of
    /// it must be heard, in order, once, however early it was staged.
    /// </summary>
    [Fact]
    public void StagedLongBeforeTheSeam_NextSongLosesNothing()
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        Assert.SkipWhen(EngineOff, "engine harness");
        const double ASecs = 27, BSecs = 24;
        var a = DcWav("a.wav", ASecs, 8000);
        var b = CounterWav("b.wav", BSecs);
        using var player = NewPlayer();
        player.SetGapless(true);
        var ended = 0; string? error = null; var current = 0; var prepared = 0; var advanced = 0;
        StartLog(player, () => Volatile.Read(ref current), () => Interlocked.Increment(ref ended), e => error = e);
        player.PositionChanged += (_, pos) =>
        {
            if (Volatile.Read(ref current) != 0) return;
            if (pos > TimeSpan.FromSeconds(1) && Interlocked.CompareExchange(ref prepared, 1, 0) == 0)
            {
                Note($"PrepareNext b at {pos.TotalMilliseconds:F0} ms");
                player.PrepareNext(b);
                return;
            }
            var dur = player.Duration;
            if (dur <= TimeSpan.Zero) return;
            var remaining = dur - pos;
            if (remaining <= TimeSpan.FromSeconds(0.5) && player.IsNextStaged(b) && Interlocked.CompareExchange(ref advanced, 1, 0) == 0)
            {
                Note($"Advance -> b (remaining {remaining.TotalMilliseconds:F0} ms)");
                Volatile.Write(ref current, 1);
                ThreadPool.QueueUserWorkItem(_ => player.Play(b));
            }
        };
        Note("Play a");
        player.Play(a);
        var sw = Stopwatch.StartNew();
        while (Volatile.Read(ref ended) == 0 && sw.ElapsedMilliseconds < (ASecs + BSecs + 20) * 1000) Thread.Sleep(20);
        Thread.Sleep(1500);
        player.Stop();

        var (l, ms, bs) = Rendered();
        float[] r;
        lock (_render)
        {
            var list = new List<float>(l.Length);
            foreach (var blk in _render) for (var i = 1; i < blk.Frames.Length; i += 2) list.Add(blk.Frames[i]);
            r = list.ToArray();
        }
        DumpTimeline("staged long before the seam");
        // a is one long run at its level; b's counter never holds a level for two frames.
        var aRun = Runs(l).Last(x => Math.Abs(x.Level - 8000) <= 2 && x.Count > Rate);
        var lastA = aRun.First + aRun.Count - 1;
        // b's frames: each names its index (see CounterWav).
        var jumps = new List<(int At, long From, long To)>();
        long prev = -1, maxIdx = -1; var bFrames = 0;
        // Up to b's last frame: what follows it is the end's 5 ms declick ramp, not b.
        for (var i = lastA + 1; i < l.Length && prev != (long)(BSecs * Rate) - 1; i++)
        {
            double lv = l[i] * 32768.0, rv = r[i] * 32768.0;
            if (lv == 0 && rv == 0) continue;
            var idx = (long)(Math.Round(rv) + 15000) * 30000 + (long)(Math.Round(lv) + 15000);
            bFrames++;
            if (prev >= 0 && idx != prev + 1) jumps.Add((i, prev, idx));
            prev = idx;
            maxIdx = Math.Max(maxIdx, idx);
        }
        foreach (var j in jumps.Take(20))
            _o.WriteLine($"  jump at render frame {j.At}: {j.From} -> {j.To} ({(j.To - j.From - 1) * 1000.0 / Rate:F1} ms)");
        _o.WriteLine($"b frames heard={bFrames} of {(int)(BSecs * Rate)}, jumps={jumps.Count}, last index={maxIdx}, " +
                     $"WriteDropped lines={LogCount("GaplessEngine.WriteDropped")}, buffer-too-late={LogCount("vlc Warning main: buffer too late")}, " +
                     $"TrackEnded x{ended}, error={error ?? "none"}");
        Assert.Null(error);
        Assert.True(jumps.Count == 0, $"b skipped: {jumps.Count} jumps, first {(jumps.Count == 0 ? "" : $"{jumps[0].From} -> {jumps[0].To}")}");
        Assert.InRange(bFrames, (int)(BSecs * Rate) - 300, (int)(BSecs * Rate));
    }

    /// <summary>
    /// The same field log: the restored song (resumed at 19.8 s) staged its successor a second
    /// after it started. Opened at a position, the engine reported a length of what the ring had
    /// delivered plus 2 s while VLC did not know the length yet, so the view model read the song
    /// as ending in a few seconds. No tick may report a length shorter than the file.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResumedAtAPosition_NeverReportsAShortLength(bool streamedFlac)
    {
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        Assert.SkipWhen(EngineOff, "engine harness");
        const int Secs = 60;
        var flac = FlacOf(DcWav("long.wav", Secs, 8000), "long.flac", streamedFlac);
        using var player = NewPlayer();
        player.SetGapless(true);
        var ticks = new List<(long Wall, long Pos, long Len)>();
        long playAt = 0;
        player.PositionChanged += (_, pos) =>
        {
            var len = (long)player.Duration.TotalMilliseconds;
            lock (ticks) ticks.Add((_clock.ElapsedMilliseconds - Volatile.Read(ref playAt), (long)pos.TotalMilliseconds, len));
        };
        player.PendingSeekMs = 19790;
        Volatile.Write(ref playAt, _clock.ElapsedMilliseconds);
        player.Play(flac);
        Thread.Sleep(3000);
        player.Stop();
        List<(long Wall, long Pos, long Len)> seen;
        lock (ticks) seen = ticks.ToList();
        foreach (var t in seen.Take(40))
            _o.WriteLine($"  +{t.Wall,5} ms  pos={t.Pos,6}  length={t.Len,6}");
        var shortTicks = seen.Where(t => t.Len > 0 && t.Len < (Secs - 1) * 1000).ToList();
        Assert.NotEmpty(seen);
        Assert.True(shortTicks.Count == 0,
            $"{shortTicks.Count} ticks reported a short length, first +{shortTicks.FirstOrDefault().Wall} ms: length={shortTicks.FirstOrDefault().Len} at pos={shortTicks.FirstOrDefault().Pos}");
    }
}
