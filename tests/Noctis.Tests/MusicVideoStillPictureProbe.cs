using System.Text.Json;
using Noctis.Services.YouTube;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// <see cref="StillPictureCheck"/> over saved storyboards (GitHub #307): per video a
/// <c>&lt;id&gt;.sb.json</c> (title, channel, storyboards: format_id, width, height, rows, columns,
/// fps, fragments' durations) and its sheets as <c>&lt;id&gt;.&lt;format_id&gt;.&lt;n&gt;.jpg</c>. The smallest
/// storyboard with sheets is read, as the app does. Explicit only: NOCTIS_MV_SBDIR=&lt;folder&gt;;
/// the lines also go to NOCTIS_MEMORY_OUT when set.
/// </summary>
public class MusicVideoStillPictureProbe
{
    private readonly ITestOutputHelper _o;
    public MusicVideoStillPictureProbe(ITestOutputHelper o) => _o = o;

    private void Log(string line)
    {
        _o.WriteLine(line);
        var path = Environment.GetEnvironmentVariable("NOCTIS_MEMORY_OUT");
        if (!string.IsNullOrEmpty(path)) File.AppendAllText(path, line + Environment.NewLine);
    }

    [Fact]
    public void Readings()
    {
        var dir = Environment.GetEnvironmentVariable("NOCTIS_MV_SBDIR");
        Assert.SkipUnless(!string.IsNullOrEmpty(dir), "set NOCTIS_MV_SBDIR (saved storyboards)");
        foreach (var file in Directory.GetFiles(dir!, "*.sb.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(file));
            var root = doc.RootElement;
            var id = root.GetProperty("id").GetString()!;
            var boards = root.GetProperty("storyboards").EnumerateArray()
                .Select(s => (Id: s.GetProperty("format_id").GetString()!, Board: new YouTubeStoryboard(
                    s.GetProperty("width").GetInt32(), s.GetProperty("height").GetInt32(), s.GetProperty("rows").GetInt32(),
                    s.GetProperty("columns").GetInt32(), s.GetProperty("fps").ValueKind == JsonValueKind.Number ? s.GetProperty("fps").GetDouble() : 0,
                    s.GetProperty("fragments").EnumerateArray().Select((f, i) => new YouTubeStoryboardSheet(
                        Path.Combine(dir!, $"{id}.{s.GetProperty("format_id").GetString()}.{i}.jpg"),
                        f.GetProperty("duration").ValueKind == JsonValueKind.Number ? f.GetProperty("duration").GetDouble() : null)).ToList())))
                .Where(b => File.Exists(b.Board.Sheets[0].Url))
                .OrderBy(b => b.Board.TileWidth * b.Board.TileHeight).ToList();
            if (boards.Count == 0) { Log($"{id}: no sheets"); continue; }
            var (fid, sb) = boards[0];
            var sheets = MusicVideoStreamService.SheetsToRead(sb)
                .Select(s => (File.Exists(s.Url) ? File.ReadAllBytes(s.Url) : null, sb.RealTiles(s))).ToList();
            var reading = StillPictureCheck.Classify(sheets, sb.TileWidth, sb.TileHeight, sb.Rows, sb.Columns);
            Log($"{id} {fid} {sb.TileWidth}x{sb.TileHeight} sheets={sheets.Count}/{sb.Sheets.Count} {reading} | {root.GetProperty("channel").GetString()} | {root.GetProperty("title").GetString()}");
        }
    }
}
