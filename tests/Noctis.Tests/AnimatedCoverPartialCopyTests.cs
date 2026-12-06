using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// GitHub #287 follow-up: ImportAsync wrote straight into the loop's final name, so a copy that
/// failed partway (a source on a drive that went away, a full disk) left a cut-off file there,
/// which Resolve then played; and the album's previous loop was already deleted by then. The
/// copy goes to a ".part" beside it now and replaces the loop only once complete.
/// </summary>
public class AnimatedCoverPartialCopyTests : IDisposable
{
    private readonly TestPersistenceService _persistence = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "Noctis287part", Guid.NewGuid().ToString("N"));
    private readonly Track _song;

    public AnimatedCoverPartialCopyTests()
    {
        Directory.CreateDirectory(_dir);
        _persistence.EnsureAnimatedCoverDir();
        _song = new Track { Id = Guid.NewGuid(), AlbumId = Guid.NewGuid(), Album = "A", AlbumArtist = "B", FilePath = Path.Combine(_dir, "1.m4a") };
    }

    public void Dispose()
    {
        _persistence.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    /// <summary>Gives <paramref name="good"/> bytes, then fails like a drive that went away.</summary>
    private sealed class FailingStream(int good) : Stream
    {
        private int _given;
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_given >= good) throw new IOException("The device is not ready.");
            var n = Math.Min(count, good - _given);
            Array.Fill(buffer, (byte)7, offset, n);
            _given += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _given; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private string Source()
    {
        var p = Path.Combine(_dir, "pick.mp4");
        File.WriteAllBytes(p, new byte[100_000]);
        return p;
    }

    private List<string> LoopFolderFiles() => Directory
        .EnumerateFiles(Path.GetDirectoryName(_persistence.GetAnimatedCoverPath(_song.AlbumId, null, ".mp4"))!, "*", SearchOption.AllDirectories)
        .ToList();

    [Fact]
    public async Task ACopyThatFailsPartway_LeavesNoCutOffLoop_AndKeepsTheAlbumsPreviousOne()
    {
        var albumLoop = _persistence.GetAnimatedCoverPath(_song.AlbumId, null, ".mp4");
        var previous = Enumerable.Range(0, 5000).Select(i => (byte)i).ToArray();
        File.WriteAllBytes(albumLoop, previous);
        var svc = new AnimatedCoverService(_persistence) { OpenSource = _ => new FailingStream(40_000) };

        await Assert.ThrowsAsync<IOException>(() => svc.ImportAsync(_song, Source(), AnimatedCoverScope.Album));

        Assert.Equal(previous, File.ReadAllBytes(albumLoop));
        Assert.Equal(albumLoop, svc.Resolve(_song));
        Assert.Equal(new[] { albumLoop }, LoopFolderFiles());          // no ".part" left either
    }

    [Fact]
    public async Task ACopyThatFailsPartway_WithNoLoopBefore_ResolvesToNone()
    {
        var svc = new AnimatedCoverService(_persistence) { OpenSource = _ => new FailingStream(40_000) };

        await Assert.ThrowsAsync<IOException>(() => svc.ImportAsync(_song, Source(), AnimatedCoverScope.Track));

        Assert.Null(svc.Resolve(_song));
        Assert.Empty(LoopFolderFiles());
    }

    [Fact]
    public void AStalePartFromACrash_IsSweptAtStartUp_AFreshOneStays()
    {
        var stale = _persistence.GetAnimatedCoverPath(_song.AlbumId, null, ".mp4") + ".part";
        var fresh = _persistence.GetAnimatedCoverPath(Guid.NewGuid(), null, ".mp4") + ".part";
        File.WriteAllBytes(stale, new byte[10]);
        File.WriteAllBytes(fresh, new byte[10]);
        File.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-2));

        new AnimatedCoverService(_persistence).ReclaimDuplicates();

        Assert.False(File.Exists(stale));
        Assert.True(File.Exists(fresh));
    }

    [Fact]
    public async Task ACompleteCopy_ReplacesTheLoop_AndLeavesNoPart()
    {
        var albumLoop = _persistence.GetAnimatedCoverPath(_song.AlbumId, null, ".mp4");
        File.WriteAllBytes(albumLoop, new byte[] { 1, 2, 3 });
        var svc = new AnimatedCoverService(_persistence);
        var src = Source();

        var dst = await svc.ImportAsync(_song, src, AnimatedCoverScope.Album);

        Assert.Equal(albumLoop, dst);
        Assert.Equal(File.ReadAllBytes(src), File.ReadAllBytes(dst));
        Assert.Equal(new[] { albumLoop }, LoopFolderFiles());
    }
}
