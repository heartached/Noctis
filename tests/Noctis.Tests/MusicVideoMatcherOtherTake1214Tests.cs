using Noctis.Services.YouTube;
using Xunit;

namespace Noctis.Tests;

/// <summary>
/// 12-14 (owner): "Faust Arp" by Radiohead (In Rainbows, 130 s) was matched to YFYp_AK8G3w
/// "Radiohead - Faust Arp (Scotch Mist)", the band's film performance, not the album recording.
/// A named take after the song's title that the version words do not know is now another
/// performance, unless the artist's own channel calls it the official video. The neutral notes
/// below are the ones live searches of 12-14 showed on official videos (27 songs, 270 results).
/// </summary>
public class MusicVideoMatcherOtherTake1214Tests
{
    [Fact]
    public void FaustArp_TheScotchMistTake_IsNoLongerTaken()
    {
        var scotchMist = new YouTubeVideoInfo("YFYp_AK8G3w", "Radiohead - Faust Arp (Scotch Mist)", "Radiohead", 137, 1_336_375, true);
        var album = new YouTubeVideoInfo("PRc0iMRoIoc", "Faust Arp", "Radiohead", 130, 4_420_605, true);
        Assert.Equal("Scotch Mist", MusicVideoMatcher.OtherTake(scotchMist.Title, "Radiohead", "Faust Arp", "In Rainbows"));
        Assert.True(MusicVideoMatcher.Score(scotchMist, "Radiohead", "Faust Arp", 130, "In Rainbows") < MusicVideoMatcher.Threshold);
        Assert.Same(album, MusicVideoMatcher.PickBest(new[] { scotchMist, album }, "Radiohead", "Faust Arp", 130, "In Rainbows"));
        Assert.Null(MusicVideoMatcher.PickBest(new[] { scotchMist }, "Radiohead", "Faust Arp", 130, "In Rainbows"));
    }

    [Theory]
    [InlineData("BTS (방탄소년단) 'Dynamite' Official MV (Choreography ver.)", "BTS", "Dynamite", "Choreography ver.")]
    [InlineData("Arctic Monkeys  - 505 | Reading Festival 2022", "Arctic Monkeys", "505", "Reading Festival 2022")]
    [InlineData("Mark Forster - Chöre (Willkommen bei den Hartmanns Version)", "Mark Forster", "Chöre", "Willkommen bei den Hartmanns Version")]
    [InlineData("Videotape | Radiohead | From The Basement", "Radiohead", "Videotape", "From The Basement")]
    [InlineData("Billie Eilish - What Was I Made For? (From The Motion Picture \"Barbie\") [The Barbie Montage]", "Billie Eilish", "What Was I Made For?", "The Barbie Montage")]
    [InlineData("Frank Ocean - Skyline To (432hz)", "Frank Ocean", "Skyline To", "432hz")]
    public void ANamedTake_IsAnotherPerformance(string videoTitle, string artist, string title, string note) =>
        Assert.Equal(note, MusicVideoMatcher.OtherTake(videoTitle, artist, title));

