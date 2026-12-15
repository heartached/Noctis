using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Noctis.Services.LyricsStudio;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Noctis.Services.Lyrics;

/// <summary>What one publish sends: the song as LRCLIB files it, and the lyrics as reviewed.</summary>
public sealed record LrcLibSubmission(string Title, string Artist, string Album, TimeSpan Duration, IReadOnlyList<AlignedLine> Lines);

/// <summary>A publish LRCLIB did not take: <see cref="Exception.Message"/> is its own answer, or the network's.</summary>
public sealed class LrcLibPublishException(string message, bool busy = false, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>LRCLIB answered 429 or 503: up, just not taking it now.</summary>
    public bool IsBusy { get; } = busy;
}

public interface ILrcLibPublisher
{
    /// <summary>Publishes the lyrics to LRCLIB's public database. Throws <see cref="LrcLibPublishException"/>
    /// when LRCLIB refuses or cannot be reached; cancelling throws <see cref="OperationCanceledException"/>.</summary>
    Task PublishAsync(LrcLibSubmission submission, CancellationToken ct = default);
}

/// <summary>
/// Publishes lyrics to LRCLIB (Discord 12-13, asked for Lyrics Studio). Its API (lrclib.net/docs.md,
/// read 12-13): open to any application with no key or account; <c>POST /api/request-challenge</c>
/// gives a prefix and a target, the client finds a nonce (proof of work) and sends
/// <c>POST /api/publish</c> with <c>X-Publish-Token: {prefix}:{nonce}</c>, one token per publish, a
/// challenge good for five minutes. The proof of work is LRCGET's (its challenge_solver.rs): SHA-256
/// of the prefix followed by the nonce in decimal, accepted when the digest is not above the
/// target. Word timings go up as a Lyricsfile (LRCLIB marks only those records word-synced).
/// One attempt per publish, as LRCGET does: a token must not be sent twice.
/// </summary>
public sealed class LrcLibPublisher(HttpClient http) : ILrcLibPublisher
{
    private const string BaseUrl = "https://lrclib.net/api";
    private const string UserAgent = "Noctis (https://github.com/heartached/Noctis)";

