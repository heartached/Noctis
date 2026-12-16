using Noctis.Services.YouTube;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-16: the line-up by sound on real recordings. Off by default. NOCTIS_MV_ALIGN_PROBE =
/// "song|videoId;…": the song is a file, or "yt:&lt;id&gt;" for a YouTube upload of the album track
/// (its "- Topic" art track); NOCTIS_MV_YTDLP / NOCTIS_MV_FFMPEG name the tools (no cookies,
/// no account). Prints the result and the time it took.
/// </summary>
public class MusicVideoAlignLiveProbe
{
    private readonly ITestOutputHelper _o;
    public MusicVideoAlignLiveProbe(ITestOutputHelper o) => _o = o;

    [Fact]
    public async Task AlignRealVideos()
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_MV_ALIGN_PROBE") is not { Length: > 0 } spec) return;
        var ytdlp = Environment.GetEnvironmentVariable("NOCTIS_MV_YTDLP") ?? "yt-dlp";
        var ffmpeg = Environment.GetEnvironmentVariable("NOCTIS_MV_FFMPEG") ?? "ffmpeg";
        var data = Path.Combine(Path.GetTempPath(), "noctis-alignprobe-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(data);
        try
        {
            var tool = new YtDlpTool(new HttpClient(), data, () => ytdlp);
            var aligner = new MusicVideoAligner(tool, () => ffmpeg);
            Noctis.Services.DebugLogger.IsEnabled = true;
            foreach (var pair in spec.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = pair.Split('|');
                var song = parts[0];
                if (song.StartsWith("yt:", StringComparison.Ordinal))
                    song = await tool.ResolveAudioUrlAsync(song[3..], CancellationToken.None) ?? throw new InvalidOperationException("no audio for the song");
                var sw = System.Diagnostics.Stopwatch.StartNew();
                var result = await aligner.AlignAsync(song, parts[1], 150_000, CancellationToken.None);
                _o.WriteLine($"{parts[0]} vs {parts[1]}: {result?.ToString() ?? "not measured"} in {sw.ElapsedMilliseconds} ms");
            }
            foreach (var e in Noctis.Services.DebugLogger.GetEntries().Where(e => e.Action.StartsWith("MusicVideo.Align")))
                _o.WriteLine($"  log: {e.Action} | {e.Metadata}");
        }
        finally
        {
            try { Directory.Delete(data, true); } catch { }
        }
    }
}
