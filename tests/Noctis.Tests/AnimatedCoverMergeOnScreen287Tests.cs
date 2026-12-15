using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Noctis.Controls;
using Noctis.Models;
using Noctis.Services;
using Noctis.ViewModels;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #287 follow-up: the start-up merge (AnimatedCoverService.ReclaimDuplicates) runs on a
/// worker while the restored session's song resolves its loop. A song loop on screen, or about to
/// be, must never end up without its loop because the merge moved or deleted its file.
/// </summary>
public class AnimatedCoverMergeOnScreen287Tests : IDisposable
{
    private readonly ITestOutputHelper _out;
    private readonly TestPersistenceService _persistence = new();
    private readonly AnimatedCoverService _svc;
    private readonly Guid _albumId = Guid.NewGuid();
    private readonly List<Track> _songs;
    private static readonly byte[] Loop = Enumerable.Range(0, 2048).Select(i => (byte)(i % 199)).ToArray();

    public AnimatedCoverMergeOnScreen287Tests(ITestOutputHelper output)
    {
        _out = output;
        _svc = new AnimatedCoverService(_persistence);
        _persistence.EnsureAnimatedCoverDir();
        _songs = Enumerable.Range(1, 3).Select(i => new Track
        {
            Id = Guid.NewGuid(), AlbumId = _albumId, Album = "Album", AlbumArtist = "Artist", Title = $"Song {i}",
            FilePath = Path.Combine(Path.GetTempPath(), "Noctis287screen", $"{i}.m4a"),
        }).ToList();
    }

    public void Dispose() => _persistence.Dispose();

    private string SongLoop(Track t) => _persistence.GetAnimatedCoverPath(_albumId, t.Id, ".mp4");
    private string AlbumLoop => _persistence.GetAnimatedCoverPath(_albumId, null, ".mp4");

    private void SeedCopies(byte[] bytes)
    {
        foreach (var s in _songs) File.WriteAllBytes(SongLoop(s), bytes);
    }

    [Fact]
    public void AnAlbumWithALoopOnScreen_IsLeftForTheNextStart_TheOthersAreMerged()
    {
        SeedCopies(Loop);
        var other = Guid.NewGuid();
        var otherSongs = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var id in otherSongs) File.WriteAllBytes(_persistence.GetAnimatedCoverPath(other, id, ".mp4"), Loop);
        var showing = SongLoop(_songs[1]);

