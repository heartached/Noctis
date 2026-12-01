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
}
