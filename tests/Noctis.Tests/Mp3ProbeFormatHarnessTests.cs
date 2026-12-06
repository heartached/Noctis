using System.Diagnostics;
using LibVLCSharp.Shared;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Evidence harness for "Skipping track bug" (Discord, 12-05), second day: which format
/// LibVLC's avformat demuxer guesses for each file under the app's forced
/// <c>--demux=avformat</c>, and whether the pre-parse then ends Done. VLC probes only the
/// first 2261 bytes after the ID3 tag (avformat demux.c), so a file whose first audio frames
/// look like little MP3 can lose to (or tie with) another FFmpeg format. For every .mp3 in
/// <c>NOCTIS_PARSE_SHAPES</c>: the probe result (a verbose LibVLC with the app's demux flag),
/// the parse status, and the same parse with the forced demuxer lifted per media
/// (<c>:demux=any</c>). Explicit only; no device behind it.
/// </summary>
public class Mp3ProbeFormatHarnessTests
{
    private readonly ITestOutputHelper _o;
    public Mp3ProbeFormatHarnessTests(ITestOutputHelper o) => _o = o;

    [Fact]
    public void Shapes_ProbedFormat_AndParseStatus()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_PARSE_SHAPES");
        Assert.SkipWhen(string.IsNullOrEmpty(dir) || !Directory.Exists(dir), "set NOCTIS_PARSE_SHAPES");
        var only = Environment.GetEnvironmentVariable("NOCTIS_PARSE_SHAPES_ONLY");
        var pattern = Environment.GetEnvironmentVariable("NOCTIS_PARSE_SHAPES_GLOB") ?? "*.mp3";

        Core.Initialize();
        using var lib = new LibVLC("--no-video", "--demux=avformat", "--verbose=2", "--aout=dummy");
        var lines = new List<string>();
        var capture = false;
        lib.Log += (_, e) =>
        {
            if (!Volatile.Read(ref capture)) return;
            var m = e.Message ?? "";
            lock (lines) if (lines.Count < 400) lines.Add($"{e.Level} {e.Module}: {m}");
        };

        var dump = Environment.GetEnvironmentVariable("NOCTIS_PROBE_DUMP") == "1";
        // Many files: parse only, and the open (for the guessed format) only for a parse not Done.
        var fast = Environment.GetEnvironmentVariable("NOCTIS_PROBE_FAST") == "1";
        int total = 0, failed = 0;
        var formats = new Dictionary<string, int>();
        _o.WriteLine("file | format | parse(avformat) | parse(:demux=any) | open (avformat)");
        foreach (var path in Directory.GetFiles(dir!, pattern).OrderBy(p => p, StringComparer.Ordinal))
        {
            var name = Path.GetFileName(path);
            if (!string.IsNullOrEmpty(only) && !name.Contains(only, StringComparison.OrdinalIgnoreCase)) continue;
            var (p, ms, audio) = Parse(lib, path, null);
            if (fast && p == MediaParsedStatus.Done && audio > 0)
            {
                total++;
                continue;
            }
            // A pre-parse input is created quiet (VLC input.c: OBJECT_FLAGS_QUIET), so it logs
            // nothing: the guess is read from a real (silent) open of the same file.
            lock (lines) lines.Clear();
            Volatile.Write(ref capture, true);
            var opened = Open(lib, path);
            Volatile.Write(ref capture, false);
            string format;
            lock (lines)
            {
                var det = lines.FirstOrDefault(l => l.Contains("detected format: ", StringComparison.Ordinal));
                format = det != null ? det[(det.IndexOf("detected format: ", StringComparison.Ordinal) + 17)..]
                    : lines.Any(l => l.Contains("couldn't guess format", StringComparison.Ordinal)) ? "(no guess)"
                    : "(?)";
            }
            var (pAny, _, audioAny) = Parse(lib, path, ":demux=any");
            total++;
            if (p != MediaParsedStatus.Done || audio == 0) failed++;
            formats[format] = formats.GetValueOrDefault(format) + 1;
            _o.WriteLine($"{name} | {format} | {p} {ms} ms, audio tracks {audio} | {pAny}, audio tracks {audioAny} | open {opened} | taglib {TagLibSays(path)}");
            if (p != MediaParsedStatus.Done || format != "mp3" || dump)
                lock (lines)
                    foreach (var l in lines.Where(l => dump || IsTelling(l)).Take(dump ? 400 : 12))
                        _o.WriteLine("    " + l);
        }
        _o.WriteLine($"TOTAL {total}, parse not Done or no audio track {failed}; formats: " +
                     string.Join(", ", formats.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key}={kv.Value}")));
    }

    private static string Open(LibVLC lib, string path)
    {
        using var m = new Media(lib, path, FromType.FromPath);
        using var mp = new MediaPlayer(lib) { Volume = 0 };
        var err = false;
        mp.EncounteredError += (_, _) => err = true;
        mp.Play(m);
        var sw = Stopwatch.StartNew();
        while (mp.Time < 300 && !err && mp.State != VLCState.Ended && sw.ElapsedMilliseconds < 4000) Thread.Sleep(10);
        var r = err ? "error" : mp.Time >= 300 ? "plays" : $"no ({mp.State})";
        mp.Stop();
        return r;
    }

    // What the library scan reads (MetadataService: ReadStyle.Average): the length and title.
    private static string TagLibSays(string path)
    {
        try
        {
            using var f = TagLib.File.Create(path, TagLib.ReadStyle.Average | TagLib.ReadStyle.PictureLazy);
            return $"{f.Properties?.Duration.TotalSeconds:0.0} s, title={f.Tag.Title ?? "-"}";
        }
        catch (Exception ex)
        {
            return ex.GetType().Name;
        }
    }

    private static bool IsTelling(string l) =>
        l.StartsWith("Warning", StringComparison.Ordinal) || l.StartsWith("Error", StringComparison.Ordinal) ||
        l.Contains("avformat", StringComparison.Ordinal) || l.Contains("demux", StringComparison.Ordinal) ||
        l.Contains("format", StringComparison.Ordinal);

    private static (MediaParsedStatus, long, int) Parse(LibVLC lib, string path, string? option)
    {
        using var m = new Media(lib, path, FromType.FromPath);
        if (option != null) m.AddOption(option);
        var sw = Stopwatch.StartNew();
        var st = m.Parse(MediaParseOptions.ParseLocal, timeout: 8000).GetAwaiter().GetResult();
        var ms = sw.ElapsedMilliseconds;
        return (st, ms, m.Tracks.Count(t => t.TrackType == TrackType.Audio));
    }
}
