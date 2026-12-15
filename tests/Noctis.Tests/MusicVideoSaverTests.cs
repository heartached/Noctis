using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.Services.YouTube;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// "Save this video" (Discord 11-29, Duckyvictus) and "Only play saved videos" (12-01): the state
/// logic with a fake download and a fake keeper (the app keeps the file as the song's own lyrics
/// background video, in step), the dialog's save / cancel / remove, the yt-dlp arguments, and no
/// YouTube lookups while only saved videos play.
/// </summary>
public class MusicVideoSaverTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-mvsave-" + Guid.NewGuid().ToString("N")[..8]);
    private static readonly DateTime Now = DateTimeOffset.FromUnixTimeSeconds(1_795_670_000).UtcDateTime;

    public MusicVideoSaverTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class Source : IYouTubeVideoSource
    {
        public int Lookups;
        public bool IsAvailable => true;
        public Task<IReadOnlyList<YouTubeVideoInfo>> SearchAsync(string query, int count, CancellationToken ct)
        { Interlocked.Increment(ref Lookups); return Task.FromResult<IReadOnlyList<YouTubeVideoInfo>>(Array.Empty<YouTubeVideoInfo>()); }
        public Task<YouTubeVideoInfo?> GetInfoAsync(string url, CancellationToken ct) => Task.FromResult<YouTubeVideoInfo?>(null);
        public Task<string> ResolveStreamUrlAsync(string videoId, int maxHeight, CancellationToken ct)
        { Interlocked.Increment(ref Lookups); return Task.FromResult($"https://x.googlevideo.com/videoplayback?expire=1795679982&id={videoId}"); }
    }

    private sealed class Harness
    {
        public required MusicVideoStreamService Service;
        public required MusicVideoSaver Saver;
        public required Source Source;
        public readonly List<(string Id, int Height)> Downloads = new();
        public readonly List<Track> Dropped = new();
        /// <summary>The songs' own clips (the app: Settings' lyrics background entries).</summary>
        public readonly Dictionary<Guid, string> OwnClip = new();
        public Func<CancellationToken, Task>? DownloadGate;
        /// <summary>Runs after a song's own clip was kept or dropped (the app: Settings hands the
        /// player its lyrics background entries at that moment).</summary>
        public Action? OwnClipChanged;
    }

    private Harness Make()
    {
        var source = new Source();
        var store = new MusicVideoChoiceStore(Path.Combine(_dir, "choices.json"));
        var service = new MusicVideoStreamService(source, store) { Clock = () => Now };
        Harness? h = null;
        var keepDir = Path.Combine(_dir, "lyrics_background");
        var saver = new MusicVideoSaver(service, store,
            async (id, height, progress, ct) =>
            {
                h!.Downloads.Add((id, height));
                progress?.Report(0.5);
                if (h.DownloadGate is { } gate) await gate(ct);
                ct.ThrowIfCancellationRequested();
                var file = Path.Combine(_dir, "run", id + ".mp4");
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllBytesAsync(file, new byte[1234], ct);
                return file;
            },
            (track, file) =>
            {
                Directory.CreateDirectory(keepDir);
                var target = Path.Combine(keepDir, "track_" + track.Id.ToString("N") + ".mp4");
                File.Copy(file, target, true);
                h!.OwnClip[track.Id] = target;
                h.OwnClipChanged?.Invoke();
                return Task.FromResult<string?>(target);
            },
            (track, savedFile) =>
            {
                // As the app: only while the song's own clip is still that copy.
                h!.Dropped.Add(track);
                if (h.OwnClip.TryGetValue(track.Id, out var own) && own == savedFile)
                {
                    h.OwnClip.Remove(track.Id);
                    File.Delete(savedFile);
                    h.OwnClipChanged?.Invoke();
                }
            });
        h = new Harness { Service = service, Saver = saver, Source = source };
        return h;
    }

    private static Track Song() => new() { Id = Guid.NewGuid(), Title = "Song", Artist = "Artist", Duration = TimeSpan.FromSeconds(200), FilePath = @"C:\m\s.flac" };

    [Fact]
    public async Task Save_KeepsTheFile_CountsIt_AndRemoveLetsItGo()
    {
        var h = Make();
        var song = Song();
        Assert.False(h.Saver.CanSave(song)); // no video for it yet
        h.Service.SetUserVideo(song, new YouTubeVideoInfo("dQw4w9WgXcQ", "Official Video", "Artist", 200));
        Assert.True(h.Saver.CanSave(song));

        await h.Saver.SaveAsync(song, 1440, null, CancellationToken.None);
        Assert.Equal(new[] { ("dQw4w9WgXcQ", 1440) }, h.Downloads);
        var saved = h.Saver.SavedFileFor(song);
        Assert.NotNull(saved);
        Assert.True(File.Exists(saved));
        Assert.False(h.Saver.CanSave(song));
        Assert.Equal((1, 1234L), h.Saver.Usage());

        // The same video picked again keeps the copy.
        h.Service.SetUserVideo(song, new YouTubeVideoInfo("dQw4w9WgXcQ", "Official Video", "Artist", 200));
        Assert.Equal(saved, h.Saver.SavedFileFor(song));
        Assert.Empty(h.Dropped);

        h.Saver.Remove(song);
        Assert.Single(h.Dropped);
        Assert.Null(h.Saver.SavedFileFor(song));
        Assert.Equal((0, 0L), h.Saver.Usage());
        Assert.True(h.Saver.CanSave(song));
    }

    [Fact]
    public async Task ACancelledOrNoVideoSave_KeepsNothing()
    {
        var h = Make();
        var song = Song();
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Saver.SaveAsync(song, 1080, null, CancellationToken.None));
        h.Service.SetNoVideo(song);
        Assert.False(h.Saver.CanSave(song));

        h.Service.SetUserVideo(song, new YouTubeVideoInfo("dQw4w9WgXcQ", "Official Video", "Artist", 200));
        using var cts = new CancellationTokenSource();
        h.DownloadGate = async ct => { cts.Cancel(); await Task.Delay(Timeout.Infinite, ct); };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Saver.SaveAsync(song, 1080, null, cts.Token));
        Assert.Null(h.Saver.SavedFileFor(song));
        Assert.Equal((0, 0L), h.Saver.Usage());
    }

    [AvaloniaFact]
    public async Task TheDialog_SavesWithProgress_CancelsAndRemoves()
    {
        var h = Make();
        var song = Song();
        h.Service.SetUserVideo(song, new YouTubeVideoInfo("dQw4w9WgXcQ", "Official Video", "Artist", 200));
        var vm = new MusicVideoPickerViewModel(song, h.Service, saver: h.Saver, saveHeight: () => 720);
        Assert.True(vm.CanSaveVideo);
        Assert.False(vm.IsVideoSaved);

        var gate = new TaskCompletionSource();
        h.DownloadGate = ct => gate.Task.WaitAsync(ct);
        var saving = vm.SaveVideoCommand.ExecuteAsync(null);
        Assert.True(vm.IsSaving);
        Assert.False(vm.CanSaveVideo);
        vm.CancelSaveCommand.Execute(null);
        await saving;
        Assert.False(vm.IsSaving);
        Assert.False(vm.IsVideoSaved);
        Assert.True(vm.CanSaveVideo);

        h.DownloadGate = null;
        await vm.SaveVideoCommand.ExecuteAsync(null);
        Assert.True(vm.IsVideoSaved);
        Assert.False(vm.CanSaveVideo);
        Assert.Equal(720, h.Downloads[^1].Height);

        vm.RemoveSavedVideoCommand.Execute(null);
        Assert.False(vm.IsVideoSaved);
        Assert.True(vm.CanSaveVideo);
    }

    [AvaloniaFact]
    public async Task OnlySavedVideos_LooksNothingUp()
    {
        var h = Make();
        var vm = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService())
        {
            MusicVideosEnabled = true,
            MusicVideoAutoFindEnabled = true,
            MusicVideoOnlySaved = true,
            MusicVideoStreams = h.Service,
        };
        var song = Song();
        h.Service.SetUserVideo(song, new YouTubeVideoInfo("dQw4w9WgXcQ", "Official Video", "Artist", 200));
        vm.CurrentTrack = song;
        await vm.MusicVideoStreamTask;
        vm.CurrentTrack = Song(); // automatic search would run for this one
        await vm.MusicVideoStreamTask;
        Assert.Equal(0, h.Source.Lookups);
        Assert.False(vm.IsStreamingMusicVideo);

        vm.MusicVideoOnlySaved = false; // back: the chosen video streams again
        vm.CurrentTrack = song;
        await vm.MusicVideoStreamTask;
        Assert.True(vm.IsStreamingMusicVideo);
    }

    [Fact]
    public void SaveArgs_VideoOnly_TheQualitysHeight_RemuxOnlyWithFfmpeg()
    {
        var plain = YtDlpParsing.MusicVideoSaveArgs("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "T/%(id)s.%(ext)s", null, 1440);
        var f = plain[plain.ToList().IndexOf("-f") + 1];
        Assert.StartsWith("bestvideo[height<=1440]", f);
        Assert.DoesNotContain("bestaudio", f);
        Assert.Equal("res:1440,+vcodec:avc,proto", plain[plain.ToList().IndexOf("-S") + 1]);
        Assert.Equal("T/%(id)s.%(ext)s", plain[plain.ToList().IndexOf("-o") + 1]);
        Assert.DoesNotContain("--remux-video", plain);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", plain[^1]);

        var withFf = YtDlpParsing.MusicVideoSaveArgs("https://www.youtube.com/watch?v=dQw4w9WgXcQ", "t", @"C:\ffmpeg\bin", 720);
        Assert.Equal(@"C:\ffmpeg\bin", withFf[withFf.ToList().IndexOf("--ffmpeg-location") + 1]);
        Assert.Equal("mp4", withFf[withFf.ToList().IndexOf("--remux-video") + 1]);
    }

    [Fact]
    public void TheCardsLine_CountsAndSizes()
    {
        Assert.Equal(Noctis.Localization.Loc.T("Settings.MusicVideoSavedNone"), SettingsViewModel.SavedVideosLine(0, 0));
        Assert.Contains("3", SettingsViewModel.SavedVideosLine(3, 412L * 1024 * 1024));
        Assert.Contains("412", SettingsViewModel.SavedVideosLine(3, 412L * 1024 * 1024));
    }

    // ── The saved copy belongs to its video (review 12-01) ──

    private async Task<(Harness H, Track Song, string Saved)> Saved()
    {
        var h = Make();
        var song = Song();
        h.Service.SetUserVideo(song, new YouTubeVideoInfo("dQw4w9WgXcQ", "Official Video", "Artist", 200));
        await h.Saver.SaveAsync(song, 1080, null, CancellationToken.None);
        var saved = h.Saver.SavedFileFor(song)!;
        Assert.True(File.Exists(saved));
        return (h, song, saved);
    }

    private static void AssertCopyGone(Harness h, Track song, string saved)
    {
        Assert.False(File.Exists(saved));                 // the file
        Assert.False(h.OwnClip.ContainsKey(song.Id));     // the song's own-clip entry
        Assert.Null(h.Saver.SavedFileFor(song));
        Assert.Equal((0, 0L), h.Saver.Usage());           // the card's count follows
    }

    [Fact]
    public async Task AnotherVideoPicked_RemovesTheOldCopy_AndOffersSavingTheNewOne()
    {
        var (h, song, saved) = await Saved();
        var changed = 0;
        h.Saver.Changed += (_, _) => changed++;
        h.Service.SetUserVideo(song, new YouTubeVideoInfo("yPYZpwSpKmA", "Other", "Artist", 200));
        AssertCopyGone(h, song, saved);
        Assert.Equal(1, changed);                         // the card refreshes on it
        Assert.Equal("yPYZpwSpKmA", h.Saver.VideoIdFor(song));
        Assert.True(h.Saver.CanSave(song));
    }

    [Fact]
    public async Task NoVideo_RemovesTheCopy()
    {
        var (h, song, saved) = await Saved();
        h.Service.SetNoVideo(song);
        AssertCopyGone(h, song, saved);
        Assert.False(h.Saver.CanSave(song));
    }

    [Fact]
    public async Task BackToAutomatic_RemovesTheCopy()
    {
        var (h, song, saved) = await Saved();
        h.Service.ClearChoice(song);
        AssertCopyGone(h, song, saved);
    }

    [Fact]
    public async Task ANewAutomaticMatch_RemovesTheCopyOfTheOldOne()
    {
        var h = Make();
        var song = Song();
        // An automatic match from the old matcher, saved: the next lookup searches again and
        // (this fake finds nothing) the choice becomes "no video".
        h.Service.Store.Set(new MusicVideoChoice { TrackKey = MusicVideoChoiceStore.KeyFor(song.Id), Kind = MusicVideoChoiceKind.Video,
            Source = MusicVideoChoiceSource.Auto, VideoId = "ZKspel3BEog", UpdatedUtc = Now });
        await h.Saver.SaveAsync(song, 1080, null, CancellationToken.None);
        var saved = h.Saver.SavedFileFor(song)!;
        await h.Service.FindForTrackAsync(song, autoFind: true, CancellationToken.None);
        AssertCopyGone(h, song, saved);
    }

    [Fact]
    public async Task AClipTheUserChoseThemselves_IsNeverTouched()
    {
        var (h, song, saved) = await Saved();
        // "Choose video for this song": the song's own clip is the user's file now (the app's copy
        // under the same name replaces the saved one).
        var mine = Path.Combine(_dir, "mine.mp4");
        File.WriteAllBytes(mine, new byte[10]);
        File.Delete(saved);
        h.OwnClip[song.Id] = mine;

        h.Service.SetUserVideo(song, new YouTubeVideoInfo("yPYZpwSpKmA", "Other", "Artist", 200));
        h.Service.SetNoVideo(song);
        Assert.Equal(mine, h.OwnClip[song.Id]);
        Assert.True(File.Exists(mine));
    }

    [AvaloniaFact]
    public async Task APickWhileOnlySavedVideosPlay_StaysInTheDialog_AndSaysSo()
    {
        var (h, song, saved) = await Saved();
        var vm = new MusicVideoPickerViewModel(song, h.Service, saver: h.Saver, onlySaved: () => true);
        var closed = false;
        vm.Closed += (_, _) => closed = true;
        Assert.True(vm.IsVideoSaved);

        vm.UseCandidateCommand.Execute(new MusicVideoCandidateRow(new YouTubeVideoInfo("yPYZpwSpKmA", "Other", "Artist", 200)));
        Assert.False(closed);
        Assert.Equal(Noctis.Localization.Loc.T("MusicVideo.OnlySavedPick"), vm.SaveStatus);
        Assert.False(vm.IsVideoSaved);
        Assert.True(vm.CanSaveVideo);
        Assert.False(File.Exists(saved));

        // Without the switch a pick closes the dialog as before.
        var vm2 = new MusicVideoPickerViewModel(song, h.Service, saver: h.Saver, onlySaved: () => false);
        var closed2 = false;
        vm2.Closed += (_, _) => closed2 = true;
        vm2.UseCandidateCommand.Execute(new MusicVideoCandidateRow(new YouTubeVideoInfo("dQw4w9WgXcQ", "Official Video", "Artist", 200)));
        Assert.True(closed2);
    }

    [AvaloniaFact]
    public async Task AfterAnotherPick_TheNewVideoStreams()
    {
        var (h, song, _) = await Saved();
        var vm = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService())
        {
            MusicVideosEnabled = true,
            MusicVideoStreams = h.Service,
        };
        vm.StreamClock = () => Now;
        vm.CurrentTrack = song;
        await vm.MusicVideoStreamTask;
        h.Service.SetUserVideo(song, new YouTubeVideoInfo("yPYZpwSpKmA", "Other", "Artist", 200));
        await vm.MusicVideoStreamTask;
        Assert.True(vm.IsStreamingMusicVideo);
        Assert.Contains("id=yPYZpwSpKmA", vm.CurrentMusicVideoPath);
    }

    // ── "Wrong video?" for a saved copy (lead 12-01 b, live: the round button went away once the
    // song's YouTube video was saved; the saved copy can still be the wrong video, and the dialog
    // is the only place with "Remove saved video") ──

    [AvaloniaFact]
    public async Task WrongVideo_ShowsForTheSavedCopy_RightAfterTheSave_AndGoesWithIt()
    {
        var h = Make();
        var vm = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService())
        {
            MusicVideosEnabled = true,
            MusicVideoOnlySaved = true, // no stream comes back after the remove
            MusicVideoStreams = h.Service,
        };
        vm.AttachMusicVideoSaver(h.Saver);
        var song = Song();
        // As the app: the kept copy is the song's own clip, in step; the player is handed it at once.
        h.OwnClipChanged = () =>
        {
            var key = Noctis.Helpers.LyricsBackgroundOverrides.KeyForTrack(song);
            vm.SetLyricsBackgroundSources("",
                h.OwnClip.TryGetValue(song.Id, out var clip) ? new Dictionary<string, string> { [key] = clip } : new(),
                new Dictionary<string, string> { [key] = Noctis.Helpers.LyricsVideoSync.InStepValue });
        };
        h.Service.SetUserVideo(song, new YouTubeVideoInfo("dQw4w9WgXcQ", "Official Video", "Artist", 200));
        vm.CurrentTrack = song;
        await vm.MusicVideoStreamTask;
        Assert.False(vm.ShowsWrongMusicVideo);

        await h.Saver.SaveAsync(song, 1080, null, CancellationToken.None);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        var saved = h.Saver.SavedFileFor(song)!;
        Assert.Equal(saved, vm.CurrentMusicVideoPath);
        Assert.False(vm.IsStreamingMusicVideo);
        Assert.True(vm.ShowsWrongMusicVideo);

        h.Saver.Remove(song);
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.Null(vm.CurrentMusicVideoPath);
        Assert.False(vm.ShowsWrongMusicVideo);
    }

    [AvaloniaFact]
    public void WrongVideo_NotForAClipTheUserChoseThemselves()
    {
        var h = Make();
        var vm = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService())
        {
            MusicVideosEnabled = true,
            MusicVideoOnlySaved = true,
            MusicVideoStreams = h.Service,
        };
        vm.AttachMusicVideoSaver(h.Saver);
        var song = Song();
        var clip = Path.Combine(_dir, "mine.mp4");
        File.WriteAllBytes(clip, new byte[10]);
        var key = Noctis.Helpers.LyricsBackgroundOverrides.KeyForTrack(song);
        h.Service.SetUserVideo(song, new YouTubeVideoInfo("dQw4w9WgXcQ", "Official Video", "Artist", 200));
        vm.SetLyricsBackgroundSources("", new Dictionary<string, string> { [key] = clip },
            new Dictionary<string, string> { [key] = Noctis.Helpers.LyricsVideoSync.InStepValue });
        vm.CurrentTrack = song;
        Assert.Equal(clip, vm.CurrentMusicVideoPath);
        Assert.False(vm.ShowsWrongMusicVideo);

        // A stream: as before.
        vm.IsStreamingMusicVideo = true;
        Assert.True(vm.ShowsWrongMusicVideo);
    }
}
