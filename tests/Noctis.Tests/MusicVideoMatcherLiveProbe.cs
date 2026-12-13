using System.Globalization;
using Noctis.Services.YouTube;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The music video matcher against live YouTube searches, through the app's own search
/// (<see cref="YtDlpTool.SearchAsync"/>, yt-dlp from PATH or NOCTIS_YTDLP): each song searched
/// NOCTIS_MV_RUNS times (default 3), every candidate logged with its channel, length, views,
/// verified flag and score, and the pick. The raw search output is saved to NOCTIS_MV_SAVE (a
/// folder) for fixtures. Explicit only (network): NOCTIS_MV_LIVE=1.
/// </summary>
public class MusicVideoMatcherLiveProbe
{
    private readonly ITestOutputHelper _o;
    public MusicVideoMatcherLiveProbe(ITestOutputHelper o) => _o = o;

    private static bool Enabled => Environment.GetEnvironmentVariable("NOCTIS_MV_LIVE") == "1";

    public static readonly (string Artist, string Title, double Seconds, string Expected)[] Songs =
    {
        ("a-ha", "Take On Me", 225, "djV11Xbc914"),
        ("Queen", "Bohemian Rhapsody", 355, "fJ9rUzIMcZQ"),
        ("Nirvana", "Smells Like Teen Spirit", 301, "hTWKbfoikeg"),
        ("The Weeknd", "Blinding Lights", 200, "4NRXx6U8ABQ"),
        ("Rick Astley", "Never Gonna Give You Up", 213, "dQw4w9WgXcQ"),
    };

    private void Log(string line)
    {
        _o.WriteLine(line);
        var path = Environment.GetEnvironmentVariable("NOCTIS_MEMORY_OUT");
        if (!string.IsNullOrEmpty(path)) File.AppendAllText(path, line + Environment.NewLine);
    }

    [Fact]
    public async Task OfficialUploadWins_EveryRun()
    {
        Assert.SkipUnless(Enabled, "set NOCTIS_MV_LIVE=1 (network)");
        var runs = int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_MV_RUNS"), out var r) && r > 0 ? r : 3;
        var save = Environment.GetEnvironmentVariable("NOCTIS_MV_SAVE");
        var exe = Environment.GetEnvironmentVariable("NOCTIS_YTDLP") ?? "";
        using var http = new HttpClient();
        var tool = new YtDlpTool(http, Path.Combine(Path.GetTempPath(), "noctis-mv-probe"), () => exe);
        var lastStdout = "";
        var inner = tool.Runner;
        tool.Runner = async (e, a, line, ct) =>
        {
            var res = await inner(e, a, line, ct);
            lastStdout = res.Stdout;
            return res;
        };
        var misses = new List<string>();
        foreach (var (artist, title, seconds, expected) in Songs)
        {
            for (var run = 1; run <= runs; run++)
            {
                var query = MusicVideoMatcher.SearchQuery(artist, title);
                var results = await tool.SearchAsync(query, MusicVideoStreamService.SearchCount, CancellationToken.None);
                if (!string.IsNullOrEmpty(save))
                {
                    Directory.CreateDirectory(save);
                    File.WriteAllText(Path.Combine(save, $"{MusicVideoMatcher.Normalize(title).Replace(' ', '-')}-{run}.jsonl"), lastStdout);
                }
                var best = MusicVideoMatcher.PickBest(results, artist, title, seconds);
                Log($"{artist} - {title} run {run}: picked {best?.Id ?? "none"} {(best?.Id == expected ? "(official)" : "<-- NOT the official " + expected)}");
                foreach (var v in results)
                    Log(string.Create(CultureInfo.InvariantCulture,
                        $"    {MusicVideoMatcher.Score(v, artist, title, seconds),6:0.00} {v.Id} \"{v.Title}\" | {v.Channel ?? "(no channel)"} | {v.DurationSeconds?.ToString("0") ?? "?"} s | views {v.ViewCount?.ToString() ?? "?"} | verified {v.ChannelVerified}"));
                if (best?.Id != expected) misses.Add($"{title} run {run}: {best?.Id ?? "none"}");
            }
        }
        Assert.True(misses.Count == 0, string.Join("; ", misses));
    }
}
