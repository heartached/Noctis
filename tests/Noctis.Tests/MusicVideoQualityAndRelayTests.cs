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
        public bool Fail { get; set; }
        public Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct)
        {
            if (Fail) return Task.FromException<string>(new YtDlpRunException(1, "ERROR: unable to download", "unable to download"));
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
        // A name Settings does not list is still refused, folder or not (Helium is listed since
        // 12-01: MusicVideoSignInHeliumAndWrapTests).
        Assert.Null(YtDlpParsing.NormalizeCookieBrowser("netscape:" + folder));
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

    // ── The relay against misbehaving clients and upstreams (review 12-01) ──

    private static async Task WaitFor(Func<bool> condition, int ms = 5000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < ms) await Task.Delay(20);
    }

    /// <summary>Reads until the server closes (0) or 10 s pass (-1).</summary>
    private static async Task<int> ReadUntilClosed(System.Net.Sockets.NetworkStream s)
    {
        var buffer = new byte[4096];
        using var cts = new CancellationTokenSource(10_000);
        try { while (await s.ReadAsync(buffer, cts.Token) > 0) { } return 0; }
        catch (OperationCanceledException) { return -1; }
        catch (IOException) { return 0; }
    }

    [Theory]
    [InlineData("")]                               // connects and sends nothing
    [InlineData("GET /v/abc HTTP/1.1\r\nHost: x")]   // half a request head
    public async Task Relay_ASilentOrHalfRequest_IsDroppedAfterTheRequestTimeout(string sent)
    {
        var old = StreamRangeProxy.RequestTimeout;
        StreamRangeProxy.RequestTimeout = TimeSpan.FromMilliseconds(300);
        try
        {
            using var relay = Relay(Data(1000), new List<(long, long)>());
            var port = new Uri(relay.Register("https://x/videoplayback?clen=1000")).Port;
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            var s = tcp.GetStream();
            if (sent.Length > 0) await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes(sent));
            await WaitFor(() => relay.ActiveConnections == 1, 2000);
            Assert.Equal(0, await ReadUntilClosed(s)); // the relay hung up
            await WaitFor(() => relay.ActiveConnections == 0);
            Assert.Equal(0, relay.ActiveConnections);
        }
        finally { StreamRangeProxy.RequestTimeout = old; }
    }

    /// <summary>
    /// Review 12-01 b: a client that resets its connection before the relay accepts it makes
    /// Windows fail the pending accept (SocketException ConnectionReset). The accept loop ended
    /// on any exception, for good: the listener stayed bound with nobody accepting, its backlog
    /// filled, and every later stream was refused until Noctis restarted (each song: the video
    /// arrives, fails, is retried three times, gives up). A burst of such clients hit it every run.
    /// </summary>
    [Fact]
    public async Task Relay_AClientThatResetsBeforeItIsAccepted_DoesNotStopTheRelay()
    {
        var data = Data(100_000);
        using var relay = Relay(data, new List<(long, long)>());
        var address = relay.Register("https://x/videoplayback?clen=" + data.Length);
        var port = new Uri(address).Port;
        for (var i = 0; i < 300; i++)
        {
            using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            socket.LingerState = new System.Net.Sockets.LingerOption(true, 0); // close = reset
            try { socket.Connect(IPAddress.Loopback, port); }
            catch (System.Net.Sockets.SocketException) { break; } // the backlog is full: the burst has done its part
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        byte[]? body = null;
        for (var attempt = 0; attempt < 20 && body == null; attempt++)
        {
            try { body = await http.GetByteArrayAsync(address); }
            catch (HttpRequestException) { await Task.Delay(250); }
        }
        Assert.Equal(data, body);
    }

    /// <summary>A body that never yields data until cancelled; records the cancellation.</summary>
    private sealed class StalledBody : Stream
    {
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set { } }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static StreamRangeProxy StalledRelay(StalledBody body) =>
        new((url, start, end, ct) => Task.FromResult(new StreamRangeProxy.UpstreamRange(206, body, 1_000_000, "video/mp4")));

    [Fact]
    public async Task Relay_AStalledUpstream_EndsAfterTheIdleLimit()
    {
        var old = StreamRangeProxy.UpstreamIdleLimit;
        StreamRangeProxy.UpstreamIdleLimit = TimeSpan.FromMilliseconds(400);
        try
        {
            var body = new StalledBody();
            using var relay = StalledRelay(body);
            var address = new Uri(relay.Register("https://x/videoplayback?clen=1000000"));
            using var tcp = new System.Net.Sockets.TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, address.Port);
            var s = tcp.GetStream();
            await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"GET {address.AbsolutePath} HTTP/1.1\r\nRange: bytes=0-\r\n\r\n"));
            Assert.Equal(0, await ReadUntilClosed(s)); // head sent, then the connection ended
            Assert.True(body.Cancelled.Task.IsCompleted);
            await WaitFor(() => relay.ActiveConnections == 0);
            Assert.Equal(0, relay.ActiveConnections);
        }
        finally { StreamRangeProxy.UpstreamIdleLimit = old; }
    }

    [Fact]
    public async Task Relay_TheDecoderHangingUp_CancelsTheUpstreamRead()
    {
        // No idle limit in reach: only the hang-up can end it.
        var body = new StalledBody();
        using var relay = StalledRelay(body);
        var address = new Uri(relay.Register("https://x/videoplayback?clen=1000000"));
        var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, address.Port);
        var s = tcp.GetStream();
        await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"GET {address.AbsolutePath} HTTP/1.1\r\nRange: bytes=0-\r\n\r\n"));
        await WaitFor(() => relay.ActiveConnections == 1, 2000);
        await Task.Delay(200);
        tcp.Dispose(); // a seek: the decoder closes this connection
        var cancelled = await Task.WhenAny(body.Cancelled.Task, Task.Delay(5000)) == body.Cancelled.Task;
        Assert.True(cancelled, "the upstream read was not cancelled when the decoder hung up");
        await WaitFor(() => relay.ActiveConnections == 0);
        Assert.Equal(0, relay.ActiveConnections);
    }

    [Theory]
    [InlineData("POST /v/{0} HTTP/1.1", "405")]
    [InlineData("DELETE /v/{0} HTTP/1.1", "405")]
    [InlineData("GET /other HTTP/1.1", "404")]
    [InlineData("GET /v/nottoken HTTP/1.1", "404")]
    public async Task Relay_AnythingButGetOrHeadOfAToken_GetsAPlainError(string requestLine, string status)
    {
        var asked = new List<(long, long)>();
        using var relay = Relay(Data(1000), asked);
        var address = new Uri(relay.Register("https://x/videoplayback?clen=1000"));
        var token = address.AbsolutePath[3..];
        using var tcp = new System.Net.Sockets.TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, address.Port);
        var s = tcp.GetStream();
        await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes(string.Format(requestLine, token) + "\r\n\r\n"));
        using var reader = new StreamReader(s);
        var statusLine = await reader.ReadLineAsync();
        Assert.StartsWith("HTTP/1.1 " + status, statusLine);
        Assert.Empty(asked); // nothing was fetched upstream
    }

    // ── A quality change keeps the video on screen (review 12-01) ──

    [Avalonia.Headless.XUnit.AvaloniaFact]
    public async Task AQualityChange_KeepsTheStreamUntilTheNewOne_AndKeepsItWhenTheLookupFails()
    {
        var dir = Path.Combine(Path.GetTempPath(), "noctis-mvq2-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var source = new HeightSource();
            var now = DateTimeOffset.FromUnixTimeSeconds(1_795_670_000).UtcDateTime;
            var service = new MusicVideoStreamService(source, new MusicVideoChoiceStore(Path.Combine(dir, "c.json"))) { Clock = () => now };
            var vm = new Noctis.ViewModels.PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService())
            {
                MusicVideosEnabled = true,
                MusicVideoStreams = service,
            };
            vm.StreamClock = () => now;
            var track = new Track { Id = Guid.NewGuid(), Title = "Song", Artist = "Artist", Duration = TimeSpan.FromSeconds(200), FilePath = @"C:\m\s.flac" };
            service.SetUserVideo(track, new YouTubeVideoInfo("dQw4w9WgXcQ", "Official Video", "Artist", 200));
            vm.CurrentTrack = track;
            await vm.MusicVideoStreamTask;
            var before = vm.CurrentMusicVideoPath;
            Assert.Contains("h=1080", before);

            var gaps = 0;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(vm.CurrentMusicVideoPath) && vm.CurrentMusicVideoPath is null) gaps++;
                if (e.PropertyName == nameof(vm.IsStreamingMusicVideo) && !vm.IsStreamingMusicVideo) gaps++;
            };
            vm.MusicVideoQuality = MusicVideoQualities.P2160;
            Assert.Equal(before, vm.CurrentMusicVideoPath); // still the old one while the new one is looked up
            await vm.MusicVideoStreamTask;
            Assert.Contains("h=2160", vm.CurrentMusicVideoPath);
            Assert.True(vm.IsStreamingMusicVideo);
            Assert.Equal(0, gaps);

            // The lookup fails (offline, bot check): the stream playing stays.
            var playing = vm.CurrentMusicVideoPath;
            source.Fail = true;
            vm.MusicVideoQuality = MusicVideoQualities.P720;
            await vm.MusicVideoStreamTask;
            Assert.Equal(playing, vm.CurrentMusicVideoPath);
            Assert.Equal(0, gaps);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
