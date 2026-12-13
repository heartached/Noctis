using Noctis.Services;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-13: the phone app's folder scan (AndroidFileSystemSource, SAF: no paths, so neither
/// MusicVideoClips.IsSongClip nor AnimatedCoverLocator.IsAlbumLoop can look at the disk) still
/// imported a song's music video clip and the album's cover.mp4 as songs, which the desktop scan
/// stopped on 12-01 and 12-12. The same rules, read from the folder listing the scan already has.
/// </summary>
public class PhoneScanClips1213Tests
{
    private static readonly string[] Album = { "01 Song.flac", "01 Song.mp4", "02 Other.m4a", "cover.mp4", "cover.jpg", "Lone.mp4" };

    [Theory]
    [InlineData("01 Song.mp4")]        // the song's clip beside it
    [InlineData("01 song.MKV")]        // any clip extension, any case
    [InlineData("cover.mp4")]          // the album's loop
    [InlineData("COVER.WEBM")]
    public void ClipsAndTheAlbumsLoop_BesideSongs_AreNotSongs(string name)
        => Assert.True(MusicVideoClips.IsNotASongInListing(name, Album.Append(name).Distinct().ToList()));

    [Theory]
    [InlineData("01 Song.flac")]
    [InlineData("02 Other.m4a")]
    [InlineData("Lone.mp4")]           // a video with no song of its name stays importable
    public void SongsAndLoneVideos_StayImportable(string name)
        => Assert.False(MusicVideoClips.IsNotASongInListing(name, Album));

    [Fact]
    public void ACoverMp4AloneInAFolder_StaysImportable_AsOnTheDesktop()
        => Assert.False(MusicVideoClips.IsNotASongInListing("cover.mp4", new[] { "cover.mp4", "cover.jpg" }));

    [Fact]
    public void AnAudioFileOfTheClipsName_ThatIsNoctisOwnTempCopy_DoesNotCount()
        => Assert.False(MusicVideoClips.IsNotASongInListing("Song.mp4", new[] { "Song.mp4", ".noctis-1234.flac" }));

    [Fact]
    public void AClipInAVideosFolder_BesideItsSong_IsNotASong()
    {
        Assert.True(MusicVideoClips.IsNotASongInListing("01 Song.mp4", new[] { "01 Song.mp4" }, "Videos", Album));
        Assert.False(MusicVideoClips.IsNotASongInListing("Lone2.mp4", new[] { "Lone2.mp4" }, "Videos", Album));
        // Not a videos folder: the folder above does not count.
        Assert.False(MusicVideoClips.IsNotASongInListing("01 Song.mp4", new[] { "01 Song.mp4" }, "Extras", Album));
    }

    [Fact]
    public void TheListingRule_AgreesWithTheDesktopScan()
    {
        var dir = Directory.CreateTempSubdirectory("noctis-phone-scan-").FullName;
        try
        {
            foreach (var n in Album) File.WriteAllBytes(Path.Combine(dir, n), new byte[] { 1 });
            foreach (var n in Album)
            {
                var path = Path.Combine(dir, n);
                var desktop = MusicVideoClips.IsSongClip(path) || AnimatedCoverLocator.IsAlbumLoop(path);
                Assert.Equal(desktop, MusicVideoClips.IsNotASongInListing(n, Album));
            }
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }
}
