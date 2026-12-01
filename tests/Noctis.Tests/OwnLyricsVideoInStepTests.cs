using System.Diagnostics;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Noctis.Controls;
using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Noctis.Views;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Discord 11-29 (Halil, v1.7.4): "local/downloaded videos behave very differently from YouTube
/// streams: the top Audio / Video pill does not appear at all when playing a local video. Local
/// videos are not synced with the music ... they just play on an endless loop". A video chosen
/// for one song (Lyrics Background Video ▸ Choose video for this song, or Music Video from
/// YouTube ▸ Download, which saves the same way) was always the looping background: never in
/// step, no switch. Now one about as long as the song plays as its music video (in step, behind
/// the lyrics, with the switch); a short clip keeps looping; the user can switch it per song.
/// Album and default videos keep looping.
/// </summary>
public class OwnLyricsVideoInStepTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", "ownclip-" + Guid.NewGuid().ToString("N"));

    public OwnLyricsVideoInStepTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private static readonly TimeSpan SongLength = TimeSpan.FromMinutes(3.5);

    private string Clip(string name, TimeSpan? length)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, "not a real container");
        if (length is { } l) LyricsVideoSync.RememberLengthForTests(path, l);
        return path;
    }

    private static PlayerViewModel NewPlayer() =>
        new(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService());

    private static Track Song() => new() { Title = "Song", Artist = "Artist", Album = "Album", AlbumId = Guid.NewGuid(), Duration = SongLength };

    private static Dictionary<string, string> Own(Track t, string clip) => new() { [LyricsBackgroundOverrides.KeyForTrack(t)] = clip };

    [Theory]
    [InlineData(210, 210, true)]   // the song's own length
    [InlineData(230, 210, true)]   // a 20 s longer intro/outro
    [InlineData(185, 210, true)]
    [InlineData(400, 360, true)]   // a long song: within 15 % (54 s)
    [InlineData(170, 210, false)]  // 40 s short of a 3.5 min song
    [InlineData(12, 210, false)]   // a loop
    [InlineData(3600, 210, false)] // an hour-long video is not this song's
    [InlineData(0, 210, false)]    // unknown length (a GIF): loops as before
    [InlineData(210, 0, false)]    // unknown song length
    public void LengthDecides_InStepOrLoop(int clipSeconds, int songSeconds, bool inStep) =>
        Assert.Equal(inStep, LyricsVideoSync.PlaysInStepByLength(TimeSpan.FromSeconds(clipSeconds), TimeSpan.FromSeconds(songSeconds)));

    [Fact]
    public void SongLengthVideo_PlaysInStep_AsTheSongsMusicVideo_BehindTheLyrics()
    {
        var player = NewPlayer();
        var song = Song();
        var clip = Clip("song.mp4", SongLength + TimeSpan.FromSeconds(4));
        player.SetLyricsBackgroundSources("", Own(song, clip));
        player.CurrentTrack = song;

        Assert.Equal(clip, player.CurrentMusicVideoPath);
        Assert.True(player.HasMusicVideo);               // the Audio / Video switch shows
        Assert.True(player.IsOwnLyricsVideoPlaying);
        Assert.True(player.ShowsMusicVideoBackdrop);     // behind the lyrics, where it was chosen to be
        Assert.False(player.ShowsMusicVideoInCover);
        Assert.False(player.ShowsLyricsBackgroundMedia); // not also as the looping background
        Assert.Equal(string.Empty, player.LyricsBackgroundMediaPath);

        player.ShowMusicVideoFullSizeCommand.Execute(null);
        Assert.True(player.ShowsMusicVideoFullSize);
    }

    [Fact]
    public void ShortClip_KeepsLooping_AsBefore()
    {
        var player = NewPlayer();
        var song = Song();
        var clip = Clip("loop.mp4", TimeSpan.FromSeconds(12));
        player.SetLyricsBackgroundSources("", Own(song, clip));
        player.CurrentTrack = song;

        Assert.Equal(clip, player.LyricsBackgroundMediaPath);
        Assert.True(player.ShowsLyricsBackgroundMedia);
        Assert.False(player.HasMusicVideo);
        Assert.False(player.IsOwnLyricsVideoPlaying);
    }

    [Fact]
    public void TheUsersChoice_BeatsTheLength_BothWays()
    {
        var player = NewPlayer();
        var song = Song();
        var key = LyricsBackgroundOverrides.KeyForTrack(song);
        var full = Clip("full.mp4", SongLength);
        player.CurrentTrack = song;

        player.SetLyricsBackgroundSources("", Own(song, full), new Dictionary<string, string> { [key] = LyricsVideoSync.LoopValue });
        Assert.False(player.HasMusicVideo);
        Assert.Equal(full, player.LyricsBackgroundMediaPath);

        var loop = Clip("loop.mp4", TimeSpan.FromSeconds(8));
        player.SetLyricsBackgroundSources("", Own(song, loop), new Dictionary<string, string> { [key] = LyricsVideoSync.InStepValue });
        Assert.Equal(loop, player.CurrentMusicVideoPath);
        Assert.Equal(string.Empty, player.LyricsBackgroundMediaPath);

        // Back to loop mid-song: the switch goes, the clip loops in the background layer.
        player.SetLyricsBackgroundSources("", Own(song, loop), new Dictionary<string, string> { [key] = LyricsVideoSync.LoopValue });
        Assert.Null(player.CurrentMusicVideoPath);
        Assert.Equal(loop, player.LyricsBackgroundMediaPath);
    }

    [Fact]
    public void AlbumAndDefaultVideos_KeepLooping_EvenAtTheSongsLength()
    {
        var player = NewPlayer();
        var song = Song();
        var albumClip = Clip("album.mp4", SongLength);
        player.SetLyricsBackgroundSources("", new Dictionary<string, string> { [LyricsBackgroundOverrides.KeyForAlbumId(song.AlbumId)] = albumClip });
        player.CurrentTrack = song;
        Assert.Equal(albumClip, player.LyricsBackgroundMediaPath);
        Assert.False(player.HasMusicVideo);

        var defaultClip = Clip("default.mp4", SongLength);
        player.SetLyricsBackgroundSources(defaultClip, new Dictionary<string, string>());
        Assert.Equal(defaultClip, player.LyricsBackgroundMediaPath);
        Assert.False(player.HasMusicVideo);
    }

    [Fact]
    public void ClipNextToTheSong_StillWins_OverItsOwnChosenVideo()
    {
        var player = NewPlayer();
        player.MusicVideosEnabled = true;
        var song = Song();
        song.FilePath = Path.Combine(_dir, "Song.flac");
        File.WriteAllText(song.FilePath, "x");
        var sidecar = Path.Combine(_dir, "Song.mp4");
        File.WriteAllText(sidecar, "x");
        var own = Clip("own.mp4", SongLength);
        player.SetLyricsBackgroundSources("", Own(song, own));
        player.CurrentTrack = song;

        Assert.Equal(sidecar, player.CurrentMusicVideoPath);
        Assert.False(player.IsOwnLyricsVideoPlaying);
    }

    /// <summary>12-01 (lead): the first play of a song's own clip started it looping, then started
    /// it again in step once its length was read: a visible reload. Now nothing starts while the
    /// length is read; the clip opens once, in the right layer.</summary>
    [AvaloniaFact]
    public async Task FirstPlay_HoldsThePicture_WhileTheLengthIsRead_ThenOpensItOnce()
    {
        var player = NewPlayer();
        var song = Song();
        var clip = Clip("unread.mp4", null);
        var gate = new TaskCompletionSource();
        var reader = LyricsVideoSync.ContainerReader;
        LyricsVideoSync.ContainerReader = p => p == clip ? Gate(gate, SongLength) : LyricsVideoSync.ReadContainer(p);
        try
        {
            var paths = new List<string>();
            player.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(PlayerViewModel.LyricsBackgroundMediaPath) && player.LyricsBackgroundMediaPath.Length > 0)
                    paths.Add("loop");
                if (e.PropertyName == nameof(PlayerViewModel.CurrentMusicVideoPath) && player.CurrentMusicVideoPath != null)
                    paths.Add("in step");
            };
            player.SetLyricsBackgroundSources("", Own(song, clip));
            player.CurrentTrack = song;
            Assert.Equal(string.Empty, player.LyricsBackgroundMediaPath); // held
            Assert.False(player.HasMusicVideo);

            gate.SetResult();
            await player.OwnLyricsVideoProbe;
            Assert.Equal(clip, player.CurrentMusicVideoPath);
            Assert.Equal(new[] { "in step" }, paths); // opened once, never as a loop first
        }
        finally { LyricsVideoSync.ContainerReader = reader; }
    }

    [AvaloniaFact]
    public async Task SlowRead_LoopsAfterTheHoldLimit_ThenGoesInStep()
    {
        var player = NewPlayer();
        var song = Song();
        var clip = Clip("slow.mp4", null);
        var gate = new TaskCompletionSource();
        var reader = LyricsVideoSync.ContainerReader;
        var limit = PlayerViewModel.OwnLyricsVideoHoldLimit;
        LyricsVideoSync.ContainerReader = p => p == clip ? Gate(gate, SongLength) : LyricsVideoSync.ReadContainer(p);
        PlayerViewModel.OwnLyricsVideoHoldLimit = TimeSpan.FromMilliseconds(50);
        try
        {
            player.SetLyricsBackgroundSources("", Own(song, clip));
            player.CurrentTrack = song;
            var until = Environment.TickCount64 + 3000;
            while (player.LyricsBackgroundMediaPath.Length == 0 && Environment.TickCount64 < until)
            {
                Dispatcher.UIThread.RunJobs();
                await Task.Delay(10);
            }
            Assert.Equal(clip, player.LyricsBackgroundMediaPath); // a slow disk: it loops meanwhile

            gate.SetResult();
            await player.OwnLyricsVideoProbe;
            Assert.Equal(clip, player.CurrentMusicVideoPath);
            Assert.Equal(string.Empty, player.LyricsBackgroundMediaPath);
        }
        finally
        {
            LyricsVideoSync.ContainerReader = reader;
            PlayerViewModel.OwnLyricsVideoHoldLimit = limit;
        }
    }

    [AvaloniaFact]
    public async Task UnreadableClip_LoopsOnceItsLengthIsKnownToBeMissing()
    {
        var player = NewPlayer();
        var song = Song();
        var clip = Clip("unread.gif", null); // TagLib reads no length from it: it loops
        player.SetLyricsBackgroundSources("", Own(song, clip));
        player.CurrentTrack = song;
        await player.OwnLyricsVideoProbe;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(clip, player.LyricsBackgroundMediaPath);
        Assert.False(player.HasMusicVideo);
    }

    /// <summary>12-01 (lead): opening a song menu read the song's own clip on the UI thread to
    /// decide the In step check, so a clip on a slow or sleeping disk froze the menu. Bind uses
    /// what is known and reads an unknown length off the UI thread, then sets the check.</summary>
    [AvaloniaFact]
    public async Task SongMenu_Bind_ReadsNoClipOnTheUiThread_AndChecksWhenTheLengthArrives()
    {
        var song = Song();
        var key = LyricsBackgroundOverrides.KeyForTrack(song);
        var clip = Clip("menu.mp4", null);
        var persistence = new PersistenceService(Path.Combine(_dir, "menu-data"));
        await persistence.SaveSettingsAsync(new AppSettings { LyricsBackgroundMediaOverrides = new() { [key] = clip } });
        var settings = new SettingsViewModel(persistence, new FakeLibraryService(), new NoOpPlayHistoryService());
        await settings.LoadAsync();
        var gate = new TaskCompletionSource();
        var readThreads = new List<int>();
        var reader = LyricsVideoSync.ContainerReader;
        LyricsVideoSync.ContainerReader = p =>
        {
            if (p != clip) return LyricsVideoSync.ReadContainer(p);
            lock (readThreads) readThreads.Add(Environment.CurrentManagedThreadId);
            return Gate(gate, SongLength); // a disk that does not answer
        };
        LyricsBackgroundOverrides.SettingsForTests = settings;
        try
        {
            var builder = new TrackContextMenuBuilder();
            builder.Build("Remove", null, new Border(), v2: true);
            ICommand none = new CommunityToolkit.Mvvm.Input.RelayCommand(() => { });
            var clock = System.Diagnostics.Stopwatch.StartNew();
            builder.Bind(song, none, none, none, none, none, none, none, none, none, none);
            Assert.True(clock.ElapsedMilliseconds < 2000, $"Bind waited {clock.ElapsedMilliseconds} ms");
            var check = (Control)builder.LyricsBackgroundInStep.Icon!;
            Assert.True(builder.LyricsBackgroundInStep.IsVisible);
            Assert.False(check.IsVisible); // not known yet

            gate.SetResult();
            await builder.InStepCheckRead;
            Dispatcher.UIThread.RunJobs();
            Assert.True(check.IsVisible); // the song's length: in step
            Assert.DoesNotContain(Environment.CurrentManagedThreadId, readThreads);

            // Known now: the next open reads nothing.
            lock (readThreads) readThreads.Clear();
            builder.Bind(song, none, none, none, none, none, none, none, none, none, none);
            Assert.True(check.IsVisible);
            await builder.InStepCheckRead;
            Assert.Empty(readThreads);
        }
        finally
        {
            LyricsVideoSync.ContainerReader = reader;
            LyricsBackgroundOverrides.SettingsForTests = null;
        }
    }

    private static TimeSpan Gate(TaskCompletionSource gate, TimeSpan length)
    {
        gate.Task.Wait(TimeSpan.FromSeconds(10));
        return length;
    }

    [Fact]
    public void RealClips_TheirLengthIsRead_FromEveryContainerThePickerOffers()
    {
        var ffmpeg = new AudioConverterService(() => string.Empty, new MetadataService()).GetFfmpegPath();
        Assert.SkipWhen(ffmpeg == null, "no ffmpeg on this machine");
        foreach (var ext in new[] { "mp4", "mov", "m4v", "mkv", "webm" })
        {
            var path = Path.Combine(_dir, "real." + ext);
            var codec = ext == "webm" ? "-c:v libvpx-vp9 -b:v 100k" : "";
            var psi = new ProcessStartInfo(ffmpeg!, $"-v error -y -f lavfi -i testsrc=size=160x90:rate=10 -t 7 -an {codec} -f {(ext is "m4v" ? "mp4" : ext is "mkv" ? "matroska" : ext)} \"{path}\"")
            { UseShellExecute = false, CreateNoWindow = true };
            using (var p = Process.Start(psi)!) p.WaitForExit(60_000);
            Assert.True(File.Exists(path), ext);
            var length = LyricsVideoSync.ReadLength(path);
            Assert.True(length.TotalSeconds is > 6.5 and < 7.5, $"{ext}: {length}");
        }
    }

    [AvaloniaFact]
    public void Page_OwnVideoInStep_GetsTheSwitch_AndFollowsTheSong()
    {
        var player = NewPlayer();
        player.LyricsCenterWhenNoLyrics = false;
        var song = Song();
        var clip = Clip("page.mp4", SongLength);
        player.SetLyricsBackgroundSources("", Own(song, clip));
        player.CurrentTrack = song;
        var vm = new LyricsViewModel(player, new StubLrcLib(), new StubNetEase(), new MetadataService(),
            new TestPersistenceService(), new FakeLibraryService())
        {
            ShowLyricsSearchDialog = _ => Task.CompletedTask,
            ExtraLyricsSources = Array.Empty<Services.Lyrics.OnlineLyricsSource>(),
        };
        var view = new LyricsView { DataContext = vm };
        var win = new Window { Width = 1400, Height = 850, Content = view };
        win.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(view.FindControl<Border>("MusicVideoSwitch")!.IsVisible);
            var behind = view.FindControl<VideoBackdrop>("MusicVideoBackdrop")!;
            Assert.True(behind.IsActive);
            Assert.Equal(clip, behind.Source);
            Assert.NotNull(behind.SyncPosition); // follows the song (a looping layer has none)
            Assert.False(view.FindControl<VideoBackdrop>("MediaBackdrop")!.IsActive);
        }
        finally { win.Close(); }
    }

    private sealed class NoOpPlayHistoryService : IPlayHistoryService
    {
        public IReadOnlyList<PlayHistoryEvent> Events => Array.Empty<PlayHistoryEvent>();
        public Task PreloadAsync() => Task.CompletedTask;
        public void RecordPlay(Track track) { }
        public void RecordSkip(Track track) { }
        public Task FlushAsync() => Task.CompletedTask;
    }

    [AvaloniaFact]
    public async Task TheChoice_IsSavedPerSong_AppliedAtOnce_AndDroppedWithItsVideo()
    {
        var song = Song();
        var key = LyricsBackgroundOverrides.KeyForTrack(song);
        var clip = Clip("chosen.mp4", TimeSpan.FromSeconds(10)); // a loop by length
        var persistence = new PersistenceService(Path.Combine(_dir, "data"));
        await persistence.SaveSettingsAsync(new AppSettings { LyricsBackgroundMediaOverrides = new() { [key] = clip } });
        var settings = new SettingsViewModel(persistence, new FakeLibraryService(), new NoOpPlayHistoryService());
        settings.SetAudioPlayer(new FakeAudioPlayer());
        var player = NewPlayer();
        settings.SetPlayer(player);
        await settings.LoadAsync();
        player.CurrentTrack = song;
        Assert.Null(settings.GetLyricsBackgroundSyncMode(key));
        Assert.False(player.HasMusicVideo);

        settings.SetLyricsBackgroundSyncMode(key, true);
        Assert.Equal(clip, player.CurrentMusicVideoPath);
        await settings.SaveAsync();
        Assert.Equal(LyricsVideoSync.InStepValue, (await persistence.LoadSettingsAsync()).LyricsBackgroundSyncModes?[key]);

        // Use default video: the song's clip goes and so does its choice.
        settings.ClearLyricsBackgroundOverride(key);
        Assert.Null(settings.GetLyricsBackgroundSyncMode(key));
        Assert.False(player.HasMusicVideo);
        await settings.SaveAsync();
        Assert.Null((await persistence.LoadSettingsAsync()).LyricsBackgroundSyncModes);
    }

    private sealed class StubLrcLib : ILrcLibService
    {
        public Task<LrcLibResult?> GetLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
        public Task<List<LrcLibResult>> SearchLyricsAsync(string artist, string trackName, CancellationToken ct = default)
            => Task.FromResult(new List<LrcLibResult>());
    }

    private sealed class StubNetEase : INetEaseService
    {
        public Task<LrcLibResult?> SearchLyricsAsync(string artist, string trackName, double durationSeconds, CancellationToken ct = default)
            => Task.FromResult<LrcLibResult?>(null);
    }
}
