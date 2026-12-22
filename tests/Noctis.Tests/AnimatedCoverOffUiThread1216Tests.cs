using System.Collections.Concurrent;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-16: opening an album page (and refreshing it, coming back to it, starting one of its
/// songs) looked for cover.mp4 beside the music on the UI thread. On the owner's sleeping
/// external drive every such look waits for the drive; on a path that never answers it held the
/// UI thread 14 s a time (AlbumPageDiskTrace1216Tests). What is known without the drive shows at
/// once now, the music folder is looked at off the UI thread, and an older answer never replaces
/// a newer one.
/// </summary>
public class AnimatedCoverOffUiThread1216Tests
{
    /// <summary>Answers <see cref="Resolve"/> only once its song's gate opens, and notes the
    /// thread of every call (a UI-thread call is answered at once, so a failing test can't hang).</summary>
    private sealed class GatedCovers : IAnimatedCoverService
    {
        public readonly ConcurrentDictionary<Guid, ManualResetEventSlim> Gates = new();
        public readonly ConcurrentQueue<bool> ResolveOnUiThread = new();
        public Func<Track, string?> Answer { get; set; } = _ => null;
        public Func<Track, string?> Known { get; set; } = _ => null;

        public ManualResetEventSlim Gate(Track t) => Gates.GetOrAdd(t.Id, _ => new ManualResetEventSlim(false));

        public string? Resolve(Track track)
        {
            var ui = Dispatcher.UIThread.CheckAccess();
            ResolveOnUiThread.Enqueue(ui);
            if (!ui) Gate(track).Wait(TimeSpan.FromSeconds(10));
            return Answer(track);
        }

        public string? ResolveKnown(Track track) => Known(track);
        public Task<string> ImportAsync(Track track, string sourcePath, AnimatedCoverScope scope) => Task.FromResult(string.Empty);
        public Task RemoveAsync(Track track, AnimatedCoverScope scope) => Task.CompletedTask;
    }

    private static Track Song(string album, int n) => new()
    {
        Id = Guid.NewGuid(), Title = $"Song {n}", Artist = "Artist", AlbumArtist = "Artist", Album = album, TrackNumber = n,
        AlbumId = Track.ComputeAlbumId("Artist", album), FilePath = TestPaths.Primary("Music", album, $"{n:00}.flac"),
        Duration = TimeSpan.FromMinutes(3),
    };

    private static Album AlbumOf(params Track[] tracks) => new()
    {
        Id = tracks[0].AlbumId, Name = tracks[0].Album, Artist = "Artist", Tracks = tracks.ToList(), TrackCount = tracks.Length,
    };

    private static (AlbumDetailViewModel Vm, FakeLibraryService Lib) Page(Album album, IAnimatedCoverService covers)
    {
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(album.Tracks);
        lib.Albums = new List<Album> { album };
        var persistence = new TestPersistenceService();
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, persistence, new FakeAnimatedCoverService());
        var vm = new AlbumDetailViewModel(album, player, persistence, lib, new SidebarViewModel(persistence, lib), null!, null, covers);
        return (vm, lib);
    }

    private static string Loop(Track t) => TestPaths.Primary("Music", t.Album!, "cover.mp4");

    [AvaloniaFact]
    public async Task AlbumPage_Opening_LooksForTheLoopOffTheUiThread_AndShowsItWhenFound()
    {
        var song = Song("A", 1);
        var covers = new GatedCovers { Answer = Loop };
        var (vm, _) = Page(AlbumOf(song, Song("A", 2)), covers);
        Dispatcher.UIThread.RunJobs();

        // Not known yet: no loop until the drive answers; nothing asked on the UI thread.
        Assert.Null(vm.AnimatedCoverPath);
        covers.Gate(song).Set();
        await vm.AnimatedCoverChecked;
        Assert.Equal(Loop(song), vm.AnimatedCoverPath);
        Assert.DoesNotContain(true, covers.ResolveOnUiThread);
    }

    [AvaloniaFact]
    public async Task AlbumPage_ALoopKnownBefore_ShowsAtOnce_WithoutAFlicker()
    {
        var song = Song("B", 1);
        var covers = new GatedCovers { Answer = Loop, Known = Loop };
        var (vm, _) = Page(AlbumOf(song), covers);
        Assert.Equal(Loop(song), vm.AnimatedCoverPath);

        var changes = 0;
        vm.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(AlbumDetailViewModel.AnimatedCoverPath)) changes++; };
        covers.Gate(song).Set();
        await vm.AnimatedCoverChecked;
        Assert.Equal(Loop(song), vm.AnimatedCoverPath);
        Assert.Equal(0, changes);
    }

    [AvaloniaFact]
    public async Task AlbumPage_RefreshAndComingBack_AskTheDriveOffTheUiThread_AndAnOlderAnswerIsDropped()
    {
        var first = Song("C", 1);
        var covers = new GatedCovers { Answer = t => ReferenceEquals(t, first) ? "old.mp4" : Loop(t) };
        var album = AlbumOf(first);
        var (vm, lib) = Page(album, covers);
        var opening = vm.AnimatedCoverChecked;

        // The library is rebuilt meanwhile: the album now starts with another file.
        var replaced = Song("C", 1);
        replaced.AlbumId = album.Id;
        lib.TrackList.Add(replaced);
        lib.Albums = new List<Album> { AlbumOf(replaced) };
        lib.RaiseLibraryUpdated();
        Dispatcher.UIThread.RunJobs();
        var refreshed = vm.AnimatedCoverChecked;
        Assert.NotSame(opening, refreshed);

        covers.Gate(replaced).Set();
        await refreshed;
        Assert.Equal(Loop(replaced), vm.AnimatedCoverPath);

        // The opening's answer comes in last: it is for an older lookup and is dropped.
        covers.Gate(first).Set();
        await opening;
        Assert.Equal(Loop(replaced), vm.AnimatedCoverPath);

        // Back from history (ResolveAnimatedCoverIfGone): looked up again, off the UI thread.
        vm.IsActive = false;
        vm.IsActive = true;
        Dispatcher.UIThread.RunJobs();
        await vm.AnimatedCoverChecked;
        Assert.Equal(Loop(replaced), vm.AnimatedCoverPath);
        Assert.DoesNotContain(true, covers.ResolveOnUiThread);
    }

    [AvaloniaFact]
    public async Task Player_ASongStarting_LooksForTheLoopOffTheUiThread_AndTheLastSongWins()
    {
        var a = Song("D", 1);
        var b = Song("E", 1);
        var covers = new GatedCovers { Answer = Loop };
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(new[] { a, b });
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, new TestPersistenceService(), covers);

        player.ReplaceQueueAndPlay(new List<Track> { a, b }, 0);
        var forA = player.AnimatedCoverChecked;
        Assert.Null(player.CurrentAnimatedCoverPath);
        player.ReplaceQueueAndPlay(new List<Track> { a, b }, 1);
        var forB = player.AnimatedCoverChecked;
        Assert.Same(b, player.CurrentTrack);

        covers.Gate(b).Set();
        await forB;
        Assert.Equal(Loop(b), player.CurrentAnimatedCoverPath);
        covers.Gate(a).Set();
        await forA;
        Assert.Equal(Loop(b), player.CurrentAnimatedCoverPath);

        player.RefreshAnimatedCover();
        await player.AnimatedCoverChecked;
        Assert.Equal(Loop(b), player.CurrentAnimatedCoverPath);
        Assert.DoesNotContain(true, covers.ResolveOnUiThread);
    }

    [Fact]
    public void ResolveKnown_NeverLooksInTheMusicFolder_ItTakesWhatResolveLastSawThere()
    {
        using var persistence = new TestPersistenceService();
        var music = Path.Combine(persistence.DataDirectory, "music", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(music);
        var track = Song("F", 1);
        track.FilePath = Path.Combine(music, "01.flac");
        var loop = Path.Combine(music, "cover.mp4");
        File.WriteAllBytes(loop, new byte[] { 1, 2, 3 });
        var covers = new AnimatedCoverService(persistence);

        Assert.Null(covers.ResolveKnown(track));          // the folder was never looked at
        Assert.Equal(loop, covers.Resolve(track));
        Assert.Equal(loop, covers.ResolveKnown(track));   // as Resolve saw it

        File.Delete(loop);
        Assert.Equal(loop, covers.ResolveKnown(track));   // not looked at again
        Assert.Null(covers.Resolve(track));
        Assert.Null(covers.ResolveKnown(track));

        // The loops Noctis keeps itself are still looked at.
        var saved = persistence.GetAnimatedCoverPath(track.AlbumId, null, ".mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
        File.WriteAllBytes(saved, new byte[] { 4 });
        Assert.Equal(saved, covers.ResolveKnown(track));
    }
}
