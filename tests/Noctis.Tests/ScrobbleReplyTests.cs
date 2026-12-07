using System.Net;
using System.Text;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// A Wi-Fi sign-in page (hotel, train) answers every address with "200 OK" and its own HTML. That
/// counted as "the service took the plays", and the queue then dropped them unsent (desktop and
/// phone share these clients). Only the service's own reply, a JSON object, is a success.
/// </summary>
public class ScrobbleReplyTests
{
    private static readonly ScrobbleEntry Play = new("Gracie Abrams", "Risk", "The Secret of Us", 199, 1_800_000_000);

    private static HttpClient Http(HttpStatusCode status, string body, string type)
        => new(new AnimatedArtworkChooserTests.StubHandler(_ => Task.FromResult(
            new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, type) })));

    private const string Portal = "<html><head><title>Hotel Wi-Fi</title></head><body>Sign in to continue</body></html>";

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"scrobbles":{"@attr":{"accepted":1,"ignored":0}}}""", "application/json", ScrobbleSendResult.Ok)]
    [InlineData(HttpStatusCode.OK, Portal, "text/html", ScrobbleSendResult.Retry)]
    [InlineData(HttpStatusCode.OK, "", "text/plain", ScrobbleSendResult.Retry)]
    [InlineData(HttpStatusCode.OK, """{"error":9,"message":"Invalid session key"}""", "application/json", ScrobbleSendResult.SessionInvalid)]
    [InlineData(HttpStatusCode.OK, """{"error":16,"message":"Try again"}""", "application/json", ScrobbleSendResult.Retry)]
    [InlineData(HttpStatusCode.BadRequest, """{"error":6,"message":"Bad parameters"}""", "application/json", ScrobbleSendResult.Rejected)]
    [InlineData(HttpStatusCode.ServiceUnavailable, "down", "text/plain", ScrobbleSendResult.Retry)]
    public async Task LastFm_OnlyItsOwnReplyCounts(HttpStatusCode status, string body, string type, ScrobbleSendResult expected)
        => Assert.Equal(expected, await new LastFmScrobbleClient(Http(status, body, type)).ScrobbleAsync("key", new[] { Play }));

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"status":"ok"}""", "application/json", ScrobbleSendResult.Ok)]
    [InlineData(HttpStatusCode.OK, Portal, "text/html", ScrobbleSendResult.Retry)]
    [InlineData(HttpStatusCode.OK, "", "text/plain", ScrobbleSendResult.Retry)]
    [InlineData(HttpStatusCode.Unauthorized, """{"code":401,"error":"Invalid authorization token."}""", "application/json", ScrobbleSendResult.SessionInvalid)]
    [InlineData(HttpStatusCode.BadRequest, """{"code":400,"error":"bad"}""", "application/json", ScrobbleSendResult.Rejected)]
    [InlineData(HttpStatusCode.TooManyRequests, "", "text/plain", ScrobbleSendResult.Retry)]
    public async Task ListenBrainz_OnlyItsOwnReplyCounts(HttpStatusCode status, string body, string type, ScrobbleSendResult expected)
        => Assert.Equal(expected, await new ListenBrainzScrobbleClient(Http(status, body, type)).SubmitAsync("token", new[] { Play }));
}
