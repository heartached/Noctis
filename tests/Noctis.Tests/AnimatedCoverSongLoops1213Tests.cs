using Noctis.Helpers;
using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-13 media batch: a song's own loop (one picked for that song that differs from its album's).
/// <list type="bullet">
/// <item>It shows for that song even when the album has a cover.mp4 beside the music: Resolve
/// looked beside the music first, so the song's pick was stored and never shown.</item>
/// <item>Two songs given the same loop share one file on disk (an NTFS hard link, the per-song
/// covers' way, <see cref="SharedTrackCovers"/>), when saved and in the start-up merge.</item>
/// <item>The start-up merge does not turn songs' loops into the album's saved loop when the
/// album has a cover.mp4 beside the music: that one is shown first, so the songs lost their pick.</item>
/// </list>
/// </summary>
public class AnimatedCoverSongLoops1213Tests : IDisposable
{
    private readonly TestPersistenceService _persistence = new();
    private readonly string _music;
    private readonly AnimatedCoverService _svc;
    private readonly Guid _albumId = Guid.NewGuid();
    private readonly List<Track> _songs;

    private static readonly byte[] LoopA = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
    private static readonly byte[] LoopB = Enumerable.Range(0, 4096).Select(i => (byte)(i % 241)).ToArray();

    public AnimatedCoverSongLoops1213Tests()
    {
        _music = Path.Combine(Path.GetTempPath(), "Noctis1213", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_music);
        _svc = new AnimatedCoverService(_persistence);
        _persistence.EnsureAnimatedCoverDir();
        _songs = Enumerable.Range(1, 4).Select(i => new Track
        {
            Id = Guid.NewGuid(),
            AlbumId = _albumId,
            Album = "Album",
            AlbumArtist = "Artist",
            Title = $"Song {i}",
            FilePath = Path.Combine(_music, $"{i:00}.m4a"),
        }).ToList();
        foreach (var s in _songs) File.WriteAllBytes(s.FilePath, new byte[] { 1 });
    }

    public void Dispose()
    {
        _persistence.Dispose();
        try { Directory.Delete(_music, true); } catch { }
    }

    private string Source(byte[] bytes)
    {
        // Outside the music folder: a pick is any file the user chooses.
        var dir = Path.Combine(_music, "picks");
        Directory.CreateDirectory(dir);
        var p = Path.Combine(dir, $"pick-{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(p, bytes);
        return p;
    }

    private string SongLoop(Track t) => _persistence.GetAnimatedCoverPath(_albumId, t.Id, ".mp4");
    private string AlbumLoop => _persistence.GetAnimatedCoverPath(_albumId, null, ".mp4");
    private string Beside => Path.Combine(_music, "cover.mp4");

    private static void Put(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    // ── A song's own loop shows over cover.mp4 beside the music ──

    [Fact]
    public async Task ASongsOwnLoop_Shows_EvenWithACoverMp4BesideTheMusic()
    {
        File.WriteAllBytes(Beside, LoopA);

        await _svc.ImportAsync(_songs[1], Source(LoopB), AnimatedCoverScope.Track);

        Assert.Equal(SongLoop(_songs[1]), _svc.Resolve(_songs[1]));
        Assert.Equal(LoopB, File.ReadAllBytes(_svc.Resolve(_songs[1])!));
        // The album's other songs keep the user's file beside the music.
        Assert.Equal(Beside, _svc.Resolve(_songs[0]));
        Assert.Equal(Beside, _svc.Resolve(_songs[2]));
    }

    [Fact]
    public void ASongsOwnLoop_OutranksTheAlbumsSavedLoop_AsBefore()
    {
        Put(AlbumLoop, LoopA);
        Put(SongLoop(_songs[2]), LoopB);

        Assert.Equal(SongLoop(_songs[2]), _svc.Resolve(_songs[2]));
        Assert.Equal(AlbumLoop, _svc.Resolve(_songs[0]));
    }

    // ── Two songs, one loop of their own: one file ──

    [Fact]
    public async Task TwoSongsGivenTheSameLoop_OtherThanTheAlbums_ShareOneFile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "hard links: Windows only (elsewhere each song keeps a copy, as before)");
        await _svc.ImportAsync(_songs[0], Source(LoopA), AnimatedCoverScope.Album);

        await _svc.ImportAsync(_songs[1], Source(LoopB), AnimatedCoverScope.Track);
        await _svc.ImportAsync(_songs[2], Source(LoopB), AnimatedCoverScope.Track);

        Assert.Equal(LoopB, File.ReadAllBytes(SongLoop(_songs[1])));
        Assert.Equal(LoopB, File.ReadAllBytes(SongLoop(_songs[2])));
        Assert.True(HardLinks.SameFile(SongLoop(_songs[1]), SongLoop(_songs[2])), "the second song's loop is a copy, not the first one's file");
        Assert.Equal(LoopA.Length + LoopB.Length, HardLinks.DiskBytes(new[] { AlbumLoop, SongLoop(_songs[1]), SongLoop(_songs[2]) }));
        Assert.Equal(SongLoop(_songs[2]), _svc.Resolve(_songs[2]));
        Assert.Equal(AlbumLoop, _svc.Resolve(_songs[3]));
    }