    [Theory]
    // What it is, in English and other languages.
    [InlineData("a-ha - Take On Me (Official Video) [4K]", "a-ha", "Take On Me", null)]
    [InlineData("Daddy Yankee - Gasolina (Video Oficial)", "Daddy Yankee", "Gasolina", null)]
    [InlineData("Stromae - Alors on danse (Clip officiel)", "Stromae", "Alors on danse", null)]
    [InlineData("Mark Forster - Chöre (Offizielles Video)", "Mark Forster", "Chöre", null)]
    [InlineData("STROMAE - Alors on danse (official videoclip)", "Stromae", "Alors on danse", null)]
    [InlineData("Artist - 曲 (公式)", "Artist", "曲", null)]
    [InlineData("BLACKPINK - ‘뚜두뚜두 (DDU-DU DDU-DU)’ M/V", "BLACKPINK", "DDU-DU DDU-DU", null)]
    [InlineData("BTS (방탄소년단) 'Dynamite' Official MV", "BTS", "Dynamite", null)]
    [InlineData("Taylor Swift - Anti-Hero (Official Lyric Video)", "Taylor Swift", "Anti-Hero", null)]
    [InlineData("Pink Floyd - Comfortably Numb (Visualizer)", "Pink Floyd", "Comfortably Numb", null)]
    // Quality, remaster, edit.
    [InlineData("Queen – Bohemian Rhapsody (Official Video Remastered)", "Queen", "Bohemian Rhapsody", null)]
    [InlineData("Queen - Bohemian Rhapsody (Official Video Remastered 4K - 50FPS)", "Queen", "Bohemian Rhapsody", null)]
    [InlineData("Gotye - Somebody That I Used to Know (2015 Remaster)", "Gotye", "Somebody That I Used To Know", null)]
    [InlineData("Daddy Yankee - Gasolina [2004] 4K Remastered 60fps", "Daddy Yankee", "Gasolina", null)]
    [InlineData("Artist - Song (Explicit)", "Artist", "Song", null)]
    [InlineData("Skyline To (Clean) - Frank Ocean", "Frank Ocean", "Skyline To", null)]
    [InlineData("Artist - Song (Radio Edit) [HD]", "Artist", "Song", null)]
    // Credits, sources, subtitles, the song's own title and album.
    [InlineData("Gotye - Somebody That I Used To Know (feat. Kimbra) [Official Music Video]", "Gotye feat. Kimbra", "Somebody That I Used To Know", null)]
    [InlineData("Lil Yachty - Song (Official Video) [Dir. by Cole Bennett]", "Lil Yachty", "Song", null)]
    [InlineData("Artist - Song (Prod. by Someone)", "Artist", "Song", null)]
    [InlineData("Dua Lipa - Dance The Night (From Barbie The Album) [Official Music Video]", "Dua Lipa", "Dance The Night", null)]
    [InlineData("Billie Eilish - What Was I Made For? (From The Motion Picture \"Barbie\")", "Billie Eilish", "What Was I Made For?", null)]
    [InlineData("Childish Gambino - This Is America (Official Video) | LEGENDADO", "Childish Gambino", "This Is America", null)]
    [InlineData("Gotye, Kimbra - Somebody That I Used To Know (Sub. Español + Lyrics)", "Gotye", "Somebody That I Used To Know", null)]
    [InlineData("505 - Arctic Monkeys (2007)", "Arctic Monkeys", "505", null)]
    [InlineData("ROSALÍA - MALAMENTE  (Cap.1: Augurio)", "ROSALÍA", "MALAMENTE (Cap.1: Augurio)", null)]
    public void NeutralNotes_AreTheSongsOwnVideo(string videoTitle, string artist, string title, string? expected) =>
        Assert.Equal(expected, MusicVideoMatcher.OtherTake(videoTitle, artist, title));

    [Fact]
    public void TheAlbumsName_IsNeutral()
    {
        Assert.Null(MusicVideoMatcher.OtherTake("HUMBLE - Kendrick Lamar (DAMN)", "Kendrick Lamar", "HUMBLE.", "DAMN."));
        Assert.Equal("DAMN", MusicVideoMatcher.OtherTake("HUMBLE - Kendrick Lamar (DAMN)", "Kendrick Lamar", "HUMBLE."));
    }

    [Fact]
    public void TheArtistsChannel_CallingItTheOfficialVideo_IsTaken()
    {
        var own = new YouTubeVideoInfo("aaaaaaaaaa1", "Radiohead - Faust Arp (Scotch Mist) (Official Video)", "Radiohead", 137, 2_000_000, true);
        var other = own with { Id = "aaaaaaaaaa2", Channel = "Some Fan", ChannelVerified = false, ViewCount = 5_000 };
        Assert.True(MusicVideoMatcher.Score(own, "Radiohead", "Faust Arp", 130) >= MusicVideoMatcher.Threshold);
        Assert.True(MusicVideoMatcher.Score(other, "Radiohead", "Faust Arp", 130) < MusicVideoMatcher.Threshold);
    }

    [Fact]
    public void TheMatcherVersion_IsBumped_SoOlderMatchesAreSearchedAgain() =>
        Assert.True(MusicVideoMatcher.Version >= 6);
}
