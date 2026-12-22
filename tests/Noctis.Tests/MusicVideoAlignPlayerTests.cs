using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.Services.YouTube;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-16: the song's YouTube video is lined up with the song by their sound, once, in the
/// background; the user's own Video offset always wins; an unsure line-up changes nothing.
/// The decode is replaced by synthetic recordings (MusicVideoAlignmentTests.Music).
/// </summary>
public class MusicVideoAlignPlayerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-mvalign-" + Guid.NewGuid().ToString("N")[..8]);

    public MusicVideoAlignPlayerTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class Source : IYouTubeVideoSource
    {
        public bool IsAvailable => true;
        public int AudioResolves;
        public Task<IReadOnlyList<YouTubeVideoInfo>> SearchAsync(string query, int count, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<YouTubeVideoInfo>>(Array.Empty<YouTubeVideoInfo>());
        public Task<YouTubeVideoInfo?> GetInfoAsync(string url, CancellationToken ct) => Task.FromResult<YouTubeVideoInfo?>(null);
        public Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct) =>
            Task.FromResult($"https://rr1---sn-x.googlevideo.com/videoplayback?expire=1795679982&id={videoId}");
        public Task<string?> ResolveAudioUrlAsync(string videoId, CancellationToken ct)
        {
            Interlocked.Increment(ref AudioResolves);
            return Task.FromResult<string?>("audio:" + videoId);
        }
    }

    private static readonly float[] SongPcm = MusicVideoAlignmentTests.Music(17, 100);

    /// <summary>The service with an aligner whose "decode" hands out synthetic recordings: the
    /// song, a video with a 12.34 s intro ("WithIntro01"), an unrelated one ("Unrelated01").</summary>
    private (MusicVideoStreamService Service, Source Source, Func<int> Decodes) Make(bool decodeFails = false)
    {
        var source = new Source();
        var decodes = 0;
        var aligner = new MusicVideoAligner(source, () => "ffmpeg")
        {
            Decode = (what, ct) =>
            {
                Interlocked.Increment(ref decodes);
                if (decodeFails) return Task.FromResult<float[]?>(null);
                var pcm = what switch
                {
                    "audio:WithIntro01" => MusicVideoAlignmentTests.Concat(MusicVideoAlignmentTests.Skit(3, 12.34), SongPcm),
                    "audio:Unrelated01" => MusicVideoAlignmentTests.Music(99, 110),
                    _ => SongPcm,
                };
                return Task.FromResult<float[]?>(MusicVideoAlignment.Envelope(pcm));
            },
        };
        var store = new MusicVideoChoiceStore(Path.Combine(_dir, "choices.json"));
        return (new MusicVideoStreamService(source, store) { Aligner = aligner }, source, () => Volatile.Read(ref decodes));
    }

    private static Track Song() => new()
    {
        Id = Guid.NewGuid(),
        Title = "Whisper My Name",
        Artist = "Drake",
        Duration = TimeSpan.FromSeconds(100),
        FilePath = @"C:\Music\Drake\Whisper My Name.flac",
    };

    private static PlayerViewModel Player(MusicVideoStreamService service) =>
        new(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService())
        {
            MusicVideosEnabled = true,
            MusicVideoStreams = service,
            MusicVideoAlignDelay = TimeSpan.Zero,
        };

    private static async Task Play(PlayerViewModel vm, Track track)
    {
        vm.CurrentTrack = track;
        await vm.MusicVideoStreamTask;
        await vm.MusicVideoAlignTask;
    }

    [AvaloniaFact]
    public async Task AVideoWithAnIntro_IsLinedUp_AndKeptForThatVideo()
    {
        var (service, source, decodes) = Make();
        var track = Song();
        service.SetUserVideo(track, new YouTubeVideoInfo("WithIntro01", "Drake - Whisper My Name (Official Music Video)", "DrakeVEVO", 112));
        var vm = Player(service);
        await Play(vm, track);

        Assert.True(vm.IsStreamingMusicVideo);
        Assert.InRange(vm.MusicVideoOffsetMs, 12_340 - 20, 12_340 + 20);
        Assert.Equal(TimeSpan.FromMilliseconds(vm.MusicVideoOffsetMs) + vm.Position - vm.OutputLatency, vm.MusicVideoSyncPosition);
        var choice = service.GetChoice(track)!;
        Assert.Equal("WithIntro01", choice.AlignedVideoId);
        Assert.False(choice.VideoOffsetByUser);
        Assert.Equal(1, source.AudioResolves);
        Assert.Equal(2, decodes()); // the song and the video's sound, once

        // The next play reads it from the choice: no second line-up.
        var vm2 = Player(service);
        await Play(vm2, track);
        Assert.Equal(vm.MusicVideoOffsetMs, vm2.MusicVideoOffsetMs);
        Assert.Equal(1, source.AudioResolves);
    }

    [AvaloniaFact]
    public async Task TheUsersOwnOffset_AlwaysWins_TheLineUpNeverRuns()
    {
        var (service, source, decodes) = Make();
        var track = Song();
        service.SetUserVideo(track, new YouTubeVideoInfo("WithIntro01", "x", "DrakeVEVO", 112));
        Assert.True(service.Store.SetVideoOffset(track.Id, "WithIntro01", 3_000));
        var vm = Player(service);
        await Play(vm, track);

        Assert.Equal(3_000, vm.MusicVideoOffsetMs);
        Assert.Equal(0, source.AudioResolves);
        Assert.Equal(0, decodes());

        // Reset in the menu is the user's 0: still theirs.
        vm.ResetMusicVideoOffsetCommand.Execute(null);
        var vm2 = Player(service);
        await Play(vm2, track);
        Assert.Equal(0, vm2.MusicVideoOffsetMs);
        Assert.Equal(0, source.AudioResolves);
    }

    [AvaloniaFact]
    public async Task AnOffsetFromBefore1216_CountsAsTheUsers()
    {
        var (service, source, _) = Make();
        var track = Song();
        service.SetUserVideo(track, new YouTubeVideoInfo("WithIntro01", "x", "DrakeVEVO", 112));
        // As 12-13's menu wrote it: an offset, no "by user" flag, no line-up mark.
        var old = service.GetChoice(track)!;
        old.VideoOffsetMs = 5_000;
        service.Store.Set(old);
        var vm = Player(service);
        await Play(vm, track);

        Assert.Equal(5_000, vm.MusicVideoOffsetMs);
        Assert.Equal(0, source.AudioResolves);
    }

    [AvaloniaFact]
    public async Task UnrelatedSound_ChangesNothing_AndIsNotTriedAgain()
    {
        var (service, source, _) = Make();
        var track = Song();
        service.SetUserVideo(track, new YouTubeVideoInfo("Unrelated01", "x", "Someone", 110));
        var vm = Player(service);
        await Play(vm, track);

        Assert.Equal(0, vm.MusicVideoOffsetMs);
        Assert.Equal("Unrelated01", service.GetChoice(track)!.AlignedVideoId);
        var vm2 = Player(service);
        await Play(vm2, track);
        Assert.Equal(1, source.AudioResolves);
    }

    [AvaloniaFact]
    public async Task ALineUpThatCouldNotRun_IsTriedOnALaterPlay()
    {
        var (service, source, _) = Make(decodeFails: true);
        var track = Song();
        service.SetUserVideo(track, new YouTubeVideoInfo("WithIntro01", "x", "DrakeVEVO", 112));
        var vm = Player(service);
        await Play(vm, track);

        Assert.Equal(0, vm.MusicVideoOffsetMs);
        Assert.Null(service.GetChoice(track)!.AlignedVideoId);
        var vm2 = Player(service);
        await Play(vm2, track);
        Assert.Equal(2, source.AudioResolves);
    }

    [AvaloniaFact]
    public async Task AnotherVideo_IsLinedUpAfresh_TheOldOffsetDoesNotCarryOver()
    {
        var (service, _, _) = Make();
        var track = Song();
        service.SetUserVideo(track, new YouTubeVideoInfo("WithIntro01", "x", "DrakeVEVO", 112));
        var vm = Player(service);
        await Play(vm, track);
        Assert.NotEqual(0, vm.MusicVideoOffsetMs);

        service.SetUserVideo(track, new YouTubeVideoInfo("Unrelated01", "y", "Someone", 110));
        await vm.MusicVideoStreamTask;
        await vm.MusicVideoAlignTask;
        Assert.Equal(0, vm.MusicVideoOffsetMs);
        Assert.Equal("Unrelated01", service.GetChoice(track)!.AlignedVideoId);
    }
}
