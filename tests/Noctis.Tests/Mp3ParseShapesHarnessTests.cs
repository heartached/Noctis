using System.Diagnostics;
using System.Reflection;
using LibVLCSharp.Shared;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Evidence harness for "Skipping track bug" (Discord, 12-05): an MP3 that exists and was read
/// was skipped at once with "Could not parse". For every .mp3 in <c>NOCTIS_PARSE_SHAPES</c> it
/// reports (1) the pre-parse status on the app's own LibVLC instance (forced avformat demuxer),
/// also with the demuxer the play then uses; (2) whether LibVLC plays the file when the parse
/// result is ignored; (3) what the app's real open path does with it: plays, or reports an
/// error. No device behind it (NOCTIS_AOUT=dummy). Explicit only.
/// </summary>
public class Mp3ParseShapesHarnessTests
{
    private readonly ITestOutputHelper _o;
    public Mp3ParseShapesHarnessTests(ITestOutputHelper o) => _o = o;

    [Fact]
    public void Shapes_ParseStatus_RawPlay_AndAppOpen()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_PARSE_SHAPES");
        Assert.SkipWhen(string.IsNullOrEmpty(dir) || !Directory.Exists(dir), "set NOCTIS_PARSE_SHAPES");
        Assert.SkipUnless(NullWavePlayer.SilentMode, "needs NOCTIS_AOUT=dummy for the test run");
        var only = Environment.GetEnvironmentVariable("NOCTIS_PARSE_SHAPES_ONLY");

        using var player = new VlcAudioPlayer();
        var lib = (LibVLC)typeof(VlcAudioPlayer).GetField("_libVlc", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(player)!;
        var appLines = new List<string>();
        DebugLogger.IsEnabled = true;
        DebugLogger.EntryAdded += en =>
        {
            if (en.Category != DebugLogger.Category.Playback) return;
            lock (appLines) appLines.Add($"{en.Action} | {en.Metadata}");
        };
        long heard = 0;
        string? error = null;
        var ended = 0;
        TimeSpan resolved = default;
        player.PositionChanged += (_, p) => Interlocked.Exchange(ref heard, (long)p.TotalMilliseconds);
        player.PlaybackError += (_, e) => error = e;
        player.TrackEnded += (_, _) => Interlocked.Increment(ref ended);
        player.DurationResolved += (_, d) => resolved = d;

        _o.WriteLine("file | parse(app) ms | parse(:demux=es) | parse(:demux=any) | raw play (avformat) | raw play (any) | app open");
        foreach (var path in Directory.GetFiles(dir!, "*.mp3").OrderBy(p => p, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(path);
            if (!string.IsNullOrEmpty(only) && !name.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
            var vlcLines = new List<string>();
            EventHandler<LogEventArgs> onLog = (_, e) =>
            {
                if (e.Level < LogLevel.Warning) return;
                lock (vlcLines) if (vlcLines.Count < 8) vlcLines.Add($"{e.Level} {e.Module}: {e.Message}");
            };
            lib.Log += onLog;
            var (pApp, msApp) = ParseWith(lib, path, null);
            lib.Log -= onLog;
            if (pApp != MediaParsedStatus.Done)
                lock (vlcLines) foreach (var l in vlcLines) _o.WriteLine($"    vlc during parse of {name}: {l}");
            var (pEs, _) = ParseWith(lib, path, ":demux=es");
            var (pAny, _) = ParseWith(lib, path, ":demux=any");
            var rawAv = RawPlay(lib, path, null);
            var rawAny = RawPlay(lib, path, ":demux=any");

            Interlocked.Exchange(ref heard, 0);
            error = null;
            resolved = default;
            lock (appLines) appLines.Clear();
            var sw = Stopwatch.StartNew();
            player.Play(path);
            while (Interlocked.Read(ref heard) < 1000 && error == null && sw.ElapsedMilliseconds < 8000) Thread.Sleep(20);
            var app = error != null ? $"ERROR after {sw.ElapsedMilliseconds} ms: {error}"
                : Interlocked.Read(ref heard) >= 1000 ? $"plays (first second after {sw.ElapsedMilliseconds} ms, length {player.Duration.TotalSeconds:0.0} s)"
                : $"silent after {sw.ElapsedMilliseconds} ms";
            player.Stop();
            Thread.Sleep(150);
            _o.WriteLine($"{name} | {pApp} {msApp} | {pEs} | {pAny} | {rawAv} | {rawAny} | {app}");
            lock (appLines)
                foreach (var l in appLines.Where(l => l.StartsWith("Parse", StringComparison.Ordinal) || l.StartsWith("Open", StringComparison.Ordinal) || l.StartsWith("Mp3.", StringComparison.Ordinal)))
                    _o.WriteLine("    app " + l);
        }
    }

    private static (MediaParsedStatus, long) ParseWith(LibVLC lib, string path, string? option)
    {
        using var m = new Media(lib, path, FromType.FromPath);
        if (option != null) m.AddOption(option);
        var sw = Stopwatch.StartNew();
        var st = m.Parse(MediaParseOptions.ParseLocal, timeout: 8000).GetAwaiter().GetResult();
        return (st, sw.ElapsedMilliseconds);
    }

    private static string RawPlay(LibVLC lib, string path, string? option)
    {
        using var m = new Media(lib, path, FromType.FromPath);
        if (option != null) m.AddOption(option);
        using var mp = new MediaPlayer(lib) { Volume = 0 };
        var err = false;
        mp.EncounteredError += (_, _) => err = true;
        mp.Play(m);
        var sw = Stopwatch.StartNew();
        while (mp.Time < 1000 && !err && sw.ElapsedMilliseconds < 5000) Thread.Sleep(20);
        var r = err ? "error" : mp.Time >= 1000 ? $"plays (len {mp.Length / 1000.0:0.0} s)" : $"no ({mp.State})";
        mp.Stop();
        return r;
    }
}
