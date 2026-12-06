using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #287 ("Why should every song inside an album download its own version of animated
/// cover?"): a loop picked in a song's Edit Info was saved for that song only
/// (<c>animated_covers/&lt;album&gt;__&lt;song&gt;.mp4</c>), so the album's other songs showed no loop
/// and each one picked got its own copy of the same bytes. Now the songs of one album share one
/// file; a song keeps a loop of its own only when it differs from the album's. Copies already on
/// disk are merged at start-up, byte-identical ones only.
/// </summary>
public class AnimatedCoverOnePerAlbum287Tests : IDisposable
{
    private readonly TestPersistenceService _persistence = new();
    private readonly string _music;
    private readonly AnimatedCoverService _svc;
    private readonly Guid _albumId = Guid.NewGuid();
    private readonly List<Track> _songs;

    private static readonly byte[] LoopA = Enumerable.Range(0, 4096).Select(i => (byte)(i % 251)).ToArray();
    private static readonly byte[] LoopB = Enumerable.Range(0, 4096).Select(i => (byte)(i % 241)).ToArray();

    public AnimatedCoverOnePerAlbum287Tests()
    {
        _music = Path.Combine(Path.GetTempPath(), "Noctis287", Guid.NewGuid().ToString("N"));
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
    }

    public void Dispose()
    {
        _persistence.Dispose();
        try { Directory.Delete(_music, true); } catch { }
    }

    private string Folder => Path.GetDirectoryName(_persistence.GetAnimatedCoverPath(_albumId, null, ".mp4"))!;

