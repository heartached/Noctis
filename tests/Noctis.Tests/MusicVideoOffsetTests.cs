using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.Services.YouTube;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// The per-song music video offset (12-13): an official video with an intro (video 4:04, song
/// 3:45) played position for position with the song, so the picture ran the intro over the
/// music. The ⋯ menu's Video offset shifts the video; the offset is kept on the song's music
/// video choice, so it belongs to that video. All offline: yt-dlp is a fake source.
/// </summary>
public class MusicVideoOffsetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-mvoffset-" + Guid.NewGuid().ToString("N")[..8]);

    public MusicVideoOffsetTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class FakeSource : IYouTubeVideoSource
    {
        public bool IsAvailable => true;

        public Task<IReadOnlyList<YouTubeVideoInfo>> SearchAsync(string query, int count, CancellationToken ct)
            => Task.FromResult<IReadOnlyList<YouTubeVideoInfo>>(Array.Empty<YouTubeVideoInfo>());

        public Task<YouTubeVideoInfo?> GetInfoAsync(string url, CancellationToken ct)
            => Task.FromResult<YouTubeVideoInfo?>(null);

        public Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct)
            => Task.FromResult($"https://rr1---sn-x.googlevideo.com/videoplayback?expire=1795679982&id={videoId}");
    }

    private static readonly DateTime Now = DateTimeOffset.FromUnixTimeSeconds(1_795_670_000).UtcDateTime;

    private string StorePath => Path.Combine(_dir, "music_video_choices.json");

    private MusicVideoStreamService Service() =>
        new(new FakeSource(), new MusicVideoChoiceStore(StorePath)) { Clock = () => Now };

    private static Track Song(string title = "Runaway") => new()
    {
        Id = Guid.NewGuid(),
        Title = title,
        Artist = "Kanye West",
        Duration = TimeSpan.FromSeconds(225),
        FilePath = @"C:\Music\Kanye West\" + title + ".flac",
    };

    private static YouTubeVideoInfo Video(string id) => new(id, "Official Video", "Kanye West", 244);

    private static (PlayerViewModel Vm, FakeAudioPlayer Engine) Player(MusicVideoStreamService service)
    {
        var engine = new FakeAudioPlayer();
        var vm = new PlayerViewModel(engine, new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService())
        {
            MusicVideosEnabled = true,
            MusicVideoAutoFindEnabled = false,
            MusicVideoStreams = service,
        };
        vm.StreamClock = () => Now;
        vm.IsNetworkUp = () => true;
        return (vm, engine);
    }

    private static async Task Play(PlayerViewModel vm, MusicVideoStreamService service, Track track, string videoId = "vid-official")
    {
        service.SetUserVideo(track, Video(videoId));
        vm.CurrentTrack = track;
        await vm.MusicVideoStreamTask;
        Assert.True(vm.IsStreamingMusicVideo);
    }

    // ── Sync ──

    [AvaloniaFact]
    public async Task PositiveOffset_ShowsTheVideoAhead_SkippingTheIntro()
    {
        var service = Service();
        var (vm, engine) = Player(service);
        engine.OutputLatency = TimeSpan.FromMilliseconds(100);
        await Play(vm, service, Song());

        for (var i = 0; i < 38; i++) vm.NudgeMusicVideoOffsetCommand.Execute("500"); // a 19 s intro

        Assert.Equal(19_000, vm.MusicVideoOffsetMs);
        vm.Position = TimeSpan.FromSeconds(30);
        Assert.Equal(TimeSpan.FromMilliseconds(30_000 - 100 + 19_000), vm.MusicVideoSyncPosition);
        // At the song's start the video is already past its intro.
        vm.Position = TimeSpan.Zero;
        Assert.Equal(TimeSpan.FromMilliseconds(19_000 - 100), vm.MusicVideoSyncPosition);
    }

    [AvaloniaFact]
    public async Task NegativeOffset_HoldsTheFirstFrame_UntilTheSongReachesIt()
    {
        var service = Service();
        var (vm, engine) = Player(service);
        await Play(vm, service, Song());
        vm.State = PlaybackState.Playing;

        vm.NudgeMusicVideoOffsetCommand.Execute("-5000");
        Assert.Equal(-5_000, vm.MusicVideoOffsetMs);

        vm.Position = TimeSpan.FromSeconds(2);
        Assert.Equal(TimeSpan.Zero, vm.MusicVideoSyncPosition);
        Assert.True(vm.MusicVideoHeld); // paused on frame 0 while the song plays

        vm.Position = TimeSpan.FromSeconds(7);
        Assert.Equal(TimeSpan.FromSeconds(2), vm.MusicVideoSyncPosition);
        Assert.False(vm.MusicVideoHeld);

        // Sought back before the video's start: held again.
        vm.Position = TimeSpan.FromSeconds(1);
        Assert.True(vm.MusicVideoHeld);
        // A pause holds it as before, whatever the offset.
        vm.Position = TimeSpan.FromSeconds(10);
        Assert.False(vm.MusicVideoHeld);
        vm.State = PlaybackState.Paused;
        Assert.True(vm.MusicVideoHeld);
    }

    [AvaloniaFact]
    public async Task ZeroOffset_SyncsAsBefore_AndNeverHoldsAPlayingSong()
    {
        var service = Service();
        var (vm, engine) = Player(service);
        engine.OutputLatency = TimeSpan.FromMilliseconds(100);
        await Play(vm, service, Song());
        vm.State = PlaybackState.Playing;

        Assert.Equal(0, vm.MusicVideoOffsetMs);
        vm.Position = TimeSpan.FromMilliseconds(40);
        Assert.Equal(TimeSpan.Zero, vm.MusicVideoSyncPosition);
        Assert.False(vm.MusicVideoHeld);
        vm.Position = TimeSpan.FromSeconds(30);
        Assert.Equal(TimeSpan.FromMilliseconds(29_900), vm.MusicVideoSyncPosition);
    }

    [AvaloniaFact]
    public async Task Offset_IsClamped_ToWhatTheMatcherAcceptsAsALongerVideo()
    {
        var service = Service();
        var (vm, _) = Player(service);
        await Play(vm, service, Song());

        for (var i = 0; i < 40; i++) vm.NudgeMusicVideoOffsetCommand.Execute("5000");
        Assert.Equal(PlayerViewModel.MaxMusicVideoOffsetMs, vm.MusicVideoOffsetMs);
        Assert.Equal((int)(MusicVideoMatcher.OfficialExtraSeconds * 1000), PlayerViewModel.MaxMusicVideoOffsetMs);

        for (var i = 0; i < 80; i++) vm.NudgeMusicVideoOffsetCommand.Execute("-5000");
        Assert.Equal(-PlayerViewModel.MaxMusicVideoOffsetMs, vm.MusicVideoOffsetMs);
        // Past the video's end the layer holds its last frame (no loop): VideoBackdrop.PlanSync,
        // covered by MusicVideoAudioTests.VideoSync_SeeksOrRestartsAnEndedClip.
    }

    // ── Control ──

    [AvaloniaFact]
    public async Task Steps_AreTheLyricsOffsetsHalfSecond_AndResetGoesBackToZero()
    {
        Assert.Equal(LyricsViewModel.LyricsOffsetStepMs, PlayerViewModel.MusicVideoOffsetStepMs);
        var service = Service();
        var (vm, _) = Player(service);
        await Play(vm, service, Song());

        vm.NudgeMusicVideoOffsetCommand.Execute(PlayerViewModel.MusicVideoOffsetStepMs.ToString());
        Assert.Equal(500, vm.MusicVideoOffsetMs);
        Assert.Equal("Video 0.5 s ahead", vm.MusicVideoOffsetText);
        vm.NudgeMusicVideoOffsetCommand.Execute("-500");
        vm.NudgeMusicVideoOffsetCommand.Execute("-500");
        Assert.Equal(-500, vm.MusicVideoOffsetMs);
        Assert.Equal("Video 0.5 s behind", vm.MusicVideoOffsetText);

        vm.ResetMusicVideoOffsetCommand.Execute(null);
        Assert.Equal(0, vm.MusicVideoOffsetMs);
        Assert.Equal("Video in sync", vm.MusicVideoOffsetText);
        Assert.Equal(0, service.GetChoice(vm.CurrentTrack!)!.VideoOffsetMs);
    }

    [AvaloniaFact]
    public async Task Control_ShowsOnlyWhileTheSongsVideoPlays()
    {
        var service = Service();
        var (vm, _) = Player(service);
        var song = Song();
        vm.CurrentTrack = song;
        await vm.MusicVideoStreamTask;
        Assert.False(vm.CanAdjustMusicVideoOffset); // no video
        vm.NudgeMusicVideoOffsetCommand.Execute("500");
        Assert.Equal(0, vm.MusicVideoOffsetMs);

        service.SetUserVideo(song, Video("vid-official"));
        await vm.MusicVideoStreamTask;
        Assert.True(vm.IsStreamingMusicVideo);
        Assert.True(vm.CanAdjustMusicVideoOffset);

        service.SetNoVideo(song);
        await vm.MusicVideoStreamTask;
        Assert.False(vm.HasMusicVideo);
        Assert.False(vm.CanAdjustMusicVideoOffset);
    }

    [Fact]
    public void Menu_OffersTheSameStepsInBothDirections_UnderThePlayersMenu()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Noctis.sln"))) dir = dir.Parent;
        var bar = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Noctis", "Views", "PlaybackBarView.axaml"));
        var at = bar.IndexOf("{loc:T MusicVideo.OffsetMenu}", StringComparison.Ordinal);
        Assert.True(at > 0);
        var menu = bar.Substring(at, bar.IndexOf("</MenuItem>\n                                <Separator />", at, StringComparison.Ordinal) - at);
        Assert.Contains("IsVisible=\"{Binding CanAdjustMusicVideoOffset}\"", menu);
        Assert.Contains("Text=\"{Binding MusicVideoOffsetText}\"", menu);
        foreach (var step in new[] { PlayerViewModel.MusicVideoOffsetStepMs, PlayerViewModel.MusicVideoOffsetLargeStepMs })
        {
            Assert.Contains($"CommandParameter=\"{step}\"", menu);
            Assert.Contains($"CommandParameter=\"-{step}\"", menu);
        }
        Assert.Contains("ResetMusicVideoOffsetCommand", menu);
        // The video layers hold on the offset's lead-in, not only on a pause.
        var page = File.ReadAllText(Path.Combine(dir.FullName, "src", "Noctis", "Views", "LyricsView.axaml"));
        Assert.DoesNotContain("IsPaused=\"{Binding !Player.IsPlaying}\"", page);
        Assert.Equal(3, page.Split("IsPaused=\"{Binding Player.MusicVideoHeld}\"").Length - 1);
    }

    // ── Storage ──

    [AvaloniaFact]
    public async Task Offset_IsSavedWithTheChoice_AndLoadsAgain()
    {
        var service = Service();
        var (vm, _) = Player(service);
        var song = Song();
        await Play(vm, service, song);
        vm.NudgeMusicVideoOffsetCommand.Execute("5000");
        vm.NudgeMusicVideoOffsetCommand.Execute("500");

        // A fresh start: a new store reads the file.
        var reloaded = new MusicVideoChoiceStore(StorePath).Get(song.Id);
        Assert.Equal(5_500, reloaded!.VideoOffsetMs);
        Assert.Equal("vid-official", reloaded.VideoId);

        // And a new player picks it up for the same video.
        var service2 = new MusicVideoStreamService(new FakeSource(), new MusicVideoChoiceStore(StorePath)) { Clock = () => Now };
        var (vm2, _) = Player(service2);
        vm2.CurrentTrack = song;
        await vm2.MusicVideoStreamTask;
        Assert.True(vm2.IsStreamingMusicVideo);
        Assert.Equal(5_500, vm2.MusicVideoOffsetMs);
    }

    [Fact]
    public void OldChoicesFile_WithoutAnOffset_LoadsAsZero()
    {
        var id = Guid.NewGuid();
        File.WriteAllText(StorePath, $$"""
            { "Version": 1, "Choices": [ { "TrackKey": "{{MusicVideoChoiceStore.KeyFor(id)}}", "Kind": "Video", "Source": "User", "VideoId": "abc" } ] }
            """);
        var choice = new MusicVideoChoiceStore(StorePath).Get(id);
        Assert.NotNull(choice);
        Assert.Equal("abc", choice!.VideoId);
        Assert.Equal(0, choice.VideoOffsetMs);
    }

    [AvaloniaFact]
    public async Task AnotherVideo_StartsAtZero_TheSameVideoKeepsItsOffset()
    {
        var service = Service();
        var (vm, _) = Player(service);
        var song = Song();
        await Play(vm, service, song);
        vm.NudgeMusicVideoOffsetCommand.Execute("5000");

        // Picked again (the dialog's same result): the offset stays.
        service.SetUserVideo(song, Video("vid-official"));
        await vm.MusicVideoStreamTask;
        Assert.Equal(5_000, vm.MusicVideoOffsetMs);

        // Another video for the song: 0, in the player and on disk.
        service.SetUserVideo(song, Video("vid-lyric-video"));
        await vm.MusicVideoStreamTask;
        Assert.True(vm.IsStreamingMusicVideo);
        Assert.Equal(0, vm.MusicVideoOffsetMs);
        Assert.Equal(0, new MusicVideoChoiceStore(StorePath).Get(song.Id)!.VideoOffsetMs);

        // Back to automatic forgets the choice and its offset.
        vm.NudgeMusicVideoOffsetCommand.Execute("500");
        service.ClearChoice(song);
        await vm.MusicVideoStreamTask;
        Assert.Null(service.GetChoice(song));
        Assert.Equal(0, vm.MusicVideoOffsetMs);
    }

    [Fact]
    public void Store_WritesTheOffset_OnlyForTheSongsCurrentVideo()
    {
        var store = new MusicVideoChoiceStore(StorePath);
        var id = Guid.NewGuid();
        store.Set(new MusicVideoChoice { TrackKey = MusicVideoChoiceStore.KeyFor(id), Kind = MusicVideoChoiceKind.Video, VideoId = "now" });

        Assert.False(store.SetVideoOffset(id, "before", 3_000)); // picked away meanwhile
        Assert.False(store.SetVideoOffset(Guid.NewGuid(), "now", 3_000)); // no choice
        Assert.True(store.SetVideoOffset(id, "now", 3_000));
        Assert.Equal(3_000, new MusicVideoChoiceStore(StorePath).Get(id)!.VideoOffsetMs);
    }

    [Fact]
    public void ResetEverything_ClearsTheOffset_WithTheChoicesFile()
    {
        var store = new MusicVideoChoiceStore(StorePath);
        var id = Guid.NewGuid();
        store.Set(new MusicVideoChoice { TrackKey = MusicVideoChoiceStore.KeyFor(id), Kind = MusicVideoChoiceKind.Video, VideoId = "now" });
        store.SetVideoOffset(id, "now", 3_000);

        store.Clear(); // Settings › Reset Everything (music_video_choices.json is on its list)

        Assert.Null(store.Get(id));
        Assert.Null(new MusicVideoChoiceStore(StorePath).Get(id));
    }
}
