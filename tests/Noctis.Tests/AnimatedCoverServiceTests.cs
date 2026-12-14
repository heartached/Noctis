using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

public class AnimatedCoverServiceTests : IDisposable
{
    private readonly TestPersistenceService _persistence = new();
    private readonly string _libraryRoot;
    private readonly AnimatedCoverService _svc;

    public AnimatedCoverServiceTests()
    {
        _libraryRoot = Path.Combine(Path.GetTempPath(), "NoctisAnim", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_libraryRoot);
        _svc = new AnimatedCoverService(_persistence);
    }

    public void Dispose()
    {
        _persistence.Dispose();
        try { if (Directory.Exists(_libraryRoot)) Directory.Delete(_libraryRoot, true); } catch { }
    }

    private Track NewTrack(out string folder)
    {
        folder = Path.Combine(_libraryRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var audioPath = Path.Combine(folder, "song.flac");
        File.WriteAllBytes(audioPath, new byte[] { 0 });
        return new Track
        {
            FilePath = audioPath,
            AlbumId = Guid.NewGuid(),
            Id = Guid.NewGuid(),
            Album = "X",
            AlbumArtist = "Y"
        };
    }

    private static void Touch(string path) => File.WriteAllBytes(path, new byte[] { 1 });

    [Fact]
    public void Resolve_IgnoresTheSongsOwnClip_ItIsTheMusicVideo()
    {
        // A same-name clip beside the song is what MusicVideoLocator finds; treating it as
        // an animated cover too showed the clip cropped into the square cover slot the
        // moment "Music videos" was off (Discord, aaron 2026-09-21).
        var t = NewTrack(out var folder);
        Touch(Path.Combine(folder, "song.mp4"));
        Touch(Path.Combine(folder, "cover.mp4"));

        Assert.Equal(Path.Combine(folder, "cover.mp4"), _svc.Resolve(t));
        Assert.Equal(Path.Combine(folder, "song.mp4"), Noctis.Helpers.MusicVideoLocator.Find(t.FilePath));
    }

    [Fact]
    public void Resolve_OnlyTheSongsOwnClip_IsNotAnAnimatedCover()
    {
        var t = NewTrack(out var folder);
        Touch(Path.Combine(folder, "song.webm"));

        Assert.Null(_svc.Resolve(t));
    }

    [Fact]
    public void Resolve_FallsBackToAlbumSidecar()
    {
        var t = NewTrack(out var folder);
        Touch(Path.Combine(folder, "cover.webm"));

        var result = _svc.Resolve(t);

        Assert.Equal(Path.Combine(folder, "cover.webm"), result);
    }

    [Fact]
    public void Resolve_FallsBackToTrackCache()
    {
        var t = NewTrack(out _);
        var cachePath = _persistence.GetAnimatedCoverPath(t.AlbumId, t.Id, ".mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        Touch(cachePath);

        var result = _svc.Resolve(t);

        Assert.Equal(cachePath, result);
    }

    [Fact]
    public void Resolve_FallsBackToAlbumCache()
    {
        var t = NewTrack(out _);
        var cachePath = _persistence.GetAnimatedCoverPath(t.AlbumId, null, ".mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
        Touch(cachePath);

        var result = _svc.Resolve(t);

        Assert.Equal(cachePath, result);
    }

    [Fact]
    public void Resolve_PrefersTrackCacheOverAlbumCache()
    {
        var t = NewTrack(out _);
        var trackCache = _persistence.GetAnimatedCoverPath(t.AlbumId, t.Id, ".mp4");
        var albumCache = _persistence.GetAnimatedCoverPath(t.AlbumId, null, ".mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(trackCache)!);
        Touch(trackCache);
        Touch(albumCache);

        var result = _svc.Resolve(t);

        Assert.Equal(trackCache, result);
    }

    [Fact]
    public void Resolve_ReturnsNullWhenNothingPresent()
    {
        var t = NewTrack(out _);
        Assert.Null(_svc.Resolve(t));
    }

    [Fact]
    public async Task ImportAsync_Track_WritesTrackScopedCacheFile()
    {
        // A song's own loop is one that differs from its album's (GitHub #287: with no album
        // loop, or the same one, the song shares the album's file instead).
        var t = NewTrack(out var folder);
        var albumSrc = Path.Combine(folder, "album.mp4");
        File.WriteAllBytes(albumSrc, new byte[] { 1, 1, 1 });
        await _svc.ImportAsync(t, albumSrc, AnimatedCoverScope.Album);
        var src = Path.Combine(folder, "src.mp4");
        File.WriteAllBytes(src, new byte[] { 9, 9, 9 });

        var dst = await _svc.ImportAsync(t, src, AnimatedCoverScope.Track);

        Assert.Equal(_persistence.GetAnimatedCoverPath(t.AlbumId, t.Id, ".mp4"), dst);
        Assert.True(File.Exists(dst));
        Assert.Equal(new byte[] { 9, 9, 9 }, File.ReadAllBytes(dst));
    }

    [Fact]
    public async Task ImportAsync_Album_WritesAlbumScopedCacheFile()
    {
        var t = NewTrack(out var folder);
        var src = Path.Combine(folder, "src.webm");
        File.WriteAllBytes(src, new byte[] { 1, 2, 3 });

        var dst = await _svc.ImportAsync(t, src, AnimatedCoverScope.Album);

        Assert.Equal(_persistence.GetAnimatedCoverPath(t.AlbumId, null, ".webm"), dst);
        Assert.True(File.Exists(dst));
    }

    [Fact]
    public async Task ImportAsync_Overwrites_ExistingEntry()
    {
        var t = NewTrack(out var folder);
        var src1 = Path.Combine(folder, "a.mp4"); File.WriteAllBytes(src1, new byte[] { 1 });
        var src2 = Path.Combine(folder, "b.mp4"); File.WriteAllBytes(src2, new byte[] { 2 });

        await _svc.ImportAsync(t, src1, AnimatedCoverScope.Album);
        var dst = await _svc.ImportAsync(t, src2, AnimatedCoverScope.Album);

        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(dst));
    }

    /// <summary>12-14: a loop on screen is held open the way a playing cover holds it (shared for
    /// reading, writing and deleting); Windows refuses to move a file over it with "access
    /// denied", not the sharing violation the retry waited out, so saving a new loop over the
    /// one playing failed at once. It is retried until the cover lets go.</summary>
    [Fact]
    public async Task ImportAsync_OverALoopStillPlaying_WaitsForItToLetGo()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows' rename-over rule");
        var t = NewTrack(out var folder);
        var src1 = Path.Combine(folder, "a.mp4"); File.WriteAllBytes(src1, new byte[] { 1 });
        var src2 = Path.Combine(folder, "b.mp4"); File.WriteAllBytes(src2, new byte[] { 2 });
        var dst = await _svc.ImportAsync(t, src1, AnimatedCoverScope.Album);

        var playing = new FileStream(dst, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        _ = Task.Delay(400).ContinueWith(_ => playing.Dispose());
        var again = await _svc.ImportAsync(t, src2, AnimatedCoverScope.Album);

        Assert.Equal(dst, again);
        Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(dst));
    }

    [Fact]
    public async Task Remove_DeletesBothScopeEntries()
    {
        // Resolve falls back track → album, so Remove must clear both scopes or the
        // cover keeps showing (a track-scoped dialog couldn't remove an album cover).
        var t = NewTrack(out var folder);
        var src = Path.Combine(folder, "src.mp4"); File.WriteAllBytes(src, new byte[] { 1 });
        var other = Path.Combine(folder, "other.mp4"); File.WriteAllBytes(other, new byte[] { 2 });
        var albumDst = await _svc.ImportAsync(t, src, AnimatedCoverScope.Album);
        var trackDst = await _svc.ImportAsync(t, other, AnimatedCoverScope.Track);
        Assert.NotEqual(albumDst, trackDst);

        await _svc.RemoveAsync(t, AnimatedCoverScope.Track);

        Assert.False(File.Exists(trackDst));
        Assert.False(File.Exists(albumDst));
    }

    [Fact]
    public async Task Remove_DoesNotDeleteSidecars()
    {
        var t = NewTrack(out var folder);
        var sidecar = Path.Combine(folder, "song.mp4");
        Touch(sidecar);

        await _svc.RemoveAsync(t, AnimatedCoverScope.Track);
        await _svc.RemoveAsync(t, AnimatedCoverScope.Album);

        Assert.True(File.Exists(sidecar));
    }
}