    /// <summary>Every loop file Noctis keeps for animated covers (saved and fetched).</summary>
    private List<string> StoredLoops() => Directory.EnumerateFiles(Folder, "*.*", SearchOption.AllDirectories)
        .Where(p => p.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) || p.EndsWith(".webm", StringComparison.OrdinalIgnoreCase))
        .ToList();

    private string Source(byte[] bytes)
    {
        var p = Path.Combine(_music, $"pick-{Guid.NewGuid():N}.mp4");
        File.WriteAllBytes(p, bytes);
        return p;
    }

    private string SongLoop(Track t) => _persistence.GetAnimatedCoverPath(_albumId, t.Id, ".mp4");
    private string AlbumLoop => _persistence.GetAnimatedCoverPath(_albumId, null, ".mp4");
    private string FetchedLoop => ((IPersistenceService)_persistence).GetCachedAnimatedCoverPath(_albumId);

    private void Put(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    // ── Saving ──

    [Fact]
    public async Task TheSameLoopPickedOnEverySong_IsKeptOnce_AndEverySongShowsIt()
    {
        foreach (var song in _songs.Take(3))
            await _svc.ImportAsync(song, Source(LoopA), AnimatedCoverScope.Track);

        var kept = Assert.Single(StoredLoops());
        Assert.Equal(LoopA, File.ReadAllBytes(kept));
        foreach (var song in _songs)
            Assert.Equal(kept, _svc.Resolve(song));
    }

    [Fact]
    public async Task ALoopPickedOnOneSong_OfAnAlbumWithoutOne_IsTheAlbums()
    {
        await _svc.ImportAsync(_songs[1], Source(LoopA), AnimatedCoverScope.Track);

        Assert.Equal(AlbumLoop, Assert.Single(StoredLoops()));
        Assert.Equal(AlbumLoop, _svc.Resolve(_songs[0]));
        Assert.Equal(AlbumLoop, _svc.Resolve(_songs[3]));
    }

    [Fact]
    public async Task ASongsPick_ThatDiffersFromTheAlbumsLoop_IsThatSongsOwn()
    {
        await _svc.ImportAsync(_songs[0], Source(LoopA), AnimatedCoverScope.Album);

        await _svc.ImportAsync(_songs[1], Source(LoopB), AnimatedCoverScope.Track);

        Assert.Equal(2, StoredLoops().Count);
        Assert.Equal(SongLoop(_songs[1]), _svc.Resolve(_songs[1]));
        Assert.Equal(LoopB, File.ReadAllBytes(SongLoop(_songs[1])));
        Assert.Equal(AlbumLoop, _svc.Resolve(_songs[0]));
        Assert.Equal(AlbumLoop, _svc.Resolve(_songs[2]));
    }

    [Fact]
    public async Task ASongsPick_SameAsTheAlbumsLoop_AddsNoFile_AndTheSongsOldOwnLoopGoes()
    {
        await _svc.ImportAsync(_songs[0], Source(LoopA), AnimatedCoverScope.Album);
        Put(SongLoop(_songs[1]), LoopB);

        var result = await _svc.ImportAsync(_songs[1], Source(LoopA), AnimatedCoverScope.Track);

        Assert.Equal(AlbumLoop, result);
        Assert.Equal(AlbumLoop, Assert.Single(StoredLoops()));
        Assert.Equal(AlbumLoop, _svc.Resolve(_songs[1]));
    }

    [Fact]
    public async Task ANewLoopPickedOnASongWithItsOwn_ReplacesThatSongsOwn()
    {
        // No album loop: the pick becomes the album's, and the song's older own loop (which
        // Resolve would put first) goes, or the song kept showing the replaced one.
        Put(SongLoop(_songs[1]), LoopB);

        await _svc.ImportAsync(_songs[1], Source(LoopA), AnimatedCoverScope.Track);

        Assert.False(File.Exists(SongLoop(_songs[1])));
        Assert.Equal(AlbumLoop, _svc.Resolve(_songs[1]));
        Assert.Equal(LoopA, File.ReadAllBytes(AlbumLoop));
    }

    [Fact]
    public async Task ASongsPick_OverAFetchedLoop_BecomesTheAlbumsSavedLoop()
    {
        // The fetched loop is the app's guess, kept in a size-capped cache: the user's pick
        // replaces it for the album, whatever its quality, instead of sitting beside it.
        Put(FetchedLoop, LoopB);

        await _svc.ImportAsync(_songs[2], Source(LoopA), AnimatedCoverScope.Track);

        Assert.Equal(AlbumLoop, Assert.Single(StoredLoops()));
        Assert.Equal(AlbumLoop, _svc.Resolve(_songs[0]));
    }

    [Fact]
    public async Task SavingTheAlbumsLoop_DropsSongCopiesOfTheSameBytes_KeepsADifferentOne()
    {
        Put(SongLoop(_songs[0]), LoopA);
        Put(SongLoop(_songs[1]), LoopA);
        Put(SongLoop(_songs[2]), LoopB);

        await _svc.ImportAsync(_songs[3], Source(LoopA), AnimatedCoverScope.Album);

        Assert.False(File.Exists(SongLoop(_songs[0])));
        Assert.False(File.Exists(SongLoop(_songs[1])));
        Assert.Equal(LoopB, File.ReadAllBytes(SongLoop(_songs[2])));
        Assert.Equal(AlbumLoop, _svc.Resolve(_songs[0]));
        Assert.Equal(SongLoop(_songs[2]), _svc.Resolve(_songs[2]));
    }

    // ── Copies already on disk (start-up pass) ──

    [Fact]
    public void Reclaim_SongCopiesOfTheAlbumsLoop_AreDeleted_AndCountedWithTheirBytes()
    {
        Put(AlbumLoop, LoopA);
        Put(SongLoop(_songs[0]), LoopA);
        Put(SongLoop(_songs[1]), LoopA);
        Put(SongLoop(_songs[2]), LoopB);

        var (files, bytes) = _svc.ReclaimDuplicates();

        Assert.Equal(2, files);
        Assert.Equal(2L * LoopA.Length, bytes);
        Assert.False(File.Exists(SongLoop(_songs[0])));
        Assert.False(File.Exists(SongLoop(_songs[1])));
        Assert.True(File.Exists(SongLoop(_songs[2])));       // differs: a user may have chosen it
        Assert.Equal(LoopA, File.ReadAllBytes(AlbumLoop));
        Assert.Equal(AlbumLoop, _svc.Resolve(_songs[0]));
    }

    [Fact]
    public void Reclaim_TheSameLoopSavedForSeveralSongs_BecomesTheAlbumsOne()
    {
        // What the reporter's library holds: one copy per song, no album loop.
        Put(SongLoop(_songs[0]), LoopA);
        Put(SongLoop(_songs[1]), LoopA);
        Put(SongLoop(_songs[2]), LoopA);

        var (files, bytes) = _svc.ReclaimDuplicates();

        Assert.Equal(2, files);
        Assert.Equal(2L * LoopA.Length, bytes);
        Assert.Equal(AlbumLoop, Assert.Single(StoredLoops()));
        Assert.Equal(LoopA, File.ReadAllBytes(AlbumLoop));
        foreach (var song in _songs)
            Assert.Equal(AlbumLoop, _svc.Resolve(song));
    }

    [Fact]
    public void Reclaim_AFetchedCopyOfASongsLoop_IsMerged()
    {
        Put(FetchedLoop, LoopA);
        Put(SongLoop(_songs[0]), LoopA);

        var (files, _) = _svc.ReclaimDuplicates();

        Assert.Equal(1, files);
        Assert.Equal(AlbumLoop, Assert.Single(StoredLoops()));
        foreach (var song in _songs)
            Assert.Equal(AlbumLoop, _svc.Resolve(song));
    }

    [Fact]
    public void Reclaim_LeavesDifferentLoops_ALoneSongLoop_SameSizeOtherBytes_AndTheMusicFolder()
    {
        var other = Guid.NewGuid();
        var lone = _persistence.GetAnimatedCoverPath(other, Guid.NewGuid(), ".mp4");
        Put(lone, LoopA);                                    // one song's loop, nothing to merge with
        Put(SongLoop(_songs[0]), LoopA);
        Put(SongLoop(_songs[1]), LoopB);                     // same size, other bytes
        var beside = Path.Combine(_music, "cover.mp4");
        File.WriteAllBytes(beside, LoopA);                   // the user's own file
        Put(AlbumLoop, LoopB);
        var before = StoredLoops().ToDictionary(p => p, File.ReadAllBytes);

        // LoopA and LoopB have the same length: only the bytes tell them apart.
        Assert.Equal(LoopA.Length, LoopB.Length);
        var (files, bytes) = _svc.ReclaimDuplicates();

        Assert.Equal(1, files);                              // only song 2's copy of the album's LoopB
        Assert.Equal(LoopB.Length, bytes);
        Assert.False(File.Exists(SongLoop(_songs[1])));
        Assert.True(File.Exists(lone));
        Assert.Equal(LoopA, File.ReadAllBytes(SongLoop(_songs[0])));
        Assert.Equal(LoopA, File.ReadAllBytes(beside));
        Assert.Equal(before.Count - 1, StoredLoops().Count);
    }

    [Fact]
    public void Reclaim_WithNothingToMerge_ReportsNothing()
    {
        Assert.Equal((0, 0L), _svc.ReclaimDuplicates());
        Put(AlbumLoop, LoopA);
        Assert.Equal((0, 0L), _svc.ReclaimDuplicates());
        Assert.True(File.Exists(AlbumLoop));
    }
}
