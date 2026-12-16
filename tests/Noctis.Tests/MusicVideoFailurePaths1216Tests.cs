using Avalonia.Headless.XUnit;
using Noctis.Localization;
using Noctis.Models;
using Noctis.Services.YouTube;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-16 (owner: "sometimes it doesn't work at all"): the ways from a song to its music video's
/// first frame that left nothing on screen and said nothing.
/// </summary>
public class MusicVideoFailurePaths1216Tests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-mvfail-" + Guid.NewGuid().ToString("N")[..8]);

    public MusicVideoFailurePaths1216Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>yt-dlp's line for an age-restricted video (YouTube's playability reason).</summary>
    internal const string AgeStderr =
        "ERROR: [youtube] AgeGate0001: Sign in to confirm your age. This video may be inappropriate for some users. " +
        "Use --cookies-from-browser or --cookies for the authentication. See  https://github.com/yt-dlp/yt-dlp/wiki/FAQ#how-do-i-pass-cookies-to-yt-dlp  for how to manually pass cookies.";

    internal const string BotStderr =
        "ERROR: [youtube] dQw4w9WgXcQ: Sign in to confirm you’re not a bot. Use --cookies-from-browser or --cookies for the authentication.";

    // ── An age-restricted video is not a bot check ──

    [Fact]
    public void AnAgeRestrictedVideo_IsNotABotCheck_NorABlockedYtDlp()
    {
        // Before: "Sign in to confirm" matched both, so one age-restricted video started the
        // 30-minute bot-check pause for every song's video, with the bot-check message.
        Assert.False(YtDlpParsing.IsBotCheckError(AgeStderr));
        Assert.Equal(YtDlpFailureKind.Other, YtDlpParsing.ClassifyFailure(AgeStderr));
        Assert.Equal(YtDlpFailureKind.Other, YtDlpParsing.ClassifyFailure(AgeStderr, cookiesFromBrowser: true));
        Assert.False(YtDlpParsing.IsBlockedError(AgeStderr)); // no yt-dlp update and retry for it
        Assert.True(YtDlpParsing.IsAgeRestrictedError(AgeStderr));
        Assert.True(YtDlpParsing.IsUnplayableHere(AgeStderr));

        // The bot check stays one.
        Assert.True(YtDlpParsing.IsBotCheckError(BotStderr));
        Assert.Equal(YtDlpFailureKind.BotCheck, YtDlpParsing.ClassifyFailure(BotStderr));
        Assert.False(YtDlpParsing.IsAgeRestrictedError(BotStderr));
        Assert.False(YtDlpParsing.IsUnplayableHere(BotStderr));
    }

    // ── The service ──

    private sealed class Source : IYouTubeVideoSource
    {
        public bool IsAvailable => true;
        public List<string> Resolves { get; } = new();
        public string SearchOutput { get; set; } = string.Empty;
        /// <summary>Per video id: what its resolve throws (null: it resolves).</summary>
        public Dictionary<string, Exception> ResolveErrors { get; } = new();
        /// <summary>The next N resolves fail with a passing error (network trouble).</summary>
        public int TransientFailures { get; set; }

        public Task<IReadOnlyList<YouTubeVideoInfo>> SearchAsync(string query, int count, CancellationToken ct) =>
            Task.FromResult(YtDlpParsing.ParseVideoInfos(SearchOutput));

        public Task<YouTubeVideoInfo?> GetInfoAsync(string url, CancellationToken ct) => Task.FromResult<YouTubeVideoInfo?>(null);

        public Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct)
        {
            lock (Resolves) Resolves.Add(videoId);
            if (TransientFailures > 0)
            {
                TransientFailures--;
                return Task.FromException<string>(new YtDlpRunException(1, "ERROR: [youtube] x: Unable to download API page: <urlopen error timed out>", "Unable to download API page"));
            }
            if (ResolveErrors.TryGetValue(videoId, out var e)) return Task.FromException<string>(e);
            return Task.FromResult($"https://rr1---sn-x.googlevideo.com/videoplayback?expire=1795679982&id={videoId}");
        }
    }

    private static string Line(string id, string title, string channel, double duration, long views, bool verified = true) =>
        System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id, ["title"] = title, ["channel"] = channel, ["duration"] = duration,
            ["view_count"] = views, ["channel_is_verified"] = verified,
        });

    private static Track Song() => new()
    {
        Id = Guid.NewGuid(),
        Title = "Whisper My Name",
        Artist = "Drake",
        Duration = TimeSpan.FromSeconds(223),
        FilePath = @"C:\Music\Drake\Whisper My Name.flac",
    };

    private static YtDlpRunException Age(string id) => new(1, AgeStderr.Replace("AgeGate0001", id), "Sign in to confirm your age.");

    private (MusicVideoStreamService Service, MusicVideoChoiceStore Store, Source Source) Make()
    {
        var source = new Source
        {
            SearchOutput = string.Join("\n",
                Line("OfficialAg1", "Drake - Whisper My Name (Official Music Video)", "DrakeVEVO", 310, 20_000_000),
                Line("OfficialCl1", "Drake - Whisper My Name (Official Video) (Clean)", "Drake", 226, 3_000_000)),
        };
        var store = new MusicVideoChoiceStore(Path.Combine(_dir, "choices.json"));
        return (new MusicVideoStreamService(source, store), store, source);
    }

    [Fact]
    public async Task AutomaticMatch_AnAgeRestrictedPick_GivesWayToTheNextCandidate_AndPausesNothing()
    {
        var (service, store, source) = Make();
        source.ResolveErrors["OfficialAg1"] = Age("OfficialAg1");
        var track = Song();

        var lookup = await service.LookUpForTrackAsync(track, autoFind: true, CancellationToken.None);

        Assert.NotNull(lookup.Stream);
        Assert.Equal("OfficialCl1", lookup.Stream!.VideoId);
        Assert.Equal(new[] { "OfficialAg1", "OfficialCl1" }, source.Resolves);
        Assert.Equal("OfficialCl1", store.Get(track.Id)!.VideoId); // remembered: the next play goes straight there
        Assert.False(service.IsCoolingDown);
        Assert.Null(service.LastProblem);
    }

    [Fact]
    public async Task UsersChoice_AgeRestricted_SaysWhy_AndKeepsTheChoice()
    {
        var (service, store, source) = Make();
        var track = Song();
        service.SetUserVideo(track, new YouTubeVideoInfo("OfficialAg1", "Drake - Whisper My Name (Official Music Video)", "DrakeVEVO", 310));
        source.ResolveErrors["OfficialAg1"] = Age("OfficialAg1");

        var lookup = await service.LookUpForTrackAsync(track, autoFind: true, CancellationToken.None);

        Assert.Null(lookup.Stream);
        Assert.Equal(MusicVideoLookupFailure.Unplayable, lookup.Failure);
        Assert.Equal(Loc.T("MusicVideo.AgeRestricted"), lookup.Message);
        Assert.Equal("OfficialAg1", store.Get(track.Id)!.VideoId); // the user's choice stays theirs
        Assert.False(service.IsCoolingDown);
    }

    [Fact]
    public async Task NetworkTrouble_IsTransient_ABotCheckIsNot()
    {
        var (service, _, source) = Make();
        var track = Song();
        service.SetUserVideo(track, new YouTubeVideoInfo("OfficialCl1", "x", "Drake", 226));
        source.TransientFailures = 1;
        var first = await service.LookUpForTrackAsync(track, autoFind: false, CancellationToken.None);
        Assert.Equal(MusicVideoLookupFailure.Transient, first.Failure);
        var second = await service.LookUpForTrackAsync(track, autoFind: false, CancellationToken.None);
        Assert.NotNull(second.Stream);

        // YouTube's bot check: not worth asking again soon; the cool-down starts.
        var other = Song();
        service.SetUserVideo(other, new YouTubeVideoInfo("OtherVideo1", "x", "Drake", 226));
        source.ResolveErrors["OtherVideo1"] = new YtDlpAccessException(YtDlpFailureKind.BotCheck, null, new YtDlpRunException(1, BotStderr, "bot")); // as YtDlpTool throws it
        var bot = await service.LookUpForTrackAsync(other, autoFind: false, CancellationToken.None);
        Assert.Equal(MusicVideoLookupFailure.Access, bot.Failure);
        Assert.True(service.IsCoolingDown);
    }

    // ── The player ──

    private static PlayerViewModel Player(MusicVideoStreamService service) =>
        new(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService())
        {
            MusicVideosEnabled = true,
            MusicVideoAutoFindEnabled = true,
            MusicVideoStreams = service,
            StreamRetryDelay = (_, _) => Task.CompletedTask,
            IsNetworkUp = () => true,
        };

    [AvaloniaFact]
    public async Task Player_AFirstLookupThatFailsOnTheNetwork_IsTriedAgain()
    {
        // Before: a resolve that failed once (a timeout, a dropped connection) left the song
        // without its video until the next time it played.
        var (service, _, source) = Make();
        var track = Song();
        service.SetUserVideo(track, new YouTubeVideoInfo("OfficialCl1", "x", "Drake", 226));
        source.TransientFailures = 2;
        var vm = Player(service);
        vm.CurrentTrack = track;
        await vm.MusicVideoStreamTask;

        Assert.True(vm.IsStreamingMusicVideo);
        Assert.Contains("id=OfficialCl1", vm.CurrentMusicVideoPath);
        Assert.Equal(3, source.Resolves.Count);
    }

    [AvaloniaFact]
    public async Task Player_NetworkTroubleThatLasts_GivesUpAfterThreeRetries_AndSaysSo()
    {
        var (service, _, source) = Make();
        var track = Song();
        service.SetUserVideo(track, new YouTubeVideoInfo("OfficialCl1", "x", "Drake", 226));
        source.TransientFailures = 100;
        var vm = Player(service);
        var toasts = new List<PlayerToast>();
        vm.ToastRequested += (_, t) => toasts.Add(t);
        vm.CurrentTrack = track;
        await vm.MusicVideoStreamTask;

        Assert.False(vm.IsStreamingMusicVideo);
        Assert.Equal(1 + PlayerViewModel.StreamRetryDelays.Length, source.Resolves.Count);
        var toast = Assert.Single(toasts);
        Assert.StartsWith(Loc.T("MusicVideo.LastLookupFailed", "").TrimEnd(), toast.Detail);
    }

    [AvaloniaFact]
    public async Task Player_AnAutomaticMatchThatCannotPlay_StaysQuiet()
    {
        var (service, _, source) = Make();
        source.ResolveErrors["OfficialAg1"] = Age("OfficialAg1");
        source.ResolveErrors["OfficialCl1"] = Age("OfficialCl1");
        var vm = Player(service);
        var toasts = new List<PlayerToast>();
        vm.ToastRequested += (_, t) => toasts.Add(t);
        vm.CurrentTrack = Song();
        await vm.MusicVideoStreamTask;

        Assert.False(vm.IsStreamingMusicVideo);
        Assert.Empty(toasts);
        Assert.False(service.IsCoolingDown);
    }

    [AvaloniaFact]
    public async Task Player_TheUsersVideoCannotPlay_ThePillSaysWhy()
    {
        var (service, _, source) = Make();
        var track = Song();
        service.SetUserVideo(track, new YouTubeVideoInfo("OfficialAg1", "x", "DrakeVEVO", 310));
        source.ResolveErrors["OfficialAg1"] = Age("OfficialAg1");
        var vm = Player(service);
        var toasts = new List<PlayerToast>();
        vm.ToastRequested += (_, t) => toasts.Add(t);
        vm.CurrentTrack = track;
        await vm.MusicVideoStreamTask;

        Assert.False(vm.IsStreamingMusicVideo);
        var toast = Assert.Single(toasts);
        Assert.Equal(Loc.T("MusicVideo.CantPlayToast"), toast.Headline);
        Assert.Equal(Loc.T("MusicVideo.AgeRestricted"), toast.Detail);
        Assert.Single(source.Resolves); // the video itself cannot play: not asked again
    }
}
