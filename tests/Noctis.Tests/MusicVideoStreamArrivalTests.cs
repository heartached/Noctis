using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.Services.YouTube;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 12-01 (Halil, v1.7.4): "it seems to find one, then fails to load it properly and
/// causes the lyrics page to kind of reload". A stream is always shown behind the lyrics, yet
/// the trace of a live run (NOCTIS_MV_TRACE) showed every arrival flip the placement to the
/// cover slot for an instant: the cover slot's decoder started on the stream (a network probe
/// and a LibVLC player) and was shut down again right after. The page must see one placement
/// per arrival, failure and recovery.
/// </summary>
public class MusicVideoStreamArrivalTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-mvarrive-" + Guid.NewGuid().ToString("N")[..8]);

    public MusicVideoStreamArrivalTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class FakeSource : IYouTubeVideoSource
    {
        private int _n;
        public bool IsAvailable => true;
        public Task<IReadOnlyList<YouTubeVideoInfo>> SearchAsync(string query, int count, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<YouTubeVideoInfo>>(Array.Empty<YouTubeVideoInfo>());
        public Task<YouTubeVideoInfo?> GetInfoAsync(string url, CancellationToken ct) => Task.FromResult<YouTubeVideoInfo?>(null);
        public Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct)
            => Task.FromResult($"https://rr1---sn-x.googlevideo.com/videoplayback?expire=1795679982&id={videoId}&n={Interlocked.Increment(ref _n)}");
    }

    private static readonly DateTime Now = DateTimeOffset.FromUnixTimeSeconds(1_795_670_000).UtcDateTime;

    [AvaloniaFact]
    public async Task ArrivalFailureAndRecovery_NeverPutTheStreamInTheCoverSlot()
    {
        var service = new MusicVideoStreamService(new FakeSource(), new MusicVideoChoiceStore(Path.Combine(_dir, "c.json"))) { Clock = () => Now };
        var vm = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService())
        {
            MusicVideosEnabled = true,
            MusicVideoStreams = service,
        };
        vm.StreamClock = () => Now;
        vm.StreamRetryDelay = (_, _) => Task.CompletedTask;
        vm.IsNetworkUp = () => true;
        var inCover = 0;
        var backdropFlips = new List<bool>();
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(PlayerViewModel.ShowsMusicVideoInCover) && vm.ShowsMusicVideoInCover) inCover++;
            if (e.PropertyName == nameof(PlayerViewModel.ShowsMusicVideoBackdrop)) backdropFlips.Add(vm.ShowsMusicVideoBackdrop);
        };
        var track = new Track { Id = Guid.NewGuid(), Title = "Never Gonna Give You Up", Artist = "Rick Astley", Duration = TimeSpan.FromSeconds(213), FilePath = @"C:\Music\x.flac" };
        service.SetUserVideo(track, new YouTubeVideoInfo("dQw4w9WgXcQ", "Official Video", "Rick Astley", 213));

        vm.CurrentTrack = track;               // arrival
        await vm.MusicVideoStreamTask;
        Assert.True(vm.ShowsMusicVideoBackdrop);
        vm.MusicVideoStreamFailedCommand.Execute(vm.CurrentMusicVideoPath); // failure, then recovery
        await vm.MusicVideoStreamTask;
        Assert.True(vm.ShowsMusicVideoBackdrop);

        Assert.Equal(0, inCover);
        // Behind the lyrics: on at the arrival, off at the failure, on at the recovery; nothing between.
        var changes = backdropFlips.Where((v, i) => i == 0 ? v : v != backdropFlips[i - 1]).ToList();
        Assert.Equal(new[] { true, false, true }, changes);
    }

    // ── Keeping in step (12-01, "choppy playback") ──

    [Fact]
    public void Clock_CarriesLibVlcsCoarseStepsForward_WhilePlaying_AndHoldsWhilePaused()
    {
        var clock = new Noctis.Controls.DecoderClock();
        Assert.Equal(-1, clock.Estimate(0));
        clock.Reset(10_000, 0);
        clock.SetPlaying(true, 0);
        // LibVLC keeps answering the requested time until its clock moves: no news.
        clock.Observe(10_000, 200);
        Assert.Equal(10_300, clock.Estimate(300));
        // Its next step re-anchors; between steps the time since is added.
        clock.Observe(10_480, 500);
        Assert.Equal(10_680, clock.Estimate(700));
        clock.Observe(10_480, 700); // the same step read again changes nothing
        Assert.Equal(10_780, clock.Estimate(800));
        // A stalled decoder is not carried forward for ever.
        Assert.Equal(10_480 + Noctis.Controls.DecoderClock.MaxCarryMs, clock.Estimate(5_000));
        // Paused: it holds where it was.
        clock.Observe(11_000, 1_000);
        clock.SetPlaying(false, 1_100);
        Assert.Equal(11_100, clock.Estimate(3_000));
        // Faster: the time since counts at that speed.
        clock.SetPlaying(true, 3_000);
        clock.SetRate(1.1, 3_000);
        Assert.Equal(11_210, clock.Estimate(3_100));
    }

    [Theory]
    [InlineData(0, 1.0, 1.0, 1.0)]       // in step
    [InlineData(20, 1.06, 1.0, 1.0)]     // close enough: back to the song's speed
    [InlineData(50, 1.0, 1.0, 1.0)]      // small: left alone
    [InlineData(50, 1.06, 1.0, 1.06)]    // ... and a nudge under way is kept (no flapping)
    [InlineData(200, 1.0, 1.0, 1.1)]     // behind: faster in proportion
    [InlineData(-200, 1.0, 1.0, 0.9)]    // ahead: slower
    [InlineData(5_000, 1.0, 1.0, 1.12)]  // capped
    [InlineData(200, 1.0, 1.5, 1.65)]    // at the song's 1.5x
    public void Nudge_TakesInASmallDrift_ByTheSpeed(long drift, double current, double baseRate, double expected)
    {
        Assert.Equal(expected, Noctis.Controls.DecoderClock.NudgeRate(drift, baseRate, current), 3);
    }

    [Fact]
    public void Options_AStreamOpensWithLibavformat_AndASyncedClipAtTheSongsPosition()
    {
        var url = "https://rr1---sn-x.googlevideo.com/videoplayback?expire=1&itag=137";
        Assert.Contains(":demux=avformat", Noctis.Controls.VideoBackdrop.MediaOptions(true, true, 0, 0, url));
        Assert.DoesNotContain(":demux=avformat", Noctis.Controls.VideoBackdrop.MediaOptions(true, true, 0, 0, "https://manifest.googlevideo.com/api/manifest/hls_playlist/x/index.m3u8"));
        Assert.DoesNotContain(":demux=avformat", Noctis.Controls.VideoBackdrop.MediaOptions(true, false, 0, 0, @"C:.mp4"));
        Assert.Contains(":start-time=42.25", Noctis.Controls.VideoBackdrop.MediaOptions(true, true, 0, 42_250, url));
        Assert.DoesNotContain(Noctis.Controls.VideoBackdrop.MediaOptions(true, false, 0, 0, @"C:.mp4"), o => o.StartsWith(":start-time"));
        Assert.DoesNotContain(Noctis.Controls.VideoBackdrop.MediaOptions(false, false, 0, 5_000, @"C:.mp4"), o => o.StartsWith(":start-time"));
    }
}
