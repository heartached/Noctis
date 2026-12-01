using System.Net.Http.Headers;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Settings › Artwork › Artist videos against Apple's live endpoints: the real lookup and
/// download, through the real fetcher, into a temporary data folder, with an HttpClient set up
/// as the app's (15 s timeout, the app's agent). Off by default (network); set
/// NOCTIS_LIVE_ARTIST_VIDEO=1 to run it (NOCTIS_LIVE_ARTIST_VIDEO_DIR keeps the data folder
/// there), and read the result in the test output.
/// </summary>
public class ArtistVideoLiveProbeTests
{
    private readonly ITestOutputHelper _out;

    public ArtistVideoLiveProbeTests(ITestOutputHelper output) => _out = output;

    [Theory]
    [InlineData("Chase Atlantic", "")]
    // Namesakes (owner 11-27): told apart by the library's albums.
    [InlineData("Drake", "Take Care|Views")]
    public async Task LookupAndDownload(string artist, string albums)
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_LIVE_ARTIST_VIDEO") != "1")
            return;

        var dir = Environment.GetEnvironmentVariable("NOCTIS_LIVE_ARTIST_VIDEO_DIR") is { Length: > 0 } d
            ? d
            : Path.Combine(Path.GetTempPath(), "NoctisArtistVideoProbe-" + Guid.NewGuid().ToString("N"));
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Noctis/1.0");
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var itunes = new ITunesArtworkService(http) { HomeStorefront = "us" };
        var persistence = new PersistenceService(dir);
        var fetcher = ArtistVideoAutoFetcher.For(itunes, persistence, albums: null);

        var before = new HashSet<string>(DebugLog.Snapshot().Split('\n'));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var path = await fetcher.FetchAsync(LibraryService.ComputeArtistId(artist), artist,
            new AppSettings().AnimatedArtworkCacheMb * 1024L * 1024L, CancellationToken.None,
            albums.Split('|', StringSplitOptions.RemoveEmptyEntries));

        _out.WriteLine($"{artist}: {path ?? "(none)"} in {sw.ElapsedMilliseconds} ms" +
                       (path != null ? $", {new FileInfo(path).Length} bytes" : string.Empty));
        foreach (var line in DebugLog.Snapshot().Split('\n').Where(l => l.Contains("[AnimatedArt]") && !before.Contains(l)))
            _out.WriteLine("   log: " + line);
        Assert.NotNull(path);
    }

    /// <summary>
    /// NOCTIS_LIVE_ARTIST_VIDEO_CASES names a JSON file {"artist": ["album", …]} (the library's
    /// album titles): each artist through the real lookup, without downloading, with the line
    /// the lookup logged. Shows which artists that have a video on Apple Music get it here.
    /// </summary>
    [Fact]
    public async Task LookupOnly_FromCasesFile()
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_LIVE_ARTIST_VIDEO_CASES") is not { Length: > 0 } file) return;
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Noctis/1.0");
        http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var itunes = new ITunesArtworkService(http) { HomeStorefront = "us" };
        var gate = new PoliteGate(TimeSpan.FromSeconds(1.5));
        var cases = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(file))!;
        foreach (var (artist, albums) in cases)
        {
            var before = new HashSet<string>(DebugLog.Snapshot().Split('\n'));
            var found = await itunes.FindArtistVideoAsync(artist, gate: gate, libraryAlbums: albums, quality: ArtistVideoQualities.P2160);
            _out.WriteLine($"{artist}: {found.Outcome} id={found.ArtistId} variant={found.Variant?.Width}x{found.Variant?.Height}");
            foreach (var line in DebugLog.Snapshot().Split('\n').Where(l => l.Contains("artist video", StringComparison.Ordinal) && !before.Contains(l)))
                _out.WriteLine("   log: " + line);
        }
    }
}
