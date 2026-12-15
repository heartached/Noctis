using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Noctis.Services.YouTube;

/// <summary>
/// A loopback relay between the music video decoder and YouTube's stream servers (Discord 12-01,
/// "choppy ... at the start or when going back and forth"). LibVLC asks for a stream with an
/// open-ended range ("bytes=N-"), and googlevideo serves that at about 750 KB/s (measured 12-01:
/// 746 KB/s), against about 6.8 MB/s for a bounded 2 MB range: after every seek the decoder
/// refilled its cache at little more than the video's own bitrate, and a 1440p / 2160p stream
/// (5.7 / 13.5 Mbit/s) could not play in real time at all. yt-dlp downloads in bounded chunks for
/// the same reason. This relay answers the decoder's request from bounded ranges fetched one
/// after the other (<see cref="ChunkBytes"/>, the first one smaller so the picture comes fast).
/// <para>
/// Listens on 127.0.0.1 only (no firewall prompt, nothing reachable from the network), on a
/// port the system picks, from the first stream on. A stream is reached through a random token,
/// so its address (which carries the user's IP) never reaches the decoder's log either.
/// </para>
/// </summary>
public sealed class StreamRangeProxy : IDisposable
{
    public const int ChunkBytes = 2 * 1024 * 1024;
    public const int FirstChunkBytes = 512 * 1024;
    private const int MaxStreams = 16;

    /// <summary>One range of the upstream file: status, body, total size (-1 unknown) and type.</summary>
    public sealed record UpstreamRange(int Status, Stream Body, long Total, string? ContentType) : IDisposable
    {
        public void Dispose() => Body.Dispose();
    }

    /// <summary>Fetches bytes <c>start..end</c> (inclusive) of a URL (tests replace it).</summary>
    public delegate Task<UpstreamRange> Fetcher(string url, long start, long end, CancellationToken ct);

    private static readonly Lazy<StreamRangeProxy> s_shared = new(() => new StreamRangeProxy(HttpFetch));
    /// <summary>The app's relay.</summary>
    public static StreamRangeProxy Shared => s_shared.Value;

    private static readonly HttpClient s_http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    { Timeout = TimeSpan.FromSeconds(20) };

    private readonly Fetcher _fetch;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, (string Url, long Total)> _streams = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<string> _order = new();
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;

    /// <summary>Upstream ranges fetched (tests: each is bounded).</summary>
    internal ConcurrentQueue<(long Start, long End)> Fetched { get; } = new();

    public StreamRangeProxy(Fetcher fetch) => _fetch = fetch;

    public int Port { get; private set; }

