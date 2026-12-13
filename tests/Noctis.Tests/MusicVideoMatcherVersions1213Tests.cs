using Noctis.Services;
using Noctis.Services.YouTube;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-13: the music video matcher kept its own word list and never read the song's own version.
/// An a cappella, instrumental or live recording took the standard music video (nothing counted
/// against it), and the standard song took an "(A Cappella)" or "(アカペラ)" video (the list had only
/// "instrumental", "live" … in plain English). Versions are now read with the words Other Versions
/// uses (MatchText.AnalyzeTitle): the song's and the video's must be the same.
/// The animated-artwork matcher already keeps versions apart (only edition words are stripped).
/// </summary>
public class MusicVideoMatcherVersions1213Tests
{
    private static YouTubeVideoInfo Video(string title, double seconds = 215, string channel = "ArtistVEVO") =>
        new("id" + Math.Abs(title.GetHashCode()), title, channel, seconds, 50_000_000, ChannelVerified: true);

    private static readonly YouTubeVideoInfo Official = Video("Artist - Song (Official Music Video)");

    [Theory]
    [InlineData("Song (A Cappella)")]
    [InlineData("Song (Acapella Version)")]
    [InlineData("Song (Instrumental)")]
    [InlineData("Song (Inst.)")]
    [InlineData("Song - Live")]
    [InlineData("Song (Live at Wembley)")]
    [InlineData("Song (アカペラver.)")]
    [InlineData("Song (Acoustic)")]
    public void AnotherVersionOfTheSong_DoesNotTakeTheStandardVideo(string songTitle)
    {
        Assert.Null(MusicVideoMatcher.PickBest(new[] { Official }, "Artist", songTitle, 210));
        Assert.True(MusicVideoMatcher.Score(Official, "Artist", songTitle, 210) < MusicVideoMatcher.Score(Official, "Artist", "Song", 210));
    }

    [Theory]
    [InlineData("Artist - Song (A Cappella) [Official Video]")]
    [InlineData("Artist - Song (Acapella)")]
    [InlineData("Artist - Song (アカペラ)")]
    [InlineData("Artist - Song (Off Vocal)")]
    [InlineData("Artist - Song (Unplugged) [Official Video]")]
    public void TheStandardSong_DoesNotTakeAnotherVersionsVideo(string videoTitle)
    {
        var other = Video(videoTitle);
        Assert.Same(Official, MusicVideoMatcher.PickBest(new[] { other, Official }, "Artist", "Song", 210));
        Assert.True(MusicVideoMatcher.Score(other, "Artist", "Song", 210) < MusicVideoMatcher.Threshold);
    }

    [Theory]
    [InlineData("Song (Live)", "Artist - Song (Live at Wembley) [Official Video]")]
    [InlineData("Song - Live", "Artist - Song LIVE (Official Video)")]
    [InlineData("Song (A Cappella)", "Artist - Song (Acapella) [Official Video]")]
    [InlineData("Song (Acoustic)", "Artist - Song (Acoustic Version) [Official Music Video]")]
    public void AVersion_TakesThatVersionsVideo_OverTheStandardOne(string songTitle, string videoTitle)
    {
        var same = Video(videoTitle);
        Assert.Same(same, MusicVideoMatcher.PickBest(new[] { Official, same }, "Artist", songTitle, 210));
    }

    [Theory]
    [InlineData("Live Forever", "Oasis - Live Forever (Official Video)")]     // "live" is the title
    [InlineData("Song (Remastered 2011)", "Artist - Song (Official Music Video)")]
    [InlineData("Song (Radio Edit)", "Artist - Song (Official Music Video)")]  // the video is usually the radio edit
    public void TitleWordsAndEditionNotes_StillMatchTheOfficialVideo(string songTitle, string videoTitle)
    {
        var artist = songTitle == "Live Forever" ? "Oasis" : "Artist";
        var v = Video(videoTitle, channel: artist + "VEVO");
        Assert.Same(v, MusicVideoMatcher.PickBest(new[] { v }, artist, songTitle, 210));
    }

    // ── Animated artwork: versions were already kept apart ──

    [Theory]
    [InlineData("Album (Live)", "Album")]
    [InlineData("Album (A Cappella)", "Album")]
    [InlineData("Album (Instrumental)", "Album")]
    [InlineData("Album", "Album (Live)")]
    [InlineData("Album", "Album (Acoustic Versions)")]
    public void AnimatedArtwork_AnotherVersionOfTheAlbum_IsNotTheSameTitle(string candidate, string wanted)
        => Assert.True(AnimatedArtworkMatcher.TitleSimilarity(candidate, wanted) < AnimatedArtworkMatcher.SameTitle);
}
