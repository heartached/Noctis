using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #287 next door: songs moved to another album key (the split-album rule of #178, Group
/// into One Album, Undo Grouping) took their loops along by copying them, and the copies under
/// the key they left stayed for good: a song's own loop can only ever show for that song, and an
/// album key with no songs left shows nothing. The carried files no song can show now go, when
/// the new key holds the same bytes; a key that keeps songs keeps its loop.
/// </summary>
[Collection("ArtistCredit global configuration")]
public class AnimatedCoverRegroup287Tests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "NoctisTests", "regroup287-" + Guid.NewGuid().ToString("N"));
    private readonly PersistenceService _persistence;

    private static readonly byte[] Loop = Enumerable.Range(0, 3000).Select(i => (byte)(i * 7)).ToArray();

    public AnimatedCoverRegroup287Tests()
    {
        ArtistCredit.ResetToDefaults();
        _persistence = new PersistenceService(Path.Combine(_root, "data"));
        _persistence.EnsureAnimatedCoverDir();
    }

    public void Dispose()
    {
        ArtistCredit.ResetToDefaults();
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private static Track Untagged(string file, string artist, int number)
    {
        var albumArtist = Track.ResolveAlbumArtist("", ArtistCredit.Split(artist).FirstOrDefault(), false);
        return new Track
        {
            Title = file,
            Artist = artist,
            AlbumArtist = albumArtist,
            AlbumArtistFromTag = false,
            Album = "Prem Poojari",
            TrackNumber = number,
            FilePath = TestPaths.Primary("Music", "Prem Poojari", file + ".mp3"),
            AlbumId = Track.ComputeAlbumId(albumArtist, "Prem Poojari"),
        };
    }

    /// <summary>One soundtrack the library first split into one album per singer (#178).</summary>
    private static List<Track> Soundtrack() => new()
    {
        Untagged("01", "K. J. Yesudas", 1),
        Untagged("02", "K. S. Chithra", 2),
        Untagged("03", "M. G. Sreekumar, K. S. Chithra", 3),
    };

    private void Put(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private List<string> Loops() => Directory
        .EnumerateFiles(Path.GetDirectoryName(_persistence.GetAnimatedCoverPath(Guid.Empty, null, ".mp4"))!, "*.mp4", SearchOption.AllDirectories)
        .ToList();

    [Fact]
    public void Grouping_TakesASongsOwnLoopAlong_LeavingNoCopyUnderTheOldKey()
    {
        var tracks = Soundtrack();
        var song = tracks[1];
        var oldLoop = _persistence.GetAnimatedCoverPath(song.AlbumId, song.Id, ".mp4");
        Put(oldLoop, Loop);

        var moves = AlbumGrouping.Apply(tracks);
        LibraryService.CarryAlbumKeyedFiles(_persistence, moves, tracks);

        var newLoop = _persistence.GetAnimatedCoverPath(song.AlbumId, song.Id, ".mp4");
        Assert.Equal(Loop, File.ReadAllBytes(newLoop));
        Assert.False(File.Exists(oldLoop));
        Assert.Single(Loops());
    }

    [Fact]
    public void Grouping_TheSplitAlbumsLoops_EndAsOneFile()
    {
        // Each part fetched the same store loop on opening its page: three copies, one per singer.
        var tracks = Soundtrack();
        var oldIds = tracks.Select(t => t.AlbumId).Distinct().ToList();
        Assert.Equal(3, oldIds.Count);
        foreach (var id in oldIds) Put(_persistence.GetAnimatedCoverPath(id, null, ".mp4"), Loop);

        var moves = AlbumGrouping.Apply(tracks);
        LibraryService.CarryAlbumKeyedFiles(_persistence, moves, tracks);

        var kept = Assert.Single(Loops());
        Assert.Equal(_persistence.GetAnimatedCoverPath(tracks[0].AlbumId, null, ".mp4"), kept);
    }

    [Fact]
    public void Grouping_AKeyThatKeepsSongs_KeepsItsLoop_AndADifferentLoopIsNeverDeleted()
    {
        var tracks = Soundtrack();
        var stays = new Track { Id = Guid.NewGuid(), AlbumId = tracks[0].AlbumId, Album = "Prem Poojari", Title = "Elsewhere" };
        var keptKey = _persistence.GetAnimatedCoverPath(tracks[0].AlbumId, null, ".mp4");
        var otherKey = _persistence.GetAnimatedCoverPath(tracks[1].AlbumId, null, ".mp4");
        Put(keptKey, Loop);
        Put(otherKey, Loop.Reverse().ToArray());        // differs from what lands on the new key

        var moves = AlbumGrouping.Apply(tracks);
        LibraryService.CarryAlbumKeyedFiles(_persistence, moves, tracks.Append(stays).ToList());

        Assert.True(File.Exists(keptKey));               // "Elsewhere" still shows it
        Assert.True(File.Exists(otherKey));              // not a copy: a choice, kept
        Assert.True(File.Exists(_persistence.GetAnimatedCoverPath(tracks[0].AlbumId, null, ".mp4")));
    }

    [Fact]
    public void UndoGrouping_GivesEachPartItsLoopBack()
    {
        var tracks = Soundtrack();
        var oldIds = tracks.Select(t => t.AlbumId).ToList();
        foreach (var id in oldIds.Distinct()) Put(_persistence.GetAnimatedCoverPath(id, null, ".mp4"), Loop);
        var song = tracks[2];
        Put(_persistence.GetAnimatedCoverPath(song.AlbumId, song.Id, ".mp4"), Loop.Reverse().ToArray());

        var moves = AlbumGrouping.Apply(tracks);
        LibraryService.CarryAlbumKeyedFiles(_persistence, moves, tracks);
        var grouped = tracks[0].AlbumId;

        // Undo: each song back on its own key, the files carried the way the grouping took them.
        var back = tracks.Select((t, i) => new AlbumGrouping.Move(t.Id, grouped, oldIds[i])).ToList();
        for (var i = 0; i < tracks.Count; i++) tracks[i].AlbumId = oldIds[i];
        LibraryService.CarryAlbumKeyedFiles(_persistence, back, tracks);

        foreach (var id in oldIds.Distinct())
            Assert.Equal(Loop, File.ReadAllBytes(_persistence.GetAnimatedCoverPath(id, null, ".mp4")));
        Assert.Equal(Loop.Reverse().ToArray(), File.ReadAllBytes(_persistence.GetAnimatedCoverPath(song.AlbumId, song.Id, ".mp4")));
        Assert.False(File.Exists(_persistence.GetAnimatedCoverPath(grouped, null, ".mp4")));
        Assert.Equal(4, Loops().Count);
    }
}
