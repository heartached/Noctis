using System.Globalization;
using System.Text.Json;
using Noctis.Services.YouTube;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The matcher over saved live searches (yt-dlp <c>--flat-playlist -J</c> output, one file per
/// song, the song in a <c>_song</c> object: artist, title, seconds): each song's pick and its
/// best-scored results. Explicit only: NOCTIS_MV_SEARCHDIR=&lt;folder&gt;; the lines also go to
/// NOCTIS_MEMORY_OUT when set.
/// </summary>
public class MusicVideoSavedSearchProbe
{
    private readonly ITestOutputHelper _o;
    public MusicVideoSavedSearchProbe(ITestOutputHelper o) => _o = o;

    private void Log(string line)
    {
        _o.WriteLine(line);
        var path = Environment.GetEnvironmentVariable("NOCTIS_MEMORY_OUT");
        if (!string.IsNullOrEmpty(path)) File.AppendAllText(path, line + Environment.NewLine);
    }

    [Fact]
    public void Picks()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_MV_SEARCHDIR");
        Assert.SkipUnless(!string.IsNullOrEmpty(dir), "set NOCTIS_MV_SEARCHDIR (saved searches)");
        foreach (var file in Directory.GetFiles(dir!, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var song = doc.RootElement.GetProperty("_song");
            var artist = song.GetProperty("artist").GetString();
            var title = song.GetProperty("title").GetString();
            var seconds = song.GetProperty("seconds").GetDouble();
            var lines = string.Join('\n', doc.RootElement.GetProperty("entries").EnumerateArray().Select(e => e.GetRawText()));
            var results = YtDlpParsing.ParseVideoInfos(lines);
            var best = MusicVideoMatcher.PickBest(results, artist, title, seconds);
            Log($"## {artist} - {title}: {best?.Id ?? "none"} {best?.Title}");
            foreach (var v in MusicVideoMatcher.Rank(results, artist, title, seconds).Take(4))
                Log(string.Create(CultureInfo.InvariantCulture,
                    $"    {MusicVideoMatcher.Score(v, artist, title, seconds),6:0.00} {v.Id} \"{v.Title}\" | {v.Channel ?? "-"} | {v.DurationSeconds?.ToString("0") ?? "?"} s"));
        }
    }
}
