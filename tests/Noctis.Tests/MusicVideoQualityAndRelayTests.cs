using System.Net;
using System.Net.Http.Headers;
using Noctis.Models;
using Noctis.Services.YouTube;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-01 (Halil): "sometimes it loads at 360p", choppy starts and seeks, and the
/// YouTube sign-in from a browser yt-dlp does not list (Helium). Covers the Video quality
/// setting, the loopback relay that reads streams in bounded ranges, and the sign-in's
/// profile folder.
/// </summary>
public class MusicVideoQualityAndRelayTests
{
    // ── Video quality ──

    [Theory]
    [InlineData(null, "1080p", 1080, 1920, 2)]
    [InlineData("720P", "720p", 720, 1280, 2)]
    [InlineData("1440p", "1440p", 1440, 2560, 3)]
    [InlineData("2160p", "2160p", 2160, 3840, 3)]
    [InlineData("8k", "1080p", 1080, 1920, 2)]
    public void Quality_MapsToHeight_DecodeSide_AndThreads(string? value, string normalized, int height, int side, int threads)
    {
        Assert.Equal(normalized, MusicVideoQualities.Normalize(value));
        Assert.Equal(height, MusicVideoQualities.MaxHeight(value));
        Assert.Equal(side, MusicVideoQualities.DecodeSide(value));
        Assert.Equal(threads, MusicVideoQualities.DecoderThreads(value));
    }

    [Fact]
    public void Quality_IsPerComputer_AndANewComputerStartsAtTheDefault()
    {
        Assert.Contains(nameof(AppSettings.MusicVideoQuality), Noctis.Services.PersistenceService.ComputerOnlySettings);
        Assert.Equal(MusicVideoQualities.P1080, new AppSettings().MusicVideoQuality);
        Assert.False(new AppSettings().MusicVideoPauseInBackground);
    }

    private sealed class HeightSource : IYouTubeVideoSource
    {
        public List<int> Heights { get; } = new();
        public bool IsAvailable => true;
        public Task<IReadOnlyList<YouTubeVideoInfo>> SearchAsync(string query, int count, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<YouTubeVideoInfo>>(Array.Empty<YouTubeVideoInfo>());
        public Task<YouTubeVideoInfo?> GetInfoAsync(string url, CancellationToken ct) => Task.FromResult<YouTubeVideoInfo?>(null);
        public Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct)
        {
            Heights.Add(maxHeight);
            return Task.FromResult($"https://rr1---sn-x.googlevideo.com/videoplayback?expire=1795679982&id={videoId}&h={maxHeight}");
        }
    }

