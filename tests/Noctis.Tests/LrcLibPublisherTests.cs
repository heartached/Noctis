using System.Net;
using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.Services.Lyrics;
using Noctis.Services.LyricsStudio;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-13: Lyrics Studio's "Publish to LRCLIB". The proof of work is LRCGET's (SHA-256 of
/// prefix + decimal nonce, not above the target), checked here against a challenge LRCLIB itself
/// gave on 12-13 and a nonce found for it by another program; the request and the Lyricsfile are
/// what LRCLIB's docs and its own records show; the Studio asks first and uploads one song.
/// </summary>
public class LrcLibPublisherTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "NoctisTests", "lrclib-publish-" + Guid.NewGuid().ToString("N"));
    public LrcLibPublisherTests() => Directory.CreateDirectory(_tmp);
    public void Dispose() { try { Directory.Delete(_tmp, true); } catch { } }

    private const string Prefix = "wuJ5wCmkdp6coPn6mK5IgOo9mrMmOuRE";
    private const string Target = "000000FF00000000000000000000000000000000000000000000000000000000";

    [Fact]
    public void ProofOfWork_FindsTheNonceOfARealChallenge()
        => Assert.Equal(631583, LrcLibPublisher.SolveChallenge(Prefix, Target));

    [Fact]
    public void ProofOfWork_TakesTheFirstNonceNotAboveTheTarget_AndStopsWhenCancelled()
    {
        // An easy target: about one digest in 256 starts with a zero byte.
        var easy = "00" + new string('F', 62);
        var nonce = LrcLibPublisher.SolveChallenge("abc", easy);
        byte[] Digest(long n) => System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("abc" + n));
        Assert.Equal(0, Digest(nonce)[0]);
        Assert.All(Enumerable.Range(0, (int)nonce), n => Assert.NotEqual(0, Digest(n)[0]));

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => LrcLibPublisher.SolveChallenge("abc", new string('0', 64), cts.Token));
        Assert.Throws<FormatException>(() => LrcLibPublisher.SolveChallenge("abc", "00FF"));
    }

    private static AlignedLine Line(string text, double start, double end, params (string Text, double Start)[] words) =>
        new(text, TimeSpan.FromSeconds(start), TimeSpan.FromSeconds(end),
            words.Select((w, i) => new AlignedWord(w.Text, TimeSpan.FromSeconds(w.Start),
                TimeSpan.FromSeconds(i + 1 < words.Length ? words[i + 1].Start : end))).ToList(), 1, false);

    private static LrcLibSubmission Submission(bool words = true) => new("Lamar Avenue", "$uicideboy$", "YIN YANG TAPES: Spring Season", TimeSpan.FromSeconds(95.4),
        new[]
        {
            words ? Line("Yeah: it's \"hot\"", 1.5, 3, ("Yeah:", 1.5), ("it's", 2), ("\"hot\"", 2.5)) : Line("Yeah: it's \"hot\"", 1.5, 3),
            words ? Line("Second line", 3, 5.25, ("Second", 3), ("line", 4)) : Line("Second line", 3, 5.25),
        });

    [Fact]
    public void Lyricsfile_IsWhatLrcLibStores_AndReadsBackWordForWord()
    {
        var yaml = LyricsfileWriter.Write(Submission());

        Assert.StartsWith("version:", yaml);
        Assert.True(LyricsfileParser.LooksLikeLyricsfile(yaml));
        Assert.Contains("duration_ms: 95000", yaml);
        Assert.Contains("start_ms: 1500", yaml);
        Assert.Contains("end_ms: 5250", yaml);
        Assert.Contains("words:", yaml);
        // LRCLIB's own rule for a word-synced record (LrcLibResult.HasWordSyncedLyricsfile).
        Assert.True(new LrcLibResult { Lyricsfile = yaml }.HasWordSyncedLyricsfile);

        var (lines, plain) = LyricsfileParser.Parse(yaml);
        Assert.Equal(new[] { "Yeah: it's \"hot\"", "Second line" }, lines!.Select(l => l.Text));
        Assert.Equal(TimeSpan.FromSeconds(1.5), lines![0].Timestamp);
        Assert.Equal(new[] { "Yeah: ", "it's ", "\"hot\"" }, lines[0].Words!.Select(w => w.Text));
        Assert.Equal(TimeSpan.FromSeconds(2.5), lines[0].Words![2].Start);
        Assert.Equal("Yeah: it's \"hot\"\nSecond line", plain!.Replace("\r\n", "\n").Trim());
    }

    private sealed class Server : HttpMessageHandler
    {
        public readonly List<(string Path, string? Token, string? Agent, string Body)> Requests = new();
        public Func<string, HttpResponseMessage> Publish = _ => new HttpResponseMessage(HttpStatusCode.Created);
        public string Target = "00" + new string('F', 62);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            Requests.Add((request.RequestUri!.AbsolutePath, request.Headers.TryGetValues("X-Publish-Token", out var t) ? t.Single() : null,
                request.Headers.TryGetValues("User-Agent", out var a) ? string.Join(" ", a) : null, body));
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("lrclib.net", request.RequestUri.Host);
            return request.RequestUri.AbsolutePath == "/api/request-challenge"
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent($$"""{"prefix":"abc","target":"{{Target}}"}""", Encoding.UTF8, "application/json") }
                : Publish(body);
        }
    }

    [Fact]
    public async Task Publish_AsksForAChallenge_ThenSendsTheLyricsWithItsToken()
    {
        var server = new Server();
        await new LrcLibPublisher(new HttpClient(server)).PublishAsync(Submission());

        Assert.Equal(new[] { "/api/request-challenge", "/api/publish" }, server.Requests.Select(r => r.Path));
        Assert.All(server.Requests, r => Assert.Equal("Noctis (https://github.com/heartached/Noctis)", r.Agent));
        Assert.Null(server.Requests[0].Token);
        var expected = LrcLibPublisher.SolveChallenge("abc", server.Target);
        Assert.Equal($"abc:{expected}", server.Requests[1].Token);

        using var json = JsonDocument.Parse(server.Requests[1].Body);
        var o = json.RootElement;
        Assert.Equal("Lamar Avenue", o.GetProperty("trackName").GetString());
        Assert.Equal("$uicideboy$", o.GetProperty("artistName").GetString());
        Assert.Equal("YIN YANG TAPES: Spring Season", o.GetProperty("albumName").GetString());
        Assert.Equal(95, o.GetProperty("duration").GetDouble());
        Assert.Equal("Yeah: it's \"hot\"\nSecond line", o.GetProperty("plainLyrics").GetString()!.Replace("\r\n", "\n").Trim());
        var synced = o.GetProperty("syncedLyrics").GetString()!;
        Assert.Contains("[00:01.50]", synced);
        Assert.DoesNotContain("<", synced);   // line-synced LRC; the word timings ride in the Lyricsfile
        Assert.True(new LrcLibResult { Lyricsfile = o.GetProperty("lyricsfile").GetString() }.HasWordSyncedLyricsfile);
    }

    [Fact]
    public async Task Publish_WithoutWordTimings_SendsNoLyricsfile()
    {
        var server = new Server();
        await new LrcLibPublisher(new HttpClient(server)).PublishAsync(Submission(words: false));
        using var json = JsonDocument.Parse(server.Requests[1].Body);
        Assert.False(json.RootElement.TryGetProperty("lyricsfile", out _));
        Assert.Contains("[00:03.00]", json.RootElement.GetProperty("syncedLyrics").GetString());
    }

    [Theory]
    [InlineData(400, """{"code":400,"name":"IncorrectPublishTokenError","message":"The provided publish token is incorrect"}""", "The provided publish token is incorrect", false)]
    [InlineData(422, "Failed to deserialize the JSON body into the target type: missing field `trackName`", "Failed to deserialize the JSON body into the target type: missing field `trackName`", false)]
    [InlineData(429, "", "LRCLIB answered 429.", true)]
    [InlineData(503, """{"message":"Server overloaded"}""", "Server overloaded", true)]
    public async Task ARefusal_IsToldInLrcLibsOwnWords_AndIsNotSentAgain(int status, string body, string message, bool busy)
    {
        var server = new Server { Publish = _ => new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) } };
        var ex = await Assert.ThrowsAsync<LrcLibPublishException>(() => new LrcLibPublisher(new HttpClient(server)).PublishAsync(Submission()));
        Assert.Equal(message, ex.Message);
        Assert.Equal(busy, ex.IsBusy);
        Assert.Equal(2, server.Requests.Count);   // one challenge, one publish: a token is never reused
    }

    // ── The Studio's command ──

    private sealed class FakePublisher : ILrcLibPublisher
    {
        public readonly List<LrcLibSubmission> Sent = new();
        public Exception? Fail;
        public Task PublishAsync(LrcLibSubmission submission, CancellationToken ct = default)
        {
            Sent.Add(submission);
            return Fail is null ? Task.CompletedTask : Task.FromException(Fail);
        }
    }

    private sealed class NoEngine : ILyricsStudioEngine
    {
        public NoEngine(string root) => Models = StudioTestModel.Installed(root);
        public bool HasFfmpeg => true;
        public WhisperModelManager Models { get; }
        public IDisposable OpenSession(WhisperModelSize model) => throw new InvalidOperationException("publishing runs nothing");
        public Task<LyricsStudioResult> ProcessAsync(Track track, LyricsStudioOptions options, IProgress<LyricsStudioProgress>? progress, CancellationToken ct)
            => throw new InvalidOperationException("publishing runs nothing");
    }

    private async Task<(LyricsStudioViewModel Vm, FakePublisher Publisher, List<string> Asked, List<string> Notices, AppSettings Settings)> StudioAsync(
        string? album = "Short n' Sweet", bool confirm = true)
    {
        var track = new Track { Title = "Espresso", Artist = "Sabrina Carpenter", Album = album ?? "", Duration = TimeSpan.FromSeconds(175.4), FilePath = Path.Combine(_tmp, Guid.NewGuid().ToString("N") + ".mp3") };
        File.WriteAllText(Path.ChangeExtension(track.FilePath, ".lrc"),
            "[00:01.00]<00:01.00>Now <00:01.40>he's <00:01.80>thinkin'\n[00:03.00]<00:03.00>bout <00:03.50>me\n");
        var settings = new AppSettings { LyricsStudioWordTimings = true };
        var publisher = new FakePublisher();
        var asked = new List<string>();
        var notices = new List<string>();
        var vm = new LyricsStudioViewModel(new[] { track }, new NoEngine(_tmp), new LyricsWriter(null!, null), new FakeLibraryService(), null, () => settings, _ => { })
        {
            AutoTick = false,
            Confirm = m => { asked.Add(m); return Task.FromResult(confirm); },
            ShowNotice = notices.Add,
        };
        Assert.False(vm.ShowPublish);
        vm.LrcLibPublisher = publisher;
        Assert.True(vm.ShowPublish);
        vm.Selected = vm.Queue[0];
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (vm.ReviewLines.Count == 0 && DateTime.UtcNow < deadline) { await Task.Delay(20); Dispatcher.UIThread.RunJobs(); }
        Assert.Equal(2, vm.ReviewLines.Count);
        return (vm, publisher, asked, notices, settings);
    }

    [AvaloniaFact]
    public async Task Studio_AsksFirst_ThenPublishesTheLyricsOnScreen_AndSaysSo()
    {
        var (vm, publisher, asked, notices, _) = await StudioAsync();
        Assert.True(vm.CanPublish);

        await vm.PublishToLrcLibCommand.ExecuteAsync(null);

        var question = Assert.Single(asked);
        Assert.Contains("Espresso", question);
        Assert.Contains("Sabrina Carpenter · Short n' Sweet", question);
        Assert.Contains("public", question);
        var sent = Assert.Single(publisher.Sent);
        Assert.Equal(("Espresso", "Sabrina Carpenter", "Short n' Sweet"), (sent.Title, sent.Artist, sent.Album));
        Assert.Equal(TimeSpan.FromSeconds(175.4), sent.Duration);
        Assert.Equal(new[] { "Now he's thinkin'", "bout me" }, sent.Lines.Select(l => l.Text));
        Assert.Equal(3, sent.Lines[0].Words.Count);
        Assert.Equal("Published to LRCLIB · word timings", vm.Queue[0].StatusText);
        Assert.Equal("Published to LRCLIB · word timings", Assert.Single(notices));
        Assert.False(vm.IsPublishing);
        Assert.True(vm.CanPublish);
        // Nothing was written to disk and the song is still to be saved.
        Assert.NotEqual(LyricsStudioViewModel.StudioStatus.Saved, vm.Queue[0].Status);
    }

    [AvaloniaFact]
    public async Task Studio_SaidNo_PublishesNothing()
    {
        var (vm, publisher, asked, notices, _) = await StudioAsync(confirm: false);
        await vm.PublishToLrcLibCommand.ExecuteAsync(null);
        Assert.Single(asked);
        Assert.Empty(publisher.Sent);
        Assert.Empty(notices);
    }

    [AvaloniaFact]
    public async Task Studio_WithoutAnAlbum_SaysWhatIsMissing_AndDoesNotAsk()
    {
        var (vm, publisher, asked, notices, _) = await StudioAsync(album: null);
        await vm.PublishToLrcLibCommand.ExecuteAsync(null);
        Assert.Empty(asked);
        Assert.Empty(publisher.Sent);
        Assert.Equal("LRCLIB needs the title, artist, album and length. Fill in the missing tags first.", Assert.Single(notices));
    }

    [AvaloniaFact]
    public async Task Studio_WordTimingsOff_PublishesLineTimings_AndARefusalIsTold()
    {
        var (vm, publisher, _, notices, _) = await StudioAsync();
        vm.WordTimings = false;
        await vm.PublishToLrcLibCommand.ExecuteAsync(null);
        Assert.All(publisher.Sent[0].Lines, l => Assert.Empty(l.Words));
        Assert.Equal("Published to LRCLIB · line timings", notices[^1]);

        publisher.Fail = new LrcLibPublishException("The provided publish token is incorrect");
        await vm.PublishToLrcLibCommand.ExecuteAsync(null);
        Assert.Equal("Couldn't publish to LRCLIB: The provided publish token is incorrect", notices[^1]);
        publisher.Fail = new LrcLibPublishException("busy", busy: true);
        await vm.PublishToLrcLibCommand.ExecuteAsync(null);
        Assert.Equal("LRCLIB is busy. Try again in a minute.", notices[^1]);
        Assert.False(vm.IsPublishing);
    }
}