    [Fact]
    public async Task ASharedLoop_ReplacedForOneSong_LeavesTheOtherSongsLoop()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "hard links: Windows only");
        await _svc.ImportAsync(_songs[0], Source(LoopA), AnimatedCoverScope.Album);
        await _svc.ImportAsync(_songs[1], Source(LoopB), AnimatedCoverScope.Track);
        await _svc.ImportAsync(_songs[2], Source(LoopB), AnimatedCoverScope.Track);

        var loopC = LoopA.Select(b => (byte)(b ^ 0x5A)).ToArray();
        await _svc.ImportAsync(_songs[1], Source(loopC), AnimatedCoverScope.Track);

        Assert.Equal(loopC, File.ReadAllBytes(SongLoop(_songs[1])));
        Assert.Equal(LoopB, File.ReadAllBytes(SongLoop(_songs[2])));
        Assert.False(HardLinks.SameFile(SongLoop(_songs[1]), SongLoop(_songs[2])));
    }

    [Fact]
    public void Reclaim_TwoSongCopiesOfOneLoop_OtherThanTheAlbumsSavedLoop_BecomeOneFile()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "hard links: Windows only");
        Put(AlbumLoop, LoopA);
        Put(SongLoop(_songs[0]), LoopB);
        Put(SongLoop(_songs[1]), LoopB);

        var (files, bytes) = _svc.ReclaimDuplicates();

        Assert.Equal(1, files);
        Assert.Equal(LoopB.Length, bytes);
        Assert.True(HardLinks.SameFile(SongLoop(_songs[0]), SongLoop(_songs[1])));
        Assert.Equal(LoopB, File.ReadAllBytes(SongLoop(_songs[1])));
        Assert.Equal(SongLoop(_songs[0]), _svc.Resolve(_songs[0]));
        Assert.Equal(AlbumLoop, _svc.Resolve(_songs[2]));
        // Already one file: the next start has nothing to do.
        Assert.Equal((0, 0L), _svc.ReclaimDuplicates());
    }

    [Fact]
    public void Reclaim_WithACoverMp4BesideTheMusic_KeepsTheSongsLoops_ForThoseSongs()
    {
        File.WriteAllBytes(Beside, LoopA);
        Put(SongLoop(_songs[0]), LoopB);
        Put(SongLoop(_songs[1]), LoopB);

        _svc.ReclaimDuplicates(albumHasLoopBesideMusic: id => id == _albumId);

        // Not made the album's saved loop, which the cover.mp4 beside the music would hide.
        Assert.False(File.Exists(AlbumLoop));
        Assert.Equal(SongLoop(_songs[0]), _svc.Resolve(_songs[0]));
        Assert.Equal(SongLoop(_songs[1]), _svc.Resolve(_songs[1]));
        Assert.Equal(LoopB, File.ReadAllBytes(SongLoop(_songs[1])));
        Assert.Equal(Beside, _svc.Resolve(_songs[2]));
        if (OperatingSystem.IsWindows())
            Assert.True(HardLinks.SameFile(SongLoop(_songs[0]), SongLoop(_songs[1])));
    }
}
