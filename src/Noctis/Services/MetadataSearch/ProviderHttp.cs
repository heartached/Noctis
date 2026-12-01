using System.Net;
using System.Reflection;

namespace Noctis.Services.MetadataSearch;

/// <summary>
/// The HTTP side of one metadata provider: pacing, a per-URL response cache, bounded reads,
/// and one polite retry when the service says "slow down". 404 is an answer ("no such id"),
/// every other failure throws so the engine can report the provider as failed rather than
/// pretend it found nothing.
/// </summary>
public sealed class ProviderHttp
{
    /// <summary>Project page used as the contact in User-Agent strings (MusicBrainz requires
    /// "Application/version ( contact-url )" and throttles anonymous agents).</summary>
    public const string ProjectUrl = "https://github.com/heartached/Noctis";

    /// <summary>"Noctis/1.5.9 ( https://github.com/heartached/Noctis )".</summary>
    public static string UserAgent { get; } =
        $"Noctis/{Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0"} ( {ProjectUrl} )";

    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Retries MusicBrainz needs after a 503. Its servers shed load per request, not per
    /// client: measured 11-30 at one request every ~2 s, 16 of 40 searches came back 503
    /// ("X-RateLimit-Zone: search" or "global", Retry-After: 1) in runs of up to three in a
    /// row (~6 s), each run followed by a normal 200. One retry turned about one search in
    /// five into "MusicBrainz offline"; four ride out every run measured.
    /// </summary>
    public const int MusicBrainzRetries = 4;

    private readonly HttpClient _http;
    private readonly RequestPacer _pacer;
    private readonly LruCache<string, string>? _cache;
    private readonly Action<HttpRequestMessage>? _configure;
    private readonly int _retries;

    public ProviderHttp(HttpClient http, RequestPacer pacer, LruCache<string, string>? cache = null,
        Action<HttpRequestMessage>? configure = null, int retries = 1)
    {
        _http = http;
        _pacer = pacer;
        _cache = cache;
        _configure = configure;
        _retries = Math.Max(0, retries);
    }

    /// <summary>GETs <paramref name="url"/> as text. Null on 404; throws
    /// <see cref="HttpRequestException"/> on any other failure.</summary>
    public async Task<string?> GetStringAsync(string url, CancellationToken ct)
    {
        if (_cache is not null && _cache.TryGet(url, out var cached)) return cached;

        for (var attempt = 0; ; attempt++)
        {
            // Queueing for the service's rate is not the provider being slow.
            using (ProviderBudget.Current?.Pause())
                await _pacer.WaitAsync(ct).ConfigureAwait(false);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            // Per-request headers win over the shared client's defaults ("Noctis/1.0").
            req.Headers.UserAgent.ParseAdd(UserAgent);
            req.Headers.Accept.ParseAdd("application/json");
            _configure?.Invoke(req);

            using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.StatusCode == HttpStatusCode.NotFound) return null;

            if ((resp.StatusCode == HttpStatusCode.ServiceUnavailable || resp.StatusCode == HttpStatusCode.TooManyRequests)
                && attempt < _retries)
            {
                // MusicBrainz answers 503 and Apple 429/403 when they want us to back off. A
                // little longer each time, so a run of refusals is waited out, not hammered.
                var delay = resp.Headers.RetryAfter?.Delta ?? TimeSpan.FromMilliseconds(1500);
                delay += TimeSpan.FromMilliseconds(500 * attempt);
                await Task.Delay(delay > MaxRetryAfter ? MaxRetryAfter : delay, ct).ConfigureAwait(false);
                continue;
            }

            if (!resp.IsSuccessStatusCode)
                throw new HttpRequestException($"HTTP {(int)resp.StatusCode}", null, resp.StatusCode);

            var body = await HttpSafety.ReadStringBoundedAsync(resp.Content, ct: ct).ConfigureAwait(false);
            _cache?.Set(url, body);
            return body;
        }
    }
}