    public async Task PublishAsync(LrcLibSubmission submission, CancellationToken ct = default)
    {
        var body = BuildBody(submission);
        try
        {
            using var challengeRequest = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/request-challenge");
            challengeRequest.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            using var challengeResponse = await http.SendAsync(challengeRequest, ct).ConfigureAwait(false);
            await ThrowUnlessSuccessAsync(challengeResponse, ct).ConfigureAwait(false);
            var challenge = await HttpSafety.ReadJsonBoundedAsync<Challenge>(challengeResponse.Content, 64 * 1024, ct).ConfigureAwait(false);
            if (challenge is not { Prefix.Length: > 0, Target.Length: > 0 })
                throw new LrcLibPublishException("LRCLIB sent no challenge.");

            var nonce = await Task.Run(() => SolveChallenge(challenge.Prefix, challenge.Target, ct), ct).ConfigureAwait(false);

            using var publish = new HttpRequestMessage(HttpMethod.Post, $"{BaseUrl}/publish") { Content = JsonContent.Create(body, options: Json) };
            publish.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
            publish.Headers.TryAddWithoutValidation("X-Publish-Token", $"{challenge.Prefix}:{nonce.ToString(CultureInfo.InvariantCulture)}");
            using var response = await http.SendAsync(publish, ct).ConfigureAwait(false);
            await ThrowUnlessSuccessAsync(response, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) { throw new LrcLibPublishException(ex.Message, inner: ex); }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new LrcLibPublishException("LRCLIB did not answer in time.", inner: ex); }
        catch (Exception ex) when (ex is JsonException or FormatException or InvalidDataException) { throw new LrcLibPublishException("LRCLIB sent an answer Noctis could not read.", inner: ex); }
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record Challenge(
        [property: JsonPropertyName("prefix")] string Prefix,
        [property: JsonPropertyName("target")] string Target);

    /// <summary>The publish body: names as LRCLIB's docs give them, the length in whole seconds (LRCGET rounds too).</summary>
    internal sealed record PublishBody(string TrackName, string ArtistName, string AlbumName, double Duration,
        string? PlainLyrics, string? SyncedLyrics, string? Lyricsfile);

    /// <summary>Line-synced LRC and the plain text always; a Lyricsfile too when any word is timed
    /// (LRCLIB then stores that and ignores the other two).</summary>
    internal static PublishBody BuildBody(LrcLibSubmission s)
    {
        var lines = s.Lines.Where(l => l.Text.Trim().Length > 0).ToList();
        return new PublishBody(
            s.Title.Trim(), s.Artist.Trim(), s.Album.Trim(), Math.Round(s.Duration.TotalSeconds),
            TimedLyricsBuilder.BuildPlain(lines), TimedLyricsBuilder.BuildLrc(lines),
            lines.Any(l => l.Words.Count > 0) ? LyricsfileWriter.Write(s with { Lines = lines }) : null);
    }

    /// <summary>LRCLIB's own words when it sent any (JSON "message", or the plain text of a 422), else the status.</summary>
    private static async Task ThrowUnlessSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode) return;
        var text = string.Empty;
        try { text = (await HttpSafety.ReadStringBoundedAsync(response.Content, 64 * 1024, ct).ConfigureAwait(false)).Trim(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { }
        var message = text;
        try
        {
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                message = m.GetString() ?? text;
        }
        catch (JsonException) { }
        if (message.Length > 200) message = message[..200];
        if (message.Length == 0) message = $"LRCLIB answered {(int)response.StatusCode}.";
        throw new LrcLibPublishException(message,
            busy: response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable);
    }

    /// <summary>
    /// The nonce, counted up from 0, whose SHA-256 of <paramref name="prefix"/> + nonce (decimal) is
    /// not above <paramref name="targetHex"/> (bytes compared left to right). About 16 million
    /// tries for LRCLIB's usual target; a second or so. Throws on a target that is not a digest.
    /// </summary>
    internal static long SolveChallenge(string prefix, string targetHex, CancellationToken ct = default)
    {
        var target = Convert.FromHexString(targetHex);
        if (target.Length != SHA256.HashSizeInBytes) throw new FormatException("The challenge target is not a SHA-256 digest.");
        var prefixBytes = Encoding.UTF8.GetBytes(prefix);
        var input = new byte[prefixBytes.Length + 20];
        prefixBytes.CopyTo(input, 0);
        Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
        for (long nonce = 0; ; nonce++)
        {
            if ((nonce & 0xFFFF) == 0) ct.ThrowIfCancellationRequested();
            if (!System.Buffers.Text.Utf8Formatter.TryFormat(nonce, input.AsSpan(prefixBytes.Length), out var digits))
                throw new FormatException("The nonce does not fit.");
            SHA256.HashData(input.AsSpan(0, prefixBytes.Length + digits), digest);
            if (digest.SequenceCompareTo(target) <= 0) return nonce;
        }
    }
}

/// <summary>
/// Writes LRCGET's Lyricsfile 1.0 (the YAML LRCLIB stores and returns; shape checked against a
/// record of theirs 12-13): metadata, then each line with its text, start and end and, when timed,
/// its words (a word's text carries the space that follows it), then the plain text.
/// <see cref="LyricsfileParser"/> reads it back.
/// </summary>
public static class LyricsfileWriter
{
    private static readonly ISerializer Yaml = new SerializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull)
        .Build();

    public static string Write(LrcLibSubmission s)
    {
        static int Ms(TimeSpan t) => (int)Math.Round(Math.Max(0, t.TotalMilliseconds));
        var doc = new Doc
        {
            Metadata = new Meta
            {
                Title = s.Title.Trim(), Artist = s.Artist.Trim(), Album = s.Album.Trim(),
                DurationMs = Ms(TimeSpan.FromSeconds(Math.Round(s.Duration.TotalSeconds))),
            },
            Lines = s.Lines.Select(l => new Line
            {
                Text = l.Text.Trim(),
                StartMs = Ms(l.Start),
                EndMs = l.End > l.Start ? Ms(l.End) : null,
                Words = l.Words.Count == 0 ? null : l.Words.Select((w, i) => new Word
                {
                    Text = i == l.Words.Count - 1 || w.JoinsNext ? w.Text : w.Text + " ",
                    StartMs = Ms(w.Start),
                    EndMs = w.End > w.Start ? Ms(w.End) : null,
                }).ToList(),
            }).ToList(),
            Plain = TimedLyricsBuilder.BuildPlain(s.Lines),
        };
        return Yaml.Serialize(doc);
    }

    private sealed class Doc
    {
        public string Version { get; set; } = "1.0";
        public Meta? Metadata { get; set; }
        public List<Line>? Lines { get; set; }
        public string? Plain { get; set; }
    }

    private sealed class Meta
    {
        public string? Title { get; set; }
        public string? Artist { get; set; }
        public string? Album { get; set; }
        public int DurationMs { get; set; }
        public bool Instrumental { get; set; }
    }

    private sealed class Line
    {
        public string? Text { get; set; }
        public int StartMs { get; set; }
        public int? EndMs { get; set; }
        public List<Word>? Words { get; set; }
    }

    private sealed class Word
    {
        public string? Text { get; set; }
        public int StartMs { get; set; }
        public int? EndMs { get; set; }
    }
}
