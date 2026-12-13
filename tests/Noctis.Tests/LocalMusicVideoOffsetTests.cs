using System.Text.Json;
using Avalonia.Headless.XUnit;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// ⋯ › Video offset for a LOCAL music video (12-13): it worked only for a YouTube video (stream or
/// saved copy, kept on its choice). A clip beside the song ("videos" folder or same name) and the
/// song's own lyrics background clip in step now get the same menu and steps; the offset is kept
/// per song for that clip in Settings (AppSettings.LocalMusicVideoOffsets), older files read as 0.
/// </summary>
public class LocalMusicVideoOffsetTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "noctis-localmvoffset-" + Guid.NewGuid().ToString("N")[..8]);

    public LocalMusicVideoOffsetTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private Track Song(string stem = "Runaway")
    {
        var audio = Path.Combine(_dir, stem + ".flac");
        File.WriteAllBytes(audio, new byte[10]);
        return new Track
        {
            Id = Guid.NewGuid(), Title = stem, Artist = "Kanye West",
            Duration = TimeSpan.FromSeconds(225), FilePath = audio,
        };
    }

    private string Clip(string name)
    {
        var path = Path.Combine(_dir, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[10]);
        return path;
    }

    private static PlayerViewModel Player() =>
        new(new FakeAudioPlayer(), new FakeLibraryService(), new TestPersistenceService(), new FakeAnimatedCoverService())
        {
            MusicVideosEnabled = true,
        };

    [AvaloniaFact]
    public void ClipBesideTheSong_TakesTheOffset_AndTheVideoFollowsIt()
    {
        var vm = Player();
        var song = Song();
        var clip = Clip(Path.Combine("videos", "Runaway.mp4"));
        var raised = new List<(string Key, string Clip, int Ms)>();
        vm.LocalMusicVideoOffsetChanged += (k, c, ms) => raised.Add((k, c, ms));
        vm.CurrentTrack = song;
        Assert.Equal(clip, vm.CurrentMusicVideoPath);
        Assert.True(vm.CanAdjustMusicVideoOffset);
        Assert.Equal(0, vm.MusicVideoOffsetMs);

        vm.Position = TimeSpan.FromSeconds(30);
        var before = vm.MusicVideoSyncPosition;
        vm.NudgeMusicVideoOffsetCommand.Execute("5000");
        vm.NudgeMusicVideoOffsetCommand.Execute("500");
        Assert.Equal(5500, vm.MusicVideoOffsetMs);
        Assert.Equal(before + TimeSpan.FromMilliseconds(5500), vm.MusicVideoSyncPosition);
        Assert.Equal((Noctis.Helpers.LyricsBackgroundOverrides.KeyForTrack(song), clip, 5500), raised[^1]);

        vm.ResetMusicVideoOffsetCommand.Execute(null);
        Assert.Equal(0, vm.MusicVideoOffsetMs);
        Assert.Equal(0, raised[^1].Ms);
    }

    [AvaloniaFact]
    public void SongsOwnClipInStep_TakesTheOffset_ForThatClipOnly()
    {
        var vm = Player();
        var song = Song("Lost");
        var clip = Clip("own.mp4");
        var key = Noctis.Helpers.LyricsBackgroundOverrides.KeyForTrack(song);
        var sync = new Dictionary<string, string> { [key] = Noctis.Helpers.LyricsVideoSync.InStepValue };
        vm.SetLyricsBackgroundSources("", new Dictionary<string, string> { [key] = clip }, sync);
        vm.CurrentTrack = song;
        Assert.Equal(clip, vm.CurrentMusicVideoPath);
        Assert.True(vm.CanAdjustMusicVideoOffset);
        vm.NudgeMusicVideoOffsetCommand.Execute("-500");
        Assert.Equal(-500, vm.MusicVideoOffsetMs);

        // Stored for that clip: a different clip for the song starts in sync.
        vm.SetLocalMusicVideoOffsets(new Dictionary<string, LocalMusicVideoOffset>
        {
            [key] = new() { Clip = clip, OffsetMs = 3000 },
        });
        Assert.Equal(3000, vm.MusicVideoOffsetMs);
        var other = Clip("other.mp4");
        vm.SetLyricsBackgroundSources("", new Dictionary<string, string> { [key] = other }, sync);
        Assert.Equal(other, vm.CurrentMusicVideoPath);
        Assert.Equal(0, vm.MusicVideoOffsetMs);

        // A song with no video: no menu.
        vm.CurrentTrack = Song("Silent");
        Assert.False(vm.HasMusicVideo);
        Assert.False(vm.CanAdjustMusicVideoOffset);
    }

    [AvaloniaFact]
    public async Task Settings_KeepsTheOffset_AcrossARestart_AndOldFilesReadZero()
    {
        var root = Path.Combine(_dir, "data");
        var song = Song();
        var clip = Clip("Runaway.mp4");
        var key = Noctis.Helpers.LyricsBackgroundOverrides.KeyForTrack(song);

        var settings = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new ContentPackThemeTests.NoOpHistory());
        await settings.LoadAsync();
        var vm = Player();
        settings.SetPlayer(vm);
        vm.CurrentTrack = song;
        vm.NudgeMusicVideoOffsetCommand.Execute("5000");
        await settings.SaveAsync();

        var restarted = new SettingsViewModel(new PersistenceService(root), new FakeLibraryService(), new ContentPackThemeTests.NoOpHistory());
        await restarted.LoadAsync();
        var again = Player();
        restarted.SetPlayer(again);
        again.CurrentTrack = song;
        Assert.Equal(clip, again.CurrentMusicVideoPath);
        Assert.Equal(5000, again.MusicVideoOffsetMs);

        // A settings file from before (no LocalMusicVideoOffsets): every local clip at 0.
        var old = JsonSerializer.Deserialize<AppSettings>("""{ "MusicVideosEnabled": true }""")!;
        Assert.Null(old.LocalMusicVideoOffsets);
        var fresh = Player();
        fresh.SetLocalMusicVideoOffsets(old.LocalMusicVideoOffsets);
        fresh.CurrentTrack = song;
        Assert.Equal(0, fresh.MusicVideoOffsetMs);
        Assert.True(fresh.CanAdjustMusicVideoOffset);
        Assert.NotNull(key);
    }
}
