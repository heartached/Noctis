using Noctis.Services.YouTube;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// Review 12-01 (Halil: "sometimes it loads at 360p"): the automatic match took a fan re-upload
/// whose length equals the album track over the artist's official video (Take On Me: a 360p
/// re-upload instead of the official 4K video; Blinding Lights: a "(Music Video)" upload by
/// another channel instead of the official one, 63 s longer for its intro). Fixtures are real
/// yt-dlp search results saved 12-01 (ytsearch8, flat; "hello" came back without channel or
/// view data, as flat searches sometimes do). The length and title stay the gate; within it the
/// official upload wins.
/// </summary>
public class MusicVideoMatcherOfficialTests
{
    private static IReadOnlyList<YouTubeVideoInfo> Results(string name) =>
        YtDlpParsing.ParseVideoInfos(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "MusicVideoSearch", name + ".jsonl")));

    [Theory]
    [InlineData("takeonme", "a-ha", "Take On Me", 225, "djV11Xbc914")]              // official 4K, 19 s longer; was ZKspel3BEog (360p re-upload, exact length)
    [InlineData("blindinglights", "The Weeknd", "Blinding Lights", 200, "4NRXx6U8ABQ")] // official, 63 s intro; was ozSQPSnQOSQ (fan "Music Video", exact length)
    [InlineData("hello", "Adele", "Hello", 295, "YQHsXMglC9A")]                     // official, 72 s longer, no channel data in the results
    [InlineData("billiejean", "Michael Jackson", "Billie Jean", 294, "Zi_XLOBDo_Y")]
    [InlineData("bohemian", "Queen", "Bohemian Rhapsody", 355, "fJ9rUzIMcZQ")]       // channel "Queen Official"
    public void TheOfficialVideoWins_OverExactLengthReUploadsAndLyricVideos(string fixture, string artist, string title, double seconds, string expected)
    {
        var best = MusicVideoMatcher.PickBest(Results(fixture), artist, title, seconds);
        Assert.Equal(expected, best?.Id);
    }

    [Theory]
    [InlineData("blindinglights", "The Weeknd", "Save Your Tears", 215)]
    [InlineData("takeonme", "a-ha", "The Sun Always Shines on T.V.", 307)]
    [InlineData("billiejean", "Michael Jackson", "Beat It", 258)]
    public void AnotherSongOfTheSameArtist_IsNeverPicked(string fixture, string artist, string title, double seconds)
    {
        Assert.Null(MusicVideoMatcher.PickBest(Results(fixture), artist, title, seconds));
    }

    [Theory]
    [InlineData("takeonme", "a-ha", "Take On Me", 225, "djV11Xbc914")]
    [InlineData("blindinglights", "The Weeknd", "Blinding Lights", 200, "4NRXx6U8ABQ")]
    [InlineData("billiejean", "Michael Jackson", "Billie Jean", 294, "Zi_XLOBDo_Y")]
    public void ThePickDoesNotDependOnYouTubesOrder(string fixture, string artist, string title, double seconds, string expected)
    {
        // YouTube's order varies between searches (12-01: the app took the Take On Me re-upload on
        // a run where it ranked first; the scores were tied and the earlier one won).
        Assert.Equal(expected, MusicVideoMatcher.PickBest(Results(fixture).Reverse().ToList(), artist, title, seconds)?.Id);
    }
}
