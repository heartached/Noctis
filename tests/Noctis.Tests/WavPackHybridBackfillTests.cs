using Noctis.Models;
using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// #281 follow-up: the scan marks a hybrid WavPack file (lossy without its correction file) now,
/// but a library indexed before that kept it "lossless" until the file changed, since a rescan
/// skips unchanged files. A one-time pass (schema v15) reads each local .wv's first block header
/// and marks the hybrid ones; lossless ones and the file dates are left alone.
/// </summary>
public class WavPackHybridBackfillTests : IDisposable
{
    private readonly FolderMetadataBackfillTests.BackfillTestPersistence _persistence = new();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "NoctisTests", Guid.NewGuid().ToString("N"));

    public WavPackHybridBackfillTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _persistence.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private Track Indexed(string name, bool hybrid)
    {
        var bytes = Convert.FromBase64String(AudioFormatClassificationTests.TinyWavPack);
        if (hybrid) bytes[24] |= 0x8;
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return new Track
        {
            Id = Guid.NewGuid(), FilePath = path, Title = name, Artist = "A", AlbumArtist = "A", Album = "B",
            AlbumId = Track.ComputeAlbumId("A", "B"), Duration = TimeSpan.FromSeconds(1), FileSize = bytes.Length,
            SourceType = SourceType.Local, LastModified = DateTime.UtcNow, DateAdded = DateTime.UtcNow,
            Codec = "WavPack Version 1040 Audio", // as the scan stored it before the hybrid check
        };
    }

    private static async Task WaitUntil(Func<bool> condition, int budgetMs = 30000)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (Environment.TickCount64 < deadline && !condition())
            await Task.Delay(50);
    }

    [Fact]
    public async Task OldLibrary_HybridWavPack_BecomesLossy_Once()
    {
        var hybrid = Indexed("hybrid.wv", hybrid: true);
        var lossless = Indexed("lossless.wv", hybrid: false);
        var stamp = hybrid.LastModified;
        Assert.True(hybrid.IsLossless); // the stale row
        _persistence.LibraryTracks.AddRange(new[] { hybrid, lossless });
        _persistence.Settings.MetadataSchemaVersion = 14;

        var library = new LibraryService(new MetadataService(), _persistence, new SqliteLibraryIndexService(_persistence),
            new FolderMetadataBackfillTests.FakeAuditTrail());
        await library.LoadAsync();
        await WaitUntil(() => _persistence.Settings.MetadataSchemaVersion == 16);

        Assert.Equal(16, _persistence.Settings.MetadataSchemaVersion);
        Assert.False(hybrid.IsLossless);
        Assert.EndsWith(MetadataService.WavPackHybridSuffix, hybrid.Codec);
        Assert.True(lossless.IsLossless);
        Assert.Equal("WavPack Version 1040 Audio", lossless.Codec);
        Assert.Equal(stamp, hybrid.LastModified); // no forced rescan
        // What a fresh scan of the same file stores now, so both agree.
        Assert.Equal(new MetadataService().ReadTrackMetadata(hybrid.FilePath)!.Codec, hybrid.Codec);
    }
}