        var (files, _) = _svc.ReclaimDuplicates(p => string.Equals(p, showing, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(1, files);                                      // the other album only
        Assert.All(_songs, s => Assert.True(File.Exists(SongLoop(s))));
        Assert.False(File.Exists(AlbumLoop));
        Assert.True(File.Exists(_persistence.GetAnimatedCoverPath(other, null, ".mp4")));
    }

    [Fact]
    public void TheAlbumsSavedLoopOnScreen_AlsoHoldsItsAlbumBack()
    {
        File.WriteAllBytes(AlbumLoop, Loop);
        SeedCopies(Loop);

        var (files, _) = _svc.ReclaimDuplicates(p => string.Equals(p, AlbumLoop, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(0, files);
        Assert.All(_songs, s => Assert.True(File.Exists(SongLoop(s))));
    }

    [AvaloniaFact]
    public void ThePlayersLoop_ResolvedJustBeforeTheMerge_IsResolvedAgain()
    {
        // (b): Resolve handed the player the song's copy, then the merge moved it to the album's
        // name. The cover would open a path that is gone and stay still until the next song.
        SeedCopies(Loop);
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), _persistence, _svc)
        {
            CurrentTrack = _songs[2],
        };
        player.CurrentAnimatedCoverPath = _svc.Resolve(_songs[2]);
        Assert.Equal(SongLoop(_songs[2]), player.CurrentAnimatedCoverPath);

        var merged = _svc.ReclaimDuplicates();
        Assert.True(merged.Files > 0);
        Assert.False(File.Exists(player.CurrentAnimatedCoverPath));

        SettingsViewModel.ResolveCoversAgainAfterMerge(player);

        Assert.Equal(AlbumLoop, player.CurrentAnimatedCoverPath);
        Assert.True(File.Exists(player.CurrentAnimatedCoverPath));
    }

    private sealed class NoLastFm : ILastFmService
    {
        public bool IsAuthenticated => false;
        public string? Username => null;
        public void Configure(string? sessionKey) { }
        public Task<string> GetAuthUrlAsync() => Task.FromResult(string.Empty);
        public Task<bool> CompleteAuthAsync() => Task.FromResult(false);
        public string? GetSessionKey() => null;
        public void Logout() { }
        public Task ScrobbleAsync(Track track, DateTime startedAt) => Task.CompletedTask;
        public Task UpdateNowPlayingAsync(Track track) => Task.CompletedTask;
        public Task<string?> GetAlbumDescriptionAsync(string a, string b, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task<string?> GetAlbumDescriptionFullAsync(string a, string b, CancellationToken ct = default) => Task.FromResult<string?>(null);
        public Task SetAlbumDescriptionOverrideAsync(string a, string b, string? d, CancellationToken ct = default) => Task.CompletedTask;
        public Task ClearAlbumDescriptionOverrideAsync(string a, string b, CancellationToken ct = default) => Task.CompletedTask;
    }

    private AlbumDetailViewModel AlbumPage()
    {
        var lib = new FakeLibraryService();
        lib.TrackList.AddRange(_songs);
        var album = new Album { Id = _albumId, Name = "Album", Artist = "Artist", Tracks = _songs.ToList() };
        var player = new PlayerViewModel(new FakeAudioPlayer(), lib, _persistence, new FakeAnimatedCoverService());
        var page = new AlbumDetailViewModel(album, player, _persistence, lib, new SidebarViewModel(_persistence, lib), new NoLastFm());
        Dispatcher.UIThread.RunJobs();
        return page;
    }

    [AvaloniaFact]
    public void TheOpenAlbumPagesLoop_MovedByTheMerge_IsResolvedAgain()
    {
        // 12-13: the page's header showed its first song's own copy; the merge made that the
        // album's loop and the header kept a path that was gone (only the player was refreshed).
        SeedCopies(Loop);
        var page = AlbumPage();
        Assert.Equal(SongLoop(_songs[0]), page.AnimatedCoverPath);

        Assert.True(_svc.ReclaimDuplicates().Files > 0);
        Assert.False(File.Exists(page.AnimatedCoverPath));

        SettingsViewModel.ResolveCoversAgainAfterMerge(null, page);

        Assert.Equal(AlbumLoop, page.AnimatedCoverPath);
    }

    [AvaloniaFact]
    public void AnAlbumPageInHistory_ReadsItsLoopAgain_WhenShown()
    {
        SeedCopies(Loop);
        var page = AlbumPage();
        page.IsActive = false;                       // another page on top, this one kept for Back

        Assert.True(_svc.ReclaimDuplicates().Files > 0);
        page.IsActive = true;                        // Back

        Assert.Equal(AlbumLoop, page.AnimatedCoverPath);
    }

    [AvaloniaFact]
    public void ThePlayersLoop_ThatStillExists_IsNotTouched()
    {
        File.WriteAllBytes(AlbumLoop, Loop);
        var player = new PlayerViewModel(new FakeAudioPlayer(), new FakeLibraryService(), _persistence, _svc)
        {
            CurrentTrack = _songs[0],
        };
        player.CurrentAnimatedCoverPath = AlbumLoop;
        var changes = 0;
        player.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(PlayerViewModel.CurrentAnimatedCoverPath)) changes++; };

        SettingsViewModel.ResolveCoversAgainAfterMerge(player);

        Assert.Equal(0, changes);
    }

    /// <summary>
    /// Probe, (a): how the on-screen cover holds its file. Set NOCTIS_287_CLIP to a real mp4;
    /// the cover feed (LibVLC) plays a song's copy, then the merge runs. Prints whether the
    /// merge could move/delete the playing file and whether frames kept coming.
    /// </summary>
    [AvaloniaFact]
    public void Probe_MergeWhileTheCoverFeedPlaysTheFile()
    {
        if (Environment.GetEnvironmentVariable("NOCTIS_287_CLIP") is not { Length: > 0 } clip) return;
        foreach (var s in _songs) File.Copy(clip, SongLoop(s), true);
        var showing = SongLoop(_songs[0]);   // the keeper the merge would move first

        var cover = new AnimatedCoverImage { Source = showing, IsActive = true };
        var window = new Window { Width = 300, Height = 300, Content = cover };
        window.Show();
        for (var i = 0; i < 60 && !cover.HasFrame; i++) Pump(250);
        _out.WriteLine($"frame before merge: {cover.HasFrame}");

        // The real share mode: try what the merge does, by hand, on the playing file.
        string Try(Action a) { try { a(); return "ok"; } catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; } }
        _out.WriteLine("open for read (share read): " + Try(() => { using var _ = new FileStream(showing, FileMode.Open, FileAccess.Read, FileShare.Read); }));
        _out.WriteLine("open for read (share rw+delete): " + Try(() => { using var _ = new FileStream(showing, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }));

        var merged = _svc.ReclaimDuplicates();     // unguarded, as before the fix
        _out.WriteLine($"merge without a guard: {merged.Files} file(s); playing file exists: {File.Exists(showing)}; album loop: {File.Exists(AlbumLoop)}");
        var frames0 = cover.HasFrame;
        Pump(8000);
        _out.WriteLine($"after 8 s: has frame {cover.HasFrame} (was {frames0})");
        window.Close();
        Pump(500);
    }

    private static void Pump(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < ms)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Thread.Sleep(5);
        }
    }
}
