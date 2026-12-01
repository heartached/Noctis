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
        public Func<CancellationToken, Task>? DownloadGate;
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
                return Task.FromResult<string?>(target);
            },
            track => h!.Dropped.Add(track));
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

        // Another pick in the dialog keeps the saved copy (it plays until removed).
        h.Service.SetUserVideo(song, new YouTubeVideoInfo("yPYZpwSpKmA", "Other", "Artist", 200));
        Assert.Equal(saved, h.Saver.SavedFileFor(song));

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
}