    [Fact]
    public async Task Service_AsksForTheQualitysHeight_AndCachesEachHeightApart()
    {
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mvq-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var source = new HeightSource();
            var now = DateTimeOffset.FromUnixTimeSeconds(1_795_670_000).UtcDateTime;
            var service = new MusicVideoStreamService(source, new MusicVideoChoiceStore(Path.Combine(dir, "c.json"))) { Clock = () => now };
            var track = new Track { Id = Guid.NewGuid(), Title = "Song", Artist = "Artist", Duration = TimeSpan.FromSeconds(200), FilePath = @"C:\m\s.flac" };
            service.SetUserVideo(track, new YouTubeVideoInfo("dQw4w9WgXcQ", "Official Video", "Artist", 200));

            var a = await service.FindForTrackAsync(track, false, CancellationToken.None);
            service.MaxHeight = 2160;
            var b = await service.FindForTrackAsync(track, false, CancellationToken.None);
            service.MaxHeight = 1080;
            var c = await service.FindForTrackAsync(track, false, CancellationToken.None);

            Assert.Equal(new[] { 1080, 2160 }, source.Heights); // the 1080p address came from the cache
            Assert.Contains("h=1080", a!.Url);
            Assert.Contains("h=2160", b!.Url);
            Assert.Equal(a.Url, c!.Url);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    // ── The loopback relay ──

    private static byte[] Data(int length)
    {
        var data = new byte[length];
        new Random(7).NextBytes(data);
        return data;
    }

    private static StreamRangeProxy Relay(byte[] data, List<(long, long)> asked) => new((url, start, end, ct) =>
    {
        lock (asked) asked.Add((start, end));
        var last = Math.Min(end, data.Length - 1);
        var body = new MemoryStream(data, (int)start, (int)(last - start + 1));
        return Task.FromResult(new StreamRangeProxy.UpstreamRange(206, body, data.Length, "video/mp4"));
    });

    [Fact]
    public async Task Relay_AnswersAnOpenEndedRange_FromBoundedUpstreamRanges()
    {
        var data = Data(5 * 1024 * 1024 + 123);
        var asked = new List<(long, long)>();
        using var relay = Relay(data, asked);
        var address = relay.Register("https://rr1---sn-x.googlevideo.com/videoplayback?itag=137&clen=" + data.Length);
        Assert.StartsWith("http://127.0.0.1:", address);
        Assert.True(StreamRangeProxy.IsRelayed(address));
        Assert.DoesNotContain("googlevideo", address);

        using var http = new HttpClient();
        var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Range = new RangeHeaderValue(1000, null); // what the decoder sends: "bytes=1000-"
        using var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal(data.Length - 1000, body.Length);
        Assert.Equal(data.AsSpan(1000).ToArray(), body);
        Assert.Equal(data.Length, response.Content.Headers.ContentRange!.Length);
        // Every upstream request is bounded: the first small (fast first picture), the rest chunks.
        Assert.Equal((1000L, 1000L + StreamRangeProxy.FirstChunkBytes - 1), asked[0]);
        Assert.All(asked, r => Assert.True(r.Item2 - r.Item1 + 1 <= StreamRangeProxy.ChunkBytes));
        Assert.Equal(data.Length - 1, asked[^1].Item2);
    }

    [Fact]
    public async Task Relay_ABoundedRange_AHead_AndAnUnknownAddress()
    {
        var data = Data(3 * 1024 * 1024);
        var asked = new List<(long, long)>();
        using var relay = Relay(data, asked);
        var address = relay.Register("https://x.googlevideo.com/videoplayback?clen=" + data.Length);
        using var http = new HttpClient();

        var bounded = new HttpRequestMessage(HttpMethod.Get, address);
        bounded.Headers.Range = new RangeHeaderValue(10, 19);
        using (var r = await http.SendAsync(bounded))
            Assert.Equal(data.AsSpan(10, 10).ToArray(), await r.Content.ReadAsByteArrayAsync());

        using (var head = await http.SendAsync(new HttpRequestMessage(HttpMethod.Head, address)))
        {
            Assert.Equal(HttpStatusCode.OK, head.StatusCode);
            Assert.Equal(data.Length, head.Content.Headers.ContentLength);
        }

        using (var gone = await http.GetAsync(address[..address.LastIndexOf('/')] + "/unknown"))
            Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [Theory]
    [InlineData("https://x/videoplayback?itag=137&clen=80911999&dur=213", 80911999)]
    [InlineData("https://x/videoplayback?itag=137", -1)]
    [InlineData("https://x/videoplayback?xclen=5", -1)]
    public void Relay_ReadsTheFileSizeFromTheAddress(string url, long expected) =>
        Assert.Equal(expected, StreamRangeProxy.ClenOf(url));

    // ── Sign-in from a browser yt-dlp does not list (Helium) ──

    [Fact]
    public void SignIn_AProfileFolder_GoesToYtDlpAsBrowserColonPath()
    {
        const string folder = @"C:\Users\me\AppData\Local\imput\Helium\User Data\Default";
        var spec = YtDlpParsing.CookieSpec("chromium", "  \"" + folder + "\" ");
        Assert.Equal("chromium:" + folder, spec);
        Assert.Equal("chromium", YtDlpParsing.CookieSpec("chromium", "  "));

        var args = YtDlpParsing.WithCookiesFromBrowser(YtDlpParsing.StreamUrlArgs("https://www.youtube.com/watch?v=dQw4w9WgXcQ"), spec);
        var i = args.ToList().IndexOf("--cookies-from-browser");
        Assert.Equal("chromium:" + folder, args[i + 1]);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", args[^1]);
        Assert.Equal("Chromium", YtDlpParsing.CookieBrowserName(spec));
        // A name yt-dlp does not know is still refused, folder or not.
        Assert.Null(YtDlpParsing.NormalizeCookieBrowser("helium:" + folder));
    }

    [Fact]
    public void SignIn_ACookieStoreDpapiCannotOpen_SaysClosingDoesNotHelp()
    {
        var encrypted = YtDlpParsing.FailureMessage(YtDlpFailureKind.CookiesUnreadable, "chrome",
            "Failed to decrypt with DPAPI. See  https://github.com/yt-dlp/yt-dlp/issues/10927  for more info");
        var locked = YtDlpParsing.FailureMessage(YtDlpFailureKind.CookiesUnreadable, "chrome",
            "Could not copy Chrome cookie database. See  https://github.com/yt-dlp/yt-dlp/issues/7271  for more info");
        Assert.NotEqual(encrypted, locked);
        Assert.Contains("Chrome", encrypted);
        Assert.Contains("Firefox", encrypted);
    }
}