    /// <summary>The loopback address the decoder opens for <paramref name="url"/>.</summary>
    public string Register(string url)
    {
        EnsureStarted();
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(12)).ToLowerInvariant();
        _streams[token] = (url, ClenOf(url));
        _order.Enqueue(token);
        while (_order.Count > MaxStreams && _order.TryDequeue(out var old)) _streams.TryRemove(old, out _);
        return $"http://127.0.0.1:{Port}/v/{token}";
    }

    /// <summary>A relayed address (one of <see cref="Register"/>'s).</summary>
    public static bool IsRelayed(string? source) =>
        source != null && source.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) && source.Contains("/v/", StringComparison.Ordinal);

    /// <summary>The <c>clen=</c> (file size) a googlevideo URL carries, or -1.</summary>
    internal static long ClenOf(string url)
    {
        var i = url.IndexOf("clen=", StringComparison.Ordinal);
        if (i < 0 || i > 0 && url[i - 1] is not ('?' or '&')) return -1;
        var j = i + 5;
        var k = j;
        while (k < url.Length && char.IsAsciiDigit(url[k])) k++;
        return long.TryParse(url.AsSpan(j, k - j), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1;
    }

    private void EnsureStarted()
    {
        lock (_lock)
        {
            if (_listener != null) return;
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            _listener = listener;
            _cts = new CancellationTokenSource();
            _ = AcceptLoopAsync(listener, _cts.Token);
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            // A client that reset its connection before it was accepted fails the accept on
            // Windows; that one is gone, the next is accepted (review 12-01 b: the loop ended on
            // it and every later stream was refused until Noctis restarted).
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionReset && !ct.IsCancellationRequested) { continue; }
            catch { return; }
            _ = Task.Run(() => ServeAsync(client, ct), ct);
        }
    }

    /// <summary>Longest a client may take to send its request head; then it is dropped.</summary>
    internal static TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Longest one read of an upstream range may wait for data; then the connection
    /// ends (the decoder sees it close, asks again or reports the stream broken).</summary>
    internal static TimeSpan UpstreamIdleLimit { get; set; } = TimeSpan.FromSeconds(15);

    private int _connections;

    /// <summary>Connections being served now (tests: none is left behind).</summary>
    internal int ActiveConnections => Volatile.Read(ref _connections);

    private async Task ServeAsync(TcpClient client, CancellationToken appCt)
    {
        Interlocked.Increment(ref _connections);
        // Everything of this connection (the request read, the upstream fetches and reads, the
        // writes) ends with it: the app closing, the decoder hanging up, or a limit below.
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(appCt);
        var ct = connection.Token;
        try
        {
            using var owned = client;
            client.NoDelay = true;
            var stream = client.GetStream();
            string? method, path, range;
            using (var head = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                head.CancelAfter(RequestTimeout);
                (method, path, range) = await ReadRequestAsync(stream, head.Token).ConfigureAwait(false);
            }
            if (method is null || path is null) return;
            if (method is not ("GET" or "HEAD"))
            {
                await WriteHeadAsync(stream, 405, "Method Not Allowed", 0, null, null, ct).ConfigureAwait(false);
                return;
            }
            var token = path.StartsWith("/v/", StringComparison.Ordinal) ? path[3..] : string.Empty;
            if (!_streams.TryGetValue(token, out var entry))
            {
                await WriteHeadAsync(stream, 404, "Not Found", 0, null, null, ct).ConfigureAwait(false);
                return;
            }
            if (FailForDiagnostics(token))
            {
                await WriteHeadAsync(stream, 403, "Forbidden", 0, null, null, ct).ConfigureAwait(false);
                return;
            }
            // The decoder sends nothing after its request: a read that ends means it hung up
            // (a seek, the clip torn down), and the upstream fetch stops with it.
            _ = WatchHangUpAsync(stream, connection);
            await RelayAsync(stream, entry, method, range, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException or HttpRequestException or InvalidOperationException)
        {
            // The decoder closed the connection, a limit ran out, or the upstream failed: the
            // decoder sees the connection close and asks again or reports the stream broken.
        }
        finally
        {
            Interlocked.Decrement(ref _connections);
        }
    }

    private static async Task WatchHangUpAsync(NetworkStream stream, CancellationTokenSource connection)
    {
        try
        {
            var one = new byte[1];
            while (await stream.ReadAsync(one, connection.Token).ConfigureAwait(false) > 0) { }
        }
        catch { }
        try { connection.Cancel(); } catch (ObjectDisposedException) { }
    }

    private async Task RelayAsync(NetworkStream stream, (string Url, long Total) entry, string method, string? range, CancellationToken ct)
    {
        var total = entry.Total;
        var (start, end) = ParseRange(range);
        var firstEnd = Math.Min(start + FirstChunkBytes - 1, end ?? long.MaxValue);
        if (total >= 0) firstEnd = Math.Min(firstEnd, total - 1);
        if (total >= 0 && start >= total)
        {
            await WriteHeadAsync(stream, 416, "Range Not Satisfiable", 0, $"bytes */{total}", null, ct).ConfigureAwait(false);
            return;
        }
        // The first range answers the head too (status, size, type).
        var first = await _fetch(entry.Url, start, firstEnd, ct).ConfigureAwait(false);
        Fetched.Enqueue((start, firstEnd));
        if (first.Status is not (200 or 206))
        {
            first.Dispose();
            await WriteHeadAsync(stream, first.Status == 403 ? 403 : 502, first.Status == 403 ? "Forbidden" : "Bad Gateway", 0, null, null, ct).ConfigureAwait(false);
            return;
        }
        if (first.Total >= 0) total = first.Total;
        if (total < 0)
        {
            first.Dispose();
            await WriteHeadAsync(stream, 502, "Bad Gateway", 0, null, null, ct).ConfigureAwait(false);
            return;
        }
        var last = Math.Min(end ?? total - 1, total - 1);
        var partial = range != null;
        await WriteHeadAsync(stream, partial ? 206 : 200, partial ? "Partial Content" : "OK", last - start + 1,
            partial ? $"bytes {start}-{last}/{total}" : null, first.ContentType, ct).ConfigureAwait(false);
        if (method == "HEAD") { first.Dispose(); return; }

        var pos = start;
        var current = first;
        var currentEnd = Math.Min(firstEnd, last);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            using (current)
            {
                int n;
                while (pos <= currentEnd && (n = await ReadIdleLimitedAsync(current.Body, buffer.AsMemory(0, (int)Math.Min(buffer.Length, currentEnd - pos + 1)), ct).ConfigureAwait(false)) > 0)
                {
                    await stream.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    pos += n;
                }
            }
            if (pos > last) break;
            if (pos <= currentEnd) break; // the upstream range ended early: close, the decoder asks again
            currentEnd = Math.Min(last, pos + ChunkBytes - 1);
            current = await _fetch(entry.Url, pos, currentEnd, ct).ConfigureAwait(false);
            Fetched.Enqueue((pos, currentEnd));
            if (current.Status is not (200 or 206)) { current.Dispose(); break; }
        }
    }

    /// <summary>One read of an upstream body, given up after <see cref="UpstreamIdleLimit"/> without data.</summary>
    private static async Task<int> ReadIdleLimitedAsync(Stream body, Memory<byte> buffer, CancellationToken ct)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        idle.CancelAfter(UpstreamIdleLimit);
        return await body.ReadAsync(buffer, idle.Token).ConfigureAwait(false);
    }

    // Diagnostic, off unless NOCTIS_MV_RELAY_FAIL_AFTER names seconds: the first stream registered
    // answers 403 from that long after its registration on (an expired stream, to try recovery live).
    private static readonly int s_failAfter = int.TryParse(Environment.GetEnvironmentVariable("NOCTIS_MV_RELAY_FAIL_AFTER"), out var sec) ? sec : 0;
    private string? _firstToken;
    private long _firstAt;

    private bool FailForDiagnostics(string token)
    {
        if (s_failAfter <= 0) return false;
        lock (_lock)
        {
            if (_firstToken == null) { _firstToken = token; _firstAt = Environment.TickCount64; }
            return token == _firstToken && Environment.TickCount64 - _firstAt > s_failAfter * 1000L;
        }
    }

    internal static (long Start, long? End) ParseRange(string? range)
    {
        if (string.IsNullOrEmpty(range) || !range.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return (0, null);
        var spec = range[6..].Split(',')[0].Trim();
        var dash = spec.IndexOf('-');
        if (dash <= 0) return (0, null); // a suffix range is not something the decoder asks for
        var start = long.TryParse(spec.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? s : 0;
        long? end = dash < spec.Length - 1 && long.TryParse(spec.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var e) ? e : null;
        return (start, end);
    }

    private static async Task<(string? Method, string? Path, string? Range)> ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var filled = 0;
        while (filled < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(filled), ct).ConfigureAwait(false);
            if (n == 0) return (null, null, null);
            filled += n;
            var text = Encoding.ASCII.GetString(buffer, 0, filled);
            var endOfHead = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (endOfHead < 0) continue;
            var lines = text[..endOfHead].Split("\r\n");
            var parts = lines[0].Split(' ');
            if (parts.Length < 2) return (null, null, null);
            string? range = null;
            foreach (var line in lines.Skip(1))
                if (line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) range = line[6..].Trim();
            return (parts[0], parts[1], range);
        }
        return (null, null, null);
    }

    private static Task WriteHeadAsync(NetworkStream stream, int status, string reason, long length, string? contentRange, string? type, CancellationToken ct)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"HTTP/1.1 {status} {reason}\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        sb.Append(CultureInfo.InvariantCulture, $"Content-Length: {length}\r\n");
        if (contentRange != null) sb.Append("Content-Range: ").Append(contentRange).Append("\r\n");
        sb.Append("Content-Type: ").Append(type ?? "application/octet-stream").Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");
        return stream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct).AsTask();
    }

    private static async Task<UpstreamRange> HttpFetch(string url, long start, long end, CancellationToken ct)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Range = new RangeHeaderValue(start, end);
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/130.0.0.0 Safari/537.36");
        var response = await s_http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var total = response.Content.Headers.ContentRange?.Length ?? (response.StatusCode == HttpStatusCode.OK ? response.Content.Headers.ContentLength ?? -1 : -1);
        var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        return new UpstreamRange((int)response.StatusCode, new ResponseStream(body, response), total, response.Content.Headers.ContentType?.MediaType);
    }

    /// <summary>The body, disposing its response with it.</summary>
    private sealed class ResponseStream(Stream inner, HttpResponseMessage response) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => inner.ReadAsync(buffer, ct);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            if (disposing) { inner.Dispose(); response.Dispose(); }
            base.Dispose(disposing);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _cts?.Cancel();
            try { _listener?.Stop(); } catch { }
            _listener = null;
        }
    }
}
